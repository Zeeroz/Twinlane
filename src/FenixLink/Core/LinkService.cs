using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FenixLink.Audio;
using FenixLink.Link;

using FenixLink.Util;

using static FenixLink.Util.Loc;

namespace FenixLink.Core;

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

    // PC de stream
    private AudioLinkSender? _sender;
    private AudioLinkReceiver? _micReceiver;
    private string? _micReceiverDevice;
    private bool _vbCableMissing;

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
        Task.Run(() =>
        {
            lock (_gate)
            {
                ApplyReturn();
                ApplyShare();
                ApplyMicReceiver();
                if (s.Role != PcRole.Game || !s.ForwardMic) StopMicSender();
            }
        }).Wait();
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
            _receiver = new AudioLinkReceiver(LinkDiscovery.AudioPort, AudioDevices.Resolve(_s.ReturnDeviceId, capture: false), "FenixLink retour audio");
            Log.Info($"Retour audio : lecture sur « {_receiver.DeviceName ?? "aucune sortie"} »" + (_receiver.Error != null ? " ; erreur " + _receiver.Error : ""));
            _receiverDevice = _s.ReturnDeviceId;
        }
        if (_receiver != null) _receiver.Volume = (float)_s.ReturnVolume;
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
            _sender = new AudioLinkSender(_discovery) { ExcludeSelf = _micReceiver != null };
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
                : AudioDevices.Resolve(_s.MicOutputDeviceId, capture: false);
            _vbCableMissing = device == null;
            Log.Info(device == null ? "Micro du joueur : VB-CABLE introuvable" : $"Micro du joueur : lecture dans « {device.FriendlyName} »");
            if (device != null)
            {
                _micReceiver = new AudioLinkReceiver(LinkDiscovery.MicPort, device, "FenixLink micro du PC de jeu");
                _micReceiverDevice = _s.MicOutputDeviceId;
            }
        }
        if (!want) _vbCableMissing = false;
        if (_micReceiver != null) _micReceiver.Volume = (float)_s.MicLinkVolume;

        _discovery.WantsMic = _micReceiver != null;
        if (_sender != null) _sender.ExcludeSelf = _micReceiver != null;
    }

    /// <summary>Après installation de VB-CABLE : le prendre tout de suite.</summary>
    public void RecheckMicOutput()
    {
        Task.Run(() => { lock (_gate) ApplyMicReceiver(); }).Wait();
    }

    private int _tick;

    private void Tick()
    {
        lock (_gate)
        {
            _tick++;
            if (_s.Role == PcRole.Stream)
            {
                // VB-CABLE installé pendant que FenixLink tourne : on le prend dès qu'il apparaît.
                if (_s.ReceiveMic && _micReceiver == null && _tick % 5 == 0) ApplyMicReceiver();
                return;
            }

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
            if (_micSender != null && (_micSender.DeviceId != device || _micSender.Error != null)) StopMicSender();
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
            if (m == null) return "";
            if (m.Error != null) return m.Error;
            string into = m.DeviceName ?? T("la sortie choisie", "the chosen output");
            return m.Receiving && m.Source != null
                ? T("Micro de ", "Mic from ") + $"{_discovery.NameOf(m.Source) ?? m.Source.ToString()} → {into} · {m.LatencyMs:0} ms"
                : T("En attente du micro du PC de jeu → ", "Waiting for the gaming PC mic → ") + into;
        }
    }

    public bool VbCableMissing => _vbCableMissing;
    public bool ShareExcludesObs => _sender?.ExcludesObs ?? false;
    public bool ShareConnected => _sender is { Targets.Length: > 0 };
    public string? DiscoveryError => _discovery.Error;
    public LinkPeer? FirstPeer(PcRole role) => _discovery.Peers(role).FirstOrDefault();
    public string? PeerNameOf(System.Net.IPAddress? ip) => ip != null ? _discovery.NameOf(ip) : null;
    public double ReturnLatencyMs => _receiver is { Receiving: true } r ? r.LatencyMs : 0;
    public double MicLatencyMs => _micReceiver is { Receiving: true } m ? m.LatencyMs : 0;

    /// <summary>Annonce ou retire le flux Direct GPU sur le réseau local (vu automatiquement par le plugin OBS).</summary>
    public void SetDirectStreamAnnouncement(bool active, string sourceName, int port)
    {
        _discovery.StreamActive = active;
        _discovery.StreamSourceName = string.IsNullOrWhiteSpace(sourceName) ? "FenixLink" : sourceName.Trim();
        _discovery.DirectPort = port;
    }

    public void Dispose()
    {
        _timer.Dispose();
        lock (_gate)
        {
            StopMicSender();
            _micReceiver?.Dispose();
            _sender?.Dispose();
            _receiver?.Dispose();
        }
        _discovery.Dispose();
    }
}
