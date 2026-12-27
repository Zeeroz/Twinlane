#pragma once
#include <cstdint>

namespace twinlane {

constexpr uint32_t kFlMagic = 0x31564C46u; // "FLV1"
constexpr int kFlDefaultPort = 47816;
constexpr int kFlDiscoveryPort = 47810;
constexpr int kFlMaxChunkPayload = 1360;

enum class FlPacketType : uint8_t {
    VideoChunk = 0,
    AudioPcm16 = 1,
    Ping = 2,
    Pong = 3,
    IdrRequest = 4,
    Subscribe = 5,
    Unsubscribe = 6,
    AudioMicPcm16 = 7,
    StreamStopped = 8,
    /// Demande de renvoi : frameId = image, chunkIdx = nombre d'entrées, puis uint16 par paquet (0 entrée = image entière).
    Nack = 9,
};

enum class FlVideoCodec : uint8_t {
    H264 = 1,
    Hevc = 2,
    Av1 = 3,
};

constexpr uint8_t kFlFlagKeyFrame = 1 << 0;
constexpr uint8_t kFlFlagHasConfig = 1 << 1;

#pragma pack(push, 1)
struct FlPacketHeader {
    uint32_t magic;
    uint8_t type;
    uint8_t flags;
    uint8_t codec;
    uint8_t reserved; // VideoChunk : numéro de session 1..255 (0 = version sans renvoi de paquets)
    uint32_t frameId;
    uint16_t chunkIdx;
    uint16_t chunkCount;
    int64_t timestampUs;
};
#pragma pack(pop)

static_assert(sizeof(FlPacketHeader) == 24, "FlPacketHeader must be 24 bytes");

} // namespace twinlane
