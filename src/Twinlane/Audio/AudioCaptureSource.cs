using System;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;

using static Twinlane.Util.Loc;

namespace Twinlane.Audio;

/// <summary>
/// Capture WASAPI (boucle de sortie ou micro) convertie en stéréo flottant 48 kHz
/// et placée dans un tampon circulaire lu par le mixeur.
/// </summary>
internal sealed class AudioCaptureSource : IDisposable
{
    public const int SampleRate = 48000;

    private static readonly Guid SubtypeFloat = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid SubtypePcm = new("00000001-0000-0010-8000-00aa00389b71");

    private readonly MMDevice? _device;
    private readonly IWaveIn _capture;
    private readonly StereoRing _ring = new(SampleRate); // 1 s max
    private readonly LinearResampler _resampler;
    private readonly int _channels;
    private readonly int _bits;
    private readonly bool _float;
    private float[] _convert = Array.Empty<float>();
    private float[] _resampled = Array.Empty<float>();
    private bool _priming = true;
    private readonly Action<float[], int>? _tap;

    public string DeviceName { get; }
    /// <summary>Identifiant Windows du périphérique ouvert, ou null pour une capture par processus.</summary>
    public string? EndpointId { get; }
    public float Volume { get; set; } = 1f;
    public bool Muted { get; set; }
    /// <summary>Crête du dernier bloc (après volume), pour le vumètre.</summary>
    public float Peak;
    public string? Error { get; private set; }

    /// <param name="bufferMs">Tampon WASAPI : plus petit = moins de latence.</param>
    /// <param name="tap">Si fourni, reçoit directement les échantillons (stéréo 48 kHz entrelacés) au lieu du tampon circulaire.</param>
    public AudioCaptureSource(MMDevice device, bool loopback, int bufferMs = 10, Action<float[], int>? tap = null)
        : this(loopback ? new FastLoopbackCapture(device, bufferMs) : new WasapiCapture(device, true, bufferMs), device.FriendlyName, device, tap)
    {
    }

    /// <summary>Source sur une capture déjà créée (ex. capture par processus). Prend possession de <paramref name="capture"/>.</summary>
    public AudioCaptureSource(IWaveIn capture, string name, MMDevice? device = null, Action<float[], int>? tap = null)
    {
        _device = device;
        DeviceName = name;
        EndpointId = device?.ID;
        _capture = capture;
        _tap = tap;

        var fmt = _capture.WaveFormat;
        _channels = fmt.Channels;
        _bits = fmt.BitsPerSample;
        _float = fmt.Encoding == WaveFormatEncoding.IeeeFloat
                 || (fmt is WaveFormatExtensible ext && ext.SubFormat == SubtypeFloat);
        bool pcm = fmt.Encoding == WaveFormatEncoding.Pcm
                   || (fmt is WaveFormatExtensible ext2 && ext2.SubFormat == SubtypePcm);
        if (!_float && !pcm) throw new NotSupportedException(T($"Format audio non supporté ({fmt.Encoding}).", $"Unsupported audio format ({fmt.Encoding})."));
        if (_float && _bits != 32) throw new NotSupportedException(T($"Format flottant {_bits} bits non supporté.", $"Unsupported {_bits}-bit float format."));

        _resampler = new LinearResampler(fmt.SampleRate, SampleRate);
        _capture.DataAvailable += OnData;
        _capture.RecordingStopped += (_, e) => { if (e.Exception != null) Error = e.Exception.Message; };
        _capture.StartRecording();
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        int blockAlign = _channels * (_bits / 8);
        int frames = e.BytesRecorded / blockAlign;
        if (frames <= 0) return;
        if (_convert.Length < frames * 2) _convert = new float[frames * 2];

        var buf = e.Buffer;
        for (int f = 0; f < frames; f++)
        {
            int baseOff = f * blockAlign;
            float l, r;
            if (_channels == 1)
            {
                l = r = ReadSample(buf, baseOff);
            }
            else
            {
                l = ReadSample(buf, baseOff);
                r = ReadSample(buf, baseOff + _bits / 8);
                if (_channels >= 3)
                {
                    // Mixage descendant simple 5.1 / 7.1 : centre + surround.
                    int step = _bits / 8;
                    float c = ReadSample(buf, baseOff + 2 * step) * 0.7071f;
                    l += c; r += c;
                    if (_channels >= 6)
                    {
                        l += ReadSample(buf, baseOff + 4 * step) * 0.5f;
                        r += ReadSample(buf, baseOff + 5 * step) * 0.5f;
                    }
                    if (_channels >= 8)
                    {
                        l += ReadSample(buf, baseOff + 6 * step) * 0.5f;
                        r += ReadSample(buf, baseOff + 7 * step) * 0.5f;
                    }
                }
            }
            _convert[f * 2] = l;
            _convert[f * 2 + 1] = r;
        }

        int outFrames = _resampler.Process(_convert, frames, ref _resampled);
        if (_tap != null) _tap(_resampled, outFrames);
        else _ring.Write(_resampled, outFrames);
    }

    private float ReadSample(byte[] b, int o)
    {
        if (_float) return BitConverter.ToSingle(b, o);
        return _bits switch
        {
            16 => (short)(b[o] | (b[o + 1] << 8)) / 32768f,
            24 => ((b[o] << 8) | (b[o + 1] << 16) | (b[o + 2] << 24)) / 2147483648f,
            32 => BitConverter.ToInt32(b, o) / 2147483648f,
            _ => 0f,
        };
    }

    /// <summary>
    /// Ajoute <paramref name="frames"/> trames dans les tampons de mixage.
    /// Gère l'amorçage (anti-craquements) et la dérive d'horloge entre carte son et PC.
    /// </summary>
    public void MixInto(float[] left, float[] right, int frames)
    {
        int avail = _ring.Count;
        if (_priming)
        {
            if (avail < SampleRate / 100) { Peak = 0; return; } // attendre 10 ms (basse latence)
            _priming = false;
        }
        if (avail > SampleRate / 20) // > 50 ms de retard : on rattrape à 15 ms
        {
            _ring.Skip(avail - SampleRate * 15 / 1000);
        }

        float vol = Muted ? 0f : Volume;
        int read = _ring.ReadAdd(left, right, frames, vol, out float peak);
        Peak = peak;
        if (read < frames) _priming = true;
    }

    public void Dispose()
    {
        try { _capture.StopRecording(); } catch { /* ignoré */ }
        // Laisse au thread de capture le temps de se terminer proprement.
        Thread.Sleep(30);
        _capture.Dispose();
        _device?.Dispose();
    }
}

/// <summary>
/// Capture en boucle d'une sortie précise avec un petit tampon
/// (celle de NAudio lit par paquets de 50 ms, ce qui ajoute de la latence et des à-coups).
/// </summary>
internal sealed class FastLoopbackCapture : WasapiCapture
{
    public FastLoopbackCapture(MMDevice device, int bufferMs) : base(device, false, Math.Max(bufferMs, 10)) { }

    protected override AudioClientStreamFlags GetAudioClientStreamFlags() => AudioClientStreamFlags.Loopback;
}

/// <summary>Rééchantillonneur linéaire stéréo à état (continuité entre blocs).</summary>
internal sealed class LinearResampler
{
    private readonly double _step;
    private readonly bool _passthrough;
    private double _pos;
    private float _lastL, _lastR;
    private bool _primed;

    public LinearResampler(int inRate, int outRate)
    {
        _step = (double)inRate / outRate;
        _passthrough = inRate == outRate;
    }

    public int Process(float[] input, int frames, ref float[] output)
    {
        if (_passthrough)
        {
            if (output.Length < frames * 2) output = new float[frames * 2];
            Array.Copy(input, output, frames * 2);
            return frames;
        }

        if (!_primed) { _lastL = input[0]; _lastR = input[1]; _primed = true; }

        int maxOut = (int)(frames / _step) + 4;
        if (output.Length < maxOut * 2) output = new float[maxOut * 2];

        // Séquence virtuelle : [dernier, x0, x1, ..., x(n-1)] ; index 0 = dernier.
        int count = 0;
        while (_pos < frames)
        {
            int i = (int)_pos;
            float t = (float)(_pos - i);
            float l0 = i == 0 ? _lastL : input[(i - 1) * 2];
            float r0 = i == 0 ? _lastR : input[(i - 1) * 2 + 1];
            float l1 = input[i * 2];
            float r1 = input[i * 2 + 1];
            output[count * 2] = l0 + (l1 - l0) * t;
            output[count * 2 + 1] = r0 + (r1 - r0) * t;
            count++;
            _pos += _step;
        }
        _pos -= frames;
        _lastL = input[(frames - 1) * 2];
        _lastR = input[(frames - 1) * 2 + 1];
        return count;
    }
}

/// <summary>Tampon circulaire stéréo entrelacé, thread-safe.</summary>
internal sealed class StereoRing
{
    private readonly float[] _data;
    private readonly int _capacity; // en trames
    private int _read, _count;
    private readonly object _gate = new();

    public StereoRing(int capacityFrames)
    {
        _capacity = capacityFrames;
        _data = new float[capacityFrames * 2];
    }

    public int Count { get { lock (_gate) return _count; } }

    public void Write(float[] src, int frames)
    {
        lock (_gate)
        {
            if (frames > _capacity) { Array.Copy(src, (frames - _capacity) * 2, src, 0, _capacity * 2); frames = _capacity; }
            int overflow = _count + frames - _capacity;
            if (overflow > 0) { _read = (_read + overflow) % _capacity; _count -= overflow; }
            int write = (_read + _count) % _capacity;
            for (int i = 0; i < frames; i++)
            {
                _data[write * 2] = src[i * 2];
                _data[write * 2 + 1] = src[i * 2 + 1];
                if (++write == _capacity) write = 0;
            }
            _count += frames;
        }
    }

    public void Skip(int frames)
    {
        lock (_gate)
        {
            frames = Math.Min(frames, _count);
            _read = (_read + frames) % _capacity;
            _count -= frames;
        }
    }

    public int ReadAdd(float[] left, float[] right, int frames, float volume, out float peak)
    {
        peak = 0;
        lock (_gate)
        {
            int n = Math.Min(frames, _count);
            int r = _read;
            for (int i = 0; i < n; i++)
            {
                float l = _data[r * 2] * volume, rr = _data[r * 2 + 1] * volume;
                left[i] += l;
                right[i] += rr;
                float a = Math.Max(Math.Abs(l), Math.Abs(rr));
                if (a > peak) peak = a;
                if (++r == _capacity) r = 0;
            }
            _read = r;
            _count -= n;
            return n;
        }
    }
}
