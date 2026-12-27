using System;
using System.Buffers.Binary;

namespace Twinlane.Direct;

public enum DirectVideoCodec : byte
{
    H264 = 1,
    Hevc = 2,
    Av1 = 3,
}

internal enum DirectPacketType : byte
{
    VideoChunk = 0,
    AudioPcm16 = 1,
    Ping = 2,
    Pong = 3,
    IdrRequest = 4,
    Subscribe = 5,
    Unsubscribe = 6,
    AudioMicPcm16 = 7,
    StreamStopped = 8,
    /// <summary>Demande de renvoi : frameId = image, chunkIdx = nombre d'entrées, puis un uint16 par paquet (0 entrée = image entière).</summary>
    Nack = 9,
}

[Flags]
internal enum DirectVideoFlags : byte
{
    None = 0,
    KeyFrame = 1 << 0,
    HasConfig = 1 << 1,
}

/// <summary>
/// Protocole binaire ultra-léger « Twinlane Direct v1 » (UDP sur réseau local).
/// En-tête fixe de 24 octets little-endian, identique côté C# (PC de jeu) et côté plugin OBS C++.
/// </summary>
internal static class DirectProtocol
{
    public const uint Magic = 0x31564C46; // "FLV1"
    public const int HeaderSize = 24;
    /// <summary>1360 + 24 = 1384 octets : tient toujours dans une seule trame Ethernet (MTU 1500), zéro fragmentation IP.</summary>
    public const int MaxChunkPayload = 1360;
    public const int MaxPacketSize = HeaderSize + MaxChunkPayload;
    public const int DefaultPort = 47816;
    /// <summary>Audio intégré : blocs de 5 ms à 48 kHz stéréo PCM 16 bits (240 trames = 960 octets).</summary>
    public const int AudioBlockFrames = 240;

    public static void WriteHeader(
        Span<byte> dst,
        DirectPacketType type,
        byte flags,
        DirectVideoCodec codec,
        uint frameId,
        ushort chunkIdx,
        ushort chunkCount,
        long timestampUs,
        byte session = 0)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(0, 4), Magic);
        dst[4] = (byte)type;
        dst[5] = flags;
        dst[6] = (byte)codec;
        dst[7] = session; // VideoChunk : 1..255 change à chaque direct ; les anciennes versions l'ignorent
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(8, 4), frameId);
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(12, 2), chunkIdx);
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(14, 2), chunkCount);
        BinaryPrimitives.WriteInt64LittleEndian(dst.Slice(16, 8), timestampUs);
    }

    public static bool TryReadHeader(
        ReadOnlySpan<byte> src,
        out DirectPacketType type,
        out byte flags,
        out DirectVideoCodec codec,
        out uint frameId,
        out ushort chunkIdx,
        out ushort chunkCount,
        out long timestampUs)
    {
        if (src.Length < HeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(0, 4)) != Magic)
        {
            type = default; flags = 0; codec = default; frameId = 0; chunkIdx = 0; chunkCount = 0; timestampUs = 0;
            return false;
        }
        type = (DirectPacketType)src[4];
        flags = src[5];
        codec = (DirectVideoCodec)src[6];
        frameId = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(8, 4));
        chunkIdx = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(12, 2));
        chunkCount = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(14, 2));
        timestampUs = BinaryPrimitives.ReadInt64LittleEndian(src.Slice(16, 8));
        return true;
    }
}
