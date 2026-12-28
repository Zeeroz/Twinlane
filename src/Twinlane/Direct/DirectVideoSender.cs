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
/// - Garde les dernières images en mémoire pour renvoyer les paquets perdus à la demande (Nack).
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

    /// <summary>Une image envoyée, gardée pour les demandes de renvoi.</summary>
    private sealed class SentFrame
    {
        public byte[] Data = Array.Empty<byte>();
        public int Length;
        public uint Id;
        public byte Flags;
        public DirectVideoCodec Codec;
        public long TimestampUs;
    }

    private const long SubscriberTimeoutMs = 4500;
    private const int HistoryFrames = 32; // même profondeur que la fenêtre de réception
    private const int MaxResendPer100Ms = 1500; // ~160 Mb/s : un réseau saturé ne doit pas être aggravé par les renvois

    private readonly Socket _socket;
    private readonly ConcurrentDictionary<string, Subscriber> _subscribers = new();
    // Abonnements et expiration viennent de threads différents : sans verrou, une ancienne liste
    // de destinataires pourrait écraser la nouvelle et priver un récepteur de vidéo.
    private readonly object _subscribersGate = new();
    private readonly Thread _rxThread;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly byte[] _videoPacket = new byte[DirectProtocol.MaxPacketSize];
    private readonly byte[] _audioPacket = new byte[DirectProtocol.HeaderSize + DirectProtocol.AudioBlockFrames * 4];
    private readonly object _audioSendGate = new();

    private readonly SentFrame[] _history = Enumerable.Range(0, HistoryFrames).Select(_ => new SentFrame()).ToArray();
    private readonly object _historyGate = new();
    private readonly byte[] _resendPacket = new byte[DirectProtocol.MaxPacketSize]; // thread de contrôle uniquement
    private readonly byte _session = (byte)Random.Shared.Next(1, 256);
    private long _resendWindowMs;
    private int _resendInWindow;
    private long _chunksResent;
    private long _sendErrors;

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
    /// <summary>Paquets vidéo renvoyés parce qu'un récepteur ne les a pas reçus.</summary>
    public long ChunksResent => Interlocked.Read(ref _chunksResent);
    public long SendErrors => Interlocked.Read(ref _sendErrors);
    public long PingCount => Interlocked.Read(ref _pingCount);
    public int ConsumeMaxFrameBytes() => Interlocked.Exchange(ref _maxFrameBytes, 0);
    public double AvgEncodeMs => Volatile.Read(ref _avgEncodeUs) / 1000.0;

    /// <param name="bind">Adresse d'écoute (toutes par défaut ; boucle locale pour les tests).</param>
    public DirectVideoSender(int port = DirectProtocol.DefaultPort, IPAddress? bind = null)
    {
        Port = port;
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        // Port exclusif : deux programmes sur le même port se voleraient les paquets en silence.
        _socket.ExclusiveAddressUse = true;
        _socket.SendBufferSize = 4 * 1024 * 1024;
        _socket.ReceiveBufferSize = 256 * 1024;
        // Sur Windows, empêche SIO_UDP_CONNRESET de lever SocketException quand un client ferme son socket.
        try { _socket.IOControl(-1744830452, new byte[] { 0, 0, 0, 0 }, null); } catch { /* ignoré */ }
        try { _socket.Bind(new IPEndPoint(bind ?? IPAddress.Any, port)); }
        catch (SocketException ex)
        {
            _socket.Dispose();
            throw new InvalidOperationException(Loc.T(
                $"Le port UDP {port} est déjà utilisé par un autre programme (ou un autre Twinlane). Ferme-le puis réessaie.",
                $"UDP port {port} is already used by another program (or another Twinlane). Close it and try again."), ex);
        }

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

        // Mémorisée avant l'envoi : une demande de renvoi peut arriver pendant que l'image part encore.
        lock (_historyGate)
        {
            var h = _history[frameId % HistoryFrames];
            if (h.Data.Length < data.Length) h.Data = new byte[data.Length + data.Length / 4];
            data.CopyTo(h.Data);
            h.Length = data.Length;
            h.Id = frameId;
            h.Flags = flags;
            h.Codec = codec;
            h.TimestampUs = timestampUs;
        }

        int offset = 0;
        for (int i = 0; i < chunkCount; i++)
        {
            int len = Math.Min(DirectProtocol.MaxChunkPayload, data.Length - offset);
            DirectProtocol.WriteHeader(_videoPacket, DirectPacketType.VideoChunk, flags, codec,
                frameId, (ushort)i, (ushort)chunkCount, timestampUs, _session);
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
                catch (SocketException) { Interlocked.Increment(ref _sendErrors); /* réseau momentanément indisponible */ }
                catch (ObjectDisposedException) { return; }
            }
        }
    }

    /// <summary>Renvoie les paquets demandés par un récepteur (thread de contrôle).</summary>
    private void Resend(ReadOnlySpan<byte> request, uint frameId, int entries, SocketAddress target)
    {
        if (entries * 2 > request.Length) return;
        if (entries > 0)
        {
            for (int i = 0; i < entries; i++)
                if (!ResendChunk(frameId, BinaryPrimitives.ReadUInt16LittleEndian(request.Slice(i * 2, 2)), target)) return;
        }
        else
        {
            for (int i = 0; i <= ushort.MaxValue; i++)
                if (!ResendChunk(frameId, i, target)) return;
        }
    }

    private bool ResendChunk(uint frameId, int index, SocketAddress target)
    {
        long now = _clock.ElapsedMilliseconds;
        if (now - _resendWindowMs >= 100) { _resendWindowMs = now; _resendInWindow = 0; }
        if (_resendInWindow >= MaxResendPer100Ms) return false;

        int len;
        lock (_historyGate)
        {
            var h = _history[frameId % HistoryFrames];
            int offset = index * DirectProtocol.MaxChunkPayload;
            if (h.Id != frameId || h.Length == 0 || offset >= h.Length) return false;
            len = Math.Min(DirectProtocol.MaxChunkPayload, h.Length - offset);
            int count = (h.Length + DirectProtocol.MaxChunkPayload - 1) / DirectProtocol.MaxChunkPayload;
            DirectProtocol.WriteHeader(_resendPacket, DirectPacketType.VideoChunk, h.Flags, h.Codec,
                frameId, (ushort)index, (ushort)count, h.TimestampUs, _session);
            h.Data.AsSpan(offset, len).CopyTo(_resendPacket.AsSpan(DirectProtocol.HeaderSize));
        }
        _socket.SendTo(_resendPacket.AsSpan(0, DirectProtocol.HeaderSize + len), SocketFlags.None, target);
        _resendInWindow++;
        Interlocked.Increment(ref _chunksResent);
        return true;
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
        var buf = new byte[2048];
        var pong = new byte[DirectProtocol.HeaderSize + 4];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);

        while (_running)
        {
            try
            {
                int len = _socket.ReceiveFrom(buf, ref remote);
                if (remote is not IPEndPoint ep) continue;
                if (!DirectProtocol.TryReadHeader(buf.AsSpan(0, len),
                        out var type, out _, out _, out var frameId, out var entries, out _, out var tsUs))
                    continue;

                string key = ep.ToString();
                long nowMs = _clock.ElapsedMilliseconds;

                switch (type)
                {
                    case DirectPacketType.Subscribe:
                    {
                        bool added;
                        lock (_subscribersGate)
                        {
                            added = !_subscribers.TryGetValue(key, out var known);
                            if (known != null) known.LastSeenMs = nowMs;
                            else
                            {
                                _subscribers[key] = new Subscriber { EndPoint = ep, Address = ep.Serialize(), LastSeenMs = nowMs };
                                RebuildTargets();
                            }
                        }
                        if (added)
                        {
                            Interlocked.Exchange(ref _idrRequested, 1);
                            Log.Info($"Direct : récepteur OBS connecté ({ep})");
                        }
                        break;
                    }
                    case DirectPacketType.Unsubscribe:
                    {
                        bool gone;
                        lock (_subscribersGate)
                        {
                            gone = _subscribers.TryRemove(key, out _);
                            if (gone) RebuildTargets();
                        }
                        if (gone) Log.Info($"Direct : récepteur OBS déconnecté ({ep})");
                        break;
                    }
                    case DirectPacketType.IdrRequest:
                    {
                        if (!_subscribers.TryGetValue(key, out var sub)) break;
                        sub.LastSeenMs = nowMs;
                        Interlocked.Exchange(ref _idrRequested, 1);
                        Interlocked.Increment(ref _idrRequestsReceived);
                        break;
                    }
                    case DirectPacketType.Nack:
                    {
                        // Réservé aux abonnés : le serveur ne renvoie jamais de vidéo à une adresse inconnue.
                        if (!_subscribers.TryGetValue(key, out var sub)) break;
                        sub.LastSeenMs = nowMs;
                        Resend(buf.AsSpan(DirectProtocol.HeaderSize, len - DirectProtocol.HeaderSize), frameId, entries, sub.Address);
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

        lock (_subscribersGate)
        {
            bool removed = false;
            foreach (var kv in _subscribers)
            {
                if (now - kv.Value.LastSeenMs <= SubscriberTimeoutMs || !_subscribers.TryRemove(kv.Key, out var old)) continue;
                removed = true;
                Log.Info($"Direct : récepteur OBS expiré ({old.EndPoint})");
            }
            if (removed) RebuildTargets();
        }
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
