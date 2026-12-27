using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Twinlane.Audio;
using Twinlane.Core;
using Twinlane.Util;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

using static Twinlane.Util.Loc;

namespace Twinlane.Link;

/// <summary>Format des paquets audio : en-tête de 12 octets puis PCM 16 bits stéréo entrelacé.</summary>
internal static class AudioPacket
{
    public const uint Magic = 0x31414C46; // "FLA1"
    public const int HeaderSize = 12;
    public const int Frames = AudioCaptureSource.SampleRate / 200; // 5 ms : un paquet tient dans une trame Ethernet
    public const int Size = HeaderSize + Frames * 4;

    public static void WriteHeader(byte[] packet, uint seq, int frames)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(0), Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), seq);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(8), (ushort)frames);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(10), 0);
    }

    public static void WriteFrame(byte[] packet, int frame, float left, float right)
    {
        int o = HeaderSize + frame * 4;
        BinaryPrimitives.WriteInt16LittleEndian(packet.AsSpan(o), ToPcm(left));
        BinaryPrimitives.WriteInt16LittleEndian(packet.AsSpan(o + 2), ToPcm(right));
    }

    private static short ToPcm(float x) => (short)Math.Clamp((int)MathF.Round(x * 32767f), short.MinValue, short.MaxValue);

    /// <summary>Adresses pré-sérialisées : l'envoi ne crée aucun objet.</summary>
    public static SocketAddress[] Targets(IEnumerable<LinkPeer> peers, int port) =>
        peers.Select(p => p.Address).Distinct().Select(a => new IPEndPoint(a, port).Serialize()).ToArray();

    public static void Send(Socket socket, byte[] packet, SocketAddress[] targets)
    {
        foreach (var t in targets)
        {
            try { socket.SendTo(packet.AsSpan(0, Size), SocketFlags.None, t); }
            catch { /* réseau momentanément indisponible */ }
        }
    }
}

/// <summary>
/// PC de stream : capture le son du PC et l'envoie aux PC de jeu qui le demandent.
/// Sont exclus : OBS (sinon le joueur réentend son propre jeu) et Twinlane lui-même
/// (qui joue le micro du joueur dans VB-CABLE : sinon il s'entendrait parler).
/// </summary>
internal sealed class AudioLinkSender : IDisposable
{
    private static readonly string[] ObsNames = { "obs64", "obs32", "obs" };

    private readonly LinkDiscovery _discovery;
    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly object _gate = new(); // tenu très brièvement : partagé avec le thread audio
    // Mode simple : une capture « tout sauf un processus ».
    private AudioCaptureSource? _source;
    private int _excludedPid = -1;
    // Mode applications : une capture par application qui joue du son (quand OBS et Twinlane sont à exclure tous les deux).
    private readonly Dictionary<int, AudioCaptureSource> _apps = new();
    private Thread? _thread, _watchThread;
    private readonly ManualResetEventSlim _stop = new(false);
    private volatile SocketAddress[] _targets = Array.Empty<SocketAddress>();
    private volatile bool _running;

    public float Volume { get; set; } = 1f;
    public float Peak { get; private set; }
    public string? Error { get; private set; }
    /// <summary>Vrai quand OBS est exclu de la capture.</summary>
    public bool ExcludesObs { get; private set; }
    /// <summary>Twinlane joue quelque chose sur ce PC (le micro du joueur) : il faut l'exclure aussi.</summary>
    public bool ExcludeSelf { get; set; }
    public string[] Targets { get; private set; } = Array.Empty<string>();
    /// <summary>Applications capturées en mode « par application » (diagnostic).</summary>
    public string[] CapturedApps { get; private set; } = Array.Empty<string>();

    public AudioLinkSender(LinkDiscovery discovery) => _discovery = discovery;

    public void Start()
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(Run) { IsBackground = true, Name = "Twinlane partage audio", Priority = ThreadPriority.Highest };
        _thread.Start();
        _watchThread = new Thread(Watch) { IsBackground = true, Name = "Twinlane partage (surveillance)" };
        _watchThread.Start();
    }

    /// <summary>
    /// Tout ce qui peut prendre du temps (recherche d'OBS, ouverture de captures, liste des PC) :
    /// à part, pour que le thread audio envoie ses blocs de 5 ms sans jamais attendre.
    /// </summary>
    private void Watch()
    {
        var sw = Stopwatch.StartNew();
        double nextCapture = 0;
        while (_running)
        {
            try
            {
                var peers = _discovery.Peers(PcRole.Game).Where(p => p.WantsReturn).ToList();
                _targets = AudioPacket.Targets(peers, LinkDiscovery.AudioPort);
                Targets = peers.Select(p => p.Machine).Distinct().ToArray();

                if (sw.Elapsed.TotalSeconds >= nextCapture)
                {
                    nextCapture = sw.Elapsed.TotalSeconds + 2;
                    EnsureCapture();
                }
            }
            catch (Exception ex)
            {
                Error = ex.Message;
                Log.WarnThrottled("share-watch", "Partage du son : " + ex.Message, TimeSpan.FromMinutes(1));
            }
            _stop.Wait(500);
        }
    }

    private void Run()
    {
        using var mmcss = MmcssScope.Enter("Pro Audio");
        using var timer = new PrecisionTimer();
        const int block = AudioPacket.Frames;
        var left = new float[block];
        var right = new float[block];
        var packet = new byte[AudioPacket.Size];
        uint seq = 0;
        var sw = Stopwatch.StartNew();
        long produced = 0;

        while (_running)
        {
            try
            {
                long target = (long)(sw.Elapsed.TotalSeconds * AudioCaptureSource.SampleRate);
                if (target - produced > AudioCaptureSource.SampleRate / 5) produced = target - block;

                while (produced + block <= target && _running)
                {
                    Array.Clear(left);
                    Array.Clear(right);
                    float peak = 0;
                    lock (_gate)
                    {
                        if (_source != null)
                        {
                            _source.Volume = Volume;
                            _source.MixInto(left, right, block);
                            peak = _source.Peak;
                        }
                        foreach (var app in _apps.Values)
                        {
                            app.Volume = Volume;
                            app.MixInto(left, right, block);
                            peak = Math.Max(peak, app.Peak);
                        }
                    }
                    Peak = peak;

                    var targets = _targets;
                    if (targets.Length > 0)
                    {
                        AudioPacket.WriteHeader(packet, seq++, block);
                        for (int i = 0; i < block; i++) AudioPacket.WriteFrame(packet, i, left[i], right[i]);
                        AudioPacket.Send(_socket, packet, targets);
                    }
                    produced += block;
                }
            }
            catch (Exception ex)
            {
                Log.WarnThrottled("share-loop", "Partage du son : " + ex, TimeSpan.FromSeconds(30));
                Thread.Sleep(20);
            }

            long due = (produced + block) * Stopwatch.Frequency / AudioCaptureSource.SampleRate;
            timer.Wait(due - sw.ElapsedTicks);
        }
    }

    /// <summary>(Re)crée la capture quand OBS démarre ou s'arrête, quand le micro VB-CABLE s'active, ou après une erreur.</summary>
    private void EnsureCapture()
    {
        var obs = FindObs();
        bool self = ExcludeSelf;

        // OBS et Twinlane à exclure ensemble : la capture par processus n'exclut qu'un seul arbre,
        // on capture donc chaque application qui joue du son, sauf ces deux-là.
        if (self && obs.Count > 0)
        {
            EnsureAppCaptures(obs);
            return;
        }

        int exclude = obs.Count > 0 ? obs.Min() : Environment.ProcessId;
        ClearApps();
        if (_source != null && _source.Error == null && exclude == _excludedPid && !DefaultOutputMoved(_source)) return;
        SetSource(null);

        if (ProcessLoopbackCapture.TryCreate(exclude, exclude: true, out var cap, out _))
        {
            try
            {
                SetSource(new AudioCaptureSource(cap!, "Son du PC de stream"));
                _excludedPid = exclude;
                ExcludesObs = obs.Count > 0;
                Error = null;
                Log.Info($"Partage : capture de tout le son sauf {(obs.Count > 0 ? "OBS" : "Twinlane")} (PID {exclude})");
                return;
            }
            catch { cap!.Dispose(); }
        }

        // Windows trop ancien : capture classique de la sortie par défaut (OBS n'est alors pas exclu).
        var device = AudioDevices.Resolve(null, capture: false);
        if (device == null) { Error = T("Aucune sortie audio trouvée.", "No audio output found."); return; }
        try
        {
            SetSource(new AudioCaptureSource(device, loopback: true));
            _excludedPid = exclude;
            ExcludesObs = false;
            Error = null;
        }
        catch (Exception ex) { device.Dispose(); Error = ex.Message; }
    }

    private static bool DefaultOutputMoved(AudioCaptureSource source) =>
        source.EndpointId != null && AudioDevices.ResolveId(null, capture: false) is { } id && id != source.EndpointId;

    /// <summary>Met en place une capture déjà ouverte ; l'ancienne est fermée hors du verrou.</summary>
    private void SetSource(AudioCaptureSource? source)
    {
        AudioCaptureSource? old;
        lock (_gate) { old = _source; _source = source; }
        old?.Dispose();
    }

    /// <summary>Garde les applications de <paramref name="keep"/>, ajoute <paramref name="add"/>, ferme le reste hors du verrou.</summary>
    private void SetApps(HashSet<int> keep, Dictionary<int, AudioCaptureSource> add)
    {
        var old = new List<AudioCaptureSource>();
        lock (_gate)
        {
            foreach (var pid in _apps.Keys.ToList())
            {
                if (keep.Contains(pid)) continue;
                old.Add(_apps[pid]);
                _apps.Remove(pid);
            }
            foreach (var kv in add) _apps[kv.Key] = kv.Value;
        }
        foreach (var a in old) a.Dispose();
    }

    private void ClearApps()
    {
        if (_apps.Count > 0) SetApps(new HashSet<int>(), new Dictionary<int, AudioCaptureSource>());
        CapturedApps = Array.Empty<string>();
    }

    private void EnsureAppCaptures(List<int> obs)
    {
        var tree = ProcessTree.Snapshot();
        var excluded = new List<int>(obs) { Environment.ProcessId };
        var wanted = PickApps(AudioSessionPids(), tree, excluded);

        SetSource(null);
        _excludedPid = -1;

        // Seul le thread de surveillance modifie _apps : la lecture sans verrou est sûre ici.
        var keep = _apps.Where(kv => wanted.Contains(kv.Key) && kv.Value.Error == null).Select(kv => kv.Key).ToHashSet();
        var add = new Dictionary<int, AudioCaptureSource>();
        foreach (var pid in wanted)
        {
            if (keep.Contains(pid)) continue;
            if (!ProcessLoopbackCapture.TryCreate(pid, exclude: false, out var cap, out _)) continue;
            try { add[pid] = new AudioCaptureSource(cap!, "Application " + pid); }
            catch { cap!.Dispose(); }
        }
        SetApps(keep, add);

        ExcludesObs = true;
        Error = null;
        var apps = _apps.Keys.Select(NameOf).ToArray();
        if (!apps.SequenceEqual(CapturedApps)) Log.Info("Partage : capture par application : " + string.Join(", ", apps));
        CapturedApps = apps;
    }

    /// <summary>
    /// Garde les processus à capturer : pas OBS ni Twinlane ni leurs enfants, pas un parent qui les contient
    /// (l'inclure les inclurait aussi), et pas un enfant d'un processus déjà pris (sinon le son serait doublé).
    /// </summary>
    internal static HashSet<int> PickApps(IEnumerable<int> sessionPids, Dictionary<int, int> tree, List<int> excluded)
    {
        var candidates = new HashSet<int>();
        foreach (var pid in sessionPids)
        {
            if (pid <= 4) continue; // sons système
            if (excluded.Any(e => ProcessTree.IsInTree(tree, pid, e))) continue;
            if (excluded.Any(e => ProcessTree.IsInTree(tree, e, pid))) continue;
            candidates.Add(pid);
        }
        var result = new HashSet<int>();
        foreach (var pid in candidates)
        {
            bool hasAncestor = tree.TryGetValue(pid, out var parent)
                               && candidates.Any(c => c != pid && ProcessTree.IsInTree(tree, parent, c));
            if (!hasAncestor) result.Add(pid);
        }
        return result;
    }

    /// <summary>Processus ayant une session audio sur une des sorties actives.</summary>
    internal static HashSet<int> AudioSessionPids()
    {
        var pids = new HashSet<int>();
        try
        {
            using var en = new MMDeviceEnumerator();
            foreach (var device in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                {
                    try
                    {
                        var sessions = device.AudioSessionManager.Sessions;
                        for (int i = 0; i < sessions.Count; i++)
                        {
                            using var s = sessions[i];
                            if (s.State == AudioSessionState.AudioSessionStateExpired || s.IsSystemSoundsSession) continue;
                            pids.Add((int)s.GetProcessID);
                        }
                    }
                    catch { /* sortie indisponible */ }
                }
            }
        }
        catch { /* pas d'audio */ }
        return pids;
    }

    private static string NameOf(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return p.ProcessName; }
        catch { return pid.ToString(); }
    }

    private static List<int> FindObs()
    {
        var list = new List<int>();
        foreach (var name in ObsNames)
        {
            var procs = Process.GetProcessesByName(name);
            foreach (var p in procs) { list.Add(p.Id); p.Dispose(); }
        }
        return list;
    }

    public void Dispose()
    {
        _running = false;
        _stop.Set();
        _thread?.Join(1000);
        void CloseAll() { SetSource(null); ClearApps(); }
        var watch = _watchThread;
        // Si une capture est en train de s'ouvrir, on n'attend pas : fermeture dès qu'elle a répondu.
        if (watch == null || watch.Join(1000)) CloseAll();
        else System.Threading.Tasks.Task.Run(() => { watch.Join(); CloseAll(); });
        _socket.Close();
    }
}

/// <summary>
/// PC de jeu : envoie le micro au PC de stream, qui le joue dans VB-CABLE pour Discord.
/// Aucun thread en plus : les paquets partent directement depuis la capture WASAPI (tampon de 10 ms).
/// Le micro n'est ouvert que tant qu'un PC de stream le demande.
/// </summary>
internal sealed class MicLinkSender : IDisposable
{
    private readonly LinkDiscovery _discovery;
    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly AudioCaptureSource _capture;
    private readonly byte[] _packet = new byte[AudioPacket.Size];
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private SocketAddress[] _targets = Array.Empty<SocketAddress>();
    private long _nextTargetsMs;
    private int _fill;
    private uint _seq;

    public string DeviceId { get; }
    public string DeviceName => _capture.DeviceName;
    public string? Error => _capture.Error;
    /// <summary>Identifiant du micro réellement ouvert.</summary>
    public string? EndpointId => _capture.EndpointId;
    public float Peak { get; private set; }
    public string[] Targets { get; private set; } = Array.Empty<string>();

    public MicLinkSender(LinkDiscovery discovery, string deviceId)
    {
        _discovery = discovery;
        DeviceId = deviceId;
        var device = AudioDevices.Resolve(deviceId, capture: true) ?? throw new InvalidOperationException(T("Aucun micro trouvé.", "No microphone found."));
        try { _capture = new AudioCaptureSource(device, loopback: false, bufferMs: 10, tap: OnSamples); }
        catch { device.Dispose(); throw; }
    }

    private void OnSamples(float[] interleaved, int frames)
    {
        long now = _clock.ElapsedMilliseconds;
        if (now >= _nextTargetsMs)
        {
            _nextTargetsMs = now + 500;
            var peers = _discovery.Peers(PcRole.Stream).Where(p => p.WantsMic).ToList();
            _targets = AudioPacket.Targets(peers, LinkDiscovery.MicPort);
            Targets = peers.Select(p => p.Machine).Distinct().ToArray();
        }

        float peak = 0;
        for (int f = 0; f < frames; f++)
        {
            float l = interleaved[f * 2], r = interleaved[f * 2 + 1];
            float a = MathF.Max(MathF.Abs(l), MathF.Abs(r));
            if (a > peak) peak = a;
            AudioPacket.WriteFrame(_packet, _fill++, l, r);
            if (_fill == AudioPacket.Frames)
            {
                AudioPacket.WriteHeader(_packet, _seq++, AudioPacket.Frames);
                AudioPacket.Send(_socket, _packet, _targets);
                _fill = 0;
            }
        }
        Peak = peak;
    }

    public void Dispose()
    {
        _capture.Dispose();
        _socket.Close();
    }
}
