using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using FenixLink.Audio;
using FenixLink.Capture;
using FenixLink.Ndi;
using FenixLink.Util;

using static FenixLink.Util.Loc;

namespace FenixLink.Core;

public enum EngineState { Stopped, Starting, Live, Recovering, Error }

/// <summary>Orchestre capture vidéo, mixage audio et émission NDI.</summary>
public sealed class StreamEngine : IDisposable
{
    private NdiSender? _sender;
    private NdiSender? _micSender;
    private AudioMixer? _audio;
    private Thread? _videoThread;
    private volatile bool _running;
    private DisplayInfo? _display;
    private int _fps;
    private int _targetHeight;
    private bool _showCursor;
    private bool _gamePriority;

    private long _framesSent;
    private long _framesLate;
    private long _framesSkipped;
    /// <summary>Images identiques non réencodées (écran immobile).</summary>
    public long FramesSkipped => Interlocked.Read(ref _framesSkipped);

    public event Action<EngineState, string?>? StateChanged;

    public EngineState State { get; private set; } = EngineState.Stopped;
    public string? StatusMessage { get; private set; }
    public bool IsRunning => _running;

    public long FramesSent => Interlocked.Read(ref _framesSent);
    public long FramesLate => Interlocked.Read(ref _framesLate);
    public int OutputWidth { get; private set; }
    public int OutputHeight { get; private set; }
    public string? SourceFullName { get; private set; }
    public string? GpuName { get; private set; }
    /// <summary>Priorité GPU de la capture (-7 = derrière le jeu, 0 = normale).</summary>
    public int GpuPriority { get; private set; }

    /// <summary>
    /// Priorité au jeu côté processeur : tout FenixLink, encodage NDI compris, passe sous les programmes normaux.
    /// Le son garde son boost multimédia (Windows MMCSS), indépendant de cette priorité.
    /// </summary>
    public static void ApplyProcessPriority(bool low)
    {
        try
        {
            using var p = Process.GetCurrentProcess();
            p.PriorityClass = low ? ProcessPriorityClass.BelowNormal : ProcessPriorityClass.Normal;
        }
        catch { /* ignoré */ }
    }

    public int Connections => _sender?.GetConnections() ?? 0;
    public float SystemPeak => _audio?.SystemPeak ?? 0;
    public float MicPeak => _audio?.MicPeak ?? 0;
    public string? AudioError => _audio?.SystemError ?? _audio?.MicError;

    public void Start(AppSettings s, DisplayInfo display)
    {
        if (_running) return;
        if (!NdiLib.TryInitialize())
            throw new InvalidOperationException(T("Runtime NDI® introuvable. Installe le « NDI 6 Runtime » gratuit puis relance FenixLink.", "NDI® Runtime not found. Install the free “NDI 6 Runtime”, then restart FenixLink."));

        _display = display;
        _fps = Math.Clamp(s.Fps, 10, 240);
        _targetHeight = s.TargetHeight;
        _showCursor = s.ShowCursor;
        _gamePriority = s.GamePriority;
        _framesSent = 0;
        _framesLate = 0;

        var name = string.IsNullOrWhiteSpace(s.SourceName) ? "FenixLink" : s.SourceName.Trim();
        _sender = new NdiSender(name);
        SourceFullName = $"{Environment.MachineName.ToUpperInvariant()} ({name})";
        // Source micro séparée : toujours créée (même micro coupé) pour que la scène OBS reste stable.
        _micSender = s.SeparateMicSource ? new NdiSender(name + " Micro") : null;

        Log.Info($"Direct : écran {display.DeviceName}, {(_targetHeight == 0 ? "natif" : _targetHeight + "p")}{_fps}, source « {SourceFullName} »" +
                 $"{(_micSender != null ? " + Micro" : "")}, curseur {_showCursor}, priorité au jeu {_gamePriority}");
        _audio = new AudioMixer(_sender, _micSender);
        ConfigureAudio(s);
        _audio.Start();

        _running = true;
        SetState(EngineState.Starting, null);
        _videoThread = new Thread(VideoLoop)
        {
            IsBackground = true,
            Name = "FenixLink vidéo",
            Priority = _gamePriority ? ThreadPriority.Normal : ThreadPriority.AboveNormal,
        };
        _videoThread.Start();
    }

    /// <summary>Applique les réglages audio à chaud (activation, périphérique, volume).</summary>
    public void ConfigureAudio(AppSettings s)
    {
        var a = _audio;
        if (a == null) return;
        // WASAPI préfère être initialisé hors du thread UI (STA).
        Task.Run(() => a.Configure(
            s.SystemAudio, s.SystemAudioDeviceId, (float)s.SystemVolume,
            s.Microphone, s.MicrophoneDeviceId, (float)s.MicrophoneVolume)).Wait();
    }

    public void SetVolumes(double system, double mic) => _audio?.SetVolumes((float)system, (float)mic);

    private void VideoLoop()
    {
        // Priorité au jeu : pas de boost multimédia pour la vidéo (le son, lui, le garde : il ne coûte presque rien).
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
                        cap = new DisplayCapturer(_display!, _targetHeight, _showCursor, _gamePriority);
                        GpuPriority = cap.GpuPriority;
                        OutputWidth = cap.OutputWidth;
                        OutputHeight = cap.OutputHeight;
                        GpuName = cap.AdapterName;
                        failures = 0;
                        next = sw.ElapsedTicks;
                        SetState(EngineState.Live, null);
                        Log.Info($"Capture {cap.SourceWidth}x{cap.SourceHeight} → {cap.OutputWidth}x{cap.OutputHeight} sur {cap.AdapterName}, priorité GPU {cap.GpuPriority}");
                        nextStats = sw.ElapsedTicks + statsEvery;
                    }

                    // Bilan toutes les minutes : de quoi comprendre un « ça a saccadé » après coup.
                    if (sw.ElapsedTicks >= nextStats)
                    {
                        nextStats = sw.ElapsedTicks + statsEvery;
                        long sent = FramesSent, late = FramesLate, skipped = FramesSkipped;
                        Log.Info($"Bilan 60 s : {(sent - statSent) / 60.0:0.0} i/s, {late - statLate} retard(s), " +
                                 $"{(skipped - statSkipped) / 60.0:0.0} i/s identiques, {Connections} récepteur(s)" +
                                 (AudioError != null ? ", audio : " + AudioError : ""));
                        statSent = sent; statLate = late; statSkipped = skipped;
                    }

                    long now = sw.ElapsedTicks;
                    if (next > now) timer.Wait((long)(next - now));

                    if (cap.Capture(out var data, out var stride))
                    {
                        // Image identique : NDI la réencoderait pour rien (c'est son plus gros coût CPU).
                        // OBS garde la dernière image affichée ; on en renvoie une toutes les 250 ms pour rester « vivant ».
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
                        // Trop de retard (PC surchargé) : on saute des images plutôt que d'accumuler.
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
                    Log.Error("Erreur vidéo", ex);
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
        if (!_running && _sender == null) return;
        _running = false;
        _videoThread?.Join(3000);
        _videoThread = null;
        _audio?.Dispose();
        _audio = null;
        _sender?.Dispose();
        _sender = null;
        _micSender?.Dispose();
        _micSender = null;
        OutputWidth = OutputHeight = 0;
        Log.Info($"Direct coupé : {FramesSent} images, {FramesLate} retard(s), {FramesSkipped} identiques non réencodées");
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
