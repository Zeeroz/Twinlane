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

    internal static string? FindVbCableId()
    {
        using var d = FindVbCable();
        return d?.ID;
    }

    internal static string? ResolveExactId(string? id)
    {
        using var d = ResolveExact(id, capture: false);
        return d?.ID;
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
        return ActiveDevice(en, id);
    }

    /// <summary>Windows rend aussi les périphériques débranchés : on ne garde que ceux qui sont vraiment utilisables.</summary>
    private static MMDevice? ActiveDevice(MMDeviceEnumerator en, string id)
    {
        try
        {
            var d = en.GetDevice(id);
            if (d.State == DeviceState.Active) return d;
            d.Dispose();
        }
        catch { /* identifiant inconnu */ }
        return null;
    }

    /// <summary>Identifiant du périphérique que <see cref="Resolve"/> choisirait maintenant, ou null.</summary>
    internal static string? ResolveId(string? id, bool capture)
    {
        using var d = Resolve(id, capture);
        return d?.ID;
    }

    internal static MMDevice? Resolve(string? id, bool capture)
    {
        using var en = new MMDeviceEnumerator();
        try
        {
            // Débranché : on retombe sur le périphérique par défaut.
            if (!string.IsNullOrEmpty(id) && ActiveDevice(en, id) is { } chosen) return chosen;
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
    private readonly object _gate = new();       // tenu très brièvement : partagé avec le thread audio
    private readonly object _configGate = new(); // tenu pendant l'ouverture d'un périphérique (peut durer des secondes)
    private volatile bool _disposed;
    private int _recovering;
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
        lock (_configGate)
        {
            if (_disposed) return;
            _wantSystem = systemOn;
            _wantSystemId = systemId;
            _wantSystemVol = systemVol;
            _wantMic = micOn;
            _wantMicId = micId;
            _wantMicVol = micVol;
            _wantCapturedApps = string.IsNullOrWhiteSpace(capturedApps) ? null : capturedApps.Trim();

            ApplySystem(logFailureOnce: false);
            ApplyMic(logFailureOnce: false);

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

    /// <summary>Remplace une source sans jamais faire attendre le thread audio pendant une ouverture ou une fermeture.</summary>
    private void Swap<T>(ref T? field, T? value) where T : class, IDisposable
    {
        T? old;
        lock (_gate) { old = field; field = value; }
        if (!ReferenceEquals(old, value)) old?.Dispose();
    }

    private void ApplySystem(bool logFailureOnce)
    {
        if (!_wantSystem)
        {
            Swap(ref _appSystem, null); _appsKey = null;
            Swap(ref _system, null); _systemKey = null;
            SystemError = null;
            return;
        }

        // Mode filtré par applications (ex. cs2.exe, spotify.exe) via process-tree loopback.
        if (!string.IsNullOrEmpty(_wantCapturedApps) && AppAudioCapture.ParseNames(_wantCapturedApps).Count > 0)
        {
            Swap(ref _system, null); _systemKey = null;
            SystemError = null;
            if (_appSystem != null && string.Equals(_appsKey, _wantCapturedApps, StringComparison.OrdinalIgnoreCase))
            {
                _appSystem.Volume = _wantSystemVol;
                return;
            }
            Swap(ref _appSystem, null);
            Swap(ref _appSystem, new AppAudioCapture(_wantCapturedApps) { Volume = _wantSystemVol });
            _appsKey = _wantCapturedApps;
            return;
        }

        Swap(ref _appSystem, null); _appsKey = null;
        Reconfigure(ref _system, ref _systemKey, _wantSystemId, loopback: true, _wantSystemVol, out var se);
        SystemError = se;
        if (_system == null && se != null && logFailureOnce)
            Log.WarnThrottled("audio-sys-retry", $"Son du PC indisponible (silence envoyé, nouvelle tentative toutes les 2 s) : {se}", TimeSpan.FromMinutes(2));
    }

    private void ApplyMic(bool logFailureOnce)
    {
        if (!_wantMic)
        {
            Swap(ref _mic, null); _micKey = null;
            MicError = null;
            return;
        }
        var before = _mic;
        Reconfigure(ref _mic, ref _micKey, _wantMicId, loopback: false, _wantMicVol, out var me);
        MicError = me;
        if (!logFailureOnce) return;
        if (_mic != null)
        {
            if (!ReferenceEquals(before, _mic)) Log.Info($"Micro reconnecté : {_mic.DeviceName}");
        }
        else if (me != null)
        {
            Log.WarnThrottled("audio-mic-retry", $"Micro indisponible (silence envoyé, nouvelle tentative toutes les 2 s) : {me}", TimeSpan.FromMinutes(2));
        }
    }

    /// <summary>Source en erreur, absente, ou périphérique qui n'est plus celui que Windows donnerait (casque rebranché, défaut changé).</summary>
    private static bool IsStale(AudioCaptureSource? src, string? id, bool capture)
    {
        if (src == null || src.Error != null) return true;
        if (src.EndpointId == null) return false;
        var now = AudioDevices.ResolveId(id, capture);
        return now != null && now != src.EndpointId;
    }

    /// <summary>Vérifie les périphériques toutes les 2 s, hors du thread audio et sans jamais se chevaucher.</summary>
    private void TryRecoverDevices()
    {
        if (Interlocked.Exchange(ref _recovering, 1) != 0) return;
        System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                lock (_configGate)
                {
                    if (_disposed || !_running) return;
                    if (_wantSystem && _appSystem == null && IsStale(_system, _wantSystemId, capture: false))
                    {
                        _systemKey = null;
                        ApplySystem(logFailureOnce: true);
                    }
                    if (_wantMic && IsStale(_mic, _wantMicId, capture: true))
                    {
                        _micKey = null;
                        ApplyMic(logFailureOnce: true);
                    }
                }
            }
            catch (Exception ex) { Log.WarnThrottled("audio-recover", "Reprise audio : " + ex.Message, TimeSpan.FromMinutes(1)); }
            finally { Interlocked.Exchange(ref _recovering, 0); }
        });
    }

    private void Reconfigure(ref AudioCaptureSource? field, ref string? key, string? id, bool loopback, float volume, out string? error)
    {
        error = null;
        var wanted = id ?? "";
        if (field != null && wanted == key && field.Error == null) { field.Volume = volume; return; }

        Swap(ref field, null);
        key = null;
        var opened = Open(id, loopback, out error);
        if (opened == null) return;
        opened.Volume = volume;
        Swap(ref field, opened);
        key = wanted;
    }

    private static AudioCaptureSource? Open(string? id, bool loopback, out string? error)
    {
        error = null;

        // Sortie par défaut : on capture tout le son du PC sauf celui de Twinlane lui-même,
        // pour que le retour du PC de stream (joué par Twinlane) ne reparte pas dans le flux.
        if (loopback && string.IsNullOrEmpty(id)
            && ProcessLoopbackCapture.TryCreate(Environment.ProcessId, exclude: true, out var pl, out _))
        {
            try { return new AudioCaptureSource(pl!, "Son du PC"); }
            catch { pl!.Dispose(); /* repli sur la capture classique */ }
        }

        var device = AudioDevices.Resolve(id, capture: !loopback);
        if (device == null)
        {
            error = loopback ? T("Aucune sortie audio trouvée.", "No audio output found.") : T("Aucun micro trouvé.", "No microphone found.");
            return null;
        }
        try { return new AudioCaptureSource(device, loopback); }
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
            try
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
            catch (Exception ex)
            {
                // Une erreur isolée ne doit ni couper le son jusqu'à la fin du direct, ni fermer Twinlane.
                Log.WarnThrottled("audio-loop", "Mixage audio : " + ex, TimeSpan.FromSeconds(30));
                Thread.Sleep(20);
            }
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
        _disposed = true;
        _thread?.Join(1000);
        // Si un périphérique est en train de s'ouvrir, on n'attend pas : la fermeture se fera juste après.
        if (Monitor.TryEnter(_configGate, 1500))
        {
            try { CloseAll(); } finally { Monitor.Exit(_configGate); }
        }
        else System.Threading.Tasks.Task.Run(() => { lock (_configGate) CloseAll(); });
    }

    private void CloseAll()
    {
        Swap(ref _appSystem, null); _appsKey = null;
        Swap(ref _system, null); _systemKey = null;
        Swap(ref _mic, null); _micKey = null;
    }
}
