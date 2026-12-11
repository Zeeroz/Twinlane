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
/// Reçoit un flux audio Twinlane en UDP et le joue sur une sortie :
/// le son du PC de stream dans le casque du PC de jeu, ou le micro du PC de jeu dans VB-CABLE.
/// Petit tampon (20 ms) avec rattrapage de la dérive d'horloge entre les deux PC.
/// Réception sans allocation : rien à nettoyer pour le ramasse-miettes.
/// </summary>
internal sealed class AudioLinkReceiver : IDisposable, IWaveProvider
{
    private const int Rate = AudioCaptureSource.SampleRate;
    // Tampon adaptatif : il démarre au plus bas, grandit de 5 ms à chaque coupure,
    // et redescend doucement après 20 s sans coupure. Le plus faible retard qui reste propre.
    private const int MinTargetFrames = Rate * 10 / 1000;
    private const int MaxTargetFrames = Rate * 60 / 1000;
    private const int GrowFrames = Rate * 5 / 1000;
    private const int ShrinkFrames = Rate * 25 / 10000; // 2,5 ms
    private const int DriftMarginFrames = Rate * 30 / 1000;
    private const long StableMs = 20_000;
    private const int OutputLatencyMs = 10;
    private int _targetFrames = MinTargetFrames;
    private long _lastAdjustMs;

    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly StereoRing _ring = new(Rate);
    private readonly Thread _thread;
    private readonly WasapiOut? _out;
    private readonly MMDevice? _device;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private volatile bool _running = true;
    private long _lastPacketMs = long.MinValue / 2;
    private IPAddress? _source;
    private bool _priming = true;
    private float[] _left = Array.Empty<float>(), _right = Array.Empty<float>();

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2);
    public float Volume { get; set; } = 1f;
    public float Peak { get; private set; }
    public string? Error { get; private set; }
    /// <summary>Vrai si du son est arrivé dans la dernière seconde.</summary>
    public bool Receiving => _clock.ElapsedMilliseconds - Interlocked.Read(ref _lastPacketMs) < 1000;
    public IPAddress? Source => _source;
    public string? DeviceName { get; }
    /// <summary>Retard actuel du tampon de réception, en millisecondes (hors sortie audio).</summary>
    public double BufferMs => _targetFrames * 1000.0 / Rate;
    /// <summary>Retard total ajouté côté réception : tampon + sortie WASAPI.</summary>
    public double LatencyMs => BufferMs + OutputLatencyMs;
    /// <summary>Nombre de coupures depuis le démarrage (diagnostic).</summary>
    public int Underruns { get; private set; }
    /// <summary>Nombre de rattrapages d'horloge (échantillons sautés pour éviter la dérive).</summary>
    public int DriftSkips { get; private set; }
    /// <summary>Remplissage instantané du tampon de réception, en millisecondes.</summary>
    public double FillMs => _ring.Count * 1000.0 / Rate;
    private long _packetsReceived;
    public long PacketsReceived => Interlocked.Read(ref _packetsReceived);

    /// <param name="device">Sortie de lecture (le récepteur en prend possession) ; null = ne rien jouer.</param>
    public AudioLinkReceiver(int port, MMDevice? device, string threadName)
    {
        try { _socket.Bind(new IPEndPoint(IPAddress.Any, port)); }
        catch (Exception ex) { Error = T($"Port {port} indisponible : ", $"Port {port} unavailable: ") + ex.Message; }

        _device = device;
        if (_device != null)
        {
            DeviceName = _device.FriendlyName;
            try
            {
                _out = new WasapiOut(_device, AudioClientShareMode.Shared, true, OutputLatencyMs);
                _out.Init(this);
                _out.Play();
            }
            catch (Exception ex) { Error ??= "Lecture impossible : " + ex.Message; }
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
        bool hasCurrent = false;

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
                    _source = ((IPEndPoint)new IPEndPoint(IPAddress.Any, 0).Create(from)).Address;
                }
                Interlocked.Exchange(ref _lastPacketMs, now);
                Interlocked.Increment(ref _packetsReceived);

                if (pcm.Length < frames * 2) pcm = new float[frames * 2];
                var body = buffer.AsSpan(AudioPacket.HeaderSize);
                for (int i = 0; i < frames * 2; i++)
                    pcm[i] = BinaryPrimitives.ReadInt16LittleEndian(body.Slice(i * 2)) / 32768f;
                _ring.Write(pcm, frames);
            }
            catch when (!_running) { return; }
            catch (SocketException) { Thread.Sleep(200); }
            catch { /* paquet invalide */ }
        }
    }

    /// <summary>Appelé par WASAPI pour remplir le tampon de sortie.</summary>
    public int Read(byte[] buffer, int offset, int count)
    {
        int frames = count / 8;
        if (_left.Length < frames) { _left = new float[frames]; _right = new float[frames]; }
        Array.Clear(_left, 0, frames);
        Array.Clear(_right, 0, frames);

        int avail = _ring.Count;
        long now = _clock.ElapsedMilliseconds;
        int target = _targetFrames;
        if (_priming && avail >= target) _priming = false;
        if (!_priming)
        {
            // Horloges des deux PC légèrement différentes : on rattrape le retard accumulé.
            if (avail > target + DriftMarginFrames)
            {
                _ring.Skip(avail - target);
                DriftSkips++;
            }
            int read = _ring.ReadAdd(_left, _right, frames, Volume, out float peak);
            Peak = peak;
            if (read < frames)
            {
                _priming = true;
                // Coupure alors que le son arrive : le réseau ou un PC a eu un à-coup, on garde plus de marge.
                if (Receiving)
                {
                    Underruns++;
                    _targetFrames = Math.Min(MaxTargetFrames, target + GrowFrames);
                    _lastAdjustMs = now;
                }
            }
            else if (target > MinTargetFrames && now - _lastAdjustMs > StableMs)
            {
                _targetFrames = Math.Max(MinTargetFrames, target - ShrinkFrames);
                _lastAdjustMs = now;
            }
        }
        else Peak = 0;

        var span = buffer.AsSpan(offset, frames * 8);
        for (int i = 0; i < frames; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(i * 8), _left[i]);
            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(i * 8 + 4), _right[i]);
        }
        return frames * 8;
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
