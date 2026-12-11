using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Twinlane.Util;

namespace Twinlane.Direct;

/// <summary>
/// Serveur UDP ultra-basse latence côté PC de jeu :
/// - Reçoit les abonnements (Subscribe / Ping / IdrRequest) des plugins OBS sur le réseau local.
/// - Découpe et envoie immédiatement chaque image encodée GPU (Annex-B) et chaque bloc audio de 5 ms.
/// - Zéro allocation par paquet sur le chemin chaud.
/// </summary>
internal sealed class DirectVideoSender : IDisposable
{
    private sealed class Subscriber
    {
        public required IPEndPoint EndPoint;
        public required SocketAddress Address;
        public long LastSeenMs;
    }

    private const long SubscriberTimeoutMs = 4500;

    private readonly Socket _socket;
    private readonly ConcurrentDictionary<string, Subscriber> _subscribers = new();
    private readonly Thread _rxThread;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly byte[] _videoPacket = new byte[DirectProtocol.MaxPacketSize];
    private readonly byte[] _audioPacket = new byte[DirectProtocol.HeaderSize + DirectProtocol.AudioBlockFrames * 4];
    private readonly object _audioSendGate = new();

    private volatile bool _running = true;
    private volatile SocketAddress[] _targets = Array.Empty<SocketAddress>();
    private long _nextPruneMs;
    private uint _videoFrameSeq;
    private uint _audioSeq;
    private int _idrRequested;
    private int _avgEncodeUs;
    private long _bytesSent;
    private long _packetsSent;
    private long _audioPacketsSent;
    private long _idrRequestsReceived;
    private long _keyFramesSent;
    private long _pingCount;
    private int _maxFrameBytes;

    public int Port { get; }
    public int SubscriberCount
    {
        get { PruneIfNeeded(); return _targets.Length; }
    }
    public bool HasSubscribers
    {
        get { PruneIfNeeded(); return _targets.Length > 0; }
    }
    public IPAddress? FirstSubscriberAddress
    {
        get
        {
            PruneIfNeeded();
            foreach (var sub in _subscribers.Values) return sub.EndPoint.Address;
            return null;
        }
    }
    public long BytesSent => Interlocked.Read(ref _bytesSent);
    public long PacketsSent => Interlocked.Read(ref _packetsSent);
    public long AudioPacketsSent => Interlocked.Read(ref _audioPacketsSent);
    public long IdrRequestsReceived => Interlocked.Read(ref _idrRequestsReceived);
    public long KeyFramesSent => Interlocked.Read(ref _keyFramesSent);
    public long PingCount => Interlocked.Read(ref _pingCount);
    public int ConsumeMaxFrameBytes() => Interlocked.Exchange(ref _maxFrameBytes, 0);
    public double AvgEncodeMs => Volatile.Read(ref _avgEncodeUs) / 1000.0;

    public DirectVideoSender(int port = DirectProtocol.DefaultPort)
    {
        Port = port;
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _socket.SendBufferSize = 4 * 1024 * 1024;
        _socket.ReceiveBufferSize = 256 * 1024;
        // Sur Windows, empêche SIO_UDP_CONNRESET de lever SocketException quand un client ferme son socket.
        try { _socket.IOControl(-1744830452, new byte[] { 0, 0, 0, 0 }, null); } catch { /* ignoré */ }
        _socket.Bind(new IPEndPoint(IPAddress.Any, port));

        _rxThread = new Thread(ReceiveLoop)
        {
            IsBackground = true,
            Name = "Twinlane Direct (contrôle)",
            Priority = ThreadPriority.AboveNormal,
        };
        _rxThread.Start();
    }

    /// <summary>Met à jour la moyenne glissante du temps d'encodage GPU (envoyée dans les réponses Pong).</summary>
    public void ReportEncodeDurationUs(int encodeUs)
    {
        int prev = Volatile.Read(ref _avgEncodeUs);
        int next = prev == 0 ? encodeUs : (prev * 7 + encodeUs) / 8;
        Volatile.Write(ref _avgEncodeUs, next);
    }

    public bool ConsumeIdrRequest() => Interlocked.Exchange(ref _idrRequested, 0) != 0;

    public void RequestIdr() => Interlocked.Exchange(ref _idrRequested, 1);

    /// <summary>Envoie une image encodée Annex-B (H.264 ou HEVC) découpée en paquets MTU LAN.</summary>
    public void SendEncodedFrame(ReadOnlySpan<byte> data, bool isKeyFrame, bool hasConfig, DirectVideoCodec codec, long timestampUs)
    {
        PruneIfNeeded();
        var targets = _targets;
        if (targets.Length == 0 || data.IsEmpty) return;

        uint frameId = unchecked(++_videoFrameSeq);
        int chunkCount = (data.Length + DirectProtocol.MaxChunkPayload - 1) / DirectProtocol.MaxChunkPayload;
        if (chunkCount > ushort.MaxValue) return;

        byte flags = 0;
        if (isKeyFrame)
        {
            flags |= (byte)DirectVideoFlags.KeyFrame;
            Interlocked.Increment(ref _keyFramesSent);
        }
        if (hasConfig) flags |= (byte)DirectVideoFlags.HasConfig;

        int prevMax = Volatile.Read(ref _maxFrameBytes);
        if (data.Length > prevMax) Interlocked.CompareExchange(ref _maxFrameBytes, data.Length, prevMax);

        int offset = 0;
        for (int i = 0; i < chunkCount; i++)
        {
            int len = Math.Min(DirectProtocol.MaxChunkPayload, data.Length - offset);
            DirectProtocol.WriteHeader(_videoPacket, DirectPacketType.VideoChunk, flags, codec,
                frameId, (ushort)i, (ushort)chunkCount, timestampUs);
            data.Slice(offset, len).CopyTo(_videoPacket.AsSpan(DirectProtocol.HeaderSize));
            offset += len;

            int packetLen = DirectProtocol.HeaderSize + len;
            var span = _videoPacket.AsSpan(0, packetLen);
            for (int t = 0; t < targets.Length; t++)
            {
                try
                {
                    _socket.SendTo(span, SocketFlags.None, targets[t]);
                    Interlocked.Add(ref _bytesSent, packetLen);
                    Interlocked.Increment(ref _packetsSent);
                }
                catch { /* réseau momentanément indisponible */ }
            }
        }
    }

    /// <summary>Envoie un bloc audio stéréo PCM 16 bits (5 ms = 240 trames @ 48 kHz) dans le même flux Direct.</summary>
    public void SendAudio(ReadOnlySpan<float> left, ReadOnlySpan<float> right, int frames, long timestampUs, bool isMic = false)
    {
        var targets = _targets;
        if (targets.Length == 0 || frames <= 0) return;

        lock (_audioSendGate)
        {
            int pos = 0;
            while (pos < frames)
            {
                int n = Math.Min(DirectProtocol.AudioBlockFrames, frames - pos);
                uint seq = unchecked(++_audioSeq);
                DirectProtocol.WriteHeader(_audioPacket,
                    isMic ? DirectPacketType.AudioMicPcm16 : DirectPacketType.AudioPcm16,
                    0, DirectVideoCodec.H264, seq, (ushort)n, 2, timestampUs);

                var dst = _audioPacket.AsSpan(DirectProtocol.HeaderSize);
                for (int i = 0; i < n; i++)
                {
                    short l = ToPcm16(left[pos + i]);
                    short r = ToPcm16(right[pos + i]);
                    BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(i * 4, 2), l);
                    BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(i * 4 + 2, 2), r);
                }

                int packetLen = DirectProtocol.HeaderSize + n * 4;
                var span = _audioPacket.AsSpan(0, packetLen);
                for (int t = 0; t < targets.Length; t++)
                {
                    try
                    {
                        _socket.SendTo(span, SocketFlags.None, targets[t]);
                        Interlocked.Increment(ref _audioPacketsSent);
                    }
                    catch { /* ignoré */ }
                }
                pos += n;
            }
        }
    }

    private static short ToPcm16(float x) =>
        (short)Math.Clamp((int)MathF.Round(x * 32767f), short.MinValue, short.MaxValue);

    private void ReceiveLoop()
    {
        var buf = new byte[256];
        var pong = new byte[DirectProtocol.HeaderSize + 4];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);

        while (_running)
        {
            try
            {
                int len = _socket.ReceiveFrom(buf, ref remote);
                if (remote is not IPEndPoint ep) continue;
                if (!DirectProtocol.TryReadHeader(buf.AsSpan(0, len),
                        out var type, out _, out _, out var frameId, out _, out _, out var tsUs))
                    continue;

                string key = ep.ToString();
                long nowMs = _clock.ElapsedMilliseconds;

                switch (type)
                {
                    case DirectPacketType.Subscribe:
                    {
                        bool added = !_subscribers.ContainsKey(key);
                        _subscribers[key] = new Subscriber
                        {
                            EndPoint = ep,
                            Address = ep.Serialize(),
                            LastSeenMs = nowMs,
                        };
                        if (added)
                        {
                            RebuildTargets();
                            Interlocked.Exchange(ref _idrRequested, 1);
                            Log.Info($"Direct : récepteur OBS connecté ({ep})");
                        }
                        break;
                    }
                    case DirectPacketType.Unsubscribe:
                    {
                        if (_subscribers.TryRemove(key, out _))
                        {
                            RebuildTargets();
                            Log.Info($"Direct : récepteur OBS déconnecté ({ep})");
                        }
                        break;
                    }
                    case DirectPacketType.IdrRequest:
                    {
                        if (_subscribers.TryGetValue(key, out var sub)) sub.LastSeenMs = nowMs;
                        Interlocked.Exchange(ref _idrRequested, 1);
                        Interlocked.Increment(ref _idrRequestsReceived);
                        break;
                    }
                    case DirectPacketType.Ping:
                    {
                        if (_subscribers.TryGetValue(key, out var sub)) sub.LastSeenMs = nowMs;
                        Interlocked.Increment(ref _pingCount);
                        DirectProtocol.WriteHeader(pong, DirectPacketType.Pong, 0, DirectVideoCodec.H264, frameId, 0, 0, tsUs);
                        BinaryPrimitives.WriteInt32LittleEndian(pong.AsSpan(DirectProtocol.HeaderSize, 4), Volatile.Read(ref _avgEncodeUs));
                        try { _socket.SendTo(pong, 0, pong.Length, SocketFlags.None, ep); } catch { /* ignoré */ }
                        break;
                    }
                }
            }
            catch when (!_running) { return; }
            catch (SocketException) { Thread.Sleep(50); }
            catch { /* paquet ignoré */ }
        }
    }

    private void PruneIfNeeded()
    {
        long now = _clock.ElapsedMilliseconds;
        if (now < Volatile.Read(ref _nextPruneMs)) return;
        Volatile.Write(ref _nextPruneMs, now + 1000);

        bool removed = false;
        foreach (var kv in _subscribers)
        {
            if (now - kv.Value.LastSeenMs > SubscriberTimeoutMs)
            {
                if (_subscribers.TryRemove(kv.Key, out var old))
                {
                    removed = true;
                    Log.Info($"Direct : récepteur OBS expiré ({old.EndPoint})");
                }
            }
        }
        if (removed) RebuildTargets();
    }

    private void RebuildTargets()
    {
        _targets = _subscribers.Values.Select(s => s.Address).ToArray();
    }

    /// <summary>Notifie immédiatement les abonnés OBS que le direct est coupé (évite d'attendre le timeout).</summary>
    public void SendStreamStopped()
    {
        var targets = _targets;
        if (targets.Length == 0) return;
        Span<byte> pkt = stackalloc byte[DirectProtocol.HeaderSize];
        DirectProtocol.WriteHeader(pkt, DirectPacketType.StreamStopped, 0, DirectVideoCodec.H264, 0, 0, 0, 0);
        for (int repeat = 0; repeat < 3; repeat++)
        {
            for (int t = 0; t < targets.Length; t++)
            {
                try { _socket.SendTo(pkt, SocketFlags.None, targets[t]); } catch { }
            }
            if (repeat < 2) Thread.Sleep(5);
        }
    }

    public void Dispose()
    {
        try { SendStreamStopped(); } catch { }
        _running = false;
        try { _socket.Close(); } catch { /* ignoré */ }
        _rxThread.Join(500);
    }
}
