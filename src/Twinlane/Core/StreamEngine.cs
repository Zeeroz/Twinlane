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

        _display = display;
        _transport = s.Transport;
        _directCodec = s.DirectCodec;
        _directBitrateMbps = Math.Clamp(s.DirectBitrateMbps, 15, 200);
        _directPort = s.DirectPort is > 1024 and < 65536 ? s.DirectPort : DirectProtocol.DefaultPort;
        _lowLatencyCapture = s.LowLatencyCapture;
        _fps = Math.Clamp(s.Fps, 10, 240);
        _targetHeight = s.TargetHeight;
        _showCursor = s.ShowCursor;
        _gamePriority = s.GamePriority;
        _framesSent = 0;
        _framesLate = 0;
        _framesSkipped = 0;
        EncoderName = null;

        var name = string.IsNullOrWhiteSpace(s.SourceName) ? "Twinlane" : s.SourceName.Trim();

        if (_transport == TransportMode.Direct)
        {
            _directSender = new DirectVideoSender(_directPort);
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
        _videoThread = new Thread(_transport == TransportMode.Direct ? DirectVideoLoop : NdiVideoLoop)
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
        Task.Run(() => a.Configure(
            s.SystemAudio, s.SystemAudioDeviceId, (float)s.SystemVolume,
            s.Microphone, s.MicrophoneDeviceId, (float)s.MicrophoneVolume,
            s.CapturedApps)).Wait();
    }

    public void SetVolumes(double system, double mic) => _audio?.SetVolumes((float)system, (float)mic);

    // -------------------------------------------------------------------------
    // Mode Direct GPU (Zero-Copy VRAM -> NVENC/AMF/QSV -> UDP)
    // -------------------------------------------------------------------------

    private void DirectVideoLoop()
    {
        using var mmcss = _gamePriority ? null : MmcssScope.Enter("Capture");
        using var timer = new PrecisionTimer();
        GpuDisplayCapturer? cap = null;
        IGpuVideoEncoder? enc = null;
        var sw = Stopwatch.StartNew();
        double period = (double)Stopwatch.Frequency / _fps;
        double next = sw.ElapsedTicks;
        int failures = 0;
        long lastSend = 0, keepAlive = Stopwatch.Frequency / 4;
        long statsEvery = Stopwatch.Frequency * 60, nextStats = long.MaxValue, statSent = 0, statLate = 0, statSkipped = 0;

        try
        {
            while (_running)
            {
                try
                {
                    if (cap == null || enc == null)
                    {
                        DisposeDirect(ref cap, ref enc);
                        cap = new GpuDisplayCapturer(_display!, _targetHeight, _showCursor, _gamePriority);
                        GpuPriority = cap.GpuPriority;
                        OutputWidth = cap.OutputWidth;
                        OutputHeight = cap.OutputHeight;
                        GpuName = cap.AdapterName;

                        var sender = _directSender!;
                        DirectVideoCodec negotiatedCodec = _directCodec;
                        enc = GpuEncoderFactory.Create(
                            cap.Device, cap.AdapterName,
                            cap.OutputWidth, cap.OutputHeight,
                            _fps, _directBitrateMbps, _directCodec,
                            (annexB, isKey, hasConfig, tsUs, encodeUs) =>
                            {
                                sender.ReportEncodeDurationUs(encodeUs);
                                sender.SendEncodedFrame(annexB, isKey, hasConfig, negotiatedCodec, tsUs);
                                Interlocked.Increment(ref _framesSent);
                            });
                        negotiatedCodec = ActiveCodec = enc.Codec;
                        EncoderName = enc.EncoderName;
                        failures = 0;
                        next = sw.ElapsedTicks;
                        SetState(EngineState.Live, null);
                        Log.Info($"Direct GPU actif : {cap.SourceWidth}x{cap.SourceHeight} → {cap.OutputWidth}x{cap.OutputHeight}@{_fps}, " +
                                 $"{enc.EncoderName} ({enc.Codec}, {_directBitrateMbps} Mbps), priorité GPU {cap.GpuPriority}");
                        nextStats = sw.ElapsedTicks + statsEvery;
                    }

                    if (sw.ElapsedTicks >= nextStats)
                    {
                        nextStats = sw.ElapsedTicks + statsEvery;
                        long sent = FramesSent, late = FramesLate, skipped = FramesSkipped;
                        Log.Info($"Bilan Direct 60 s : {(sent - statSent) / 60.0:0.0} i/s, encodage {AvgEncodeMs:0.0} ms, " +
                                 $"{late - statLate} retard(s), {(skipped - statSkipped) / 60.0:0.0} i/s identiques, {Connections} récepteur(s)");
                        statSent = sent; statLate = late; statSkipped = skipped;
                    }

                    // Veille complète quand aucun OBS n'est abonné : 0 % GPU / 0 % CPU.
                    if (!_directSender!.HasSubscribers)
                    {
                        Thread.Sleep(50);
                        next = sw.ElapsedTicks;
                        continue;
                    }

                    // Cadencement exact : évite d'encoder à 240 FPS quand le jeu dépasse la fréquence cible (ex. 60 FPS),
                    // tout en capturant la frame DXGI la plus fraîche (< 1 ms) à chaque échéance.
                    long now = sw.ElapsedTicks;
                    if (next > now) timer.Wait((long)(next - now));

                    bool needIdr = _directSender.ConsumeIdrRequest();
                    bool needKeepAlive = sw.ElapsedTicks - lastSend >= keepAlive;
                    uint captureWaitMs = (uint)Math.Clamp(1000 / _fps / 2, 1, 8);

                    if (cap.CaptureNv12(captureWaitMs, forceProduce: needIdr || needKeepAlive, out var nv12, out _))
                    {
                        long tsUs = sw.ElapsedTicks * 1_000_000L / Stopwatch.Frequency;
                        if (enc.EncodeTexture(nv12, tsUs, forceKeyFrame: needIdr))
                        {
                            lastSend = sw.ElapsedTicks;
                        }
                    }
                    else
                    {
                        Interlocked.Increment(ref _framesSkipped);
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
                    // Réacquisition rapide à la volée (ex. changement de résolution 4:3 en jeu ou Alt-Tab) sans couper l'encodeur ni OBS.
                    if (cap != null && enc != null && cap.TryReacquireInPlace())
                    {
                        failures = 0;
                        next = sw.ElapsedTicks;
                        continue;
                    }
                    DisposeDirect(ref cap, ref enc);
                    Log.WarnThrottled("capture-lost", "Capture perdue : " + ex.Message, TimeSpan.FromSeconds(10));
                    SetState(EngineState.Recovering, ex.Message);
                    Thread.Sleep(Math.Min(100 * ++failures, 1000));
                }
                catch (Exception ex)
                {
                    DisposeDirect(ref cap, ref enc);
                    Log.Error("Erreur vidéo Direct GPU", ex);
                    SetState(EngineState.Error, ex.Message);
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

    private void NdiVideoLoop()
    {
        using var mmcss = _gamePriority ? null : MmcssScope.Enter("Capture");
        using var timer = new PrecisionTimer();
        DisplayCapturer? cap = null;
        var sw = Stopwatch.StartNew();
        double period = (double)Stopwatch.Frequency / _fps;
        double next = sw.ElapsedTicks;
        int failures = 0;
        long lastSend = 0, keepAlive = Stopwatch.Frequency / 4;
        long statsEvery = Stopwatch.Frequency * 60, nextStats = long.MaxValue, statSent = 0, statLate = 0, statSkipped = 0;

        try
        {
            while (_running)
            {
                try
                {
                    if (cap == null)
                    {
                        cap = new DisplayCapturer(_display!, _targetHeight, _showCursor, _gamePriority, _lowLatencyCapture);
                        GpuPriority = cap.GpuPriority;
                        OutputWidth = cap.OutputWidth;
                        OutputHeight = cap.OutputHeight;
                        GpuName = cap.AdapterName;
                        failures = 0;
                        next = sw.ElapsedTicks;
                        SetState(EngineState.Live, null);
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
                            _sender!.SendVideoAsync(data, cap.OutputWidth, cap.OutputHeight, stride, NdiLib.FourCC_UYVY, _fps, 1);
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
                    DisposeCapturer(ref cap);
                    Log.WarnThrottled("capture-lost", "Capture perdue : " + ex.Message, TimeSpan.FromSeconds(10));
                    SetState(EngineState.Recovering, ex.Message);
                    Thread.Sleep(Math.Min(100 * ++failures, 1000));
                }
                catch (Exception ex)
                {
                    DisposeCapturer(ref cap);
                    Log.Error("Erreur vidéo NDI", ex);
                    SetState(EngineState.Error, ex.Message);
                    Thread.Sleep(2000);
                }
            }
        }
        finally
        {
            DisposeCapturer(ref cap);
        }
    }

    private void DisposeCapturer(ref DisplayCapturer? cap)
    {
        if (cap == null) return;
        try { _sender?.FlushVideo(); } catch { /* ignoré */ }
        cap.Dispose();
        cap = null;
    }

    public void Stop()
    {
        if (!_running && _sender == null && _directSender == null) return;
        _running = false;
        App.Link?.SetDirectStreamAnnouncement(false, "", _directPort);
        _videoThread?.Join(3000);
        _videoThread = null;
        _audio?.Dispose();
        _audio = null;
        _directSender?.Dispose();
        _directSender = null;
        _sender?.Dispose();
        _sender = null;
        _micSender?.Dispose();
        _micSender = null;
        OutputWidth = OutputHeight = 0;
        EncoderName = null;
        Log.Info($"Direct coupé : {FramesSent} images, {FramesLate} retard(s), {FramesSkipped} identiques ignorées");
        SetState(EngineState.Stopped, null);
    }

    private void SetState(EngineState state, string? message)
    {
        if (State == state && StatusMessage == message) return;
        if (State != state) Log.Info($"État : {State} → {state}" + (message != null ? " (" + message + ")" : ""));
        State = state;
        StatusMessage = message;
        StateChanged?.Invoke(state, message);
    }

    public void Dispose() => Stop();
}
