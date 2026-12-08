using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using FenixLink.Direct;
using FenixLink.Ndi;
using FenixLink.Util;
using NAudio.CoreAudioApi;

using static FenixLink.Util.Loc;

namespace FenixLink.Audio;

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

    /// <summary>L'entrée du câble virtuel VB-CABLE (« CABLE Input »), ou null s'il n'est pas installé.</summary>
    internal static MMDevice? FindVbCable()
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            MMDevice? found = null;
            foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                if (found == null && d.FriendlyName.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase)) found = d;
                else d.Dispose();
            }
            return found;
        }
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
/// Mixe le son du PC et le micro, puis envoie des blocs de 10 ms à NDI,
/// cadencés sur l'horloge système (le son continue même quand rien ne joue).
/// Avec une source micro séparée, le micro part seul sur sa propre source NDI.
/// </summary>
internal sealed unsafe class AudioMixer : IDisposable
{
    // Blocs de 5 ms (240 trames @ 48 kHz) : basse latence, aligné sur le protocole Direct UDP.
    private const int Block = DirectProtocol.AudioBlockFrames;

    private readonly NdiSender? _sender;
    private readonly NdiSender? _micSender;
    private readonly DirectVideoSender? _directSender;
    private readonly object _gate = new();
    private AudioCaptureSource? _system;
    private AudioCaptureSource? _mic;
    private string? _systemKey, _micKey;
    private Thread? _thread;
    private volatile bool _running;

    public float SystemPeak => _system?.Peak ?? 0;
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

    public void Configure(bool systemOn, string? systemId, float systemVol, bool micOn, string? micId, float micVol)
    {
        lock (_gate)
        {
            _system = Reconfigure(_system, ref _systemKey, systemOn, systemId, loopback: true, out var se);
            _mic = Reconfigure(_mic, ref _micKey, micOn, micId, loopback: false, out var me);
            SystemError = se;
            MicError = me;
            Log.Info($"Audio du direct : son {(_system?.DeviceName ?? (systemOn ? "ERREUR " + se : "coupé"))}, micro {(_mic?.DeviceName ?? (micOn ? "ERREUR " + me : "coupé"))}");
            if (_system != null) _system.Volume = systemVol;
            if (_mic != null) _mic.Volume = micVol;
        }
    }

    public void SetVolumes(float systemVol, float micVol)
    {
        var s = _system; if (s != null) s.Volume = systemVol;
        var m = _mic; if (m != null) m.Volume = micVol;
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

        // Sortie par défaut : on capture tout le son du PC sauf celui de FenixLink lui-même,
        // pour que le retour du PC de stream (joué par FenixLink) ne reparte pas dans le flux.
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
        _thread = new Thread(Run) { IsBackground = true, Name = "FenixLink audio", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    private void Run()
    {
        using var mmcss = MmcssScope.Enter("Pro Audio");
        // Réveil une fois par bloc de 10 ms (100/s), sans changer la résolution d'horloge de Windows.
        using var timer = new PrecisionTimer();
        var left = new float[Block];
        var right = new float[Block];
        var micLeft = new float[Block];
        var micRight = new float[Block];
        var planar = new float[Block * 2];
        var micPlanar = new float[Block * 2];
        var sw = Stopwatch.StartNew();
        long produced = 0;

        while (_running)
        {
            long target = (long)(sw.Elapsed.TotalSeconds * AudioCaptureSource.SampleRate);
            if (target - produced > AudioCaptureSource.SampleRate / 5) produced = target - Block; // rattrapage après un gel

            while (produced + Block <= target && _running)
            {
                Array.Clear(left);
                Array.Clear(right);
                Array.Clear(micLeft);
                Array.Clear(micRight);
                lock (_gate)
                {
                    _system?.MixInto(left, right, Block);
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
            _system?.Dispose(); _system = null; _systemKey = null;
            _mic?.Dispose(); _mic = null; _micKey = null;
        }
    }
}
