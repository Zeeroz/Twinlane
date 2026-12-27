using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Twinlane.Audio;
using NAudio.CoreAudioApi;
using NAudio.Wave;

using static Twinlane.Util.Loc;

namespace Twinlane.Link;

/// <summary>
/// Reçoit un flux audio Twinlane en UDP (48 kHz stéréo) et le joue sur une sortie WASAPI
/// à sa fréquence native (44,1 / 48 / 96 kHz) sans passer par le rééchantillonneur DMO Windows.
/// Utilise un tampon adaptatif anti-coupure, une compensation douce de dérive d'horloge (ASRC ±0,15 %)
/// et des fondus de 32 échantillons pour éliminer tout grésillement (notamment sur VB-CABLE et Hi-Fi Cable).
/// </summary>
internal sealed class AudioLinkReceiver : IDisposable, IWaveProvider
{
    private const int InRate = AudioCaptureSource.SampleRate; // 48 000 Hz
    private const int FadeSamples = 32; // ~0,7 ms : supprime tout clic en cas de coupure/reprise

    // Tampon adaptatif (en trames d'entrée 48 kHz) : démarre avec assez de marge pour absorber
    // un bloc WASAPI complet + gigue réseau, grandit si coupure, redescend doucement si stable.
    private const int MinTargetFrames = InRate * 20 / 1000;      // 20 ms
    private const int MaxTargetFrames = InRate * 200 / 1000;     // 200 ms : mieux vaut du retard que des coupures (Wi-Fi)
    private const int GrowFrames = InRate * 10 / 1000;           // +10 ms, doublé si les coupures s'enchaînent
    private const int MaxGrowFrames = InRate * 40 / 1000;
    private const int MaxShrinkFrames = InRate * 5 / 1000;       // -5 ms au plus par période stable
    private const int SpareFrames = InRate * 10 / 1000;          // on ne réduit que si cette marge n'a jamais servi
    private const int MaxConcealedPackets = 4;                   // 20 ms : au-delà, un silence s'entend moins qu'une répétition
    private const int HardSkipMarginFrames = InRate * 80 / 1000; // saut dur seulement si > 80 ms de retard
    private const long StableMs = 20_000;

    private readonly int _outRate;
    private readonly double _baseStep;
    private readonly int _outputLatencyMs;
    private int _targetFrames = MinTargetFrames;
    private long _lastAdjustMs;
    private long _lastUnderrunMs = long.MinValue / 2;
    private int _growFrames = GrowFrames;
    private int _minSpare = int.MaxValue; // plus petit reste observé dans le tampon pendant la période
    private long _lastReadMs;
    private volatile bool _failed;

    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly StereoRing _ring = new(InRate);
    private readonly Thread _thread;
    private readonly WasapiOut? _out;
    private readonly MMDevice? _device;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private volatile bool _running = true;
    private long _lastPacketMs = long.MinValue / 2;
    private IPAddress? _source;
    private bool _priming = true;

    // Tampon intermédiaire 48 kHz + état du rééchantillonneur fractionnaire (ASRC)
    private float[] _inL = new float[4096], _inR = new float[4096];
    private float[] _pullL = new float[2048], _pullR = new float[2048];
    private int _inStart, _inEnd;
    private double _fracPos;
    private float _prevL, _prevR;
    private bool _hasPrev;
    private float _lastOutL, _lastOutR;
    private int _fadeInRemaining;

    public WaveFormat WaveFormat { get; }
    public int OutputSampleRate => _outRate;
    public float Volume { get; set; } = 1f;
    public float Peak { get; private set; }
    public string? Error { get; private set; }
    /// <summary>La lecture ou l'écoute est morte (casque débranché, veille, port pris) : il faut recréer ce récepteur.</summary>
    public bool Failed => _failed || (_out != null && _clock.ElapsedMilliseconds - Interlocked.Read(ref _lastReadMs) > 3000);
    /// <summary>Identifiant Windows de la sortie ouverte, ou null.</summary>
    public string? DeviceId { get; }
    /// <summary>Paquets perdus sur le réseau et masqués par une répétition atténuée.</summary>
    public int Concealed { get; private set; }
    /// <summary>Vrai si du son est arrivé dans la dernière seconde.</summary>
    public bool Receiving => _clock.ElapsedMilliseconds - Interlocked.Read(ref _lastPacketMs) < 1000;
    public IPAddress? Source => _source;
    public string? DeviceName { get; }
    /// <summary>Retard actuel du tampon de réception, en millisecondes (hors sortie audio).</summary>
    public double BufferMs => _targetFrames * 1000.0 / InRate;
    /// <summary>Retard total ajouté côté réception : tampon + sortie WASAPI.</summary>
    public double LatencyMs => BufferMs + _outputLatencyMs;
    /// <summary>Nombre de coupures depuis le démarrage (diagnostic).</summary>
    public int Underruns { get; private set; }
    /// <summary>Nombre de rattrapages brusques (devrait rester à 0 grâce à l'ASRC).</summary>
    public int DriftSkips { get; private set; }
    /// <summary>Remplissage instantané du tampon de réception, en millisecondes.</summary>
    public double FillMs => ((_inEnd - _inStart) + _ring.Count) * 1000.0 / InRate;
    private long _packetsReceived;
    public long PacketsReceived => Interlocked.Read(ref _packetsReceived);

    private static bool IsVirtualCable(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        var s = name.ToLowerInvariant();
        return s.Contains("hi-fi") || s.Contains("cable") || s.Contains("vb-audio") || s.Contains("voicemeeter") || s.Contains("virtual");
    }

    /// <param name="device">Sortie de lecture (le récepteur en prend possession) ; null = ne rien jouer.</param>
    public AudioLinkReceiver(int port, MMDevice? device, string threadName)
    {
        try { _socket.Bind(new IPEndPoint(IPAddress.Any, port)); }
        catch (Exception ex) { _failed = true; Error = T($"Port {port} indisponible : ", $"Port {port} unavailable: ") + ex.Message; }

        int outRate = InRate;
        int latencyMs = 20;
        bool useEventSync = false;

        _device = device;
        if (_device != null)
        {
            try { DeviceName = _device.FriendlyName; DeviceId = _device.ID; } catch { /* périphérique retiré à l'instant */ }
            try
            {
                int mixRate = _device.AudioClient.MixFormat.SampleRate;
                if (mixRate >= 24000 && mixRate <= 192000) outRate = mixRate;
            }
            catch { /* repli sur 48 kHz */ }

            // Les câbles virtuels (Hi-Fi Cable, VB-CABLE) grésillent en mode event-sync trop court :
            // on utilise le mode partagé piloté par horloge à 25 ms (et 20 ms ailleurs) à la fréquence native.
            bool vcab = IsVirtualCable(DeviceName);
            latencyMs = vcab ? 25 : 20;
            useEventSync = !vcab;
        }

        _outRate = outRate;
        _baseStep = (double)InRate / _outRate;
        _outputLatencyMs = latencyMs;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(_outRate, 2);

        if (_device != null)
        {
            try
            {
                _out = new WasapiOut(_device, AudioClientShareMode.Shared, useEventSync, _outputLatencyMs);
                _out.PlaybackStopped += (_, e) =>
                {
                    if (!_running) return;
                    Error = T("Lecture interrompue : ", "Playback interrupted: ") + (e.Exception?.Message ?? T("sortie audio retirée", "audio output removed"));
                    _failed = true;
                };
                _out.Init(this);
                _out.Play();
            }
            catch (Exception ex) { _failed = true; Error ??= T("Lecture impossible : ", "Playback failed: ") + ex.Message; }
        }

        _thread = new Thread(Listen) { IsBackground = true, Name = threadName, Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    private void Listen()
    {
        var buffer = new byte[2048];
        var pcm = new float[AudioPacket.Frames * 2];
        var from = new SocketAddress(AddressFamily.InterNetwork);
        var current = new SocketAddress(AddressFamily.InterNetwork);
        bool hasCurrent = false, hasSeq = false;
        uint expected = 0;
        var last = new float[AudioPacket.Frames * 2];
        int lastFrames = 0;

        while (_running)
        {
            try
            {
                int len = _socket.ReceiveFrom(buffer, SocketFlags.None, from);
                if (len < AudioPacket.HeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(buffer) != AudioPacket.Magic) continue;
                int frames = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(8));
                if (frames <= 0 || len < AudioPacket.HeaderSize + frames * 4) continue;

                // Une seule source à la fois : on la garde tant qu'elle émet.
                long now = _clock.ElapsedMilliseconds;
                bool same = hasCurrent && from.Equals(current);
                if (!same)
                {
                    if (hasCurrent && now - Interlocked.Read(ref _lastPacketMs) < 1000) continue;
                    from.Buffer.CopyTo(current.Buffer);
                    current.Size = from.Size;
                    hasCurrent = true;
                    hasSeq = false;
                    _source = ((IPEndPoint)new IPEndPoint(IPAddress.Any, 0).Create(from)).Address;
                }
                bool resumed = now - Interlocked.Read(ref _lastPacketMs) >= 1000;
                Interlocked.Exchange(ref _lastPacketMs, now);
                Interlocked.Increment(ref _packetsReceived);

                uint seq = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(4));
                int gap = hasSeq && !resumed ? unchecked((int)(seq - expected)) : 0;
                if (gap is < 0 and > -20) continue; // doublon, ou retardataire déjà remplacé
                hasSeq = true;
                expected = unchecked(seq + 1);

                if (pcm.Length < frames * 2) pcm = new float[frames * 2];
                var body = buffer.AsSpan(AudioPacket.HeaderSize);
                for (int i = 0; i < frames * 2; i++)
                    pcm[i] = BinaryPrimitives.ReadInt16LittleEndian(body.Slice(i * 2)) / 32768f;

                bool conceal = gap is > 0 and <= MaxConcealedPackets && lastFrames == frames;
                if (last.Length < frames * 2) last = new float[frames * 2];
                if (conceal)
                {
                    Conceal(last, frames, gap, pcm);
                    Concealed += gap;
                }
                _ring.Write(pcm, frames);
                Array.Copy(pcm, last, frames * 2);
                lastFrames = frames;
            }
            catch when (!_running) { return; }
            catch (SocketException) { Thread.Sleep(200); }
            catch { /* paquet invalide */ }
        }
    }

    /// <summary>
    /// Comble des paquets perdus en rejouant le dernier bloc, à l'envers puis à l'endroit (la forme d'onde reste continue),
    /// de plus en plus faible, puis raccorde en fondu le premier bloc bien reçu.
    /// </summary>
    private void Conceal(float[] last, int frames, int count, float[] next)
    {
        var fill = new float[frames * 2];
        float gain = 1f, tailL = 0, tailR = 0;
        for (int p = 0; p < count; p++)
        {
            float to = gain * 0.6f;
            for (int i = 0; i < frames; i++)
            {
                int src = p % 2 == 0 ? frames - 1 - i : i;
                float g = gain + (to - gain) * i / frames;
                fill[i * 2] = tailL = last[src * 2] * g;
                fill[i * 2 + 1] = tailR = last[src * 2 + 1] * g;
            }
            gain = to;
            _ring.Write(fill, frames);
        }
        int fade = Math.Min(FadeSamples, frames);
        for (int i = 0; i < fade; i++)
        {
            float g = (i + 1f) / (fade + 1f);
            next[i * 2] = tailL * (1 - g) + next[i * 2] * g;
            next[i * 2 + 1] = tailR * (1 - g) + next[i * 2 + 1] * g;
        }
    }

    private void PullFromRing(int minBuffered)
    {
        int have = _inEnd - _inStart;
        if (have >= minBuffered) return;

        // Compacte le tampon intermédiaire s'il reste peu de place à la fin.
        if (_inStart > 0)
        {
            if (have > 0)
            {
                Array.Copy(_inL, _inStart, _inL, 0, have);
                Array.Copy(_inR, _inStart, _inR, 0, have);
            }
            _inStart = 0;
            _inEnd = have;
        }

        int need = minBuffered - have;
        if (_inEnd + need > _inL.Length)
        {
            int newCap = Math.Max(_inL.Length * 2, _inEnd + need + 512);
            Array.Resize(ref _inL, newCap);
            Array.Resize(ref _inR, newCap);
        }
        if (_pullL.Length < need)
        {
            int pCap = Math.Max(_pullL.Length * 2, need);
            _pullL = new float[pCap];
            _pullR = new float[pCap];
        }

        Array.Clear(_pullL, 0, need);
        Array.Clear(_pullR, 0, need);
        int got = _ring.ReadAdd(_pullL, _pullR, need, 1f, out _);
        if (got > 0)
        {
            Array.Copy(_pullL, 0, _inL, _inEnd, got);
            Array.Copy(_pullR, 0, _inR, _inEnd, got);
            _inEnd += got;
        }
    }

    /// <summary>Appelé par WASAPI pour remplir le tampon de sortie à la fréquence native.</summary>
    public int Read(byte[] buffer, int offset, int count)
    {
        Interlocked.Exchange(ref _lastReadMs, _clock.ElapsedMilliseconds);
        int outFrames = count / 8;
        if (outFrames <= 0) return 0;

        var span = buffer.AsSpan(offset, outFrames * 8);
        int neededIn = (int)Math.Ceiling(_fracPos + outFrames * _baseStep * 1.003) + 2;

        // Ne laisse jamais la cible descendre sous la taille d'un appel WASAPI + 15 ms de marge.
        int minSafeTarget = Math.Min(MaxTargetFrames, Math.Max(MinTargetFrames, neededIn + InRate * 15 / 1000));
        if (_targetFrames < minSafeTarget) _targetFrames = minSafeTarget;

        int totalAvail = (_inEnd - _inStart) + _ring.Count;
        long now = _clock.ElapsedMilliseconds;
        int target = _targetFrames;

        if (_priming)
        {
            // Attend d'avoir au moins la cible + de quoi servir ce bloc sans vider le tampon.
            int primeGoal = Math.Min(InRate / 4, Math.Max(target, neededIn + InRate * 10 / 1000));
            if (totalAvail < primeGoal)
            {
                span.Clear();
                Peak = 0;
                _lastOutL = 0;
                _lastOutR = 0;
                return outFrames * 8;
            }
            _priming = false;
            _fadeInRemaining = FadeSamples;
        }

        // Rattrapage dur uniquement si un blocage système massif a accumulé > 80 ms d'avance.
        if (totalAvail > target + neededIn + HardSkipMarginFrames)
        {
            int excess = totalAvail - (target + neededIn);
            int dropLocal = Math.Min(excess, _inEnd - _inStart);
            if (dropLocal > 0)
            {
                _prevL = _inL[_inStart + dropLocal - 1];
                _prevR = _inR[_inStart + dropLocal - 1];
                _hasPrev = true;
                _inStart += dropLocal;
                excess -= dropLocal;
            }
            if (excess > 0)
            {
                _ring.Skip(excess);
                _hasPrev = false;
            }
            _fracPos = 0;
            _fadeInRemaining = FadeSamples;
            DriftSkips++;
            totalAvail = (_inEnd - _inStart) + _ring.Count;
        }

        // Compensation douce de dérive d'horloge (ASRC ±0,15 %, inaudible) : verrouille les 2 PC sans clic.
        double errFrames = (totalAvail - neededIn) - target;
        double drift = Math.Clamp(errFrames / (InRate * 1.5), -0.0015, 0.0015);
        double step = _baseStep * (1.0 + drift);

        int reqIn = (int)Math.Ceiling(_fracPos + outFrames * step) + 2;
        PullFromRing(reqIn);

        int inCount = _inEnd - _inStart;
        float vol = Volume;
        float peak = 0;
        bool underran = false;

        for (int i = 0; i < outFrames; i++)
        {
            int idx = (int)_fracPos;
            if (idx >= inCount)
            {
                underran = true;
                // Fondu doux vers 0 pour éviter tout clic/grésillement sur coupure.
                int rem = outFrames - i;
                int ramp = Math.Min(FadeSamples, rem);
                for (int k = 0; k < ramp; k++)
                {
                    float g = 1f - (k + 1f) / (ramp + 1f);
                    int o = (i + k) * 8;
                    BinaryPrimitives.WriteSingleLittleEndian(span.Slice(o), _lastOutL * g);
                    BinaryPrimitives.WriteSingleLittleEndian(span.Slice(o + 4), _lastOutR * g);
                }
                if (i + ramp < outFrames)
                    span.Slice((i + ramp) * 8).Clear();
                _lastOutL = 0;
                _lastOutR = 0;
                break;
            }

            float frac = (float)(_fracPos - idx);
            float l0 = idx == 0 ? (_hasPrev ? _prevL : _inL[_inStart]) : _inL[_inStart + idx - 1];
            float r0 = idx == 0 ? (_hasPrev ? _prevR : _inR[_inStart]) : _inR[_inStart + idx - 1];
            float l1 = _inL[_inStart + idx];
            float r1 = _inR[_inStart + idx];

            float l = (l0 + (l1 - l0) * frac) * vol;
            float r = (r0 + (r1 - r0) * frac) * vol;

            if (_fadeInRemaining > 0)
            {
                float g = (FadeSamples - _fadeInRemaining + 1f) / (FadeSamples + 1f);
                l *= g;
                r *= g;
                _fadeInRemaining--;
            }

            l = Math.Clamp(l, -1f, 1f);
            r = Math.Clamp(r, -1f, 1f);

            float a = MathF.Max(MathF.Abs(l), MathF.Abs(r));
            if (a > peak) peak = a;

            int off = i * 8;
            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off), l);
            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 4), r);
            _lastOutL = l;
            _lastOutR = r;
            _fracPos += step;
        }

        int consumed = Math.Min(inCount, (int)_fracPos);
        if (consumed > 0)
        {
            _prevL = _inL[_inStart + consumed - 1];
            _prevR = _inR[_inStart + consumed - 1];
            _hasPrev = true;
            _inStart += consumed;
            _fracPos -= consumed;
        }
        if (_inStart == _inEnd) { _inStart = 0; _inEnd = 0; }

        Peak = peak;

        if (underran)
        {
            _priming = true;
            _fracPos = 0;
            _hasPrev = false;
            if (Receiving)
            {
                Underruns++;
                // Coupures rapprochées : le réseau est vraiment irrégulier, on prend de la marge plus vite.
                _growFrames = now - _lastUnderrunMs < 5000 ? Math.Min(_growFrames * 2, MaxGrowFrames) : GrowFrames;
                _lastUnderrunMs = now;
                _targetFrames = Math.Min(MaxTargetFrames, target + _growFrames);
                _lastAdjustMs = now;
                _minSpare = int.MaxValue;
            }
        }
        else
        {
            _minSpare = Math.Min(_minSpare, (_inEnd - _inStart) + _ring.Count);
            if (now - _lastAdjustMs > StableMs)
            {
                // Ne réduit que la part du tampon qui n'a jamais servi : sinon on recrée la coupure qu'on vient d'absorber.
                if (target > minSafeTarget && _minSpare != int.MaxValue && _minSpare > SpareFrames)
                    _targetFrames = Math.Max(minSafeTarget, target - Math.Min(MaxShrinkFrames, (_minSpare - SpareFrames) / 2));
                _lastAdjustMs = now;
                _minSpare = int.MaxValue;
            }
        }

        return outFrames * 8;
    }

    public void Dispose()
    {
        _running = false;
        _socket.Close();
        _thread.Join(500);
        try { _out?.Stop(); } catch { /* ignoré */ }
        _out?.Dispose();
        _device?.Dispose();
    }
}
