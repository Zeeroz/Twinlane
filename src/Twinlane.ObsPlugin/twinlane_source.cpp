#define WIN32_LEAN_AND_MEAN
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>

#include "obs_api.hpp"
#include "fl_protocol.hpp"
#include "mf_d3d11_decoder.hpp"

#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstring>
#include <map>
#include <mutex>
#include <sstream>
#include <string>
#include <thread>
#include <vector>

ObsApi g_obs{};

namespace twinlane {

namespace {

// ID interne conservé pour préserver la compatibilité des scènes OBS existantes.
constexpr const char *kSourceId = "fenixlink_direct_source";
constexpr const char *kPropHost = "host";
constexpr const char *kPropManualIp = "manual_ip";
constexpr const char *kPropManualPort = "manual_port";
constexpr const char *kPropAudio = "audio_enabled";
constexpr const char *kPropStatus = "status_info";
constexpr const char *kPropRefresh = "refresh_btn";

struct DiscoveredPeer {
    std::string instanceId;
    std::string machine;
    std::string sourceName;
    std::string ip;
    int port = kFlDefaultPort;
    bool streamActive = false;
    std::chrono::steady_clock::time_point lastSeen;
};

class DiscoveryService {
public:
    void start() {
        if (running_.exchange(true)) return;
        thread_ = std::thread([this] { run(); });
    }

    void stop() {
        if (!running_.exchange(false)) return;
        SOCKET s = sock_.exchange(INVALID_SOCKET);
        if (s != INVALID_SOCKET) closesocket(s);
        if (thread_.joinable()) thread_.join();
    }

    std::vector<DiscoveredPeer> listPeers() {
        std::lock_guard<std::mutex> lk(mu_);
        auto now = std::chrono::steady_clock::now();
        std::vector<DiscoveredPeer> out;
        for (auto it = peers_.begin(); it != peers_.end();) {
            if (std::chrono::duration_cast<std::chrono::seconds>(now - it->second.lastSeen).count() > 6) {
                it = peers_.erase(it);
            } else {
                out.push_back(it->second);
                ++it;
            }
        }
        return out;
    }

private:
    void run() {
        SOCKET s = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
        if (s == INVALID_SOCKET) return;
        BOOL reuse = TRUE;
        setsockopt(s, SOL_SOCKET, SO_REUSEADDR, reinterpret_cast<const char *>(&reuse), sizeof(reuse));
        BOOL broadcast = TRUE;
        setsockopt(s, SOL_SOCKET, SO_BROADCAST, reinterpret_cast<const char *>(&broadcast), sizeof(broadcast));

        sockaddr_in addr{};
        addr.sin_family = AF_INET;
        addr.sin_addr.s_addr = htonl(INADDR_ANY);
        addr.sin_port = htons(static_cast<u_short>(kFlDiscoveryPort));
        if (bind(s, reinterpret_cast<sockaddr *>(&addr), sizeof(addr)) != 0) {
            closesocket(s);
            return;
        }
        DWORD tv = 250;
        setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, reinterpret_cast<const char *>(&tv), sizeof(tv));
        sock_.store(s);

        char buf[512];
        while (running_.load()) {
            sockaddr_in from{};
            int fromLen = sizeof(from);
            int n = recvfrom(s, buf, sizeof(buf) - 1, 0, reinterpret_cast<sockaddr *>(&from), &fromLen);
            if (n <= 0) continue;
            buf[n] = '\0';

            // Format : FENIXLINK1|id|role|machine|wantsReturn|wantsMic[|streamActive|sourceName|directPort|...] (magic conservé pour compatibilité)
            std::vector<std::string> parts;
            std::stringstream ss(buf);
            std::string item;
            while (std::getline(ss, item, '|')) parts.push_back(item);
            if (parts.size() < 5 || parts[0] != "FENIXLINK1") continue;
            if (parts[2] != "game") continue;

            char ipStr[INET_ADDRSTRLEN]{};
            inet_ntop(AF_INET, &from.sin_addr, ipStr, sizeof(ipStr));

            DiscoveredPeer peer;
            peer.instanceId = parts[1];
            peer.machine = parts[3];
            peer.ip = ipStr;
            peer.streamActive = parts.size() > 6 && parts[6] == "1";
            peer.sourceName = (parts.size() > 7 && !parts[7].empty()) ? parts[7] : "Twinlane";
            if (parts.size() > 8) {
                int p = std::atoi(parts[8].c_str());
                if (p > 0 && p < 65536) peer.port = p;
            }
            peer.lastSeen = std::chrono::steady_clock::now();

            std::lock_guard<std::mutex> lk(mu_);
            peers_[peer.instanceId] = std::move(peer);
        }

        SOCKET cur = sock_.exchange(INVALID_SOCKET);
        if (cur != INVALID_SOCKET) closesocket(cur);
    }

    std::atomic<bool> running_{false};
    std::atomic<SOCKET> sock_{INVALID_SOCKET};
    std::thread thread_;
    std::mutex mu_;
    std::map<std::string, DiscoveredPeer> peers_;
};

static DiscoveryService g_discovery;

struct TwinlaneSource {
    obs_source_t *source = nullptr;

    // Réglages (protégés par cfgMutex)
    std::mutex cfgMutex;
    std::string hostChoice = "auto";
    std::string manualIp = "127.0.0.1";
    int manualPort = kFlDefaultPort;
    bool audioEnabled = true;
    std::atomic<bool> configDirty{false};

    // État partagé entre thread réseau/décodeur et thread graphique OBS
    std::mutex frameMutex;
    bool hasFrame = false;
    uint32_t width = 0;
    uint32_t height = 0;
    uint32_t gpuHandles[2] = {0, 0};
    uint32_t activeSlot = 0;
    uint64_t generation = 0;

    // Stats temps réel
    std::mutex statMutex;
    bool connected = false;
    uint32_t statWidth = 0;
    uint32_t statHeight = 0;
    std::string connectedLabel;
    FlVideoCodec lastCodec = FlVideoCodec::H264;
    bool hwAccel = false;
    bool zeroCopy = false;
    double fps = 0.0;
    double encodeMs = 0.0;
    double netMs = 0.0;
    double decodeMs = 0.0;
    uint64_t framesDecoded = 0;
    uint64_t framesDropped = 0;

    // Ressources graphiques OBS (uniquement sur le thread graphique OBS)
    gs_texture_t *obsTex[2] = {nullptr, nullptr};
    uint32_t openedHandles[2] = {0, 0};
    uint64_t openedGeneration = 0;

    // Thread réseau + décodage
    std::atomic<bool> running{false};
    std::atomic<SOCKET> sock{INVALID_SOCKET};
    std::thread rxThread;

    void start() {
        if (running.exchange(true)) return;
        rxThread = std::thread([this] { receiveLoop(); });
    }

    void stop() {
        if (!running.exchange(false)) return;
        SOCKET s = sock.exchange(INVALID_SOCKET);
        if (s != INVALID_SOCKET) closesocket(s);
        if (rxThread.joinable()) rxThread.join();
    }

    void destroyObsTextures() {
        for (int i = 0; i < 2; ++i) {
            if (obsTex[i]) {
                g_obs.gs_texture_destroy(obsTex[i]);
                obsTex[i] = nullptr;
            }
            openedHandles[i] = 0;
        }
        openedGeneration = 0;
    }

    std::string formatStatus() {
        std::lock_guard<std::mutex> lk(statMutex);
        if (!connected || statWidth == 0) {
            return "En attente d'un PC Twinlane Direct sur le réseau local...";
        }
        char buf[256];
        double totalMs = encodeMs + netMs + decodeMs;
        std::snprintf(buf, sizeof(buf),
                      "%s · %ux%u · %.0f fps · %s (%s) · %.1f ms (enc %.1f + LAN %.1f + déc %.1f)",
                      connectedLabel.c_str(),
                      statWidth, statHeight, fps,
                      lastCodec == FlVideoCodec::Av1 ? "AV1" : (lastCodec == FlVideoCodec::Hevc ? "HEVC" : "H.264"),
                      zeroCopy ? "D3D11 Zero-Copy" : (hwAccel ? "D3D11VA" : "CPU"),
                      totalMs, encodeMs, netMs, decodeMs);
        return buf;
    }

private:
    bool resolveTarget(sockaddr_in &outAddr, std::string &outLabel) {
        std::string choice, mip;
        int mport;
        {
            std::lock_guard<std::mutex> lk(cfgMutex);
            choice = hostChoice;
            mip = manualIp;
            mport = manualPort;
        }

        std::string ip;
        int port = kFlDefaultPort;
        if (choice == "manual") {
            ip = mip;
            port = mport;
            outLabel = ip;
        } else {
            auto peers = g_discovery.listPeers();
            const DiscoveredPeer *picked = nullptr;
            if (choice == "auto") {
                for (const auto &p : peers) {
                    if (p.streamActive) { picked = &p; break; }
                }
                if (!picked && !peers.empty()) picked = &peers[0];
            } else {
                for (const auto &p : peers) {
                    std::string key = p.machine + "@" + p.ip;
                    if (key == choice || p.machine == choice || p.ip == choice) {
                        picked = &p;
                        break;
                    }
                }
            }
            if (!picked) return false;
            ip = picked->ip;
            port = picked->port;
            outLabel = picked->machine + " (" + picked->sourceName + ")";
        }

        std::memset(&outAddr, 0, sizeof(outAddr));
        outAddr.sin_family = AF_INET;
        outAddr.sin_port = htons(static_cast<u_short>(port));
        return inet_pton(AF_INET, ip.c_str(), &outAddr.sin_addr) == 1;
    }

    static void sendControl(SOCKET s, const sockaddr_in &dst, FlPacketType type, uint32_t id = 0, int64_t tsUs = 0) {
        FlPacketHeader hdr{};
        hdr.magic = kFlMagic;
        hdr.type = static_cast<uint8_t>(type);
        hdr.frameId = id;
        hdr.timestampUs = tsUs;
        sendto(s, reinterpret_cast<const char *>(&hdr), sizeof(hdr), 0,
               reinterpret_cast<const sockaddr *>(&dst), sizeof(dst));
    }

    void receiveLoop() {
        CoInitializeEx(nullptr, COINIT_MULTITHREADED);

        SOCKET s = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
        if (s == INVALID_SOCKET) {
            CoUninitialize();
            return;
        }
        int rcvBuf = 4 * 1024 * 1024;
        setsockopt(s, SOL_SOCKET, SO_RCVBUF, reinterpret_cast<const char *>(&rcvBuf), sizeof(rcvBuf));
        DWORD tv = 100;
        setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, reinterpret_cast<const char *>(&tv), sizeof(tv));

        // Désactive SIO_UDP_CONNRESET pour ignorer les ICMP Port Unreachable quand l'hôte n'est pas encore en direct.
        DWORD bytesRet = 0;
        BOOL newBehavior = FALSE;
        WSAIoctl(s, SIO_UDP_CONNRESET, &newBehavior, sizeof(newBehavior), nullptr, 0, &bytesRet, nullptr, nullptr);

        sockaddr_in local{};
        local.sin_family = AF_INET;
        local.sin_addr.s_addr = htonl(INADDR_ANY);
        local.sin_port = 0;
        bind(s, reinterpret_cast<sockaddr *>(&local), sizeof(local));
        sock.store(s);

        MfD3D11Decoder decoder;
        decoder.initDevice();

        std::vector<uint8_t> pktBuf(2048);
        std::vector<uint8_t> frameBuf;
        std::vector<uint8_t> chunkMap;
        uint32_t curFrameId = 0;
        uint16_t curChunkCount = 0;
        uint16_t curReceived = 0;
        size_t curMaxSize = 0;
        uint8_t curFlags = 0;
        FlVideoCodec curCodec = FlVideoCodec::H264;
        int64_t curTsUs = 0;
        bool needKeyFrame = true;

        sockaddr_in targetAddr{};
        bool hasTarget = false;
        std::string targetLabel;

        auto lastSub = std::chrono::steady_clock::time_point{};
        auto lastPing = std::chrono::steady_clock::time_point{};
        auto lastIdrReq = std::chrono::steady_clock::time_point{};
        auto lastRx = std::chrono::steady_clock::time_point{};
        auto fpsWindowStart = std::chrono::steady_clock::now();
        uint64_t fpsFrames = 0;
        uint32_t pingSeq = 0;
        uint64_t nextAudioTsNs = 0;

        while (running.load()) {
            auto now = std::chrono::steady_clock::now();

            // Abonnement + ping toutes les 1 s (ou immédiatement après un changement de réglage)
            if (configDirty.exchange(false) ||
                std::chrono::duration_cast<std::chrono::milliseconds>(now - lastSub).count() >= 1000) {
                lastSub = now;
                sockaddr_in nextAddr{};
                std::string nextLabel;
                if (resolveTarget(nextAddr, nextLabel)) {
                    bool changed = !hasTarget ||
                                   nextAddr.sin_addr.s_addr != targetAddr.sin_addr.s_addr ||
                                   nextAddr.sin_port != targetAddr.sin_port;
                    if (changed && hasTarget) {
                        sendControl(s, targetAddr, FlPacketType::Unsubscribe);
                    }
                    targetAddr = nextAddr;
                    targetLabel = nextLabel;
                    hasTarget = true;
                    sendControl(s, targetAddr, FlPacketType::Subscribe);
                    if (changed) needKeyFrame = true;
                } else {
                    hasTarget = false;
                }
            }

            if (hasTarget && std::chrono::duration_cast<std::chrono::milliseconds>(now - lastPing).count() >= 1000) {
                lastPing = now;
                int64_t nowUs = std::chrono::duration_cast<std::chrono::microseconds>(now.time_since_epoch()).count();
                sendControl(s, targetAddr, FlPacketType::Ping, ++pingSeq, nowUs);
            }

            if (lastRx.time_since_epoch().count() != 0 &&
                std::chrono::duration_cast<std::chrono::milliseconds>(now - lastRx).count() > 3000) {
                std::lock_guard<std::mutex> lk(statMutex);
                connected = false;
            }

            sockaddr_in from{};
            int fromLen = sizeof(from);
            int n = recvfrom(s, reinterpret_cast<char *>(pktBuf.data()), static_cast<int>(pktBuf.size()), 0,
                             reinterpret_cast<sockaddr *>(&from), &fromLen);
            if (n < static_cast<int>(sizeof(FlPacketHeader))) continue;

            FlPacketHeader hdr{};
            std::memcpy(&hdr, pktBuf.data(), sizeof(hdr));
            if (hdr.magic != kFlMagic) continue;

            lastRx = std::chrono::steady_clock::now();
            const uint8_t *payload = pktBuf.data() + sizeof(FlPacketHeader);
            size_t payloadLen = static_cast<size_t>(n) - sizeof(FlPacketHeader);

            auto ptype = static_cast<FlPacketType>(hdr.type);
            if (ptype == FlPacketType::Pong) {
                int64_t nowUs = std::chrono::duration_cast<std::chrono::microseconds>(lastRx.time_since_epoch()).count();
                double rttMs = static_cast<double>(nowUs - hdr.timestampUs) / 1000.0;
                uint32_t encUs = 0;
                if (payloadLen >= 4) std::memcpy(&encUs, payload, 4);
                std::lock_guard<std::mutex> lk(statMutex);
                if (rttMs >= 0.0 && rttMs < 500.0) {
                    netMs = netMs == 0.0 ? (rttMs * 0.5) : (netMs * 0.75 + (rttMs * 0.5) * 0.25);
                }
                if (encUs > 0 && encUs < 200000) {
                    double ems = encUs / 1000.0;
                    encodeMs = encodeMs == 0.0 ? ems : (encodeMs * 0.75 + ems * 0.25);
                }
                continue;
            }

            if (ptype == FlPacketType::AudioPcm16) {
                bool wantAudio;
                {
                    std::lock_guard<std::mutex> lk(cfgMutex);
                    wantAudio = audioEnabled;
                }
                if (wantAudio && source && hdr.chunkIdx > 0 && payloadLen >= static_cast<size_t>(hdr.chunkIdx) * 4) {
                    uint64_t nowNs = g_obs.os_gettime_ns();
                    uint64_t blockNs = static_cast<uint64_t>(hdr.chunkIdx) * 1000000000ULL / 48000ULL;
                    // Horloge audio monotone lissée : évite les micro-craquements dus à la gigue UDP,
                    // tout en se recalant si l'écart dépasse 40 ms.
                    if (nextAudioTsNs == 0 ||
                        (nowNs > nextAudioTsNs && nowNs - nextAudioTsNs > 40000000ULL) ||
                        (nextAudioTsNs > nowNs && nextAudioTsNs - nowNs > 40000000ULL)) {
                        nextAudioTsNs = nowNs;
                    }
                    obs_source_audio audio{};
                    audio.data[0] = payload;
                    audio.frames = hdr.chunkIdx;
                    audio.speakers = SPEAKERS_STEREO;
                    audio.format = AUDIO_FORMAT_16BIT;
                    audio.samples_per_sec = 48000;
                    audio.timestamp = nextAudioTsNs;
                    nextAudioTsNs += blockNs;
                    g_obs.obs_source_output_audio(source, &audio);
                }
                continue;
            }

            if (ptype != FlPacketType::VideoChunk || hdr.chunkCount == 0 || hdr.chunkIdx >= hdr.chunkCount)
                continue;

            // Nouveau numéro d'image : réinitialise le tampon de réassemblage
            if (hdr.frameId != curFrameId) {
                // Ignore les paquets d'une ancienne image arrivés en retard
                if (curFrameId != 0 && static_cast<int32_t>(hdr.frameId - curFrameId) < 0)
                    continue;

                if (curChunkCount > 0 && curReceived < curChunkCount) {
                    // Trame précédente incomplète (paquet perdu) : demande une IDR immédiatement
                    {
                        std::lock_guard<std::mutex> lk(statMutex);
                        framesDropped++;
                    }
                    needKeyFrame = true;
                    if (hasTarget && std::chrono::duration_cast<std::chrono::milliseconds>(lastRx - lastIdrReq).count() > 150) {
                        lastIdrReq = lastRx;
                        sendControl(s, targetAddr, FlPacketType::IdrRequest);
                    }
                }

                curFrameId = hdr.frameId;
                curChunkCount = hdr.chunkCount;
                curReceived = 0;
                curMaxSize = 0;
                curFlags = hdr.flags;
                curCodec = static_cast<FlVideoCodec>(hdr.codec);
                curTsUs = hdr.timestampUs;

                size_t needed = static_cast<size_t>(curChunkCount) * kFlMaxChunkPayload;
                if (frameBuf.size() < needed) frameBuf.resize(needed);
                chunkMap.assign(curChunkCount, 0);
            }

            if (chunkMap[hdr.chunkIdx] == 0) {
                chunkMap[hdr.chunkIdx] = 1;
                size_t off = static_cast<size_t>(hdr.chunkIdx) * kFlMaxChunkPayload;
                if (off + payloadLen > frameBuf.size()) frameBuf.resize(off + payloadLen);
                std::memcpy(frameBuf.data() + off, payload, payloadLen);
                if (off + payloadLen > curMaxSize) curMaxSize = off + payloadLen;
                curReceived++;
            }

            if (curReceived == curChunkCount) {
                curChunkCount = 0; // Trame consommée
                bool isKey = (curFlags & kFlFlagKeyFrame) != 0;
                if (needKeyFrame && !isKey) {
                    if (hasTarget && std::chrono::duration_cast<std::chrono::milliseconds>(lastRx - lastIdrReq).count() > 150) {
                        lastIdrReq = lastRx;
                        sendControl(s, targetAddr, FlPacketType::IdrRequest);
                    }
                    continue;
                }

                DecodedGpuFrame gf{};
                if (decoder.decodeFrame(frameBuf.data(), curMaxSize, curCodec, curTsUs, gf)) {
                    needKeyFrame = false;
                    {
                        std::lock_guard<std::mutex> lk(frameMutex);
                        uint32_t slot = gf.slotIndex & 1u;
                        gpuHandles[slot] = gf.sharedHandle;
                        activeSlot = slot;
                        width = gf.width;
                        height = gf.height;
                        generation = gf.generation;
                        hasFrame = true;
                    }

                    fpsFrames++;
                    auto tNow = std::chrono::steady_clock::now();
                    double dt = std::chrono::duration<double>(tNow - fpsWindowStart).count();
                    std::lock_guard<std::mutex> lk(statMutex);
                    connected = true;
                    statWidth = gf.width;
                    statHeight = gf.height;
                    connectedLabel = targetLabel;
                    lastCodec = curCodec;
                    hwAccel = gf.hardwareAccelerated;
                    zeroCopy = gf.zeroCopy;
                    framesDecoded++;
                    double dms = gf.decodeUs / 1000.0;
                    decodeMs = decodeMs == 0.0 ? dms : (decodeMs * 0.8 + dms * 0.2);
                    if (dt >= 0.5) {
                        fps = fpsFrames / dt;
                        fpsFrames = 0;
                        fpsWindowStart = tNow;
                    }
                } else {
                    needKeyFrame = true;
                    if (hasTarget && std::chrono::duration_cast<std::chrono::milliseconds>(lastRx - lastIdrReq).count() > 200) {
                        lastIdrReq = lastRx;
                        sendControl(s, targetAddr, FlPacketType::IdrRequest);
                    }
                }
            }
        }

        if (hasTarget) sendControl(s, targetAddr, FlPacketType::Unsubscribe);
        decoder.reset();
        SOCKET cur = sock.exchange(INVALID_SOCKET);
        if (cur != INVALID_SOCKET) closesocket(cur);
        CoUninitialize();
    }
};

// Callbacks OBS

const char *fl_get_name(void *) {
    return "Twinlane (Direct GPU)";
}

void fl_get_defaults(obs_data_t *settings) {
    g_obs.obs_data_set_default_string(settings, kPropHost, "auto");
    g_obs.obs_data_set_default_string(settings, kPropManualIp, "127.0.0.1");
    g_obs.obs_data_set_default_int(settings, kPropManualPort, kFlDefaultPort);
    g_obs.obs_data_set_default_bool(settings, kPropAudio, true);
}

void fl_update(void *data, obs_data_t *settings) {
    auto *src = static_cast<TwinlaneSource *>(data);
    {
        std::lock_guard<std::mutex> lk(src->cfgMutex);
        const char *h = g_obs.obs_data_get_string(settings, kPropHost);
        const char *ip = g_obs.obs_data_get_string(settings, kPropManualIp);
        src->hostChoice = (h && *h) ? h : "auto";
        src->manualIp = (ip && *ip) ? ip : "127.0.0.1";
        src->manualPort = static_cast<int>(g_obs.obs_data_get_int(settings, kPropManualPort));
        if (src->manualPort <= 0 || src->manualPort > 65535) src->manualPort = kFlDefaultPort;
        src->audioEnabled = g_obs.obs_data_get_bool(settings, kPropAudio);
    }
    src->configDirty.store(true);
}

void *fl_create(obs_data_t *settings, obs_source_t *source) {
    auto *src = new TwinlaneSource();
    src->source = source;
    fl_update(src, settings);
    src->start();
    return src;
}

void fl_destroy(void *data) {
    auto *src = static_cast<TwinlaneSource *>(data);
    src->stop();
    g_obs.obs_enter_graphics();
    src->destroyObsTextures();
    g_obs.obs_leave_graphics();
    delete src;
}

uint32_t fl_get_width(void *data) {
    auto *src = static_cast<TwinlaneSource *>(data);
    std::lock_guard<std::mutex> lk(src->frameMutex);
    return src->width;
}

uint32_t fl_get_height(void *data) {
    auto *src = static_cast<TwinlaneSource *>(data);
    std::lock_guard<std::mutex> lk(src->frameMutex);
    return src->height;
}

void fl_video_render(void *data, gs_effect_t *effect) {
    auto *src = static_cast<TwinlaneSource *>(data);

    uint32_t handle = 0;
    uint32_t slot = 0;
    uint32_t w = 0, h = 0;
    uint64_t gen = 0;
    {
        std::lock_guard<std::mutex> lk(src->frameMutex);
        if (!src->hasFrame) return;
        slot = src->activeSlot & 1u;
        handle = src->gpuHandles[slot];
        w = src->width;
        h = src->height;
        gen = src->generation;
    }
    if (handle == 0 || w == 0 || h == 0) return;

    if (src->openedGeneration != gen) {
        src->destroyObsTextures();
        src->openedGeneration = gen;
    }

    if (!src->obsTex[slot] || src->openedHandles[slot] != handle) {
        if (src->obsTex[slot]) {
            g_obs.gs_texture_destroy(src->obsTex[slot]);
            src->obsTex[slot] = nullptr;
        }
        src->obsTex[slot] = g_obs.gs_texture_open_shared(handle);
        src->openedHandles[slot] = src->obsTex[slot] ? handle : 0;
    }

    gs_texture_t *tex = src->obsTex[slot];
    if (!tex) return;

    gs_eparam_t *image = g_obs.gs_effect_get_param_by_name(effect, "image");
    g_obs.gs_effect_set_texture(image, tex);
    g_obs.gs_draw_sprite(tex, 0, w, h);
}

void populateHostList(obs_property_t *list) {
    g_obs.obs_property_list_clear(list);
    g_obs.obs_property_list_add_string(list, "Automatique (premier PC Twinlane trouvé)", "auto");
    auto peers = g_discovery.listPeers();
    for (const auto &p : peers) {
        std::string label = p.machine + " — " + p.sourceName + " (" + p.ip + ")" + (p.streamActive ? " [En direct]" : "");
        std::string val = p.machine + "@" + p.ip;
        g_obs.obs_property_list_add_string(list, label.c_str(), val.c_str());
    }
    g_obs.obs_property_list_add_string(list, "Adresse IP manuelle…", "manual");
}

bool onHostChanged(obs_properties_t *props, obs_property_t *, obs_data_t *settings) {
    const char *h = g_obs.obs_data_get_string(settings, kPropHost);
    bool manual = (h && std::strcmp(h, "manual") == 0);
    if (obs_property_t *ip = g_obs.obs_properties_get(props, kPropManualIp))
        g_obs.obs_property_set_visible(ip, manual);
    if (obs_property_t *port = g_obs.obs_properties_get(props, kPropManualPort))
        g_obs.obs_property_set_visible(port, manual);
    return true;
}

// Note : obs_properties_add_button passe l'obs_source_t* dans `data`, alors que
// obs_properties_add_button2 passe notre `priv` (TwinlaneSource*). On n'appelle jamais
// obs_source_update_properties ici : retourner `true` demande déjà à OBS de rafraîchir les contrôles.
bool onRefreshClicked(obs_properties_t *props, obs_property_t *, void *data) {
    if (obs_property_t *host = g_obs.obs_properties_get(props, kPropHost)) {
        populateHostList(host);
    }
    auto *src = static_cast<TwinlaneSource *>(data);
    if (src && g_obs.obs_property_set_description) {
        if (obs_property_t *info = g_obs.obs_properties_get(props, kPropStatus)) {
            std::string st = src->formatStatus();
            g_obs.obs_property_set_description(info, st.c_str());
        }
    }
    return true;
}

bool onRefreshClickedFallback(obs_properties_t *props, obs_property_t *prop, void *) {
    return onRefreshClicked(props, prop, nullptr);
}

obs_properties_t *fl_get_properties(void *data) {
    auto *src = static_cast<TwinlaneSource *>(data);
    obs_properties_t *props = g_obs.obs_properties_create();

    obs_property_t *host = g_obs.obs_properties_add_list(props, kPropHost, "PC de jeu",
                                                         OBS_COMBO_TYPE_LIST, OBS_COMBO_FORMAT_STRING);
    populateHostList(host);
    g_obs.obs_property_set_modified_callback(host, onHostChanged);

    g_obs.obs_properties_add_text(props, kPropManualIp, "Adresse IP", OBS_TEXT_DEFAULT);
    g_obs.obs_properties_add_int(props, kPropManualPort, "Port UDP", 1024, 65535, 1);
    g_obs.obs_properties_add_bool(props, kPropAudio, "Recevoir l'audio du jeu");
    if (g_obs.obs_properties_add_button2) {
        g_obs.obs_properties_add_button2(props, kPropRefresh, "Actualiser les PC / latence", onRefreshClicked, src);
    } else {
        g_obs.obs_properties_add_button(props, kPropRefresh, "Actualiser les PC / latence", onRefreshClickedFallback);
    }

    std::string st = src ? src->formatStatus() : "Twinlane Direct GPU";
    obs_property_t *info = g_obs.obs_properties_add_text(props, kPropStatus, st.c_str(), OBS_TEXT_INFO);
    (void)info;

    return props;
}

} // namespace

} // namespace twinlane

// Exports standard de module OBS Studio

static obs_module_t *g_obsModule = nullptr;

extern "C" {

__declspec(dllexport) void obs_module_set_pointer(obs_module_t *module) {
    g_obsModule = module;
}

__declspec(dllexport) uint32_t obs_module_ver(void) {
    // Compatible OBS 30.0+, 31.x, 32.x, 33.x+
    return (30u << 24) | (0u << 16) | 0u;
}

__declspec(dllexport) const char *obs_module_name(void) {
    return "Twinlane Direct GPU";
}

__declspec(dllexport) const char *obs_module_description(void) {
    return "Réception vidéo/audio ultra-basse latence (~3–5 ms) D3D11VA Zero-Copy pour Twinlane.";
}

__declspec(dllexport) bool obs_module_load(void) {
    if (!g_obs.load()) return false;

    WSADATA wsa{};
    WSAStartup(MAKEWORD(2, 2), &wsa);

    twinlane::g_discovery.start();

    obs_source_info info{};
    info.id = twinlane::kSourceId;
    info.type = OBS_SOURCE_TYPE_INPUT;
    info.output_flags = OBS_SOURCE_VIDEO | OBS_SOURCE_AUDIO;
    info.get_name = twinlane::fl_get_name;
    info.create = twinlane::fl_create;
    info.destroy = twinlane::fl_destroy;
    info.get_width = twinlane::fl_get_width;
    info.get_height = twinlane::fl_get_height;
    info.get_defaults = twinlane::fl_get_defaults;
    info.get_properties = twinlane::fl_get_properties;
    info.update = twinlane::fl_update;
    info.video_render = twinlane::fl_video_render;
    info.icon_type = OBS_ICON_TYPE_DESKTOP_CAPTURE;

    g_obs.obs_register_source_s(&info, sizeof(info));
    g_obs.blog(OBS_LOG_INFO, "[twinlane-obs] Plugin Twinlane Direct GPU chargé (D3D11VA Zero-Copy).");
    return true;
}

__declspec(dllexport) void obs_module_unload(void) {
    twinlane::g_discovery.stop();
    WSACleanup();
}

} // extern "C"
