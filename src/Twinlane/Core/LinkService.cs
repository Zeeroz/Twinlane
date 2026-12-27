using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Twinlane.Audio;
using Twinlane.Link;

using Twinlane.Util;

using static Twinlane.Util.Loc;

namespace Twinlane.Core;

/// <summary>
/// Lien audio entre les deux PC, indépendant du flux vidéo :
/// le PC de stream partage son son (joué dans le casque du PC de jeu),
/// le PC de jeu envoie son micro (joué dans VB-CABLE sur le PC de stream, pour Discord).
/// </summary>
public sealed class LinkService : IDisposable
{
    public const string VbCableUrl = "https://vb-audio.com/Cable/";

    private readonly LinkDiscovery _discovery = new();
    private readonly object _gate = new();
    private readonly Timer _timer;
    private AppSettings _s = new();

    // PC de jeu
    private AudioLinkReceiver? _receiver;
    private string? _receiverDevice;
    private MicLinkSender? _micSender;
    private string? _micSenderError;
    private int _micIdleTicks;
    private readonly System.Net.Sockets.Socket _gameAudioTx = new(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
    private readonly byte[] _gameAudioPacket = new byte[AudioPacket.Size];
    private readonly object _gameAudioTxGate = new();
    private volatile System.Net.SocketAddress[] _gameAudioTargets = Array.Empty<System.Net.SocketAddress>();
    private uint _gameAudioSeq;

    // PC de stream
    private AudioLinkSender? _sender;
    private AudioLinkReceiver? _micReceiver;
    private string? _micReceiverDevice;
    private AudioLinkReceiver? _gameAudioReceiver;
    private string? _gameAudioReceiverDevice;
    private bool _vbCableMissing;
    private bool _vbCableMissingLogged;
    private bool _micOutputMissing;

    public PcRole Role => _discovery.Role;
    public bool IsSharing => _sender != null;
    public bool IsReturnOn => _receiver != null;

    public float ReturnPeak => _receiver?.Peak ?? 0;
    public float SharePeak => _sender?.Peak ?? 0;
    public float MicLinkPeak => _micReceiver?.Peak ?? 0;
    public float MicSendPeak => _micSender?.Peak ?? 0;

    public LinkService()
    {
        // Vérifie chaque seconde s'il faut ouvrir ou fermer le micro (PC de jeu) et si VB-CABLE est apparu (PC de stream).
        _timer = new Timer(_ => { try { Tick(); } catch { /* ignoré */ } }, null, 1000, 1000);
    }

    /// <summary>Applique les réglages : rôle annoncé, retour et micro (PC de jeu), partage et VB-CABLE (PC de stream).</summary>
    public void Apply(AppSettings s)
    {
        _s = s;
        _discovery.Role = s.Role;
        _discovery.WantsReturn = s.Role == PcRole.Game && s.ReturnAudio;

        // WASAPI préfère être initialisé hors du thread UI (STA).
        WaitBriefly(Task.Run(() =>
        {
            lock (_gate)
            {
                if (_disposed) return;
                ApplyReturn();
                ApplyShare();
                ApplyMicReceiver();
                ApplyGameAudioReceiver();
                if (s.Role != PcRole.Game || !s.ForwardMic) StopMicSender();
            }
        }), "Réglage du lien audio");
    }

    /// <summary>Attend la fin d'un réglage audio, mais ne fige jamais l'interface : un pilote bloqué finira en arrière-plan.</summary>
    private static void WaitBriefly(Task task, string what)
    {
        task.ContinueWith(t => Log.Error(what, t.Exception!.InnerException), TaskContinuationOptions.OnlyOnFaulted);
        try
        {
            if (!task.Wait(3000)) Log.Warn(what + " : le périphérique audio met du temps à répondre");
        }
        catch (AggregateException) { /* déjà journalisé */ }
    }

    private void ApplyReturn()
    {
        bool want = _s.Role == PcRole.Game && _s.ReturnAudio;
        if (!want || _receiverDevice != _s.ReturnDeviceId)
        {
            _receiver?.Dispose();
            _receiver = null;
        }
        if (want && _receiver == null)
        {
            _receiver = new AudioLinkReceiver(LinkDiscovery.AudioPort, AudioDevices.Resolve(_s.ReturnDeviceId, capture: false), "Twinlane retour audio");
            LogOpened("Retour audio", _receiver);
            _receiverDevice = _s.ReturnDeviceId;
        }
        if (_receiver != null) _receiver.Volume = (float)_s.ReturnVolume;
    }

    private static void LogOpened(string what, AudioLinkReceiver r)
    {
        if (r.Error != null) Log.WarnThrottled("rx-" + what, $"{what} : {r.Error}", TimeSpan.FromMinutes(1));
        else Log.Info($"{what} : lecture sur « {r.DeviceName ?? "aucune sortie"} » ({r.OutputSampleRate} Hz)");
    }

    /// <summary>
    /// Vrai si la lecture est morte ou si Windows donnerait maintenant une autre sortie
    /// (casque débranché puis rebranché, sortie par défaut changée).
    /// </summary>
    private static bool NeedsReopen(AudioLinkReceiver? r, Func<string?> wantedId) =>
        r != null && (r.Failed || wantedId() != r.DeviceId);

    /// <summary>Toutes les 3 s : rouvre les sorties audio perdues, sans que l'utilisateur ait à relancer Twinlane.</summary>
    private void RecoverReceivers()
    {
        if (NeedsReopen(_receiver, () => AudioDevices.ResolveId(_s.ReturnDeviceId, capture: false)))
        {
            LogReopen("Retour audio", _receiver!);
            _receiver!.Dispose();
            _receiver = null;
            ApplyReturn();
        }
        if (NeedsReopen(_micReceiver, () => string.IsNullOrEmpty(_s.MicOutputDeviceId) ? AudioDevices.FindVbCableId() : AudioDevices.ResolveExactId(_s.MicOutputDeviceId)))
        {
            LogReopen("Micro du joueur", _micReceiver!);
            _micReceiver!.Dispose();
            _micReceiver = null;
            ApplyMicReceiver();
        }
        if (NeedsReopen(_gameAudioReceiver, () => AudioDevices.ResolveExactId(_s.GameAudioOutputDeviceId)))
        {
            LogReopen("Son du jeu", _gameAudioReceiver!);
            _gameAudioReceiver!.Dispose();
            _gameAudioReceiver = null;
            ApplyGameAudioReceiver();
        }
    }

    /// <summary>Nombre de réouvertures automatiques (diagnostic) : doit rester à 0 quand rien ne change.</summary>
    internal int Reopened { get; private set; }

    private void LogReopen(string what, AudioLinkReceiver r)
    {
        Reopened++;
        Log.WarnThrottled("rx-reopen-" + what, $"{what} : réouverture de la sortie ({r.Error ?? "périphérique changé ou muet"})", TimeSpan.FromMinutes(1));
    }

    private void ApplyShare()
    {
        bool want = _s.Role == PcRole.Stream && _s.ShareAudio;
        if (!want)
        {
            _sender?.Dispose();
            _sender = null;
        }
        else if (_sender == null)
        {
            _sender = new AudioLinkSender(_discovery) { ExcludeSelf = _micReceiver != null || _gameAudioReceiver != null };
            Log.Info("Partage du son de ce PC démarré");
            _sender.Start();
        }
        if (_sender != null) _sender.Volume = (float)_s.ShareVolume;
    }

    private void ApplyMicReceiver()
    {
        bool want = _s.Role == PcRole.Stream && _s.ReceiveMic;
        if (!want || _micReceiverDevice != _s.MicOutputDeviceId)
        {
            _micReceiver?.Dispose();
            _micReceiver = null;
            _micReceiverDevice = null;
        }
        if (want && _micReceiver == null)
        {
            var device = string.IsNullOrEmpty(_s.MicOutputDeviceId)
                ? AudioDevices.FindVbCable()
                : AudioDevices.ResolveExact(_s.MicOutputDeviceId, capture: false); // jamais les enceintes à la place
            _vbCableMissing = device == null && string.IsNullOrEmpty(_s.MicOutputDeviceId);
            _micOutputMissing = device == null && !_vbCableMissing;
            if (device == null)
            {
                if (!_vbCableMissingLogged)
                {
                    _vbCableMissingLogged = true;
                    Log.Info(_micOutputMissing ? "Micro du joueur : sortie choisie introuvable" : "Micro du joueur : VB-CABLE introuvable");
                }
            }
            else
            {
                _vbCableMissingLogged = false;
                _micReceiver = new AudioLinkReceiver(LinkDiscovery.MicPort, device, "Twinlane micro du PC de jeu");
                _micReceiverDevice = _s.MicOutputDeviceId;
                LogOpened("Micro du joueur", _micReceiver);
            }
        }
        if (!want)
        {
            _vbCableMissing = false;
            _micOutputMissing = false;
            _vbCableMissingLogged = false;
        }
        if (_micReceiver != null) _micReceiver.Volume = (float)_s.MicLinkVolume;

        _discovery.WantsMic = _micReceiver != null;
        if (_sender != null) _sender.ExcludeSelf = _micReceiver != null || _gameAudioReceiver != null;
    }

    private void ApplyGameAudioReceiver()
    {
        bool want = _s.Role == PcRole.Stream && !string.IsNullOrEmpty(_s.GameAudioOutputDeviceId);
        if (!want || _gameAudioReceiverDevice != _s.GameAudioOutputDeviceId)
        {
            _gameAudioReceiver?.Dispose();
            _gameAudioReceiver = null;
            _gameAudioReceiverDevice = null;
        }
        if (want && _gameAudioReceiver == null)
        {
            var device = AudioDevices.ResolveExact(_s.GameAudioOutputDeviceId, capture: false);
            if (device != null)
            {
                _gameAudioReceiver = new AudioLinkReceiver(LinkDiscovery.GameAudioPort, device, "Twinlane son du jeu → Discord");
                _gameAudioReceiverDevice = _s.GameAudioOutputDeviceId;
                LogOpened("Son du jeu → câble virtuel", _gameAudioReceiver);
            }
            else
            {
                Log.WarnThrottled("game-audio-rx", "Son du jeu → câble virtuel : sortie sélectionnée introuvable", TimeSpan.FromMinutes(1));
            }
        }
        _discovery.WantsGameAudio = _gameAudioReceiver != null;
        if (_sender != null) _sender.ExcludeSelf = _micReceiver != null || _gameAudioReceiver != null;
    }

    public bool HasGameAudioTargets => _gameAudioTargets.Length > 0;

    /// <summary>PC de jeu : envoie un bloc de 5 ms du son du jeu pur (sans micro) aux PC de stream qui le demandent pour Discord.</summary>
    public void SendGameAudioBlock(ReadOnlySpan<float> left, ReadOnlySpan<float> right, int frames)
    {
        var targets = _gameAudioTargets;
        if (targets.Length == 0 || frames != AudioPacket.Frames) return;
        lock (_gameAudioTxGate)
        {
            AudioPacket.WriteHeader(_gameAudioPacket, unchecked(++_gameAudioSeq), frames);
            for (int i = 0; i < frames; i++)
                AudioPacket.WriteFrame(_gameAudioPacket, i, left[i], right[i]);
            AudioPacket.Send(_gameAudioTx, _gameAudioPacket, targets);
        }
    }

    /// <summary>Après installation de VB-CABLE : le prendre tout de suite.</summary>
    public void RecheckMicOutput()
    {
        WaitBriefly(Task.Run(() => { lock (_gate) { if (!_disposed) ApplyMicReceiver(); } }), "Sortie du micro");
    }

    private int _tick;
    private bool _disposed; // protégé par _gate
    private TimeSpan _lastStreamCpu;
    private DateTime _lastStreamCpuAt = DateTime.MinValue;

    private void Tick()
    {
        // Une ouverture de périphérique est peut-être en cours : on repassera dans une seconde.
        if (!Monitor.TryEnter(_gate)) return;
        try
        {
            if (_disposed) return;
            _tick++;
            if (_tick % 3 == 0) RecoverReceivers();
            if (_s.Role == PcRole.Stream)
            {
                // VB-CABLE / câble virtuel installé ou rebranché pendant que Twinlane tourne.
                if (_s.ReceiveMic && _micReceiver == null && _tick % 5 == 0) ApplyMicReceiver();
                if (!string.IsNullOrEmpty(_s.GameAudioOutputDeviceId) && _gameAudioReceiver == null && _tick % 5 == 0) ApplyGameAudioReceiver();
                if (_s.DetailedLogs && _tick % 5 == 0) LogStreamPcTelemetry();
                return;
            }

            // PC de jeu : met à jour la liste des PC de stream qui demandent le son du jeu (câble virtuel Discord).
            _gameAudioTargets = AudioPacket.Targets(
                _discovery.Peers(PcRole.Stream).Where(p => p.WantsGameAudio),
                LinkDiscovery.GameAudioPort);

            bool wanted = _s.Role == PcRole.Game && _s.ForwardMic
                          && _discovery.Peers(PcRole.Stream).Any(p => p.WantsMic);
            if (!wanted)
            {
                // Le micro reste ouvert quelques secondes (coupure réseau brève), puis on le libère.
                if (_micSender != null && ++_micIdleTicks >= 5) StopMicSender();
                return;
            }
            _micIdleTicks = 0;

            string device = _s.MicrophoneDeviceId ?? "";
            if (_micSender != null && (_micSender.DeviceId != device || _micSender.Error != null || (_tick % 3 == 0 && MicMoved(_micSender)))) StopMicSender();
            if (_micSender == null && (_micSenderError == null || _tick % 5 == 0))
            {
                try
                {
                    _micSender = new MicLinkSender(_discovery, device);
                    _micSenderError = null;
                    Log.Info($"Micro envoyé au PC de stream : « {_micSender.DeviceName} »");
                }
                catch (Exception ex) { _micSenderError = ex.Message; Log.WarnThrottled("mic-sender", "Envoi du micro impossible : " + ex.Message, TimeSpan.FromMinutes(1)); }
            }
        }
        finally { Monitor.Exit(_gate); }
    }

    /// <summary>Le micro choisi a été rebranché, ou le micro par défaut de Windows a changé.</summary>
    private static bool MicMoved(MicLinkSender m) =>
        AudioDevices.ResolveId(m.DeviceId, capture: true) is { } id && id != m.EndpointId;

    private void LogStreamPcTelemetry()
    {
        try
        {
            var now = DateTime.UtcNow;
            bool firstSample = _lastStreamCpuAt == DateTime.MinValue || (now - _lastStreamCpuAt).TotalSeconds > 30;
            double sec = firstSample ? 0 : Math.Max(0.5, (now - _lastStreamCpuAt).TotalSeconds);
            _lastStreamCpuAt = now;
            double cpuPct = 0;
            long wsMb = 0;
            int threads = 0;
            using (var proc = System.Diagnostics.Process.GetCurrentProcess())
            {
                var cur = proc.TotalProcessorTime;
                if (!firstSample && _lastStreamCpu != TimeSpan.Zero)
                    cpuPct = (cur - _lastStreamCpu).TotalSeconds / (sec * Environment.ProcessorCount) * 100.0;
                _lastStreamCpu = cur;
                wsMb = proc.WorkingSet64 / (1024 * 1024);
                threads = proc.Threads.Count;
            }
            var gamePeer = _discovery.Peers(PcRole.Game).FirstOrDefault();
            string peerStr = gamePeer != null ? $"{gamePeer.Machine}@{gamePeer.Address} (live={gamePeer.StreamActive})" : "aucun";
            string spanStr = firstSample ? "(init)" : $"{sec:0}s";
            Log.Info($"Télémétrie PC de stream {spanStr} : pair={peerStr} | CPU {cpuPct:0.0}% | RAM {wsMb} Mo ({threads} thr) | audio : {FormatAudioTelemetry()}");
        }
        catch { /* ignoré */ }
    }

    private void StopMicSender()
    {
        if (_micSender != null) Log.Info("Micro : envoi arrêté");
        _micSender?.Dispose();
        _micSender = null;
        _micIdleTicks = 0;
    }

    public void SetVolumes(double returnVolume, double shareVolume, double micLinkVolume)
    {
        var r = _receiver; if (r != null) r.Volume = (float)returnVolume;
        var t = _sender; if (t != null) t.Volume = (float)shareVolume;
        var m = _micReceiver; if (m != null) m.Volume = (float)micLinkVolume;
    }

    /// <summary>Une ligne d'état pour l'interface, ou null si rien à dire.</summary>
    public string? ReturnStatus
    {
        get
        {
            var r = _receiver;
            if (r == null) return null;
            if (r.Error != null) return r.Error;
            if (r.Receiving && r.Source != null) return T("Retour : ", "Return: ") + $"{_discovery.NameOf(r.Source) ?? r.Source.ToString()} · {r.LatencyMs:0} ms";
            var streams = _discovery.Peers(PcRole.Stream);
            return streams.Count > 0
                ? T($"Retour : {streams[0].Machine} trouvé, partage en pause", $"Return: {streams[0].Machine} found, sharing paused")
                : T("Retour : en attente du PC de stream…", "Return: waiting for the streaming PC…");
        }
    }

    /// <summary>PC de jeu : état de l'envoi du micro vers Discord.</summary>
    public string? MicSendStatus
    {
        get
        {
            if (_s.Role != PcRole.Game || !_s.ForwardMic) return null;
            var m = _micSender;
            if (m != null)
            {
                if (m.Error != null) return T("Micro : ", "Mic: ") + m.Error;
                return m.Targets.Length > 0 ? T("Micro envoyé à ", "Mic sent to ") + string.Join(", ", m.Targets) : T("Micro : connexion…", "Mic: connecting…");
            }
            if (_micSenderError != null) return T("Micro : ", "Mic: ") + _micSenderError;
            return null;
        }
    }

    public bool IsSendingMic => _micSender is { Targets.Length: > 0 };

    public string ShareStatus
    {
        get
        {
            var t = _sender;
            if (t == null) return T("Partage en pause", "Sharing paused");
            if (t.Error != null) return t.Error;
            var targets = t.Targets;
            return targets.Length > 0 ? T("Envoyé à ", "Sent to ") + string.Join(", ", targets) : T("En attente du PC de jeu…", "Waiting for the gaming PC…");
        }
    }

    /// <summary>PC de stream : état du micro du PC de jeu vers VB-CABLE.</summary>
    public string MicReceiveStatus
    {
        get
        {
            if (!_s.ReceiveMic) return T("Micro du PC de jeu désactivé", "Gaming PC mic turned off");
            if (_vbCableMissing) return ""; // l'encart « VB-CABLE n'est pas installé » s'affiche à la place
            var m = _micReceiver;
            if (m == null) return _micOutputMissing ? T("Sortie choisie débranchée ou introuvable", "Chosen output unplugged or not found") : "";
            if (m.Error != null) return m.Error;
            string into = m.DeviceName ?? T("la sortie choisie", "the chosen output");
            return m.Receiving && m.Source != null
                ? T("Micro de ", "Mic from ") + $"{_discovery.NameOf(m.Source) ?? m.Source.ToString()} → {into} · {m.LatencyMs:0} ms"
                : T("En attente du micro du PC de jeu → ", "Waiting for the gaming PC mic → ") + into;
        }
    }

    public bool VbCableMissing => _vbCableMissing;
    public bool HasMicReceiver => _micReceiver != null;
    public bool ShareExcludesObs => _sender?.ExcludesObs ?? false;
    public bool ShareConnected => _sender is { Targets.Length: > 0 };
    public string? DiscoveryError => _discovery.Error;
    public LinkPeer? FirstPeer(PcRole role) => _discovery.Peers(role).FirstOrDefault();
    public string? PeerNameOf(System.Net.IPAddress? ip) => ip != null ? _discovery.NameOf(ip) : null;
    public double ReturnLatencyMs => _receiver is { Receiving: true } r ? r.LatencyMs : 0;
    public double MicLatencyMs => _micReceiver is { Receiving: true } m ? m.LatencyMs : 0;

    /// <summary>Résumé diagnostique des flux audio réseau (latence, tampon, coupures, rattrapages).</summary>
    public string FormatAudioTelemetry()
    {
        var parts = new System.Collections.Generic.List<string>(3);
        var r = _receiver;
        if (r != null)
        {
            parts.Add(r.Receiving
                ? $"retour {r.LatencyMs:0.0} ms (buf {r.FillMs:0.0}/{r.BufferMs:0.0} ms, {r.Underruns} coup., {r.Concealed} masqués, {r.DriftSkips} dérives, {r.PacketsReceived} pkt)"
                : "retour inactif");
        }
        var m = _micReceiver;
        if (m != null)
        {
            parts.Add(m.Receiving
                ? $"microRx {m.LatencyMs:0.0} ms (buf {m.FillMs:0.0}/{m.BufferMs:0.0} ms, {m.Underruns} coup., {m.Concealed} masqués, {m.DriftSkips} dérives)"
                : "microRx inactif");
        }
        var g = _gameAudioReceiver;
        if (g != null)
        {
            parts.Add(g.Receiving
                ? $"jeuRx {g.LatencyMs:0.0} ms (buf {g.FillMs:0.0}/{g.BufferMs:0.0} ms, {g.OutputSampleRate} Hz, {g.Underruns} coup., {g.Concealed} masqués, {g.DriftSkips} dérives)"
                : "jeuRx inactif");
        }
        var s = _sender;
        if (s != null)
        {
            parts.Add(s.Targets.Length > 0
                ? $"partage→{string.Join(',', s.Targets)} (OBS exclu={s.ExcludesObs})"
                : "partage en attente");
        }
        return parts.Count > 0 ? string.Join(" ; ", parts) : "aucun";
    }

    /// <summary>Annonce ou retire le flux Direct GPU sur le réseau local (vu automatiquement par le plugin OBS).</summary>
    public void SetDirectStreamAnnouncement(bool active, string sourceName, int port)
    {
        _discovery.StreamActive = active;
        _discovery.StreamSourceName = string.IsNullOrWhiteSpace(sourceName) ? "Twinlane" : sourceName.Trim();
        _discovery.DirectPort = port;
    }

    public void Dispose()
    {
        _timer.Dispose();
        // Fermeture bornée : un pilote audio bloqué ne doit pas empêcher Twinlane de se fermer.
        if (Monitor.TryEnter(_gate, 3000))
        {
            try
            {
                _disposed = true;
                StopMicSender();
                _micReceiver?.Dispose();
                _gameAudioReceiver?.Dispose();
                _sender?.Dispose();
                _receiver?.Dispose();
            }
            finally { Monitor.Exit(_gate); }
        }
        _gameAudioTx.Dispose();
        _discovery.Dispose();
    }
}
