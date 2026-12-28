using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Twinlane.Audio;
using Twinlane.Capture;
using Twinlane.Direct;
using Twinlane.Ndi;
using Twinlane.Util;

using static Twinlane.Util.Loc;

namespace Twinlane.Core;

public enum EngineState { Stopped, Starting, Live, Recovering, Error }

/// <summary>
/// Orchestre capture vidéo, mixage audio et émission :
/// - Mode Direct (par défaut) : capture DXGI → NV12 VRAM → encodeur GPU matériel (NVENC/AMF/QSV) → UDP (~3–5 ms).
/// - Mode NDI : capture DXGI → UYVY → NDI Runtime (compatible DistroAV).
/// </summary>
public sealed class StreamEngine : IDisposable
{
    private NdiSender? _sender;
    private NdiSender? _micSender;
    private DirectVideoSender? _directSender;
    private AudioMixer? _audio;
    private Thread? _videoThread;
    private volatile bool _running;
    // Numéro de session : un thread resté bloqué dans un pilote ne doit pas reprendre du service après Arrêt puis Départ.
    private volatile int _epoch;
    private Task _audioConfig = Task.CompletedTask;
    private volatile int _currentBitrateMbps;

    private DisplayInfo? _display;
    private TransportMode _transport;
    private DirectVideoCodec _directCodec;
    private int _directBitrateMbps;
    private int _directPort;
    private bool _lowLatencyCapture;
    private int _fps;
    private int _targetHeight;
    private bool _showCursor;
    private bool _gamePriority;

    private long _framesSent;
    private long _framesLate;
    private long _framesSkipped;
    private long _resChanges;
    private volatile bool _detailedLogs;

    public bool DetailedLogs
    {
        get => _detailedLogs;
        set => _detailedLogs = value;
    }

    public long FramesSkipped => Interlocked.Read(ref _framesSkipped);
    public event Action<EngineState, string?>? StateChanged;

    public EngineState State { get; private set; } = EngineState.Stopped;
    public string? StatusMessage { get; private set; }
    public bool IsRunning => _running;
    public TransportMode ActiveTransport => _transport;

    public long FramesSent => Interlocked.Read(ref _framesSent);
    public long FramesLate => Interlocked.Read(ref _framesLate);
    public int OutputWidth { get; private set; }
    public int OutputHeight { get; private set; }
    public string? SourceFullName { get; private set; }
    public string? GpuName { get; private set; }
    public string? EncoderName { get; private set; }
    public DirectVideoCodec ActiveCodec { get; private set; }
    /// <summary>Débit appliqué en ce moment : inférieur au réglage quand le réseau perd des paquets.</summary>
    public int CurrentBitrateMbps => _currentBitrateMbps;
    public long ChunksResent => _directSender?.ChunksResent ?? 0;
    /// <summary>Adresse d'écoute du direct (toutes par défaut ; boucle locale pour les essais).</summary>
    internal System.Net.IPAddress? BindAddress { get; init; }
    public double AvgEncodeMs => _directSender?.AvgEncodeMs ?? 0;
    public long DirectBytesSent => _directSender?.BytesSent ?? 0;
    /// <summary>Priorité GPU de la capture (-7 = derrière le jeu, 0 = normale).</summary>
    public int GpuPriority { get; private set; }

    public static void ApplyProcessPriority(bool low)
    {
        try
        {
            using var p = Process.GetCurrentProcess();
            p.PriorityClass = low ? ProcessPriorityClass.BelowNormal : ProcessPriorityClass.Normal;
            ProcessTuning.DisableThrottling();
        }
        catch { /* ignoré */ }
    }

    public int Connections => _transport == TransportMode.Direct
        ? (_directSender?.SubscriberCount ?? 0)
        : (_sender?.GetConnections() ?? 0);
    public System.Net.IPAddress? ConnectedPeerAddress => _directSender?.FirstSubscriberAddress;
    public float SystemPeak => _audio?.SystemPeak ?? 0;
    public float MicPeak => _audio?.MicPeak ?? 0;
    public string? AudioError => _audio?.SystemError ?? _audio?.MicError;

    public void Start(AppSettings s, DisplayInfo display)
    {
        if (_running) return;
        int epoch = ++_epoch;

        _display = display;
        _transport = s.Transport;
        _directCodec = s.DirectCodec;
        _directBitrateMbps = Math.Clamp(s.DirectBitrateMbps, 15, 200);
        _currentBitrateMbps = _directBitrateMbps;
        _directPort = s.DirectPort is > 1024 and < 65536 ? s.DirectPort : DirectProtocol.DefaultPort;
        _lowLatencyCapture = s.LowLatencyCapture;
        _fps = Math.Clamp(s.Fps, 10, 240);
        _targetHeight = s.TargetHeight;
        _showCursor = s.ShowCursor;
        _gamePriority = s.GamePriority;
        _detailedLogs = s.DetailedLogs;
        _framesSent = 0;
        _framesLate = 0;
        _framesSkipped = 0;
        _resChanges = 0;
        EncoderName = null;

        var name = string.IsNullOrWhiteSpace(s.SourceName) ? "Twinlane" : s.SourceName.Trim();

        if (_transport == TransportMode.Direct)
        {
            _directSender = new DirectVideoSender(_directPort, BindAddress);
            SourceFullName = $"{Environment.MachineName.ToUpperInvariant()} ({name}) · UDP:{_directPort}";
            Log.Info($"Direct GPU : écran {display.DeviceName}, {(_targetHeight == 0 ? "natif" : _targetHeight + "p")}{_fps}, " +
                     $"codec {_directCodec}, {_directBitrateMbps} Mbps, port {_directPort}, priorité au jeu {_gamePriority}");
            _audio = new AudioMixer(_directSender);
            ConfigureAudio(s);
            _audio.Start();
            App.Link?.SetDirectStreamAnnouncement(true, name, _directPort);
        }
        else
        {
            if (!NdiLib.TryInitialize())
                throw new InvalidOperationException(T("Runtime NDI® introuvable. Installe le « NDI 6 Runtime » gratuit puis relance Twinlane.", "NDI® Runtime not found. Install the free “NDI 6 Runtime”, then restart Twinlane."));

            _sender = new NdiSender(name);
            SourceFullName = $"{Environment.MachineName.ToUpperInvariant()} ({name})";
            _micSender = s.SeparateMicSource ? new NdiSender(name + " Micro") : null;
            Log.Info($"Direct NDI : écran {display.DeviceName}, {(_targetHeight == 0 ? "natif" : _targetHeight + "p")}{_fps}, source « {SourceFullName} »" +
                     $"{(_micSender != null ? " + Micro" : "")}, curseur {_showCursor}, basse latence {_lowLatencyCapture}, priorité au jeu {_gamePriority}");
            _audio = new AudioMixer(_sender, _micSender);
            ConfigureAudio(s);
            _audio.Start();
        }

        _running = true;
        SetState(EngineState.Starting, null);
        _videoThread = new Thread(_transport == TransportMode.Direct ? () => DirectVideoLoop(epoch) : () => NdiVideoLoop(epoch))
        {
            IsBackground = true,
            Name = _transport == TransportMode.Direct ? "Twinlane Direct GPU" : "Twinlane vidéo NDI",
            Priority = _gamePriority ? ThreadPriority.Normal : ThreadPriority.AboveNormal,
        };
        if (_transport == TransportMode.Direct) _videoThread.SetApartmentState(ApartmentState.MTA);
        _videoThread.Start();
    }

    public void ConfigureAudio(AppSettings s)
    {
        var a = _audio;
        if (a == null) return;
        // Ouvrir un périphérique audio peut prendre plusieurs secondes : jamais sur le thread de l'interface.
        // Les demandes sont enchaînées et lisent les réglages au moment de s'exécuter : la dernière gagne.
        _audioConfig = _audioConfig.ContinueWith(_ =>
        {
            try
            {
                a.Configure(
                    s.SystemAudio, s.SystemAudioDeviceId, (float)s.SystemVolume,
                    s.Microphone, s.MicrophoneDeviceId, (float)s.MicrophoneVolume,
                    s.CapturedApps);
            }
            catch (Exception ex) { Log.Error("Réglage audio du direct", ex); }
        }, TaskScheduler.Default);
    }

    /// <summary>Après une coupure : l'écran a pu changer de numéro.</summary>
    private void RelocateDisplay()
    {
        try
        {
            if (_display is not { } old || DisplayEnumerator.Match(DisplayEnumerator.Enumerate(), old.DeviceName, old.FriendlyName) is not { } found) return;
            if (found.DeviceName != old.DeviceName) Log.Info($"Écran « {old.FriendlyName} » : {old.DeviceName} → {found.DeviceName}");
            _display = found;
        }
        catch (Exception ex) { Log.WarnThrottled("relocate", "Liste des écrans illisible : " + ex.Message, TimeSpan.FromMinutes(1)); }
    }

    private bool Alive(int epoch) => _running && _epoch == epoch;

    public void SetVolumes(double system, double mic) => _audio?.SetVolumes((float)system, (float)mic);

    // -------------------------------------------------------------------------
    // Mode Direct GPU (Zero-Copy VRAM -> NVENC/AMF/QSV -> UDP)
    // -------------------------------------------------------------------------

    /// <summary>L'encodeur accepte des images mais n'en rend plus : il faut le recréer.</summary>
    private sealed class EncoderStalledException : Exception
    {
        public EncoderStalledException() : base(T("L'encodeur ne répond plus, redémarrage…", "The encoder stopped responding, restarting…")) { }
    }

    private void DirectVideoLoop(int epoch)
    {
        var sender = _directSender!;
        var bitrate = new BitrateController(_directBitrateMbps);
        bool canAdapt = true;
        long nextAdapt = 0, adaptPkts = 0, adaptResent = 0, adaptIdr = 0;
        int adaptSubs = 0;
        // Images soumises depuis la dernière image rendue par l'encodeur (remis à zéro par son thread).
        int pendingFrames = 0;
        long pendingSince = 0;
        var statGate = new object();
        using var mmcss = _gamePriority ? null : MmcssScope.Enter("Capture");
        using var timer = new PrecisionTimer();
        using var awake = new KeepAwake(T("Diffusion en cours vers le PC de stream", "Streaming to the streaming PC"));
        GpuDisplayCapturer? cap = null;
        IGpuVideoEncoder? enc = null;
        var sw = Stopwatch.StartNew();
        double period = (double)Stopwatch.Frequency / _fps;
        double next = sw.ElapsedTicks;
        int failures = 0;
        long lastSend = 0, keepAlive = Stopwatch.Frequency / 4;
        long nextStats = long.MaxValue;
        long lastStatTick = 0;
        long statResent = 0, statErrors = 0;
        long statSent = 0, statLate = 0, statSkipped = 0, statBytes = 0, statPkts = 0, statAudioPkts = 0, statIdr = 0, statKeys = 0, statRes = 0;
        int statGc0 = GC.CollectionCount(0), statGc1 = GC.CollectionCount(1), statGc2 = GC.CollectionCount(2);
        TimeSpan statCpu = TimeSpan.Zero;
        try { using var p0 = Process.GetCurrentProcess(); statCpu = p0.TotalProcessorTime; } catch { }

        // Tampons circulaires sans allocation (128 mesures) pour calculer moy / p95 / max de capture et d'encodage.
        var capSamplesUs = new int[128];
        var encSamplesUs = new int[128];
        var sortScratch = new int[128];
        int capCount = 0, encCount = 0;
        long capSumUs = 0, encSumUs = 0;
        int capMaxUs = 0, encMaxUs = 0;
        long capTotalInWindow = 0, encTotalInWindow = 0;

        static (double avg, double p95, double max) ComputeStats(long sumUs, long total, int maxUs, int[] ring, int ringCount, int[] scratch)
        {
            if (total <= 0) return (0, 0, 0);
            int n = Math.Min(ringCount, ring.Length);
            double p95 = 0;
            if (n > 0)
            {
                Array.Copy(ring, scratch, n);
                Array.Sort(scratch, 0, n);
                int idx = Math.Min(n - 1, (int)Math.Ceiling(n * 0.95) - 1);
                p95 = scratch[Math.Max(0, idx)] / 1000.0;
            }
            return (sumUs / (double)total / 1000.0, p95, maxUs / 1000.0);
        }

        try
        {
            while (Alive(epoch))
            {
                bool needIdr = false;
                try
                {
                    if (cap == null || enc == null)
                    {
                        DisposeDirect(ref cap, ref enc);
                        if (failures > 0) RelocateDisplay();
                        cap = new GpuDisplayCapturer(_display!, _targetHeight, _showCursor, _gamePriority);
                        GpuPriority = cap.GpuPriority;
                        OutputWidth = cap.OutputWidth;
                        OutputHeight = cap.OutputHeight;
                        GpuName = cap.AdapterName;

                        DirectVideoCodec negotiatedCodec = _directCodec;
                        enc = GpuEncoderFactory.Create(
                            cap.Device, cap.AdapterName,
                            cap.OutputWidth, cap.OutputHeight,
                            _fps, bitrate.CurrentMbps, _directCodec,
                            (annexB, isKey, hasConfig, tsUs, encodeUs) =>
                            {
                                sender.ReportEncodeDurationUs(encodeUs);
                                sender.SendEncodedFrame(annexB, isKey, hasConfig, negotiatedCodec, tsUs);
                                Interlocked.Increment(ref _framesSent);
                                Interlocked.Exchange(ref pendingFrames, 0);
                                lock (statGate)
                                {
                                    encSamplesUs[encCount % encSamplesUs.Length] = encodeUs;
                                    encCount++;
                                    encTotalInWindow++;
                                    encSumUs += encodeUs;
                                    if (encodeUs > encMaxUs) encMaxUs = encodeUs;
                                }
                            });
                        negotiatedCodec = ActiveCodec = enc.Codec;
                        EncoderName = enc.EncoderName;
                        _currentBitrateMbps = bitrate.CurrentMbps;
                        Interlocked.Exchange(ref pendingFrames, 0);
                        next = sw.ElapsedTicks;
                        SetState(EngineState.Live, null, epoch);
                        Log.Info($"Direct GPU actif : {cap.SourceWidth}x{cap.SourceHeight} → {cap.OutputWidth}x{cap.OutputHeight}@{_fps}, " +
                                 $"{enc.EncoderName} ({enc.Codec}, {bitrate.CurrentMbps} Mbps), priorité GPU {cap.GpuPriority}");
                        lastStatTick = sw.ElapsedTicks;
                        nextStats = lastStatTick + Stopwatch.Frequency * (_detailedLogs ? 5 : 30);
                    }

                    long statIntervalTicks = Stopwatch.Frequency * (_detailedLogs ? 5 : 30);
                    if (sw.ElapsedTicks >= nextStats || sw.ElapsedTicks - lastStatTick >= statIntervalTicks)
                    {
                        long nowTick = sw.ElapsedTicks;
                        double sec = Math.Max(0.1, (nowTick - lastStatTick) / (double)Stopwatch.Frequency);
                        lastStatTick = nowTick;
                        nextStats = nowTick + statIntervalTicks;

                        var snd = sender;
                        long sent = FramesSent, late = FramesLate, skipped = FramesSkipped, resChg = Interlocked.Read(ref _resChanges);
                        long bytes = snd.BytesSent, pkts = snd.PacketsSent, apkts = snd.AudioPacketsSent;
                        long idrs = snd.IdrRequestsReceived, keys = snd.KeyFramesSent;
                        long resent = snd.ChunksResent, sendErrs = snd.SendErrors;
                        int maxFrameB = snd.ConsumeMaxFrameBytes();

                        long dSent = sent - statSent, dLate = late - statLate, dSkip = skipped - statSkipped;
                        long dBytes = bytes - statBytes, dPkts = pkts - statPkts, dApkts = apkts - statAudioPkts;
                        long dIdr = idrs - statIdr, dKeys = keys - statKeys, dRes = resChg - statRes;

                        if (dSent > 0 || _detailedLogs)
                        {
                            var capSt = ComputeStats(capSumUs, capTotalInWindow, capMaxUs, capSamplesUs, capCount, sortScratch);
                            (double avg, double p95, double max) encSt;
                            lock (statGate) encSt = ComputeStats(encSumUs, encTotalInWindow, encMaxUs, encSamplesUs, encCount, sortScratch);
                            double mbps = (dBytes * 8.0) / (sec * 1e6);
                            double avgFrameKb = dSent > 0 ? (dBytes / (double)dSent / 1024.0) : 0;

                            double cpuPct = 0;
                            long wsMb = 0, privMb = 0;
                            int threads = 0;
                            try
                            {
                                using var proc = Process.GetCurrentProcess();
                                var curCpu = proc.TotalProcessorTime;
                                cpuPct = (curCpu - statCpu).TotalSeconds / (sec * Environment.ProcessorCount) * 100.0;
                                statCpu = curCpu;
                                wsMb = proc.WorkingSet64 / (1024 * 1024);
                                privMb = proc.PrivateMemorySize64 / (1024 * 1024);
                                threads = proc.Threads.Count;
                            }
                            catch { }

                            int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
                            string audioInfo = App.Link?.FormatAudioTelemetry() ?? "n/a";
                            string audioErr = AudioError != null ? $" | errAudio={AudioError}" : "";

                            Log.Info($"Télémétrie Direct {sec:0}s : {dSent / sec:0.0}/{_fps} i/s ({dSkip / sec:0.0} ident., {dLate} ret., {dRes} resChg) | " +
                                     $"cap {capSt.avg:0.00}/{capSt.p95:0.00}/{capSt.max:0.00} ms | " +
                                     $"enc {encSt.avg:0.00}/{encSt.p95:0.00}/{encSt.max:0.00} ms | " +
                                     $"réseau {mbps:0.0} Mb/s ({dPkts / sec:0} vPkt/s, {dApkts / sec:0} aPkt/s, trame moy {avgFrameKb:0} / max {maxFrameB / 1024} Ko, IDR {dKeys}/{dIdr}, renvoyés {resent - statResent}, err {sendErrs - statErrors}, débit {bitrate.CurrentMbps}/{_directBitrateMbps}, {Connections} OBS) | " +
                                     $"CPU {cpuPct:0.0}% | RAM {wsMb} Mo (priv {privMb}, {threads} thr, GC {g0 - statGc0}/{g1 - statGc1}/{g2 - statGc2}) | " +
                                     $"audio : {audioInfo}{audioErr}");
                            statGc0 = g0; statGc1 = g1; statGc2 = g2;
                        }

                        statSent = sent; statLate = late; statSkipped = skipped; statRes = resChg;
                        statBytes = bytes; statPkts = pkts; statAudioPkts = apkts; statIdr = idrs; statKeys = keys;
                        statResent = resent; statErrors = sendErrs;
                        capCount = 0; capSumUs = 0; capMaxUs = 0; capTotalInWindow = 0;
                        lock (statGate) { encCount = 0; encSumUs = 0; encMaxUs = 0; encTotalInWindow = 0; }
                    }

                    // Veille complète quand aucun OBS n'est abonné : 0 % GPU / 0 % CPU.
                    bool watched = sender.HasSubscribers;
                    awake.Set(watched);
                    if (!watched)
                    {
                        Interlocked.Exchange(ref pendingFrames, 0);
                        Thread.Sleep(50);
                        next = sw.ElapsedTicks;
                        continue;
                    }

                    // Une fois par seconde : le débit suit ce que le réseau laisse vraiment passer.
                    if (sw.ElapsedTicks >= nextAdapt)
                    {
                        nextAdapt = sw.ElapsedTicks + Stopwatch.Frequency;
                        long pkts = sender.PacketsSent, resent = sender.ChunksResent, idrs = sender.IdrRequestsReceived;
                        int subs = sender.SubscriberCount;
                        if (subs != adaptSubs) { adaptSubs = subs; bitrate.Settle(); }
                        if (canAdapt && bitrate.Update(pkts - adaptPkts, resent - adaptResent, idrs - adaptIdr) is { } mbps)
                        {
                            if (enc.TrySetBitrate(mbps))
                            {
                                Log.Info($"Débit adapté au réseau : {_currentBitrateMbps} → {mbps} Mbps ({resent - adaptResent} renvois / {pkts - adaptPkts} paquets, {idrs - adaptIdr} images clés demandées)");
                                _currentBitrateMbps = mbps;
                            }
                            else
                            {
                                canAdapt = false;
                                bitrate = new BitrateController(_directBitrateMbps);
                                Log.Warn("Débit fixe : cet encodeur ne permet pas de le changer en direct");
                            }
                        }
                        adaptPkts = pkts; adaptResent = resent; adaptIdr = idrs;
                    }

                    // Cadencement exact : évite d'encoder à 240 FPS quand le jeu dépasse la fréquence cible (ex. 60 FPS),
                    // tout en capturant la frame DXGI la plus fraîche (< 1 ms) à chaque échéance.
                    long now = sw.ElapsedTicks;
                    if (next > now) timer.Wait((long)(next - now));

                    needIdr = sender.ConsumeIdrRequest();
                    bool needKeepAlive = sw.ElapsedTicks - lastSend >= keepAlive;
                    uint captureWaitMs = (uint)Math.Clamp(1000 / _fps / 2, 1, 8);

                    long capT0 = sw.ElapsedTicks;
                    if (cap.CaptureNv12(captureWaitMs, forceProduce: needIdr || needKeepAlive, out var nv12, out _))
                    {
                        int capUs = (int)((sw.ElapsedTicks - capT0) * 1_000_000L / Stopwatch.Frequency);
                        capSamplesUs[capCount % capSamplesUs.Length] = capUs;
                        capCount++;
                        capTotalInWindow++;
                        capSumUs += capUs;
                        if (capUs > capMaxUs) capMaxUs = capUs;

                        long tsUs = sw.ElapsedTicks * 1_000_000L / Stopwatch.Frequency;
                        if (Interlocked.Increment(ref pendingFrames) == 1) pendingSince = sw.ElapsedTicks;
                        if (enc.EncodeTexture(nv12, tsUs, forceKeyFrame: needIdr))
                        {
                            lastSend = sw.ElapsedTicks;
                            needIdr = false;
                            failures = 0;
                        }
                        if (Volatile.Read(ref pendingFrames) >= 10 && sw.ElapsedTicks - pendingSince > Stopwatch.Frequency * 3 / 2)
                            throw new EncoderStalledException();
                    }
                    else
                    {
                        Interlocked.Increment(ref _framesSkipped);
                    }

                    // Image clé demandée mais pas partie (écran sans nouvelle image, encodeur occupé) : on la garde pour l'image suivante.
                    if (needIdr) { sender.RequestIdr(); needIdr = false; }

                    next += period;
                    now = sw.ElapsedTicks;
                    if (now - next > period * 2)
                    {
                        Interlocked.Increment(ref _framesLate);
                        next = now + period;
                    }
                }
                catch (EncoderStalledException ex)
                {
                    DisposeDirect(ref cap, ref enc);
                    Log.Warn("Encodeur GPU sans réponse : recréation");
                    SetState(EngineState.Recovering, ex.Message, epoch);
                    Thread.Sleep(Math.Min(200 * ++failures, 2000));
                }
                catch (CaptureLostException ex)
                {
                    if (needIdr) sender.RequestIdr();
                    // Réacquisition rapide à la volée (ex. changement de résolution 4:3 en jeu ou Alt-Tab) sans couper l'encodeur ni OBS.
                    if (cap != null && enc != null && cap.TryReacquireInPlace())
                    {
                        Interlocked.Increment(ref _resChanges);
                        failures = 0;
                        next = sw.ElapsedTicks;
                        continue;
                    }
                    DisposeDirect(ref cap, ref enc);
                    Log.WarnThrottled("capture-lost", "Capture perdue : " + ex.Message, TimeSpan.FromSeconds(10));
                    SetState(EngineState.Recovering, ex.Message, epoch);
                    Thread.Sleep(Math.Min(100 * ++failures, 1000));
                }
                catch (Exception ex)
                {
                    DisposeDirect(ref cap, ref enc);
                    failures++;
                    Log.Error("Erreur vidéo Direct GPU", ex);
                    SetState(EngineState.Error, ex.Message, epoch);
                    Thread.Sleep(2000);
                }
            }
        }
        finally
        {
            DisposeDirect(ref cap, ref enc);
        }
    }

    private static void DisposeDirect(ref GpuDisplayCapturer? cap, ref IGpuVideoEncoder? enc)
    {
        try { enc?.Dispose(); } catch { /* ignoré */ }
        enc = null;
        try { cap?.Dispose(); } catch { /* ignoré */ }
        cap = null;
    }

    // -------------------------------------------------------------------------
    // Mode NDI (compatibilité DistroAV, optimisé basse latence)
    // -------------------------------------------------------------------------

    private void NdiVideoLoop(int epoch)
    {
        var sender = _sender!;
        using var mmcss = _gamePriority ? null : MmcssScope.Enter("Capture");
        using var timer = new PrecisionTimer();
        using var awake = new KeepAwake(T("Diffusion en cours vers le PC de stream", "Streaming to the streaming PC"));
        long nextAwake = 0;
        DisplayCapturer? cap = null;
        var sw = Stopwatch.StartNew();
        double period = (double)Stopwatch.Frequency / _fps;
        double next = sw.ElapsedTicks;
        int failures = 0;
        long lastSend = 0, keepAlive = Stopwatch.Frequency / 4;
        long statsEvery = Stopwatch.Frequency * 60, nextStats = long.MaxValue, statSent = 0, statLate = 0, statSkipped = 0;

        try
        {
            while (Alive(epoch))
            {
                try
                {
                    if (sw.ElapsedTicks >= nextAwake)
                    {
                        nextAwake = sw.ElapsedTicks + Stopwatch.Frequency * 2;
                        awake.Set(Connections > 0);
                    }
                    if (cap == null)
                    {
                        if (failures > 0) RelocateDisplay();
                        cap = new DisplayCapturer(_display!, _targetHeight, _showCursor, _gamePriority, _lowLatencyCapture);
                        GpuPriority = cap.GpuPriority;
                        OutputWidth = cap.OutputWidth;
                        OutputHeight = cap.OutputHeight;
                        GpuName = cap.AdapterName;
                        failures = 0;
                        next = sw.ElapsedTicks;
                        SetState(EngineState.Live, null, epoch);
                        Log.Info($"Capture NDI {cap.SourceWidth}x{cap.SourceHeight} → {cap.OutputWidth}x{cap.OutputHeight} sur {cap.AdapterName}, priorité GPU {cap.GpuPriority}, basse latence {_lowLatencyCapture}");
                        nextStats = sw.ElapsedTicks + statsEvery;
                    }

                    if (sw.ElapsedTicks >= nextStats)
                    {
                        nextStats = sw.ElapsedTicks + statsEvery;
                        long sent = FramesSent, late = FramesLate, skipped = FramesSkipped;
                        Log.Info($"Bilan NDI 60 s : {(sent - statSent) / 60.0:0.0} i/s, {late - statLate} retard(s), " +
                                 $"{(skipped - statSkipped) / 60.0:0.0} i/s identiques, {Connections} récepteur(s)" +
                                 (AudioError != null ? ", audio : " + AudioError : ""));
                        statSent = sent; statLate = late; statSkipped = skipped;
                    }

                    long now = sw.ElapsedTicks;
                    uint waitMs = 0;
                    if (_lowLatencyCapture)
                    {
                        long remMs = next > now ? (long)((next - now) * 1000 / Stopwatch.Frequency) : 1;
                        waitMs = (uint)Math.Clamp(remMs, 1, 16);
                    }
                    else if (next > now)
                    {
                        timer.Wait((long)(next - now));
                    }

                    if (cap.Capture(out var data, out var stride, waitMs))
                    {
                        long t = sw.ElapsedTicks;
                        if (!cap.LastWasRepeat || t - lastSend >= keepAlive)
                        {
                            sender.SendVideoAsync(data, cap.OutputWidth, cap.OutputHeight, stride, NdiLib.FourCC_UYVY, _fps, 1);
                            lastSend = t;
                        }
                        else Interlocked.Increment(ref _framesSkipped);
                        cap.ReleaseOldest();
                        Interlocked.Increment(ref _framesSent);
                    }

                    next += period;
                    now = sw.ElapsedTicks;
                    if (now - next > period * 2)
                    {
                        Interlocked.Increment(ref _framesLate);
                        next = now + period;
                    }
                }
                catch (CaptureLostException ex)
                {
                    DisposeCapturer(ref cap, sender);
                    Log.WarnThrottled("capture-lost", "Capture perdue : " + ex.Message, TimeSpan.FromSeconds(10));
                    SetState(EngineState.Recovering, ex.Message, epoch);
                    Thread.Sleep(Math.Min(100 * ++failures, 1000));
                }
                catch (Exception ex)
                {
                    DisposeCapturer(ref cap, sender);
                    failures++;
                    Log.Error("Erreur vidéo NDI", ex);
                    SetState(EngineState.Error, ex.Message, epoch);
                    Thread.Sleep(2000);
                }
            }
        }
        finally
        {
            DisposeCapturer(ref cap, sender);
        }
    }

    private static void DisposeCapturer(ref DisplayCapturer? cap, NdiSender sender)
    {
        if (cap == null) return;
        try { sender.FlushVideo(); } catch { /* ignoré */ }
        cap.Dispose();
        cap = null;
    }

    public void Stop()
    {
        if (!_running && _sender == null && _directSender == null) return;
        _running = false;
        App.Link?.SetDirectStreamAnnouncement(false, "", _directPort);
        var thread = _videoThread;
        _videoThread = null;
        bool ended = thread == null || thread.Join(3000);
        _audio?.Dispose();
        _audio = null;
        _directSender?.Dispose(); // libère le port tout de suite ; un envoi tardif est simplement ignoré
        _directSender = null;
        var ndi = _sender;
        var ndiMic = _micSender;
        _sender = null;
        _micSender = null;
        void ReleaseNdi() { ndi?.Dispose(); ndiMic?.Dispose(); }
        if (ended) ReleaseNdi();
        else
        {
            // Pilote graphique bloqué : on ne détruit pas sous ses pieds ce que le thread utilise encore.
            Log.Warn("Le thread vidéo ne s'est pas arrêté en 3 s : libération différée");
            Task.Run(() => { thread!.Join(); ReleaseNdi(); });
        }
        OutputWidth = OutputHeight = 0;
        EncoderName = null;
        Log.Info($"Direct coupé : {FramesSent} images, {FramesLate} retard(s), {FramesSkipped} identiques ignorées");
        SetState(EngineState.Stopped, null);
    }

    /// <param name="epoch">Session qui parle ; les messages d'une session terminée sont ignorés.</param>
    private void SetState(EngineState state, string? message, int epoch = 0)
    {
        if (epoch != 0 && !Alive(epoch)) return;
        if (State == state && StatusMessage == message) return;
        if (State != state) Log.Info($"État : {State} → {state}" + (message != null ? " (" + message + ")" : ""));
        State = state;
        StatusMessage = message;
        StateChanged?.Invoke(state, message);
    }

    public void Dispose() => Stop();
}
