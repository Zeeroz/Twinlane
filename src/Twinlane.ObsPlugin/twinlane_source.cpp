#define WIN32_LEAN_AND_MEAN
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>

#include "obs_api.hpp"
#include "fl_protocol.hpp"
#include "audio_smoother.hpp"
#include "frame_assembler.hpp"
#include "mf_d3d11_decoder.hpp"
#include "peer_address.hpp"

#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstring>
#include <d3d11.h>
#include <dxgi.h>
#include <exception>
#include <fstream>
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
constexpr const char *kPropOfflineMode = "offline_mode";
constexpr const char *kPropStatus = "status_info";
constexpr const char *kPropRefresh = "refresh_btn";

constexpr uint32_t kOfflineTexWidth = 1280;
constexpr uint32_t kOfflineTexHeight = 720;

// Génère une texture BGRA 1280x720 sobre (« Twinlane — Flux coupé / En attente du PC de jeu… »)
// sur le thread graphique OBS, sans aucune dépendance externe (GDI DIBSection natif).
gs_texture_t *createOfflineTexture() {
    if (!g_obs.gs_texture_create) return nullptr;

    BITMAPINFO bmi{};
    bmi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bmi.bmiHeader.biWidth = static_cast<LONG>(kOfflineTexWidth);
    bmi.bmiHeader.biHeight = -static_cast<LONG>(kOfflineTexHeight); // top-down
    bmi.bmiHeader.biPlanes = 1;
    bmi.bmiHeader.biBitCount = 32;
    bmi.bmiHeader.biCompression = BI_RGB;

    void *bits = nullptr;
    HDC screenDc = GetDC(nullptr);
    HDC memDc = CreateCompatibleDC(screenDc);
    HBITMAP bmp = CreateDIBSection(screenDc, &bmi, DIB_RGB_COLORS, &bits, nullptr, 0);
    ReleaseDC(nullptr, screenDc);
    if (!memDc || !bmp || !bits) {
        if (bmp) DeleteObject(bmp);
        if (memDc) DeleteDC(memDc);
        return nullptr;
    }

    HGDIOBJ oldBmp = SelectObject(memDc, bmp);

    // Fond sombre neutre #161618
    RECT full{0, 0, static_cast<LONG>(kOfflineTexWidth), static_cast<LONG>(kOfflineTexHeight)};
    HBRUSH bgBrush = CreateSolidBrush(RGB(22, 22, 24));
    FillRect(memDc, &full, bgBrush);
    DeleteObject(bgBrush);

    // Carte centrale #222226 avec bordure #34343A
    const int cw = 720, ch = 216;
    const int cx = (static_cast<int>(kOfflineTexWidth) - cw) / 2;
    const int cy = (static_cast<int>(kOfflineTexHeight) - ch) / 2;
    HBRUSH cardBrush = CreateSolidBrush(RGB(34, 34, 38));
    HPEN cardPen = CreatePen(PS_SOLID, 2, RGB(52, 52, 58));
    HGDIOBJ oldBrush = SelectObject(memDc, cardBrush);
    HGDIOBJ oldPen = SelectObject(memDc, cardPen);
    RoundRect(memDc, cx, cy, cx + cw, cy + ch, 18, 18);
    SelectObject(memDc, oldBrush);
    SelectObject(memDc, oldPen);
    DeleteObject(cardBrush);
    DeleteObject(cardPen);

    // Marque Twinlane (deux carrés entrelacés + point orange #FF6A3D)
    const int iconX = cx + cw / 2 - 20;
    const int iconY = cy + 32;
    HPEN whitePen = CreatePen(PS_SOLID, 3, RGB(240, 240, 244));
    HGDIOBJ prevBrush = SelectObject(memDc, GetStockObject(NULL_BRUSH));
    HGDIOBJ prevPen = SelectObject(memDc, whitePen);
    RoundRect(memDc, iconX + 14, iconY + 2, iconX + 38, iconY + 26, 6, 6);
    RoundRect(memDc, iconX + 2, iconY + 14, iconX + 26, iconY + 38, 6, 6);
    SelectObject(memDc, prevPen);
    SelectObject(memDc, prevBrush);
    DeleteObject(whitePen);

    HBRUSH accentBrush = CreateSolidBrush(RGB(255, 106, 61));
    RECT dot{iconX + 15, iconY + 15, iconX + 25, iconY + 25};
    FillRect(memDc, &dot, accentBrush);
    DeleteObject(accentBrush);

    SetBkMode(memDc, TRANSPARENT);

    HFONT titleFont = CreateFontW(-34, 0, 0, 0, FW_SEMIBOLD, FALSE, FALSE, FALSE,
                                  DEFAULT_CHARSET, OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS,
                                  ANTIALIASED_QUALITY, DEFAULT_PITCH | FF_SWISS, L"Segoe UI");
    HGDIOBJ oldFont = SelectObject(memDc, titleFont);
    SetTextColor(memDc, RGB(255, 255, 255));
    RECT rTitle{cx + 32, cy + 84, cx + cw - 32, cy + 130};
    DrawTextW(memDc, L"Twinlane — Flux coupé", -1, &rTitle, DT_CENTER | DT_VCENTER | DT_SINGLELINE);

    HFONT subFont = CreateFontW(-20, 0, 0, 0, FW_NORMAL, FALSE, FALSE, FALSE,
                                DEFAULT_CHARSET, OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS,
                                ANTIALIASED_QUALITY, DEFAULT_PITCH | FF_SWISS, L"Segoe UI");
    SelectObject(memDc, subFont);
    SetTextColor(memDc, RGB(168, 168, 176));
    RECT rSub{cx + 32, cy + 136, cx + cw - 32, cy + 176};
    DrawTextW(memDc, L"En attente du PC de jeu · reprise automatique", -1, &rSub,
              DT_CENTER | DT_VCENTER | DT_SINGLELINE);

    SelectObject(memDc, oldFont);
    DeleteObject(titleFont);
    DeleteObject(subFont);
    GdiFlush();

    // GDI laisse le canal alpha à 0 sur les pixels dessinés : on force 0xFF pour GS_BGRA opaque.
    auto *px = static_cast<uint8_t *>(bits);
    const size_t count = static_cast<size_t>(kOfflineTexWidth) * kOfflineTexHeight;
    for (size_t i = 0; i < count; ++i) px[i * 4 + 3] = 255;

    const uint8_t *planes[1] = {px};
    gs_texture_t *tex = g_obs.gs_texture_create(kOfflineTexWidth, kOfflineTexHeight, GS_BGRA, 1, planes, 0);

    SelectObject(memDc, oldBmp);
    DeleteObject(bmp);
    DeleteDC(memDc);
    return tex;
}

struct DiscoveredPeer {
    std::string instanceId;
    std::string machine;
    std::string sourceName;
    std::string ip;
    StickyAddress address; // le même PC peut s'annoncer depuis plusieurs cartes réseau
    int port = kFlDefaultPort;
    bool streamActive = false;
    std::chrono::steady_clock::time_point lastSeen;
};

class DiscoveryService {
public:
    void start() {
        if (running_.exchange(true)) return;
        thread_ = std::thread([this] {
            // Port occupé ou erreur réseau : on réessaie au lieu d'abandonner la découverte.
            while (running_.load()) {
                try { run(); } catch (...) {}
                for (int i = 0; i < 20 && running_.load(); ++i) Sleep(100);
            }
        });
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
        if (out.empty()) {
            // Repli : fichier game-peer.txt écrit par Twinlane.exe dès qu'il voit un PC de jeu sur le LAN
            // (contourne le pare-feu Windows qui bloque parfois le broadcast UDP 47810 entrant vers obs64.exe).
            std::string hintIp;
            int hintPort = kFlDefaultPort;
            if (readGamePeerHintFile(hintIp, hintPort)) {
                DiscoveredPeer p;
                p.instanceId = "twinlane-hint";
                p.machine = "PC de jeu (relais Twinlane)";
                p.sourceName = "Twinlane";
                p.ip = hintIp;
                p.port = hintPort;
                p.streamActive = true;
                p.lastSeen = now;
                out.push_back(std::move(p));
            }
        }
        return out;
    }

private:
    static bool readGamePeerHintFile(std::string &outIp, int &outPort) {
        char path[MAX_PATH]{};
        DWORD n = GetEnvironmentVariableA("APPDATA", path, MAX_PATH);
        if (n == 0 || n >= MAX_PATH - 40) return false;
        std::ifstream ifs(std::string(path) + "\\Twinlane\\game-peer.txt");
        if (!ifs.is_open()) return false;
        std::string line;
        if (!std::getline(ifs, line)) return false;
        while (!line.empty() && (line.back() == '\r' || line.back() == '\n' || line.back() == ' ')) line.pop_back();
        size_t colon = line.rfind(':');
        if (colon == std::string::npos) {
            outIp = line;
            outPort = kFlDefaultPort;
        } else {
            outIp = line.substr(0, colon);
            int p = std::atoi(line.substr(colon + 1).c_str());
            outPort = (p > 0 && p < 65536) ? p : kFlDefaultPort;
        }
        return !outIp.empty();
    }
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
            if (n <= 0) {
                const int err = n < 0 ? WSAGetLastError() : 0;
                if (n == 0 || err == WSAETIMEDOUT || err == WSAEMSGSIZE || err == WSAECONNRESET) continue;
                break;
            }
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
            peer.streamActive = parts.size() > 6 && parts[6] == "1";
            peer.sourceName = (parts.size() > 7 && !parts[7].empty()) ? parts[7] : "Twinlane";
            if (parts.size() > 8) {
                int p = std::atoi(parts[8].c_str());
                if (p > 0 && p < 65536) peer.port = p;
            }
            peer.lastSeen = std::chrono::steady_clock::now();

            std::lock_guard<std::mutex> lk(mu_);
            const auto known = peers_.find(peer.instanceId);
            if (known != peers_.end()) peer.address = known->second.address;
            peer.address.update(ipStr, peer.lastSeen);
            peer.ip = peer.address.ip;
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
    std::string offlineMode = "card"; // "card" | "transparent" | "last_frame"
    std::atomic<bool> configDirty{false};

    // État partagé entre thread réseau/décodeur et thread graphique OBS
    std::mutex frameMutex;
    bool hasFrame = false;
    bool streamLive = false;
    uint32_t width = 0;
    uint32_t height = 0;
    uint32_t gpuHandles[kSharedSlots] = {};
    uint32_t activeSlot = 0;
    uint64_t generation = 0;

    // Stats temps réel
    std::mutex statMutex;
    bool connected = false;
    bool subscribed = false;
    bool decodeFailed = false;
    uint32_t statWidth = 0;
    uint32_t statHeight = 0;
    std::string connectedLabel;
    std::string subscribedEndpoint;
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
    gs_texture_t *obsTex[kSharedSlots] = {};
    gs_texture_t *offlineTex = nullptr;
    uint32_t openedHandles[kSharedSlots] = {};
    uint64_t openedGeneration = 0;
    uint64_t failedGeneration = 0; // génération pour laquelle l'échec d'ouverture a déjà été journalisé
    std::atomic<bool> openFailed{false};

    // Carte graphique d'OBS, lue une fois à la création de la source.
    LUID obsAdapter{};
    bool hasObsAdapter = false;

    // Thread réseau + décodage
    std::atomic<bool> running{false};
    std::atomic<SOCKET> sock{INVALID_SOCKET};
    std::thread rxThread;

    void start() {
        if (running.exchange(true)) return;
        rxThread = std::thread([this] { receiveThread(); });
    }

    void stop() {
        if (!running.exchange(false)) return;
        SOCKET s = sock.exchange(INVALID_SOCKET);
        if (s != INVALID_SOCKET) closesocket(s);
        if (rxThread.joinable()) rxThread.join();
    }

    void destroyObsTextures() {
        for (uint32_t i = 0; i < kSharedSlots; ++i) {
            if (obsTex[i]) {
                g_obs.gs_texture_destroy(obsTex[i]);
                obsTex[i] = nullptr;
            }
            openedHandles[i] = 0;
        }
        openedGeneration = 0;
    }

    void destroyAllGraphics() {
        destroyObsTextures();
        if (offlineTex) {
            g_obs.gs_texture_destroy(offlineTex);
            offlineTex = nullptr;
        }
    }

    /// À appeler dans le contexte graphique d'OBS.
    void readObsAdapter() {
        constexpr int kDeviceD3D11 = 2; // GS_DEVICE_DIRECT3D_11
        if (!g_obs.gs_get_device_type || !g_obs.gs_get_device_obj || g_obs.gs_get_device_type() != kDeviceD3D11) return;
        auto *dev = static_cast<IUnknown *>(g_obs.gs_get_device_obj());
        if (!dev) return;
        static const GUID iidDxgiDevice = {0x54ec77fa, 0x1377, 0x44e6, {0x8c, 0x32, 0x88, 0xfd, 0x5f, 0x44, 0xc8, 0x4c}};
        IDXGIDevice *dxgi = nullptr;
        if (FAILED(dev->QueryInterface(iidDxgiDevice, reinterpret_cast<void **>(&dxgi))) || !dxgi) return;
        IDXGIAdapter *adapter = nullptr;
        if (SUCCEEDED(dxgi->GetAdapter(&adapter)) && adapter) {
            DXGI_ADAPTER_DESC desc{};
            if (SUCCEEDED(adapter->GetDesc(&desc))) {
                obsAdapter = desc.AdapterLuid;
                hasObsAdapter = true;
            }
            adapter->Release();
        }
        dxgi->Release();
    }

    std::string formatStatus() {
        std::lock_guard<std::mutex> lk(statMutex);
        if (!connected || statWidth == 0) {
            if (decodeFailed) {
                const char *cname = lastCodec == FlVideoCodec::Av1 ? "AV1" : (lastCodec == FlVideoCodec::Hevc ? "HEVC" : "H.264");
                return std::string("Flux reçu mais échec du décodage ") + cname + " — passe sur H.264 sur le PC de jeu.";
            }
            if (subscribed && !subscribedEndpoint.empty()) {
                return "Abonné à " + subscribedEndpoint + " — en attente de la vidéo (lance « Passer en direct » sur le PC de jeu ou clique sur Pare-feu).";
            }
            return "En attente d'un PC Twinlane Direct sur le réseau local...";
        }
        if (openFailed.load())
            return "Vidéo reçue, mais OBS ne peut pas l'afficher : OBS et le décodeur utilisent deux cartes graphiques différentes. Redémarre OBS.";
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
                // Même PC, mais son adresse a changé depuis le réglage (box redémarrée, câble au lieu du Wi-Fi).
                const std::string machine = choice.substr(0, choice.rfind('@'));
                for (size_t i = 0; !picked && i < peers.size(); ++i) {
                    if (peers[i].machine == machine || peers[i].instanceId == "twinlane-hint") picked = &peers[i];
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

    static int64_t steadyUs(std::chrono::steady_clock::time_point t) {
        return std::chrono::duration_cast<std::chrono::microseconds>(t.time_since_epoch()).count();
    }

    static void sendNack(SOCKET s, const sockaddr_in &dst, const FrameAssembler::Nack &nack) {
        uint8_t pkt[sizeof(FlPacketHeader) + FrameAssembler::kMaxNackEntries * 2];
        FlPacketHeader hdr{};
        hdr.magic = kFlMagic;
        hdr.type = static_cast<uint8_t>(FlPacketType::Nack);
        hdr.frameId = nack.frameId;
        hdr.chunkIdx = static_cast<uint16_t>(nack.chunks.size());
        std::memcpy(pkt, &hdr, sizeof(hdr));
        const size_t body = nack.chunks.size() * 2;
        if (body) std::memcpy(pkt + sizeof(hdr), nack.chunks.data(), body);
        sendto(s, reinterpret_cast<const char *>(pkt), static_cast<int>(sizeof(hdr) + body), 0,
               reinterpret_cast<const sockaddr *>(&dst), sizeof(dst));
    }

    /// Une exception dans ce thread fermerait OBS : on la journalise et on relance la réception.
    void receiveThread() {
        while (running.load()) {
            try {
                receiveLoop();
            } catch (const std::exception &ex) {
                g_obs.blog(OBS_LOG_ERROR, "[twinlane-obs] Erreur de réception, reprise : %s", ex.what());
            } catch (...) {
                g_obs.blog(OBS_LOG_ERROR, "[twinlane-obs] Erreur de réception inconnue, reprise.");
            }
            SOCKET s = sock.exchange(INVALID_SOCKET);
            if (s != INVALID_SOCKET) closesocket(s);
            for (int i = 0; i < 10 && running.load(); ++i) Sleep(100);
        }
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
        struct ComScope {
            HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
            ~ComScope() { if (SUCCEEDED(hr)) CoUninitialize(); }
        } com;

        SOCKET s = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
        if (s == INVALID_SOCKET) return;
        sock.store(s);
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
        if (bind(s, reinterpret_cast<sockaddr *>(&local), sizeof(local)) != 0) return;

        MfD3D11Decoder decoder;
        if (hasObsAdapter) decoder.setAdapterLuid(obsAdapter);
        decoder.initDevice();

        std::vector<uint8_t> pktBuf(2048);
        FrameAssembler assembler;
        FrameAssembler::Frame frame;
        std::vector<FrameAssembler::Nack> nacks;
        uint64_t lostSeen = 0, recoveredSeen = 0;
        int decodeFailures = 0; // échecs consécutifs
        int emptyDecodes = 0;   // images avalées sans rien produire

        // Une seule source à la fois : un autre PC ne peut ni injecter d'image ni couper le flux.
        sockaddr_in srcAddr{};
        bool hasSrc = false;

        sockaddr_in targetAddr{};
        bool hasTarget = false;
        std::string targetLabel;

        auto lastSub = std::chrono::steady_clock::time_point{};
        auto lastPing = std::chrono::steady_clock::time_point{};
        auto lastIdrReq = std::chrono::steady_clock::time_point{};
        auto lastRx = std::chrono::steady_clock::time_point{};
        auto lastDecErrLog = std::chrono::steady_clock::time_point{};
        auto fpsWindowStart = std::chrono::steady_clock::now();
        auto telWindowStart = std::chrono::steady_clock::now();
        uint64_t fpsFrames = 0;
        uint32_t pingSeq = 0;
        AudioSmoother smoother;
        uint64_t audioResyncsSeen = 0;
        auto lastVideoRx = std::chrono::steady_clock::time_point{};

        // Compteurs de télémétrie profonde (fenêtre de 10 s dans le journal OBS)
        bool wasLive = false;
        uint64_t telFrames = 0;
        uint64_t telBytes = 0;
        uint64_t telPackets = 0;
        uint64_t telDrops = 0;
        uint64_t telIdrReqs = 0;
        uint64_t telRecovered = 0;
        uint64_t telAudioResyncs = 0;
        uint64_t telReconnects = 0;
        double telDecodeSumMs = 0.0;
        double telDecodeMaxMs = 0.0;

        auto markOffline = [&](const char *reason) {
            bool changedLive = false;
            {
                std::lock_guard<std::mutex> lk(frameMutex);
                if (streamLive) {
                    streamLive = false;
                    changedLive = true;
                }
            }
            {
                std::lock_guard<std::mutex> lk(statMutex);
                connected = false;
                decodeFailed = false;
                fps = 0.0;
            }
            if (wasLive || changedLive) {
                g_obs.blog(OBS_LOG_INFO, "[twinlane-obs] Flux hors ligne (%s) — réinitialisation du décodeur pour reprise instantanée.", reason);
            }
            wasLive = false;
            assembler.reset();
            decodeFailures = emptyDecodes = 0;
            hasSrc = false;
            smoother.reset();
            decoder.reset();
        };

        auto requestIdr = [&](std::chrono::steady_clock::time_point t) {
            if (!hasTarget || std::chrono::duration_cast<std::chrono::milliseconds>(t - lastIdrReq).count() <= 150) return;
            lastIdrReq = t;
            telIdrReqs++;
            sendControl(s, targetAddr, FlPacketType::IdrRequest);
        };

        auto decodeAndPublish = [&](MfD3D11Decoder &dec, const FrameAssembler::Frame &fr) -> bool {
            DecodedGpuFrame gf{};
            if (!dec.decodeFrame(fr.data.data(), fr.size, fr.codec, fr.timestampUs, gf)) {
                // Un décodeur peut avaler quelques images avant de produire la première : ce n'est pas une panne.
                if (dec.needsMoreInput() && ++emptyDecodes < 8) return true;
                emptyDecodes = 0;
                decodeFailures++;
                assembler.requireKeyFrame();
                {
                    std::lock_guard<std::mutex> lk(statMutex);
                    decodeFailed = true;
                    lastCodec = fr.codec;
                }
                const auto t = std::chrono::steady_clock::now();
                const bool lost = dec.deviceLost();
                if (std::chrono::duration_cast<std::chrono::seconds>(t - lastDecErrLog).count() >= 5) {
                    lastDecErrLog = t;
                    g_obs.blog(OBS_LOG_WARNING, "[twinlane-obs] Échec décodage image (%s, %zu octets, key=%d, pilote réinitialisé=%d)",
                               fr.codec == FlVideoCodec::Av1 ? "AV1" : (fr.codec == FlVideoCodec::Hevc ? "HEVC" : "H.264"),
                               fr.size, fr.isKey() ? 1 : 0, lost ? 1 : 0);
                }
                // Pilote graphique réinitialisé ou décodeur bloqué : on repart de zéro.
                if (lost || decodeFailures == 3 || decodeFailures % 20 == 0) dec.reset();
                requestIdr(t);
                return false;
            }
            decodeFailures = emptyDecodes = 0;
            if (!wasLive) {
                wasLive = true;
                telReconnects++;
                g_obs.blog(OBS_LOG_INFO, "[twinlane-obs] Flux en direct reçu de %s (%ux%u, %s, %s).",
                           targetLabel.c_str(), gf.width, gf.height,
                           fr.codec == FlVideoCodec::Av1 ? "AV1" : (fr.codec == FlVideoCodec::Hevc ? "HEVC" : "H.264"),
                           gf.zeroCopy ? "D3D11VA Zero-Copy" : (gf.hardwareAccelerated ? "D3D11VA" : "CPU"));
            }
            {
                std::lock_guard<std::mutex> lk(frameMutex);
                uint32_t slot = gf.slotIndex % kSharedSlots;
                gpuHandles[slot] = gf.sharedHandle;
                activeSlot = slot;
                width = gf.width;
                height = gf.height;
                generation = gf.generation;
                hasFrame = true;
                streamLive = true;
            }

            double dms = gf.decodeUs / 1000.0;
            telFrames++;
            telDecodeSumMs += dms;
            if (dms > telDecodeMaxMs) telDecodeMaxMs = dms;

            fpsFrames++;
            auto tNow = std::chrono::steady_clock::now();
            double dt = std::chrono::duration<double>(tNow - fpsWindowStart).count();
            std::lock_guard<std::mutex> lk(statMutex);
            connected = true;
            decodeFailed = false;
            statWidth = gf.width;
            statHeight = gf.height;
            connectedLabel = targetLabel;
            lastCodec = fr.codec;
            hwAccel = gf.hardwareAccelerated;
            zeroCopy = gf.zeroCopy;
            framesDecoded++;
            decodeMs = decodeMs == 0.0 ? dms : (decodeMs * 0.8 + dms * 0.2);
            if (dt >= 0.5) {
                fps = fpsFrames / dt;
                fpsFrames = 0;
                fpsWindowStart = tNow;
            }
            return true;
        };

        // Livre au décodeur toutes les images prêtes, puis redemande ce qui manque.
        auto processVideo = [&](std::chrono::steady_clock::time_point t) {
            if (assembler.consumeSessionChange()) {
                g_obs.blog(OBS_LOG_INFO, "[twinlane-obs] Nouvelle session détectée : reprise immédiate.");
                smoother.reset();
                decodeFailures = emptyDecodes = 0;
                decoder.reset();
                telReconnects++;
            }
            while (assembler.pop(frame, steadyUs(std::chrono::steady_clock::now()))) {
                if (!decodeAndPublish(decoder, frame)) break;
            }
            if (assembler.framesLost() != lostSeen) {
                const uint64_t n = assembler.framesLost() - lostSeen;
                lostSeen = assembler.framesLost();
                telDrops += n;
                std::lock_guard<std::mutex> lk(statMutex);
                framesDropped += n;
            }
            telRecovered += assembler.chunksRecovered() - recoveredSeen;
            recoveredSeen = assembler.chunksRecovered();

            nacks.clear();
            assembler.collectNacks(steadyUs(t), nacks);
            for (const auto &nk : nacks) sendNack(s, targetAddr, nk);

            // Tant que des paquets vidéo arrivent sans image clé, on insiste (la demande aussi peut se perdre).
            if (assembler.needKeyFrame() && lastVideoRx.time_since_epoch().count() != 0 &&
                std::chrono::duration_cast<std::chrono::milliseconds>(t - lastVideoRx).count() < 1000)
                requestIdr(t);
        };

        while (running.load()) {
            auto now = std::chrono::steady_clock::now();

            // Abonnement toutes les 500 ms hors ligne (reprise quasi instantanée dès que le PC de jeu relance),
            // ou toutes les 1000 ms une fois connecté.
            int subPeriodMs = wasLive ? 1000 : 500;
            const bool reconfigured = configDirty.exchange(false);
            if (reconfigured ||
                std::chrono::duration_cast<std::chrono::milliseconds>(now - lastSub).count() >= subPeriodMs) {
                lastSub = now;
                sockaddr_in nextAddr{};
                std::string nextLabel;
                // Tant que la vidéo arrive, on ne change pas de cible : les annonces peuvent se perdre (Wi-Fi)
                // ou venir d'une autre carte réseau sans que le flux soit en cause.
                const bool receiving = wasLive && hasTarget && !reconfigured &&
                                       std::chrono::duration_cast<std::chrono::milliseconds>(now - lastVideoRx).count() < 1500;
                if (receiving) {
                    sendControl(s, targetAddr, FlPacketType::Subscribe);
                } else if (resolveTarget(nextAddr, nextLabel)) {
                    bool changed = !hasTarget ||
                                   nextAddr.sin_addr.s_addr != targetAddr.sin_addr.s_addr ||
                                   nextAddr.sin_port != targetAddr.sin_port;
                    if (changed && hasTarget) {
                        sendControl(s, targetAddr, FlPacketType::Unsubscribe);
                        markOffline("changement de PC cible");
                    }
                    targetAddr = nextAddr;
                    targetLabel = nextLabel;
                    hasTarget = true;
                    sendControl(s, targetAddr, FlPacketType::Subscribe);
                    if (changed) {
                        char ipStr[INET_ADDRSTRLEN]{};
                        inet_ntop(AF_INET, &targetAddr.sin_addr, ipStr, sizeof(ipStr));
                        int tport = ntohs(targetAddr.sin_port);
                        std::string ep = targetLabel + " · " + ipStr + ":" + std::to_string(tport);
                        {
                            std::lock_guard<std::mutex> lk(statMutex);
                            subscribed = true;
                            subscribedEndpoint = ep;
                        }
                        g_obs.blog(OBS_LOG_INFO, "[twinlane-obs] Abonnement UDP envoyé vers %s", ep.c_str());
                    }
                } else {
                    if (hasTarget) markOffline("aucun PC cible détecté");
                    hasTarget = false;
                    std::lock_guard<std::mutex> lk(statMutex);
                    subscribed = false;
                    subscribedEndpoint.clear();
                }
            }

            if (hasTarget && std::chrono::duration_cast<std::chrono::milliseconds>(now - lastPing).count() >= 1000) {
                lastPing = now;
                int64_t nowUs = std::chrono::duration_cast<std::chrono::microseconds>(now.time_since_epoch()).count();
                sendControl(s, targetAddr, FlPacketType::Ping, ++pingSeq, nowUs);
            }

            // Timeout rapide (1,5 s sans paquet) -> passe proprement hors ligne et réinitialise frameId/décodeur.
            if (wasLive && lastRx.time_since_epoch().count() != 0 &&
                std::chrono::duration_cast<std::chrono::milliseconds>(now - lastRx).count() > 1500) {
                markOffline("timeout 1,5 s");
            }

            // Bilan télémétrie profonde toutes les 10 s quand le flux est actif.
            auto telMs = std::chrono::duration_cast<std::chrono::milliseconds>(now - telWindowStart).count();
            if (telMs >= 10000) {
                double sec = telMs / 1000.0;
                if (telFrames > 0 || telDrops > 0 || telReconnects > 0) {
                    uint32_t sw = 0, sh = 0;
                    double enc = 0.0, lan = 0.0;
                    FlVideoCodec c = FlVideoCodec::H264;
                    bool zc = false, hw = false;
                    {
                        std::lock_guard<std::mutex> lk(statMutex);
                        sw = statWidth; sh = statHeight; enc = encodeMs; lan = netMs;
                        c = lastCodec; zc = zeroCopy; hw = hwAccel;
                    }
                    double decAvg = telFrames > 0 ? (telDecodeSumMs / telFrames) : 0.0;
                    double rxMbps = (telBytes * 8.0) / (sec * 1e6);
                    g_obs.blog(OBS_LOG_INFO,
                               "[twinlane-obs] Télémétrie %.0fs : %ux%u %.1f fps (%s %s) | déc moy %.2f ms (max %.2f ms) | enc %.2f ms | LAN %.2f ms | %.1f Mb/s (%.0f pkt/s) | pertes %llu | paquets récupérés %llu | idr %llu | resyncAudio %llu | reconnexions %llu",
                               sec, sw, sh, telFrames / sec,
                               c == FlVideoCodec::Av1 ? "AV1" : (c == FlVideoCodec::Hevc ? "HEVC" : "H.264"),
                               zc ? "Zero-Copy" : (hw ? "D3D11VA" : "CPU"),
                               decAvg, telDecodeMaxMs, enc, lan, rxMbps, telPackets / sec,
                               static_cast<unsigned long long>(telDrops),
                               static_cast<unsigned long long>(telRecovered),
                               static_cast<unsigned long long>(telIdrReqs),
                               static_cast<unsigned long long>(telAudioResyncs),
                               static_cast<unsigned long long>(telReconnects));
                }
                telWindowStart = now;
                telFrames = telBytes = telPackets = telDrops = telRecovered = telIdrReqs = telAudioResyncs = telReconnects = 0;
                telDecodeSumMs = telDecodeMaxMs = 0.0;
            }

            // Image incomplète en attente : réveil rapide pour redemander les paquets perdus sans attendre l'image suivante.
            if (assembler.hasPending()) {
                fd_set rd;
                FD_ZERO(&rd);
                FD_SET(s, &rd);
                timeval wait{0, 2000};
                if (select(0, &rd, nullptr, nullptr, &wait) == 0) {
                    processVideo(std::chrono::steady_clock::now());
                    continue;
                }
            }

            sockaddr_in from{};
            int fromLen = sizeof(from);
            int n = recvfrom(s, reinterpret_cast<char *>(pktBuf.data()), static_cast<int>(pktBuf.size()), 0,
                             reinterpret_cast<sockaddr *>(&from), &fromLen);
            if (n < 0) {
                const int err = WSAGetLastError();
                if (err == WSAETIMEDOUT || err == WSAEMSGSIZE || err == WSAECONNRESET) continue;
                if (!running.load()) break;
                g_obs.blog(OBS_LOG_WARNING, "[twinlane-obs] Socket perdu (WSA %d), réouverture.", err);
                markOffline("socket perdu");
                break;
            }
            if (n < static_cast<int>(sizeof(FlPacketHeader))) continue;

            FlPacketHeader hdr{};
            std::memcpy(&hdr, pktBuf.data(), sizeof(hdr));
            if (hdr.magic != kFlMagic || !hasTarget || from.sin_port != targetAddr.sin_port) continue;

            // Le PC de jeu peut répondre depuis une autre de ses cartes réseau : on suit la première adresse qui émet.
            const auto rxNow = std::chrono::steady_clock::now();
            const bool sameSrc = hasSrc && from.sin_addr.s_addr == srcAddr.sin_addr.s_addr;
            if (!sameSrc) {
                if (hasSrc && std::chrono::duration_cast<std::chrono::milliseconds>(rxNow - lastRx).count() < 1000) continue;
                srcAddr = from;
                hasSrc = true;
            }

            telPackets++;
            telBytes += static_cast<uint64_t>(n);

            const uint8_t *payload = pktBuf.data() + sizeof(FlPacketHeader);
            size_t payloadLen = static_cast<size_t>(n) - sizeof(FlPacketHeader);

            auto ptype = static_cast<FlPacketType>(hdr.type);
            if (ptype == FlPacketType::StreamStopped) {
                markOffline("arrêt annoncé par le PC de jeu");
                continue;
            }

            lastRx = std::chrono::steady_clock::now();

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
                    smoother.push(hdr.frameId, payload, hdr.chunkIdx, g_obs.os_gettime_ns(),
                                  [&](const int16_t *pcm, uint32_t frames, uint64_t tsNs) {
                                      obs_source_audio audio{};
                                      audio.data[0] = reinterpret_cast<const uint8_t *>(pcm);
                                      audio.frames = frames;
                                      audio.speakers = SPEAKERS_STEREO;
                                      audio.format = AUDIO_FORMAT_16BIT;
                                      audio.samples_per_sec = 48000;
                                      audio.timestamp = tsNs;
                                      g_obs.obs_source_output_audio(source, &audio);
                                  });
                    telAudioResyncs += smoother.resyncs() - audioResyncsSeen;
                    audioResyncsSeen = smoother.resyncs();
                } else if (!wantAudio) {
                    smoother.reset();
                }
                continue;
            }

            if (ptype != FlPacketType::VideoChunk) continue;
            lastVideoRx = lastRx;
            assembler.push(hdr, payload, payloadLen, steadyUs(lastRx));
            processVideo(lastRx);
        }

        if (hasTarget) sendControl(s, targetAddr, FlPacketType::Unsubscribe);
        decoder.reset();
        SOCKET cur = sock.exchange(INVALID_SOCKET);
        if (cur != INVALID_SOCKET) closesocket(cur);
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
    g_obs.obs_data_set_default_string(settings, kPropOfflineMode, "card");
}

void fl_update(void *data, obs_data_t *settings) {
    auto *src = static_cast<TwinlaneSource *>(data);
    {
        std::lock_guard<std::mutex> lk(src->cfgMutex);
        const char *h = g_obs.obs_data_get_string(settings, kPropHost);
        const char *ip = g_obs.obs_data_get_string(settings, kPropManualIp);
        const char *om = g_obs.obs_data_get_string(settings, kPropOfflineMode);
        src->hostChoice = (h && *h) ? h : "auto";
        src->manualIp = (ip && *ip) ? ip : "127.0.0.1";
        src->manualPort = static_cast<int>(g_obs.obs_data_get_int(settings, kPropManualPort));
        if (src->manualPort <= 0 || src->manualPort > 65535) src->manualPort = kFlDefaultPort;
        src->audioEnabled = g_obs.obs_data_get_bool(settings, kPropAudio);
        src->offlineMode = (om && *om) ? om : "card";
    }
    src->configDirty.store(true);
}

void *fl_create(obs_data_t *settings, obs_source_t *source) {
    auto *src = new TwinlaneSource();
    src->source = source;
    fl_update(src, settings);
    g_obs.obs_enter_graphics();
    src->readObsAdapter();
    g_obs.obs_leave_graphics();
    src->start();
    return src;
}

void fl_destroy(void *data) {
    auto *src = static_cast<TwinlaneSource *>(data);
    src->stop();
    g_obs.obs_enter_graphics();
    src->destroyAllGraphics();
    g_obs.obs_leave_graphics();
    delete src;
}

uint32_t fl_get_width(void *data) {
    auto *src = static_cast<TwinlaneSource *>(data);
    std::lock_guard<std::mutex> lk(src->frameMutex);
    return src->width > 0 ? src->width : kOfflineTexWidth;
}

uint32_t fl_get_height(void *data) {
    auto *src = static_cast<TwinlaneSource *>(data);
    std::lock_guard<std::mutex> lk(src->frameMutex);
    return src->height > 0 ? src->height : kOfflineTexHeight;
}

void fl_video_render(void *data, gs_effect_t *effect) {
    auto *src = static_cast<TwinlaneSource *>(data);

    uint32_t handle = 0;
    uint32_t slot = 0;
    uint32_t w = 0, h = 0;
    uint64_t gen = 0;
    bool live = false;
    bool hasF = false;
    {
        std::lock_guard<std::mutex> lk(src->frameMutex);
        hasF = src->hasFrame;
        live = src->streamLive;
        slot = src->activeSlot % kSharedSlots;
        handle = src->gpuHandles[slot];
        w = src->width > 0 ? src->width : kOfflineTexWidth;
        h = src->height > 0 ? src->height : kOfflineTexHeight;
        gen = src->generation;
    }

    if (!live) {
        std::string mode;
        {
            std::lock_guard<std::mutex> lk(src->cfgMutex);
            mode = src->offlineMode;
        }
        if (mode == "transparent") return;
        if (mode != "last_frame" || !hasF) {
            if (!src->offlineTex) src->offlineTex = createOfflineTexture();
            if (!src->offlineTex) return;
            gs_eparam_t *image = g_obs.gs_effect_get_param_by_name(effect, "image");
            g_obs.gs_effect_set_texture(image, src->offlineTex);
            g_obs.gs_draw_sprite(src->offlineTex, 0, w, h);
            return;
        }
    }

    if (!hasF || handle == 0 || w == 0 || h == 0) return;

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
        src->openFailed.store(src->obsTex[slot] == nullptr);
        if (!src->obsTex[slot] && src->failedGeneration != gen) {
            src->failedGeneration = gen;
            g_obs.blog(OBS_LOG_WARNING, "[twinlane-obs] Impossible d'ouvrir la texture vidéo partagée (cartes graphiques différentes ?).");
        }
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
    obs_property_t *offMode = g_obs.obs_properties_add_list(props, kPropOfflineMode, "Quand le flux est coupé",
                                                            OBS_COMBO_TYPE_LIST, OBS_COMBO_FORMAT_STRING);
    g_obs.obs_property_list_add_string(offMode, "Afficher l'écran « Flux coupé »", "card");
    g_obs.obs_property_list_add_string(offMode, "Écran noir / transparent", "transparent");
    g_obs.obs_property_list_add_string(offMode, "Garder la dernière image", "last_frame");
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
