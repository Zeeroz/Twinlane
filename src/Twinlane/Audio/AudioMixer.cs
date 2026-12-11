using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Twinlane.Direct;
using Twinlane.Ndi;
using Twinlane.Util;
using NAudio.CoreAudioApi;

using static Twinlane.Util.Loc;

namespace Twinlane.Audio;

public sealed record AudioDeviceInfo(string Id, string Name)
{
    public override string ToString() => Name;
}

public static class AudioDevices
{
    public const string DefaultId = "";

    public static List<AudioDeviceInfo> List(bool capture)
    {
        var list = new List<AudioDeviceInfo>
        {
            new(DefaultId, capture ? T("Micro par défaut de Windows", "Windows default microphone") : T("Sortie par défaut de Windows", "Windows default output")),
        };
        try
        {
            using var en = new MMDeviceEnumerator();
            foreach (var d in en.EnumerateAudioEndPoints(capture ? DataFlow.Capture : DataFlow.Render, DeviceState.Active))
            {
                using (d) list.Add(new AudioDeviceInfo(d.ID, d.FriendlyName));
            }
        }
        catch { /* pas de périphérique audio */ }
        return list;
    }

    /// <summary>L'entrée du câble virtuel VB-CABLE (« CABLE Input », hors Hi-Fi Cable), ou null s'il n'est pas installé.</summary>
    internal static MMDevice? FindVbCable()
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            MMDevice? found = null;
            foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                if (found == null
                    && d.FriendlyName.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase)
                    && !d.FriendlyName.Contains("Hi-Fi", StringComparison.OrdinalIgnoreCase))
                    found = d;
                else
                    d.Dispose();
            }
            return found;
        }
        catch { return null; }
    }

    /// <summary>L'entrée du 2e câble virtuel VB-Audio Hi-Fi Cable (« Hi-Fi Cable Input »), ou null s'il n'est pas installé.</summary>
    internal static MMDevice? FindHiFiCable()
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            MMDevice? found = null;
            foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                if (found == null && d.FriendlyName.Contains("Hi-Fi Cable Input", StringComparison.OrdinalIgnoreCase))
                    found = d;
                else
                    d.Dispose();
            }
            return found;
        }
        catch { return null; }
    }

    internal static MMDevice? ResolveExact(string? id, bool capture)
    {
        if (string.IsNullOrEmpty(id)) return null;
        using var en = new MMDeviceEnumerator();
        try { return en.GetDevice(id); }
        catch { return null; }
    }

    internal static MMDevice? Resolve(string? id, bool capture)
    {
        using var en = new MMDeviceEnumerator();
        try
        {
            if (!string.IsNullOrEmpty(id))
            {
                try { return en.GetDevice(id); } catch { /* débranché : on retombe sur le défaut */ }
            }
            var flow = capture ? DataFlow.Capture : DataFlow.Render;
            return en.HasDefaultAudioEndpoint(flow, Role.Multimedia)
                ? en.GetDefaultAudioEndpoint(flow, Role.Multimedia)
                : null;
        }
        catch { return null; }
    }
}

/// <summary>
/// Mixe le son du PC (global ou filtré par applications) et le micro, puis envoie des blocs de 5 ms
/// cadencés sur l'horloge système. Si un périphérique audio est débranché ou refusé par Windows,
/// la session continue en silence et retente automatiquement toutes les 2 secondes.
/// </summary>
internal sealed unsafe class AudioMixer : IDisposable
{
    private const int Block = DirectProtocol.AudioBlockFrames;
    private static readonly long RetryIntervalTicks = Stopwatch.Frequency * 2;

    private readonly NdiSender? _sender;
    private readonly NdiSender? _micSender;
    private readonly DirectVideoSender? _directSender;
    private readonly object _gate = new();
    private AudioCaptureSource? _system;
    private AppAudioCapture? _appSystem;
    private AudioCaptureSource? _mic;
    private string? _systemKey, _micKey, _appsKey;
    private Thread? _thread;
    private volatile bool _running;

    // Configuration souhaitée (pour reprise automatique toutes les 2 s si un périphérique est indisponible).
    private bool _wantSystem, _wantMic;
    private string? _wantSystemId, _wantMicId, _wantCapturedApps;
    private float _wantSystemVol = 1f, _wantMicVol = 1f;

    public float SystemPeak => _appSystem?.Peak ?? _system?.Peak ?? 0;
    public float MicPeak => _mic?.Peak ?? 0;
    public string? SystemError { get; private set; }
    public string? MicError { get; private set; }

    public AudioMixer(NdiSender sender, NdiSender? micSender = null)
    {
        _sender = sender;
        _micSender = micSender;
    }

    public AudioMixer(DirectVideoSender directSender)
    {
        _directSender = directSender;
    }

    public void Configure(bool systemOn, string? systemId, float systemVol, bool micOn, string? micId, float micVol, string? capturedApps = null)
    {
        lock (_gate)
        {
            _wantSystem = systemOn;
            _wantSystemId = systemId;
            _wantSystemVol = systemVol;
            _wantMic = micOn;
            _wantMicId = micId;
            _wantMicVol = micVol;
            _wantCapturedApps = string.IsNullOrWhiteSpace(capturedApps) ? null : capturedApps.Trim();

            ApplySystemLocked(logFailureOnce: false);
            ApplyMicLocked(logFailureOnce: false);

            string sysDesc = _appSystem?.DeviceName ?? _system?.DeviceName ?? (systemOn ? "indisponible (" + SystemError + ")" : "coupé");
            string micDesc = _mic?.DeviceName ?? (micOn ? "indisponible (" + MicError + ")" : "coupé");
            Log.Info($"Audio du direct : son {sysDesc}, micro {micDesc}");
        }
    }

    public void SetVolumes(float systemVol, float micVol)
    {
        _wantSystemVol = systemVol;
        _wantMicVol = micVol;
        var a = _appSystem; if (a != null) a.Volume = systemVol;
        var s = _system; if (s != null) s.Volume = systemVol;
        var m = _mic; if (m != null) m.Volume = micVol;
    }

    private void ApplySystemLocked(bool logFailureOnce)
    {
        if (!_wantSystem)
        {
            _appSystem?.Dispose(); _appSystem = null; _appsKey = null;
            _system?.Dispose(); _system = null; _systemKey = null;
            SystemError = null;
            return;
        }

        // Mode filtré par applications (ex. cs2.exe, spotify.exe) via process-tree loopback.
        if (!string.IsNullOrEmpty(_wantCapturedApps) && AppAudioCapture.ParseNames(_wantCapturedApps).Count > 0)
        {
            _system?.Dispose(); _system = null; _systemKey = null;
            if (_appSystem != null && string.Equals(_appsKey, _wantCapturedApps, StringComparison.OrdinalIgnoreCase))
            {
                _appSystem.Volume = _wantSystemVol;
                SystemError = null;
                return;
            }
            _appSystem?.Dispose();
            _appSystem = new AppAudioCapture(_wantCapturedApps) { Volume = _wantSystemVol };
            _appsKey = _wantCapturedApps;
            SystemError = null;
            return;
        }

        _appSystem?.Dispose(); _appSystem = null; _appsKey = null;
        _system = Reconfigure(_system, ref _systemKey, true, _wantSystemId, loopback: true, out var se);
        SystemError = se;
        if (_system != null) _system.Volume = _wantSystemVol;
        else if (se != null && logFailureOnce)
            Log.WarnThrottled("audio-sys-retry", $"Son du PC indisponible (silence envoyé, nouvelle tentative toutes les 2 s) : {se}", TimeSpan.FromMinutes(2));
    }

    private void ApplyMicLocked(bool logFailureOnce)
    {
        if (!_wantMic)
        {
            _mic?.Dispose(); _mic = null; _micKey = null;
            MicError = null;
            return;
        }
        bool hadMic = _mic != null && _mic.Error == null;
        _mic = Reconfigure(_mic, ref _micKey, true, _wantMicId, loopback: false, out var me);
        MicError = me;
        if (_mic != null)
        {
            _mic.Volume = _wantMicVol;
            if (!hadMic && logFailureOnce) Log.Info($"Micro reconnecté : {_mic.DeviceName}");
        }
        else if (me != null && logFailureOnce)
        {
            Log.WarnThrottled("audio-mic-retry", $"Micro indisponible (silence envoyé, nouvelle tentative toutes les 2 s) : {me}", TimeSpan.FromMinutes(2));
        }
    }

    private void TryRecoverDevices()
    {
        bool needSystem, needMic;
        lock (_gate)
        {
            needSystem = _wantSystem && _appSystem == null && (_system == null || _system.Error != null);
            needMic = _wantMic && (_mic == null || _mic.Error != null);
        }
        if (!needSystem && !needMic) return;

        // Ouvre les périphériques WASAPI hors du chemin chaud audio (sur le pool de threads).
        System.Threading.Tasks.Task.Run(() =>
        {
            if (!_running) return;
            lock (_gate)
            {
                if (!_running) return;
                if (_wantSystem && _appSystem == null && (_system == null || _system.Error != null))
                    ApplySystemLocked(logFailureOnce: true);
                if (_wantMic && (_mic == null || _mic.Error != null))
                    ApplyMicLocked(logFailureOnce: true);
            }
        });
    }

    private static AudioCaptureSource? Reconfigure(AudioCaptureSource? current, ref string? key, bool on, string? id,
        bool loopback, out string? error)
    {
        error = null;
        var wanted = on ? (id ?? "") : null;
        if (current != null && wanted == key && current.Error == null) return current;

        current?.Dispose();
        key = null;
        if (!on) return null;

        // Sortie par défaut : on capture tout le son du PC sauf celui de Twinlane lui-même,
        // pour que le retour du PC de stream (joué par Twinlane) ne reparte pas dans le flux.
        if (loopback && string.IsNullOrEmpty(id)
            && ProcessLoopbackCapture.TryCreate(Environment.ProcessId, exclude: true, out var pl, out _))
        {
            try
            {
                var src = new AudioCaptureSource(pl!, "Son du PC");
                key = wanted;
                return src;
            }
            catch { pl!.Dispose(); /* repli sur la capture classique */ }
        }

        var device = AudioDevices.Resolve(id, capture: !loopback);
        if (device == null)
        {
            error = loopback ? T("Aucune sortie audio trouvée.", "No audio output found.") : T("Aucun micro trouvé.", "No microphone found.");
            return null;
        }
        try
        {
            var src = new AudioCaptureSource(device, loopback);
            key = wanted;
            return src;
        }
        catch (Exception ex)
        {
            device.Dispose();
            error = ex.Message;
            return null;
        }
    }

    public void Start()
    {
        _running = true;
        _thread = new Thread(Run) { IsBackground = true, Name = "Twinlane audio", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    private void Run()
    {
        using var mmcss = MmcssScope.Enter("Pro Audio");
        using var timer = new PrecisionTimer();
        var left = new float[Block];
        var right = new float[Block];
        var micLeft = new float[Block];
        var micRight = new float[Block];
        var planar = new float[Block * 2];
        var micPlanar = new float[Block * 2];
        var sw = Stopwatch.StartNew();
        long produced = 0;
        long nextRetryTick = RetryIntervalTicks;

        while (_running)
        {
            if (sw.ElapsedTicks >= nextRetryTick)
            {
                nextRetryTick = sw.ElapsedTicks + RetryIntervalTicks;
                TryRecoverDevices();
            }

            long target = (long)(sw.Elapsed.TotalSeconds * AudioCaptureSource.SampleRate);
            if (target - produced > AudioCaptureSource.SampleRate / 5) produced = target - Block;

            while (produced + Block <= target && _running)
            {
                Array.Clear(left);
                Array.Clear(right);
                Array.Clear(micLeft);
                Array.Clear(micRight);
                lock (_gate)
                {
                    if (_appSystem != null) _appSystem.MixInto(left, right, Block);
                    else _system?.MixInto(left, right, Block);
                }

                // Envoie le son du jeu pur (AVANT mixage du micro) vers un éventuel câble virtuel Discord sur le PC de stream.
                if (App.Link is { HasGameAudioTargets: true } link)
                {
                    for (int i = 0; i < Block; i++)
                    {
                        left[i] = SoftClip(left[i]);
                        right[i] = SoftClip(right[i]);
                    }
                    link.SendGameAudioBlock(left, right, Block);
                }

                lock (_gate)
                {
                    if (_micSender != null) _mic?.MixInto(micLeft, micRight, Block);
                    else _mic?.MixInto(left, right, Block);
                }
                for (int i = 0; i < Block; i++)
                {
                    left[i] = SoftClip(left[i]);
                    right[i] = SoftClip(right[i]);
                }

                if (_directSender != null)
                {
                    long tsUs = sw.ElapsedTicks * 1_000_000L / Stopwatch.Frequency;
                    _directSender.SendAudio(left, right, Block, tsUs, isMic: false);
                }
                else if (_sender != null)
                {
                    for (int i = 0; i < Block; i++)
                    {
                        planar[i] = left[i];
                        planar[Block + i] = right[i];
                    }
                    fixed (float* p = planar) _sender.SendAudio(p, Block, 2, AudioCaptureSource.SampleRate);
                }

                if (_micSender != null)
                {
                    for (int i = 0; i < Block; i++)
                    {
                        micPlanar[i] = SoftClip(micLeft[i]);
                        micPlanar[Block + i] = SoftClip(micRight[i]);
                    }
                    fixed (float* p = micPlanar) _micSender.SendAudio(p, Block, 2, AudioCaptureSource.SampleRate);
                }
                produced += Block;
            }
            long due = (produced + Block) * Stopwatch.Frequency / AudioCaptureSource.SampleRate;
            timer.Wait(due - sw.ElapsedTicks);
        }
    }

    private static float SoftClip(float x)
    {
        if (x > 0.95f) return 0.95f + 0.05f * MathF.Tanh((x - 0.95f) / 0.05f);
        if (x < -0.95f) return -0.95f + 0.05f * MathF.Tanh((x + 0.95f) / 0.05f);
        return x;
    }

    public void Dispose()
    {
        _running = false;
        _thread?.Join(1000);
        lock (_gate)
        {
            _appSystem?.Dispose(); _appSystem = null; _appsKey = null;
            _system?.Dispose(); _system = null; _systemKey = null;
            _mic?.Dispose(); _mic = null; _micKey = null;
        }
    }
}
