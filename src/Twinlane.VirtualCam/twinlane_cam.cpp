#define WIN32_LEAN_AND_MEAN
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>
#include <dshow.h>
#include <dvdmedia.h>
#include <initguid.h>

#include "../Twinlane.ObsPlugin/fl_protocol.hpp"
#include "../Twinlane.ObsPlugin/frame_assembler.hpp"
#include "../Twinlane.ObsPlugin/peer_address.hpp"
#include "nv12_decoder.hpp"

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <exception>
#include <fstream>
#include <mutex>
#include <sstream>
#include <string>
#include <thread>
#include <vector>

// CLSID unique de la caméra virtuelle Twinlane : {7A4F2C10-5B3E-4D89-9E12-8C4A1F6D3B01}
DEFINE_GUID(CLSID_TwinlaneCamera,
    0x7a4f2c10, 0x5b3e, 0x4d89, 0x9e, 0x12, 0x8c, 0x4a, 0x1f, 0x6d, 0x3b, 0x01);

namespace {

HMODULE g_hModule = nullptr;
std::atomic<long> g_dllRefCount{0};

constexpr const wchar_t *kFilterName = L"Twinlane Camera";
constexpr const wchar_t *kPinName = L"Video";
constexpr const wchar_t *kClsidStr = L"{7A4F2C10-5B3E-4D89-9E12-8C4A1F6D3B01}";

std::mutex g_logMu;

void camLog(const char *fmt, ...) {
    std::lock_guard<std::mutex> lk(g_logMu);
    char path[MAX_PATH]{};
    DWORD n = GetEnvironmentVariableA("APPDATA", path, MAX_PATH);
    std::string logPath;
    if (n > 0 && n < MAX_PATH - 40) {
        std::string dir = std::string(path) + "\\Twinlane\\logs";
        CreateDirectoryA((std::string(path) + "\\Twinlane").c_str(), nullptr);
        CreateDirectoryA(dir.c_str(), nullptr);
        logPath = dir + "\\twinlane-cam.log";
    } else {
        DWORD tn = GetTempPathA(MAX_PATH, path);
        logPath = (tn > 0 ? std::string(path) : std::string(".\\")) + "twinlane-cam.log";
    }

    FILE *f = std::fopen(logPath.c_str(), "a");
    if (!f) return;
    // Garde le journal petit : il est écrit dans Discord, OBS, les navigateurs…
    std::fseek(f, 0, SEEK_END);
    if (std::ftell(f) > 1024 * 1024) {
        std::fclose(f);
        f = std::fopen(logPath.c_str(), "w");
        if (!f) return;
    }
    SYSTEMTIME st{};
    GetLocalTime(&st);
    std::fprintf(f, "%02d:%02d:%02d.%03d [pid=%lu] ", st.wHour, st.wMinute, st.wSecond, st.wMilliseconds, GetCurrentProcessId());
    va_list ap;
    va_start(ap, fmt);
    std::vfprintf(f, fmt, ap);
    va_end(ap);
    std::fputc('\n', f);
    std::fclose(f);
}

bool readGamePeerHintFile(std::string &outIp, int &outPort) {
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
        outPort = twinlane::kFlDefaultPort;
    } else {
        outIp = line.substr(0, colon);
        int p = std::atoi(line.substr(colon + 1).c_str());
        outPort = (p > 0 && p < 65536) ? p : twinlane::kFlDefaultPort;
    }
    return !outIp.empty();
}

enum class PixelFmt { NV12, YUY2, RGB32 };

struct VideoMode {
    uint32_t width;
    uint32_t height;
    uint32_t fps;
    PixelFmt fmt;
};

constexpr VideoMode kModes[] = {
    {1920, 1080, 60, PixelFmt::NV12},
    {1920, 1080, 30, PixelFmt::NV12},
    {1280,  720, 60, PixelFmt::NV12},
    {1280,  720, 30, PixelFmt::NV12},
    {1920, 1080, 60, PixelFmt::YUY2},
    {1280,  720, 60, PixelFmt::YUY2},
    {1920, 1080, 60, PixelFmt::RGB32},
    {1280,  720, 60, PixelFmt::RGB32},
};
constexpr int kModeCount = static_cast<int>(sizeof(kModes) / sizeof(kModes[0]));

uint32_t frameByteSize(uint32_t w, uint32_t h, PixelFmt fmt) {
    if (fmt == PixelFmt::NV12) return w * h * 3u / 2u;
    if (fmt == PixelFmt::YUY2) return w * h * 2u;
    return w * h * 4u;
}

GUID fmtToSubtype(PixelFmt fmt) {
    if (fmt == PixelFmt::NV12) return MEDIASUBTYPE_NV12;
    if (fmt == PixelFmt::YUY2) return MEDIASUBTYPE_YUY2;
    return MEDIASUBTYPE_RGB32;
}

DWORD fmtToFourCC(PixelFmt fmt) {
    if (fmt == PixelFmt::NV12) return MAKEFOURCC('N', 'V', '1', '2');
    if (fmt == PixelFmt::YUY2) return MAKEFOURCC('Y', 'U', 'Y', '2');
    return BI_RGB;
}

WORD fmtToBitCount(PixelFmt fmt) {
    if (fmt == PixelFmt::NV12) return 12;
    if (fmt == PixelFmt::YUY2) return 16;
    return 32;
}

bool fillMediaType(AM_MEDIA_TYPE &mt, const VideoMode &m) {
    std::memset(&mt, 0, sizeof(mt));
    auto *vih = static_cast<VIDEOINFOHEADER *>(CoTaskMemAlloc(sizeof(VIDEOINFOHEADER)));
    if (!vih) return false;
    std::memset(vih, 0, sizeof(VIDEOINFOHEADER));

    uint32_t sz = frameByteSize(m.width, m.height, m.fmt);
    vih->rcSource = {0, 0, static_cast<LONG>(m.width), static_cast<LONG>(m.height)};
    vih->rcTarget = vih->rcSource;
    vih->dwBitRate = sz * m.fps * 8u;
    vih->AvgTimePerFrame = 10000000LL / m.fps;
    vih->bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    vih->bmiHeader.biWidth = static_cast<LONG>(m.width);
    vih->bmiHeader.biHeight = static_cast<LONG>(m.height);
    vih->bmiHeader.biPlanes = 1;
    vih->bmiHeader.biBitCount = fmtToBitCount(m.fmt);
    vih->bmiHeader.biCompression = fmtToFourCC(m.fmt);
    vih->bmiHeader.biSizeImage = sz;

    mt.majortype = MEDIATYPE_Video;
    mt.subtype = fmtToSubtype(m.fmt);
    mt.bFixedSizeSamples = TRUE;
    mt.bTemporalCompression = FALSE;
    mt.lSampleSize = sz;
    mt.formattype = FORMAT_VideoInfo;
    mt.cbFormat = sizeof(VIDEOINFOHEADER);
    mt.pbFormat = reinterpret_cast<BYTE *>(vih);
    return true;
}

void freeMediaType(AM_MEDIA_TYPE &mt) {
    if (mt.cbFormat != 0 && mt.pbFormat) {
        CoTaskMemFree(mt.pbFormat);
        mt.pbFormat = nullptr;
        mt.cbFormat = 0;
    }
    if (mt.pUnk) {
        mt.pUnk->Release();
        mt.pUnk = nullptr;
    }
}

bool copyMediaType(AM_MEDIA_TYPE &dst, const AM_MEDIA_TYPE &src) {
    dst = src;
    dst.pbFormat = nullptr;
    dst.pUnk = nullptr;
    if (src.cbFormat > 0 && src.pbFormat) {
        dst.pbFormat = static_cast<BYTE *>(CoTaskMemAlloc(src.cbFormat));
        if (!dst.pbFormat) return false;
        std::memcpy(dst.pbFormat, src.pbFormat, src.cbFormat);
    }
    if (src.pUnk) {
        src.pUnk->AddRef();
        dst.pUnk = src.pUnk;
    }
    return true;
}

bool parseMediaType(const AM_MEDIA_TYPE *mt, VideoMode &outMode, bool &outBottomUp) {
    if (!mt || mt->majortype != MEDIATYPE_Video || !mt->pbFormat) return false;
    PixelFmt fmt;
    if (mt->subtype == MEDIASUBTYPE_NV12) fmt = PixelFmt::NV12;
    else if (mt->subtype == MEDIASUBTYPE_YUY2) fmt = PixelFmt::YUY2;
    else if (mt->subtype == MEDIASUBTYPE_RGB32) fmt = PixelFmt::RGB32;
    else return false;

    BITMAPINFOHEADER *bih = nullptr;
    REFERENCE_TIME avg = 10000000LL / 60;
    if (mt->formattype == FORMAT_VideoInfo && mt->cbFormat >= sizeof(VIDEOINFOHEADER)) {
        auto *v = reinterpret_cast<VIDEOINFOHEADER *>(mt->pbFormat);
        bih = &v->bmiHeader;
        if (v->AvgTimePerFrame > 0) avg = v->AvgTimePerFrame;
    } else if (mt->formattype == FORMAT_VideoInfo2 && mt->cbFormat >= sizeof(VIDEOINFOHEADER2)) {
        auto *v = reinterpret_cast<VIDEOINFOHEADER2 *>(mt->pbFormat);
        bih = &v->bmiHeader;
        if (v->AvgTimePerFrame > 0) avg = v->AvgTimePerFrame;
    } else {
        return false;
    }
    if (!bih || bih->biWidth <= 0 || bih->biHeight == 0) return false;
    uint32_t w = static_cast<uint32_t>(bih->biWidth);
    uint32_t h = static_cast<uint32_t>(bih->biHeight < 0 ? -bih->biHeight : bih->biHeight);
    if (w < 160 || h < 120 || w > 3840 || h > 2160 || (w & 1) || (h & 1)) return false;

    uint32_t fps = avg > 0 ? static_cast<uint32_t>(std::clamp<long long>(10000000LL / avg, 15, 144)) : 60u;
    outMode = {w, h, fps, fmt};
    outBottomUp = (fmt == PixelFmt::RGB32 && bih->biHeight > 0);
    return true;
}

inline uint8_t clampByte(int v) {
    return static_cast<uint8_t>(v < 0 ? 0 : (v > 255 ? 255 : v));
}

// Convertit un tampon BGRA (top-down) en NV12 (BT.709 studio) pour l'écran hors ligne.
void bgraToNv12(const uint8_t *bgra, uint32_t w, uint32_t h, std::vector<uint8_t> &nv12) {
    const size_t ySize = static_cast<size_t>(w) * h;
    nv12.resize(ySize + ySize / 2);
    uint8_t *yPlane = nv12.data();
    uint8_t *uvPlane = nv12.data() + ySize;

    for (uint32_t y = 0; y < h; ++y) {
        const uint8_t *row = bgra + static_cast<size_t>(y) * w * 4;
        uint8_t *yRow = yPlane + static_cast<size_t>(y) * w;
        for (uint32_t x = 0; x < w; ++x) {
            int b = row[x * 4 + 0];
            int g = row[x * 4 + 1];
            int r = row[x * 4 + 2];
            int Y = ((47 * r + 157 * g + 16 * b + 128) >> 8) + 16;
            yRow[x] = clampByte(Y);
        }
    }
    for (uint32_t y = 0; y < h; y += 2) {
        const uint8_t *row0 = bgra + static_cast<size_t>(y) * w * 4;
        const uint8_t *row1 = bgra + static_cast<size_t>(y + 1) * w * 4;
        uint8_t *uvRow = uvPlane + static_cast<size_t>(y / 2) * w;
        for (uint32_t x = 0; x < w; x += 2) {
            int b = (row0[x * 4] + row0[(x + 1) * 4] + row1[x * 4] + row1[(x + 1) * 4]) >> 2;
            int g = (row0[x * 4 + 1] + row0[(x + 1) * 4 + 1] + row1[x * 4 + 1] + row1[(x + 1) * 4 + 1]) >> 2;
            int r = (row0[x * 4 + 2] + row0[(x + 1) * 4 + 2] + row1[x * 4 + 2] + row1[(x + 1) * 4 + 2]) >> 2;
            int U = ((-26 * r - 87 * g + 112 * b + 128) >> 8) + 128;
            int V = ((112 * r - 102 * g - 10 * b + 128) >> 8) + 128;
            uvRow[x] = clampByte(U);
            uvRow[x + 1] = clampByte(V);
        }
    }
}

void buildOfflineCardNv12(uint32_t w, uint32_t h, std::vector<uint8_t> &outNv12) {
    BITMAPINFO bmi{};
    bmi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bmi.bmiHeader.biWidth = static_cast<LONG>(w);
    bmi.bmiHeader.biHeight = -static_cast<LONG>(h);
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
        outNv12.assign(static_cast<size_t>(w) * h * 3 / 2, 16);
        std::memset(outNv12.data() + static_cast<size_t>(w) * h, 128, static_cast<size_t>(w) * h / 2);
        return;
    }

    HGDIOBJ oldBmp = SelectObject(memDc, bmp);
    RECT full{0, 0, static_cast<LONG>(w), static_cast<LONG>(h)};
    HBRUSH bgBrush = CreateSolidBrush(RGB(22, 22, 24));
    FillRect(memDc, &full, bgBrush);
    DeleteObject(bgBrush);

    double scale = h / 720.0;
    int cw = static_cast<int>(700 * scale);
    int ch = static_cast<int>(216 * scale);
    int cx = (static_cast<int>(w) - cw) / 2;
    int cy = (static_cast<int>(h) - ch) / 2;

    HBRUSH cardBrush = CreateSolidBrush(RGB(34, 34, 38));
    HPEN cardPen = CreatePen(PS_SOLID, std::max(1, static_cast<int>(2 * scale)), RGB(52, 52, 58));
    HGDIOBJ ob = SelectObject(memDc, cardBrush);
    HGDIOBJ op = SelectObject(memDc, cardPen);
    RoundRect(memDc, cx, cy, cx + cw, cy + ch, static_cast<int>(18 * scale), static_cast<int>(18 * scale));
    SelectObject(memDc, ob);
    SelectObject(memDc, op);
    DeleteObject(cardBrush);
    DeleteObject(cardPen);

    int iconSz = static_cast<int>(40 * scale);
    int iconX = cx + (cw - iconSz) / 2;
    int iconY = cy + static_cast<int>(28 * scale);
    HPEN whitePen = CreatePen(PS_SOLID, std::max(2, static_cast<int>(3 * scale)), RGB(240, 240, 244));
    HGDIOBJ pb = SelectObject(memDc, GetStockObject(NULL_BRUSH));
    HGDIOBJ pp = SelectObject(memDc, whitePen);
    int box = static_cast<int>(24 * scale);
    int off = static_cast<int>(12 * scale);
    RoundRect(memDc, iconX + off, iconY, iconX + off + box, iconY + box, static_cast<int>(6 * scale), static_cast<int>(6 * scale));
    RoundRect(memDc, iconX, iconY + off, iconX + box, iconY + off + box, static_cast<int>(6 * scale), static_cast<int>(6 * scale));
    SelectObject(memDc, pp);
    SelectObject(memDc, pb);
    DeleteObject(whitePen);

    HBRUSH accBrush = CreateSolidBrush(RGB(255, 106, 61));
    RECT dot{iconX + off + static_cast<int>(2 * scale), iconY + off + static_cast<int>(2 * scale),
             iconX + box - static_cast<int>(2 * scale), iconY + box - static_cast<int>(2 * scale)};
    FillRect(memDc, &dot, accBrush);
    DeleteObject(accBrush);

    SetBkMode(memDc, TRANSPARENT);
    HFONT titleFont = CreateFontW(-static_cast<int>(32 * scale), 0, 0, 0, FW_SEMIBOLD, FALSE, FALSE, FALSE,
                                  DEFAULT_CHARSET, OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS,
                                  ANTIALIASED_QUALITY, DEFAULT_PITCH | FF_SWISS, L"Segoe UI");
    HGDIOBJ of = SelectObject(memDc, titleFont);
    SetTextColor(memDc, RGB(255, 255, 255));
    RECT rTitle{cx + 20, cy + static_cast<int>(82 * scale), cx + cw - 20, cy + static_cast<int>(128 * scale)};
    DrawTextW(memDc, L"Twinlane Camera", -1, &rTitle, DT_CENTER | DT_VCENTER | DT_SINGLELINE);

    HFONT subFont = CreateFontW(-static_cast<int>(20 * scale), 0, 0, 0, FW_NORMAL, FALSE, FALSE, FALSE,
                                DEFAULT_CHARSET, OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS,
                                ANTIALIASED_QUALITY, DEFAULT_PITCH | FF_SWISS, L"Segoe UI");
    SelectObject(memDc, subFont);
    SetTextColor(memDc, RGB(168, 168, 176));
    RECT rSub{cx + 20, cy + static_cast<int>(132 * scale), cx + cw - 20, cy + static_cast<int>(174 * scale)};
    DrawTextW(memDc, L"En attente du PC de jeu sur le réseau local…", -1, &rSub, DT_CENTER | DT_VCENTER | DT_SINGLELINE);

    SelectObject(memDc, of);
    DeleteObject(titleFont);
    DeleteObject(subFont);
    GdiFlush();

    bgraToNv12(static_cast<const uint8_t *>(bits), w, h, outNv12);

    SelectObject(memDc, oldBmp);
    DeleteObject(bmp);
    DeleteDC(memDc);
}

// Écrit une trame NV12 source (sw x sh) dans un tampon de sortie DirectShow (dw x dh, NV12 / YUY2 / RGB32).
void writeNv12ToSample(const uint8_t *srcNv12, uint32_t sw, uint32_t sh,
                       uint8_t *dst, uint32_t dw, uint32_t dh, PixelFmt dstFmt, bool bottomUp) {
    const uint8_t *srcY = srcNv12;
    const uint8_t *srcUV = srcNv12 + static_cast<size_t>(sw) * sh;

    if (dstFmt == PixelFmt::NV12) {
        if (sw == dw && sh == dh) {
            std::memcpy(dst, srcNv12, static_cast<size_t>(dw) * dh * 3 / 2);
            return;
        }
        uint8_t *dstY = dst;
        uint8_t *dstUV = dst + static_cast<size_t>(dw) * dh;
        for (uint32_t y = 0; y < dh; ++y) {
            uint32_t sy = static_cast<uint32_t>(static_cast<uint64_t>(y) * sh / dh);
            const uint8_t *sRow = srcY + static_cast<size_t>(sy) * sw;
            uint8_t *dRow = dstY + static_cast<size_t>(y) * dw;
            for (uint32_t x = 0; x < dw; ++x) {
                uint32_t sx = static_cast<uint32_t>(static_cast<uint64_t>(x) * sw / dw);
                dRow[x] = sRow[sx];
            }
        }
        for (uint32_t y = 0; y < dh / 2; ++y) {
            uint32_t sy = static_cast<uint32_t>(static_cast<uint64_t>(y) * (sh / 2) / (dh / 2));
            const uint8_t *sRow = srcUV + static_cast<size_t>(sy) * sw;
            uint8_t *dRow = dstUV + static_cast<size_t>(y) * dw;
            for (uint32_t x = 0; x < dw / 2; ++x) {
                uint32_t sx = static_cast<uint32_t>(static_cast<uint64_t>(x) * (sw / 2) / (dw / 2));
                dRow[x * 2 + 0] = sRow[sx * 2 + 0];
                dRow[x * 2 + 1] = sRow[sx * 2 + 1];
            }
        }
        return;
    }

    if (dstFmt == PixelFmt::YUY2) {
        for (uint32_t y = 0; y < dh; ++y) {
            uint32_t sy = (sh == dh) ? y : static_cast<uint32_t>(static_cast<uint64_t>(y) * sh / dh);
            const uint8_t *sYRow = srcY + static_cast<size_t>(sy) * sw;
            const uint8_t *sUVRow = srcUV + static_cast<size_t>(sy / 2) * sw;
            uint8_t *dRow = dst + static_cast<size_t>(y) * dw * 2;
            for (uint32_t x = 0; x < dw; x += 2) {
                uint32_t sx0 = (sw == dw) ? x : static_cast<uint32_t>(static_cast<uint64_t>(x) * sw / dw);
                uint32_t sx1 = (sw == dw) ? (x + 1) : static_cast<uint32_t>(static_cast<uint64_t>(x + 1) * sw / dw);
                uint32_t suv = (sx0 & ~1u);
                dRow[x * 2 + 0] = sYRow[sx0];
                dRow[x * 2 + 1] = sUVRow[suv];
                dRow[x * 2 + 2] = sYRow[sx1];
                dRow[x * 2 + 3] = sUVRow[suv + 1];
            }
        }
        return;
    }

    // RGB32 (BGRA) : BT.709 studio -> RGB
    for (uint32_t y = 0; y < dh; ++y) {
        uint32_t sy = (sh == dh) ? y : static_cast<uint32_t>(static_cast<uint64_t>(y) * sh / dh);
        const uint8_t *sYRow = srcY + static_cast<size_t>(sy) * sw;
        const uint8_t *sUVRow = srcUV + static_cast<size_t>(sy / 2) * sw;
        uint32_t dy = bottomUp ? (dh - 1 - y) : y;
        uint8_t *dRow = dst + static_cast<size_t>(dy) * dw * 4;
        for (uint32_t x = 0; x < dw; ++x) {
            uint32_t sx = (sw == dw) ? x : static_cast<uint32_t>(static_cast<uint64_t>(x) * sw / dw);
            int C = static_cast<int>(sYRow[sx]) - 16;
            int D = static_cast<int>(sUVRow[sx & ~1u]) - 128;
            int E = static_cast<int>(sUVRow[(sx & ~1u) + 1]) - 128;
            int Yc = 298 * C;
            dRow[x * 4 + 0] = clampByte((Yc + 540 * D + 128) >> 8);           // B
            dRow[x * 4 + 1] = clampByte((Yc - 54 * D - 137 * E + 128) >> 8);  // G
            dRow[x * 4 + 2] = clampByte((Yc + 459 * E + 128) >> 8);           // R
            dRow[x * 4 + 3] = 255;                                            // A
        }
    }
}

// ---------------------------------------------------------------------------
// Découverte LAN rapide + Récepteur Direct GPU (actif uniquement quand la caméra est ouverte)
// ---------------------------------------------------------------------------

struct DiscoveredGamePc {
    std::string id;
    std::string ip;
    twinlane::StickyAddress address; // le même PC peut s'annoncer depuis plusieurs cartes réseau
    int port = twinlane::kFlDefaultPort;
    bool streamActive = false;
    std::chrono::steady_clock::time_point lastSeen;
};

class DirectCamReceiver {
public:
    DirectCamReceiver() = default;
    ~DirectCamReceiver() { stop(); }

    void start() {
        if (running_.exchange(true)) return;
        // Ces threads vivent dans Discord, OBS ou un navigateur : une exception y fermerait l'application hôte.
        discThread_ = std::thread([this] { runGuarded("discovery", discSock_, [this] { discoveryLoop(); }); });
        rxThread_ = std::thread([this] { runGuarded("receive", rxSock_, [this] { receiveLoop(); }); });
    }

    void stop() {
        if (!running_.exchange(false)) return;
        SOCKET ds = discSock_.exchange(INVALID_SOCKET);
        if (ds != INVALID_SOCKET) closesocket(ds);
        SOCKET rs = rxSock_.exchange(INVALID_SOCKET);
        if (rs != INVALID_SOCKET) closesocket(rs);
        if (discThread_.joinable()) discThread_.join();
        if (rxThread_.joinable()) rxThread_.join();
    }

    /// Copie la dernière image NV12 décodée si le flux est actif ; sinon retourne false.
    bool copyLatestFrame(std::vector<uint8_t> &outNv12, uint32_t &outW, uint32_t &outH, uint64_t &outSeq) {
        std::lock_guard<std::mutex> lk(frameMu_);
        if (!live_ || nv12_.empty() || width_ == 0 || height_ == 0) return false;
        if (outSeq == seq_ && !outNv12.empty()) return true; // déjà copiée
        outNv12 = nv12_;
        outW = width_;
        outH = height_;
        outSeq = seq_;
        return true;
    }

private:
    template <typename Fn>
    void runGuarded(const char *name, std::atomic<SOCKET> &sock, Fn body) {
        while (running_.load()) {
            try {
                body();
            } catch (const std::exception &ex) {
                camLog("%s thread error: %s", name, ex.what());
            } catch (...) {
                camLog("%s thread error", name);
            }
            SOCKET s = sock.exchange(INVALID_SOCKET);
            if (s != INVALID_SOCKET) closesocket(s);
            for (int i = 0; i < 20 && running_.load(); ++i) Sleep(50);
        }
    }

    void discoveryLoop() {
        SOCKET s = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
        if (s == INVALID_SOCKET) return;
        BOOL reuse = TRUE;
        setsockopt(s, SOL_SOCKET, SO_REUSEADDR, reinterpret_cast<const char *>(&reuse), sizeof(reuse));
        BOOL bc = TRUE;
        setsockopt(s, SOL_SOCKET, SO_BROADCAST, reinterpret_cast<const char *>(&bc), sizeof(bc));

        sockaddr_in addr{};
        addr.sin_family = AF_INET;
        addr.sin_addr.s_addr = htonl(INADDR_ANY);
        addr.sin_port = htons(static_cast<u_short>(twinlane::kFlDiscoveryPort));
        if (bind(s, reinterpret_cast<sockaddr *>(&addr), sizeof(addr)) != 0) {
            if (!bindFailureLogged_) camLog("discovery bind(47810) failed WSA=%d (fallback game-peer.txt actif)", WSAGetLastError());
            bindFailureLogged_ = true;
            closesocket(s);
            return;
        }
        camLog("discovery listening on UDP 47810");
        DWORD tv = 200;
        setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, reinterpret_cast<const char *>(&tv), sizeof(tv));
        discSock_.store(s);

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

            std::vector<std::string> parts;
            std::stringstream ss(buf);
            std::string item;
            while (std::getline(ss, item, '|')) parts.push_back(item);
            if (parts.size() < 5 || parts[0] != "FENIXLINK1" || parts[2] != "game") continue;

            char ipStr[INET_ADDRSTRLEN]{};
            inet_ntop(AF_INET, &from.sin_addr, ipStr, sizeof(ipStr));

            DiscoveredGamePc p;
            p.id = parts[1];
            p.streamActive = parts.size() > 6 && parts[6] == "1";
            if (parts.size() > 8) {
                int port = std::atoi(parts[8].c_str());
                if (port > 0 && port < 65536) p.port = port;
            }
            p.lastSeen = std::chrono::steady_clock::now();

            std::lock_guard<std::mutex> lk(peerMu_);
            const bool samePc = p.id == peer_.id;
            // Plusieurs PC de jeu : on garde celui déjà choisi, sauf s'il se tait ou si l'autre est le seul en direct.
            const bool keepCurrent = !peer_.ip.empty() && !samePc && (peer_.streamActive || !p.streamActive) &&
                                     p.lastSeen - peer_.lastSeen < std::chrono::seconds(5);
            if (keepCurrent) continue;
            if (samePc) p.address = peer_.address;
            p.address.update(ipStr, p.lastSeen);
            p.ip = p.address.ip;
            peer_ = std::move(p);
        }

        SOCKET cur = discSock_.exchange(INVALID_SOCKET);
        if (cur != INVALID_SOCKET) closesocket(cur);
    }

    static void sendControl(SOCKET s, const sockaddr_in &dst, twinlane::FlPacketType type) {
        twinlane::FlPacketHeader hdr{};
        hdr.magic = twinlane::kFlMagic;
        hdr.type = static_cast<uint8_t>(type);
        sendto(s, reinterpret_cast<const char *>(&hdr), sizeof(hdr), 0,
               reinterpret_cast<const sockaddr *>(&dst), sizeof(dst));
    }

    static void sendNack(SOCKET s, const sockaddr_in &dst, const twinlane::FrameAssembler::Nack &nack) {
        uint8_t pkt[sizeof(twinlane::FlPacketHeader) + twinlane::FrameAssembler::kMaxNackEntries * 2];
        twinlane::FlPacketHeader hdr{};
        hdr.magic = twinlane::kFlMagic;
        hdr.type = static_cast<uint8_t>(twinlane::FlPacketType::Nack);
        hdr.frameId = nack.frameId;
        hdr.chunkIdx = static_cast<uint16_t>(nack.chunks.size());
        std::memcpy(pkt, &hdr, sizeof(hdr));
        const size_t body = nack.chunks.size() * 2;
        if (body) std::memcpy(pkt + sizeof(hdr), nack.chunks.data(), body);
        sendto(s, reinterpret_cast<const char *>(pkt), static_cast<int>(sizeof(hdr) + body), 0,
               reinterpret_cast<const sockaddr *>(&dst), sizeof(dst));
    }

    static int64_t steadyUs(std::chrono::steady_clock::time_point t) {
        return std::chrono::duration_cast<std::chrono::microseconds>(t.time_since_epoch()).count();
    }

    bool pickTarget(sockaddr_in &outAddr, std::string &outSource) {
        {
            std::lock_guard<std::mutex> lk(peerMu_);
            if (!peer_.ip.empty()) {
                auto age = std::chrono::duration_cast<std::chrono::seconds>(std::chrono::steady_clock::now() - peer_.lastSeen).count();
                if (age <= 6) {
                    std::memset(&outAddr, 0, sizeof(outAddr));
                    outAddr.sin_family = AF_INET;
                    outAddr.sin_port = htons(static_cast<u_short>(peer_.port));
                    if (inet_pton(AF_INET, peer_.ip.c_str(), &outAddr.sin_addr) == 1) {
                        outSource = "LAN " + peer_.ip + ":" + std::to_string(peer_.port);
                        return true;
                    }
                }
            }
        }
        // Repli : fichier game-peer.txt écrit par Twinlane (contourne le pare-feu Windows qui bloque
        // parfois le broadcast UDP 47810 entrant vers Discord.exe, alors que Subscribe sortant passe).
        std::string hintIp;
        int hintPort = twinlane::kFlDefaultPort;
        if (readGamePeerHintFile(hintIp, hintPort)) {
            std::memset(&outAddr, 0, sizeof(outAddr));
            outAddr.sin_family = AF_INET;
            outAddr.sin_port = htons(static_cast<u_short>(hintPort));
            if (inet_pton(AF_INET, hintIp.c_str(), &outAddr.sin_addr) == 1) {
                outSource = "hint " + hintIp + ":" + std::to_string(hintPort);
                return true;
            }
        }
        return false;
    }

    void receiveLoop() {
        struct ComScope {
            HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
            ~ComScope() { if (SUCCEEDED(hr)) CoUninitialize(); }
        } com;
        SOCKET s = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
        if (s == INVALID_SOCKET) return;
        rxSock_.store(s);
        int rcvBuf = 4 * 1024 * 1024;
        setsockopt(s, SOL_SOCKET, SO_RCVBUF, reinterpret_cast<const char *>(&rcvBuf), sizeof(rcvBuf));
        DWORD tv = 80;
        setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, reinterpret_cast<const char *>(&tv), sizeof(tv));
        DWORD bytesRet = 0;
        BOOL newBehavior = FALSE;
        WSAIoctl(s, SIO_UDP_CONNRESET, &newBehavior, sizeof(newBehavior), nullptr, 0, &bytesRet, nullptr, nullptr);

        sockaddr_in local{};
        local.sin_family = AF_INET;
        local.sin_addr.s_addr = htonl(INADDR_ANY);
        local.sin_port = 0;
        if (bind(s, reinterpret_cast<sockaddr *>(&local), sizeof(local)) != 0) return;

        twinlane::Nv12Decoder decoder;
        std::vector<uint8_t> pktBuf(2048);
        twinlane::FrameAssembler assembler;
        twinlane::FrameAssembler::Frame frame;
        std::vector<twinlane::FrameAssembler::Nack> nacks;
        int decodeFailures = 0;
        int emptyDecodes = 0;
        std::vector<uint8_t> decodedNv12;

        bool wasLive = false;

        sockaddr_in targetAddr{};
        bool hasTarget = false;
        auto lastSub = std::chrono::steady_clock::time_point{};
        auto lastIdrReq = std::chrono::steady_clock::time_point{};
        auto lastRx = std::chrono::steady_clock::time_point{};
        sockaddr_in srcAddr{};
        bool hasSrc = false;

        auto markOffline = [&]() {
            {
                std::lock_guard<std::mutex> lk(frameMu_);
                live_ = false;
            }
            wasLive = false;
            assembler.reset();
            decodeFailures = emptyDecodes = 0;
            hasSrc = false;
            decoder.reset();
        };

        auto requestIdr = [&](std::chrono::steady_clock::time_point t) {
            if (!hasTarget || std::chrono::duration_cast<std::chrono::milliseconds>(t - lastIdrReq).count() <= 150) return;
            lastIdrReq = t;
            sendControl(s, targetAddr, twinlane::FlPacketType::IdrRequest);
        };

        auto decodeAndPublish = [&]() -> bool {
            uint32_t dw = 0, dh = 0;
            if (decoder.decodeToNv12(frame.data.data(), frame.size, frame.codec, frame.timestampUs, decodedNv12, dw, dh)) {
                decodeFailures = emptyDecodes = 0;
                if (!wasLive) camLog("Live video decoded: %ux%u (codec=%u)", dw, dh, static_cast<unsigned>(frame.codec));
                wasLive = true;
                std::lock_guard<std::mutex> lk(frameMu_);
                nv12_.swap(decodedNv12);
                width_ = dw;
                height_ = dh;
                live_ = true;
                seq_++;
                return true;
            }
            // Un décodeur peut avaler quelques images avant de produire la première : ce n'est pas une panne.
            if (decoder.needsMoreInput() && ++emptyDecodes < 8) return true;
            emptyDecodes = 0;
            decodeFailures++;
            if (decodeFailures <= 3 || decodeFailures % 100 == 0)
                camLog("Decode failed (codec=%u, bytes=%zu, key=%d)", static_cast<unsigned>(frame.codec), frame.size, frame.isKey() ? 1 : 0);
            assembler.requireKeyFrame();
            if (decoder.deviceLost() || decodeFailures == 3 || decodeFailures % 20 == 0) decoder.resetDevice();
            requestIdr(std::chrono::steady_clock::now());
            return false;
        };

        auto processVideo = [&](std::chrono::steady_clock::time_point t) {
            if (assembler.consumeSessionChange()) {
                decodeFailures = emptyDecodes = 0;
                decoder.reset();
            }
            while (assembler.pop(frame, steadyUs(std::chrono::steady_clock::now()))) {
                if (!decodeAndPublish()) break;
            }
            nacks.clear();
            assembler.collectNacks(steadyUs(t), nacks);
            for (const auto &nk : nacks) sendNack(s, targetAddr, nk);
            if (assembler.needKeyFrame()) requestIdr(t);
        };

        while (running_.load()) {
            auto now = std::chrono::steady_clock::now();
            int subPeriod = wasLive ? 1000 : 500;
            if (std::chrono::duration_cast<std::chrono::milliseconds>(now - lastSub).count() >= subPeriod) {
                lastSub = now;
                sockaddr_in nextAddr{};
                std::string targetSrc;
                // Tant que la vidéo arrive, on ne change pas de cible (annonces perdues ou venant d'une autre carte réseau).
                if (wasLive && hasTarget && now - lastRx < std::chrono::milliseconds(1500)) {
                    sendControl(s, targetAddr, twinlane::FlPacketType::Subscribe);
                } else if (pickTarget(nextAddr, targetSrc)) {
                    bool changed = !hasTarget ||
                                   nextAddr.sin_addr.s_addr != targetAddr.sin_addr.s_addr ||
                                   nextAddr.sin_port != targetAddr.sin_port;
                    if (changed && hasTarget) {
                        sendControl(s, targetAddr, twinlane::FlPacketType::Unsubscribe);
                        markOffline();
                    }
                    if (changed) camLog("Subscribing to %s", targetSrc.c_str());
                    targetAddr = nextAddr;
                    hasTarget = true;
                    sendControl(s, targetAddr, twinlane::FlPacketType::Subscribe);
                } else {
                    if (hasTarget) markOffline();
                    hasTarget = false;
                }
            }

            if (wasLive && lastRx.time_since_epoch().count() != 0 &&
                std::chrono::duration_cast<std::chrono::milliseconds>(now - lastRx).count() > 1500) {
                markOffline();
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
                if (running_.load()) {
                    camLog("receive socket lost WSA=%d, reopening", err);
                    markOffline();
                }
                break;
            }
            if (n < static_cast<int>(sizeof(twinlane::FlPacketHeader))) continue;

            twinlane::FlPacketHeader hdr{};
            std::memcpy(&hdr, pktBuf.data(), sizeof(hdr));
            if (hdr.magic != twinlane::kFlMagic || !hasTarget || from.sin_port != targetAddr.sin_port) continue;

            // Le PC de jeu peut répondre depuis une autre de ses cartes réseau : on suit la première adresse qui émet.
            const auto rxNow = std::chrono::steady_clock::now();
            if (!hasSrc || from.sin_addr.s_addr != srcAddr.sin_addr.s_addr) {
                if (hasSrc && std::chrono::duration_cast<std::chrono::milliseconds>(rxNow - lastRx).count() < 1000) continue;
                srcAddr = from;
                hasSrc = true;
            }

            auto ptype = static_cast<twinlane::FlPacketType>(hdr.type);
            if (ptype == twinlane::FlPacketType::StreamStopped) {
                markOffline();
                continue;
            }
            if (ptype != twinlane::FlPacketType::VideoChunk) continue;

            lastRx = rxNow;
            assembler.push(hdr, pktBuf.data() + sizeof(twinlane::FlPacketHeader),
                           static_cast<size_t>(n) - sizeof(twinlane::FlPacketHeader), steadyUs(lastRx));
            processVideo(lastRx);
        }

        if (hasTarget) sendControl(s, targetAddr, twinlane::FlPacketType::Unsubscribe);
        decoder.reset();
        SOCKET cur = rxSock_.exchange(INVALID_SOCKET);
        if (cur != INVALID_SOCKET) closesocket(cur);
    }

    bool bindFailureLogged_ = false; // thread de découverte uniquement
    std::atomic<bool> running_{false};
    std::atomic<SOCKET> discSock_{INVALID_SOCKET};
    std::atomic<SOCKET> rxSock_{INVALID_SOCKET};
    std::thread discThread_;
    std::thread rxThread_;

    std::mutex peerMu_;
    DiscoveredGamePc peer_;

    std::mutex frameMu_;
    std::vector<uint8_t> nv12_;
    uint32_t width_ = 0;
    uint32_t height_ = 0;
    bool live_ = false;
    uint64_t seq_ = 0;
};

// ---------------------------------------------------------------------------
// DirectShow Enumerators (IEnumMediaTypes / IEnumPins)
// ---------------------------------------------------------------------------

class MediaTypeEnum final : public IEnumMediaTypes {
public:
    explicit MediaTypeEnum(int idx = 0) : idx_(idx) { g_dllRefCount++; }
    ~MediaTypeEnum() { g_dllRefCount--; }

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void **ppv) override {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IEnumMediaTypes) {
            *ppv = static_cast<IEnumMediaTypes *>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return static_cast<ULONG>(++refs_); }
    ULONG STDMETHODCALLTYPE Release() override {
        ULONG r = static_cast<ULONG>(--refs_);
        if (r == 0) delete this;
        return r;
    }

    HRESULT STDMETHODCALLTYPE Next(ULONG cMediaTypes, AM_MEDIA_TYPE **ppMediaTypes, ULONG *pcFetched) override {
        if (!ppMediaTypes) return E_POINTER;
        ULONG fetched = 0;
        while (fetched < cMediaTypes && idx_ < kModeCount) {
            auto *mt = static_cast<AM_MEDIA_TYPE *>(CoTaskMemAlloc(sizeof(AM_MEDIA_TYPE)));
            if (!mt) return E_OUTOFMEMORY;
            if (!fillMediaType(*mt, kModes[idx_])) {
                CoTaskMemFree(mt);
                return E_OUTOFMEMORY;
            }
            ppMediaTypes[fetched++] = mt;
            idx_++;
        }
        if (pcFetched) *pcFetched = fetched;
        return (fetched == cMediaTypes) ? S_OK : S_FALSE;
    }
    HRESULT STDMETHODCALLTYPE Skip(ULONG cMediaTypes) override {
        idx_ = std::min(kModeCount, idx_ + static_cast<int>(cMediaTypes));
        return idx_ < kModeCount ? S_OK : S_FALSE;
    }
    HRESULT STDMETHODCALLTYPE Reset() override { idx_ = 0; return S_OK; }
    HRESULT STDMETHODCALLTYPE Clone(IEnumMediaTypes **ppEnum) override {
        if (!ppEnum) return E_POINTER;
        *ppEnum = new MediaTypeEnum(idx_);
        return S_OK;
    }

private:
    std::atomic<long> refs_{1};
    int idx_;
};

class PinEnum final : public IEnumPins {
public:
    PinEnum(IPin *pin, int idx = 0) : pin_(pin), idx_(idx) {
        if (pin_) pin_->AddRef();
        g_dllRefCount++;
    }
    ~PinEnum() {
        if (pin_) pin_->Release();
        g_dllRefCount--;
    }

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void **ppv) override {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IEnumPins) {
            *ppv = static_cast<IEnumPins *>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return static_cast<ULONG>(++refs_); }
    ULONG STDMETHODCALLTYPE Release() override {
        ULONG r = static_cast<ULONG>(--refs_);
        if (r == 0) delete this;
        return r;
    }

    HRESULT STDMETHODCALLTYPE Next(ULONG cPins, IPin **ppPins, ULONG *pcFetched) override {
        if (!ppPins) return E_POINTER;
        ULONG fetched = 0;
        if (cPins > 0 && idx_ == 0 && pin_) {
            pin_->AddRef();
            ppPins[0] = pin_;
            fetched = 1;
            idx_ = 1;
        }
        if (pcFetched) *pcFetched = fetched;
        return (fetched == cPins) ? S_OK : S_FALSE;
    }
    HRESULT STDMETHODCALLTYPE Skip(ULONG cPins) override {
        idx_ = std::min(1, idx_ + static_cast<int>(cPins));
        return idx_ < 1 ? S_OK : S_FALSE;
    }
    HRESULT STDMETHODCALLTYPE Reset() override { idx_ = 0; return S_OK; }
    HRESULT STDMETHODCALLTYPE Clone(IEnumPins **ppEnum) override {
        if (!ppEnum) return E_POINTER;
        *ppEnum = new PinEnum(pin_, idx_);
        return S_OK;
    }

private:
    std::atomic<long> refs_{1};
    IPin *pin_;
    int idx_;
};

// ---------------------------------------------------------------------------
// TwinlaneCamPin (IPin + IAMStreamConfig + IKsPropertySet + IQualityControl)
// ---------------------------------------------------------------------------

class TwinlaneCamFilter;

class TwinlaneCamPin final : public IPin, public IAMStreamConfig, public IKsPropertySet, public IQualityControl {
public:
    explicit TwinlaneCamPin(TwinlaneCamFilter *filter);
    ~TwinlaneCamPin();

    void startStreaming();
    void stopStreaming();

    // IUnknown (délégué ou propre refcount)
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void **ppv) override;
    ULONG STDMETHODCALLTYPE AddRef() override;
    ULONG STDMETHODCALLTYPE Release() override;

    // IPin
    HRESULT STDMETHODCALLTYPE Connect(IPin *pReceivePin, const AM_MEDIA_TYPE *pmt) override;
    HRESULT STDMETHODCALLTYPE ReceiveConnection(IPin *, const AM_MEDIA_TYPE *) override { return E_UNEXPECTED; }
    HRESULT STDMETHODCALLTYPE Disconnect() override;
    HRESULT STDMETHODCALLTYPE ConnectedTo(IPin **pPin) override;
    HRESULT STDMETHODCALLTYPE ConnectionMediaType(AM_MEDIA_TYPE *pmt) override;
    HRESULT STDMETHODCALLTYPE QueryPinInfo(PIN_INFO *pInfo) override;
    HRESULT STDMETHODCALLTYPE QueryDirection(PIN_DIRECTION *pPinDir) override {
        if (!pPinDir) return E_POINTER;
        *pPinDir = PINDIR_OUTPUT;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE QueryId(LPWSTR *Id) override;
    HRESULT STDMETHODCALLTYPE QueryAccept(const AM_MEDIA_TYPE *pmt) override {
        VideoMode m{}; bool bu = false;
        return parseMediaType(pmt, m, bu) ? S_OK : S_FALSE;
    }
    HRESULT STDMETHODCALLTYPE EnumMediaTypes(IEnumMediaTypes **ppEnum) override {
        if (!ppEnum) return E_POINTER;
        *ppEnum = new MediaTypeEnum(0);
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE QueryInternalConnections(IPin **, ULONG *) override { return E_NOTIMPL; }
    HRESULT STDMETHODCALLTYPE EndOfStream() override { return S_OK; }
    HRESULT STDMETHODCALLTYPE BeginFlush() override { return S_OK; }
    HRESULT STDMETHODCALLTYPE EndFlush() override { return S_OK; }
    HRESULT STDMETHODCALLTYPE NewSegment(REFERENCE_TIME, REFERENCE_TIME, double) override { return S_OK; }

    // IAMStreamConfig
    HRESULT STDMETHODCALLTYPE SetFormat(AM_MEDIA_TYPE *pmt) override;
    HRESULT STDMETHODCALLTYPE GetFormat(AM_MEDIA_TYPE **ppmt) override;
    HRESULT STDMETHODCALLTYPE GetNumberOfCapabilities(int *piCount, int *piSize) override {
        if (!piCount || !piSize) return E_POINTER;
        *piCount = kModeCount;
        *piSize = sizeof(VIDEO_STREAM_CONFIG_CAPS);
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetStreamCaps(int iIndex, AM_MEDIA_TYPE **ppmt, BYTE *pSCC) override;

    // IKsPropertySet (PIN_CATEGORY_CAPTURE requis par Discord / Chromium / OBS)
    HRESULT STDMETHODCALLTYPE Set(REFGUID, DWORD, LPVOID, DWORD, LPVOID, DWORD) override { return E_NOTIMPL; }
    HRESULT STDMETHODCALLTYPE Get(REFGUID guidPropSet, DWORD dwPropID, LPVOID, DWORD, LPVOID pPropData, DWORD cbPropData, DWORD *pcbReturned) override;
    HRESULT STDMETHODCALLTYPE QuerySupported(REFGUID guidPropSet, DWORD dwPropID, DWORD *pTypeSupport) override;

    // IQualityControl
    HRESULT STDMETHODCALLTYPE Notify(IBaseFilter *, Quality) override { return S_OK; }
    HRESULT STDMETHODCALLTYPE SetSink(IQualityControl *) override { return S_OK; }

private:
    void deliveryLoop();
    void deliverFrames(REFERENCE_TIME &curPts);

    TwinlaneCamFilter *filter_;
    std::mutex mu_;
    IPin *connectedPin_ = nullptr;
    IMemInputPin *memInput_ = nullptr;
    IMemAllocator *allocator_ = nullptr;
    AM_MEDIA_TYPE mt_{};
    VideoMode mode_ = kModes[0];
    bool bottomUp_ = false;
    bool hasCustomFormat_ = false;

    std::atomic<bool> streaming_{false};
    std::thread deliveryThread_;
    DirectCamReceiver receiver_;
};

// ---------------------------------------------------------------------------
// TwinlaneCamFilter (IBaseFilter + IAMFilterMiscFlags)
// ---------------------------------------------------------------------------

class TwinlaneCamFilter final : public IBaseFilter, public IAMFilterMiscFlags {
public:
    TwinlaneCamFilter() {
        g_dllRefCount++;
        WSADATA wsa{};
        WSAStartup(MAKEWORD(2, 2), &wsa);
        pin_ = new TwinlaneCamPin(this);
    }
    ~TwinlaneCamFilter() {
        if (pin_) {
            pin_->stopStreaming();
            delete pin_;
            pin_ = nullptr;
        }
        if (clock_) { clock_->Release(); clock_ = nullptr; }
        WSACleanup();
        g_dllRefCount--;
    }

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void **ppv) override {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IPersist || riid == IID_IMediaFilter || riid == IID_IBaseFilter) {
            *ppv = static_cast<IBaseFilter *>(this);
            AddRef();
            return S_OK;
        }
        if (riid == IID_IAMFilterMiscFlags) {
            *ppv = static_cast<IAMFilterMiscFlags *>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return static_cast<ULONG>(++refs_); }
    ULONG STDMETHODCALLTYPE Release() override {
        ULONG r = static_cast<ULONG>(--refs_);
        if (r == 0) delete this;
        return r;
    }

    // IPersist
    HRESULT STDMETHODCALLTYPE GetClassID(CLSID *pClassID) override {
        if (!pClassID) return E_POINTER;
        *pClassID = CLSID_TwinlaneCamera;
        return S_OK;
    }

    // IMediaFilter
    HRESULT STDMETHODCALLTYPE Stop() override {
        std::lock_guard<std::mutex> lk(mu_);
        state_ = State_Stopped;
        if (pin_) pin_->stopStreaming();
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE Pause() override {
        std::lock_guard<std::mutex> lk(mu_);
        state_ = State_Paused;
        if (pin_) pin_->startStreaming();
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE Run(REFERENCE_TIME) override {
        std::lock_guard<std::mutex> lk(mu_);
        state_ = State_Running;
        if (pin_) pin_->startStreaming();
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetState(DWORD, FILTER_STATE *State) override {
        if (!State) return E_POINTER;
        std::lock_guard<std::mutex> lk(mu_);
        *State = state_;
        return (state_ == State_Paused) ? VFW_S_CANT_CUE : S_OK;
    }
    HRESULT STDMETHODCALLTYPE SetSyncSource(IReferenceClock *pClock) override {
        std::lock_guard<std::mutex> lk(mu_);
        if (clock_) clock_->Release();
        clock_ = pClock;
        if (clock_) clock_->AddRef();
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetSyncSource(IReferenceClock **pClock) override {
        if (!pClock) return E_POINTER;
        std::lock_guard<std::mutex> lk(mu_);
        *pClock = clock_;
        if (clock_) clock_->AddRef();
        return S_OK;
    }

    // IBaseFilter
    HRESULT STDMETHODCALLTYPE EnumPins(IEnumPins **ppEnum) override {
        if (!ppEnum) return E_POINTER;
        *ppEnum = new PinEnum(pin_, 0);
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE FindPin(LPCWSTR Id, IPin **ppPin) override {
        if (!ppPin) return E_POINTER;
        if (Id && std::wcscmp(Id, kPinName) == 0 && pin_) {
            pin_->AddRef();
            *ppPin = pin_;
            return S_OK;
        }
        *ppPin = nullptr;
        return VFW_E_NOT_FOUND;
    }
    HRESULT STDMETHODCALLTYPE QueryFilterInfo(FILTER_INFO *pInfo) override {
        if (!pInfo) return E_POINTER;
        std::lock_guard<std::mutex> lk(mu_);
        wcsncpy(pInfo->achName, name_.c_str(), MAX_FILTER_NAME - 1);
        pInfo->achName[MAX_FILTER_NAME - 1] = L'\0';
        pInfo->pGraph = graph_;
        if (graph_) graph_->AddRef();
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE JoinFilterGraph(IFilterGraph *pGraph, LPCWSTR pName) override {
        std::lock_guard<std::mutex> lk(mu_);
        graph_ = pGraph; // référence faible selon la spec DirectShow
        name_ = pName ? pName : kFilterName;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE QueryVendorInfo(LPWSTR *pVendorInfo) override {
        if (!pVendorInfo) return E_POINTER;
        const wchar_t *v = L"Twinlane";
        size_t bytes = (std::wcslen(v) + 1) * sizeof(wchar_t);
        *pVendorInfo = static_cast<LPWSTR>(CoTaskMemAlloc(bytes));
        if (!*pVendorInfo) return E_OUTOFMEMORY;
        std::memcpy(*pVendorInfo, v, bytes);
        return S_OK;
    }

    // IAMFilterMiscFlags
    ULONG STDMETHODCALLTYPE GetMiscFlags() override { return AM_FILTER_MISC_FLAGS_IS_SOURCE; }

private:
    std::atomic<long> refs_{1};
    std::mutex mu_;
    FILTER_STATE state_ = State_Stopped;
    IFilterGraph *graph_ = nullptr;
    IReferenceClock *clock_ = nullptr;
    std::wstring name_ = kFilterName;
    TwinlaneCamPin *pin_ = nullptr;
};

// --- Implémentation TwinlaneCamPin ---

TwinlaneCamPin::TwinlaneCamPin(TwinlaneCamFilter *filter) : filter_(filter) {
    fillMediaType(mt_, mode_);
}

TwinlaneCamPin::~TwinlaneCamPin() {
    stopStreaming();
    Disconnect();
    freeMediaType(mt_);
}

HRESULT STDMETHODCALLTYPE TwinlaneCamPin::QueryInterface(REFIID riid, void **ppv) {
    if (!ppv) return E_POINTER;
    if (riid == IID_IUnknown || riid == IID_IPin) {
        *ppv = static_cast<IPin *>(this);
        AddRef();
        return S_OK;
    }
    if (riid == IID_IAMStreamConfig) {
        *ppv = static_cast<IAMStreamConfig *>(this);
        AddRef();
        return S_OK;
    }
    if (riid == IID_IKsPropertySet) {
        *ppv = static_cast<IKsPropertySet *>(this);
        AddRef();
        return S_OK;
    }
    if (riid == IID_IQualityControl) {
        *ppv = static_cast<IQualityControl *>(this);
        AddRef();
        return S_OK;
    }
    *ppv = nullptr;
    return E_NOINTERFACE;
}

ULONG STDMETHODCALLTYPE TwinlaneCamPin::AddRef() { return filter_->AddRef(); }
ULONG STDMETHODCALLTYPE TwinlaneCamPin::Release() { return filter_->Release(); }

HRESULT STDMETHODCALLTYPE TwinlaneCamPin::Connect(IPin *pReceivePin, const AM_MEDIA_TYPE *pmt) {
    if (!pReceivePin) return E_POINTER;
    std::lock_guard<std::mutex> lk(mu_);
    if (connectedPin_) return VFW_E_ALREADY_CONNECTED;

    PIN_DIRECTION dir{};
    if (FAILED(pReceivePin->QueryDirection(&dir)) || dir != PINDIR_INPUT) return VFW_E_INVALID_DIRECTION;

    AM_MEDIA_TYPE chosen{};
    VideoMode chosenMode = mode_;
    bool chosenBu = bottomUp_;
    bool ok = false;

    if (pmt && pmt->majortype != GUID_NULL) {
        if (parseMediaType(pmt, chosenMode, chosenBu)) {
            if (copyMediaType(chosen, *pmt)) ok = true;
        } else {
            return VFW_E_TYPE_NOT_ACCEPTED;
        }
    } else if (hasCustomFormat_) {
        ok = copyMediaType(chosen, mt_);
    } else {
        for (int i = 0; i < kModeCount; ++i) {
            AM_MEDIA_TYPE candidate{};
            if (!fillMediaType(candidate, kModes[i])) continue;
            if (pReceivePin->QueryAccept(&candidate) == S_OK) {
                chosen = candidate;
                chosenMode = kModes[i];
                chosenBu = (kModes[i].fmt == PixelFmt::RGB32);
                ok = true;
                break;
            }
            freeMediaType(candidate);
        }
        if (!ok) {
            ok = fillMediaType(chosen, kModes[0]);
            chosenMode = kModes[0];
            chosenBu = false;
        }
    }

    if (!ok) return E_OUTOFMEMORY;

    HRESULT hr = pReceivePin->ReceiveConnection(this, &chosen);
    if (FAILED(hr)) {
        freeMediaType(chosen);
        return hr;
    }

    IMemInputPin *memIn = nullptr;
    hr = pReceivePin->QueryInterface(IID_IMemInputPin, reinterpret_cast<void **>(&memIn));
    if (FAILED(hr) || !memIn) {
        pReceivePin->Disconnect();
        freeMediaType(chosen);
        return E_NOINTERFACE;
    }

    IMemAllocator *alloc = nullptr;
    if (FAILED(memIn->GetAllocator(&alloc)) || !alloc) {
        CoCreateInstance(CLSID_MemoryAllocator, nullptr, CLSCTX_INPROC_SERVER,
                         IID_IMemAllocator, reinterpret_cast<void **>(&alloc));
    }
    if (!alloc) {
        memIn->Release();
        pReceivePin->Disconnect();
        freeMediaType(chosen);
        return E_OUTOFMEMORY;
    }

    ALLOCATOR_PROPERTIES req{}, actual{};
    req.cBuffers = 2;
    req.cbBuffer = static_cast<long>(frameByteSize(chosenMode.width, chosenMode.height, chosenMode.fmt));
    req.cbAlign = 16;
    req.cbPrefix = 0;
    alloc->SetProperties(&req, &actual);
    memIn->NotifyAllocator(alloc, FALSE);

    freeMediaType(mt_);
    mt_ = chosen;
    mode_ = chosenMode;
    bottomUp_ = chosenBu;
    connectedPin_ = pReceivePin;
    connectedPin_->AddRef();
    memInput_ = memIn;
    allocator_ = alloc;
    return S_OK;
}

HRESULT STDMETHODCALLTYPE TwinlaneCamPin::Disconnect() {
    stopStreaming();
    std::lock_guard<std::mutex> lk(mu_);
    if (!connectedPin_) return S_FALSE;
    if (allocator_) { allocator_->Decommit(); allocator_->Release(); allocator_ = nullptr; }
    if (memInput_) { memInput_->Release(); memInput_ = nullptr; }
    connectedPin_->Release();
    connectedPin_ = nullptr;
    return S_OK;
}

HRESULT STDMETHODCALLTYPE TwinlaneCamPin::ConnectedTo(IPin **pPin) {
    if (!pPin) return E_POINTER;
    std::lock_guard<std::mutex> lk(mu_);
    *pPin = connectedPin_;
    if (connectedPin_) {
        connectedPin_->AddRef();
        return S_OK;
    }
    return VFW_E_NOT_CONNECTED;
}

HRESULT STDMETHODCALLTYPE TwinlaneCamPin::ConnectionMediaType(AM_MEDIA_TYPE *pmt) {
    if (!pmt) return E_POINTER;
    std::lock_guard<std::mutex> lk(mu_);
    if (!connectedPin_) return VFW_E_NOT_CONNECTED;
    return copyMediaType(*pmt, mt_) ? S_OK : E_OUTOFMEMORY;
}

HRESULT STDMETHODCALLTYPE TwinlaneCamPin::QueryPinInfo(PIN_INFO *pInfo) {
    if (!pInfo) return E_POINTER;
    pInfo->pFilter = filter_;
    if (filter_) filter_->AddRef();
    pInfo->dir = PINDIR_OUTPUT;
    wcsncpy(pInfo->achName, kPinName, MAX_PIN_NAME - 1);
    pInfo->achName[MAX_PIN_NAME - 1] = L'\0';
    return S_OK;
}

HRESULT STDMETHODCALLTYPE TwinlaneCamPin::QueryId(LPWSTR *Id) {
    if (!Id) return E_POINTER;
    size_t bytes = (std::wcslen(kPinName) + 1) * sizeof(wchar_t);
    *Id = static_cast<LPWSTR>(CoTaskMemAlloc(bytes));
    if (!*Id) return E_OUTOFMEMORY;
    std::memcpy(*Id, kPinName, bytes);
    return S_OK;
}

HRESULT STDMETHODCALLTYPE TwinlaneCamPin::SetFormat(AM_MEDIA_TYPE *pmt) {
    if (!pmt) return E_POINTER;
    std::lock_guard<std::mutex> lk(mu_);
    if (connectedPin_) return VFW_E_ALREADY_CONNECTED;
    VideoMode m{};
    bool bu = false;
    if (!parseMediaType(pmt, m, bu)) return VFW_E_INVALIDMEDIATYPE;
    AM_MEDIA_TYPE copy{};
    if (!copyMediaType(copy, *pmt)) return E_OUTOFMEMORY;
    freeMediaType(mt_);
    mt_ = copy;
    mode_ = m;
    bottomUp_ = bu;
    hasCustomFormat_ = true;
    return S_OK;
}

HRESULT STDMETHODCALLTYPE TwinlaneCamPin::GetFormat(AM_MEDIA_TYPE **ppmt) {
    if (!ppmt) return E_POINTER;
    std::lock_guard<std::mutex> lk(mu_);
    auto *mt = static_cast<AM_MEDIA_TYPE *>(CoTaskMemAlloc(sizeof(AM_MEDIA_TYPE)));
    if (!mt) return E_OUTOFMEMORY;
    if (!copyMediaType(*mt, mt_)) {
        CoTaskMemFree(mt);
        return E_OUTOFMEMORY;
    }
    *ppmt = mt;
    return S_OK;
}

HRESULT STDMETHODCALLTYPE TwinlaneCamPin::GetStreamCaps(int iIndex, AM_MEDIA_TYPE **ppmt, BYTE *pSCC) {
    if (!ppmt || !pSCC) return E_POINTER;
    if (iIndex < 0 || iIndex >= kModeCount) return S_FALSE;

    const VideoMode &m = kModes[iIndex];
    auto *mt = static_cast<AM_MEDIA_TYPE *>(CoTaskMemAlloc(sizeof(AM_MEDIA_TYPE)));
    if (!mt) return E_OUTOFMEMORY;
    if (!fillMediaType(*mt, m)) {
        CoTaskMemFree(mt);
        return E_OUTOFMEMORY;
    }
    *ppmt = mt;

    auto *scc = reinterpret_cast<VIDEO_STREAM_CONFIG_CAPS *>(pSCC);
    std::memset(scc, 0, sizeof(VIDEO_STREAM_CONFIG_CAPS));
    scc->guid = FORMAT_VideoInfo;
    scc->VideoStandard = AnalogVideo_None;
    scc->InputSize = {static_cast<LONG>(m.width), static_cast<LONG>(m.height)};
    scc->MinCroppingSize = scc->InputSize;
    scc->MaxCroppingSize = scc->InputSize;
    scc->CropGranularityX = 1;
    scc->CropGranularityY = 1;
    scc->MinOutputSize = {640, 360};
    scc->MaxOutputSize = {1920, 1080};
    scc->OutputGranularityX = 2;
    scc->OutputGranularityY = 2;
    scc->MinFrameInterval = 10000000LL / 60;
    scc->MaxFrameInterval = 10000000LL / 15;
    scc->MinBitsPerSecond = 1280 * 720 * 12 * 15;
    scc->MaxBitsPerSecond = 1920 * 1080 * 12 * 60;
    return S_OK;
}

HRESULT STDMETHODCALLTYPE TwinlaneCamPin::Get(REFGUID guidPropSet, DWORD dwPropID, LPVOID, DWORD, LPVOID pPropData, DWORD cbPropData, DWORD *pcbReturned) {
    if (guidPropSet != AMPROPSETID_Pin || dwPropID != AMPROPERTY_PIN_CATEGORY) return E_PROP_ID_UNSUPPORTED;
    if (pcbReturned) *pcbReturned = sizeof(GUID);
    if (!pPropData) return S_OK;
    if (cbPropData < sizeof(GUID)) return E_UNEXPECTED;
    *reinterpret_cast<GUID *>(pPropData) = PIN_CATEGORY_CAPTURE;
    return S_OK;
}

HRESULT STDMETHODCALLTYPE TwinlaneCamPin::QuerySupported(REFGUID guidPropSet, DWORD dwPropID, DWORD *pTypeSupport) {
    if (guidPropSet != AMPROPSETID_Pin || dwPropID != AMPROPERTY_PIN_CATEGORY) return E_PROP_ID_UNSUPPORTED;
    if (pTypeSupport) *pTypeSupport = KSPROPERTY_SUPPORT_GET;
    return S_OK;
}

void TwinlaneCamPin::startStreaming() {
    if (streaming_.exchange(true)) return;
    {
        std::lock_guard<std::mutex> lk(mu_);
        if (allocator_) allocator_->Commit();
    }
    receiver_.start();
    deliveryThread_ = std::thread([this] { deliveryLoop(); });
}

void TwinlaneCamPin::stopStreaming() {
    if (!streaming_.exchange(false)) return;
    {
        std::lock_guard<std::mutex> lk(mu_);
        if (allocator_) allocator_->Decommit();
    }
    receiver_.stop();
    if (deliveryThread_.joinable()) deliveryThread_.join();
}

/// Ce thread vit dans Discord ou un navigateur : une exception y fermerait l'application hôte.
void TwinlaneCamPin::deliveryLoop() {
    const HRESULT co = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    REFERENCE_TIME curPts = 0; // conservé en cas de reprise : les temps ne reviennent jamais en arrière
    while (streaming_.load()) {
        try {
            deliverFrames(curPts);
        } catch (const std::exception &ex) {
            camLog("delivery thread error: %s", ex.what());
        } catch (...) {
            camLog("delivery thread error");
        }
        for (int i = 0; i < 10 && streaming_.load(); ++i) Sleep(50);
    }
    if (SUCCEEDED(co)) CoUninitialize();
}

void TwinlaneCamPin::deliverFrames(REFERENCE_TIME &curPts) {
    VideoMode mode{};
    bool bottomUp = false;
    struct Refs {
        IMemInputPin *memIn = nullptr;
        IMemAllocator *alloc = nullptr;
        ~Refs() {
            if (memIn) memIn->Release();
            if (alloc) alloc->Release();
        }
    } refs;
    IMemInputPin *&memIn = refs.memIn;
    IMemAllocator *&alloc = refs.alloc;
    {
        std::lock_guard<std::mutex> lk(mu_);
        mode = mode_;
        bottomUp = bottomUp_;
        memIn = memInput_;
        alloc = allocator_;
        if (memIn) memIn->AddRef();
        if (alloc) alloc->AddRef();
    }
    if (!memIn || !alloc) return;

    std::vector<uint8_t> offlineNv12;
    buildOfflineCardNv12(mode.width, mode.height, offlineNv12);

    std::vector<uint8_t> liveNv12;
    uint32_t liveW = 0, liveH = 0;
    uint64_t liveSeq = 0;
    uint32_t sampleBytes = frameByteSize(mode.width, mode.height, mode.fmt);
    REFERENCE_TIME frameDur = 10000000LL / std::max(15u, mode.fps);

    auto nextTick = std::chrono::steady_clock::now();

    while (streaming_.load()) {
        IMediaSample *sample = nullptr;
        HRESULT hr = alloc->GetBuffer(&sample, nullptr, nullptr, 0);
        if (FAILED(hr) || !sample) {
            std::this_thread::sleep_for(std::chrono::milliseconds(10));
            continue;
        }

        BYTE *dst = nullptr;
        bool hasLive = false;
        if (SUCCEEDED(sample->GetPointer(&dst)) && dst && sample->GetSize() >= static_cast<long>(sampleBytes)) {
            hasLive = receiver_.copyLatestFrame(liveNv12, liveW, liveH, liveSeq);
            if (hasLive) {
                writeNv12ToSample(liveNv12.data(), liveW, liveH, dst, mode.width, mode.height, mode.fmt, bottomUp);
            } else {
                writeNv12ToSample(offlineNv12.data(), mode.width, mode.height, dst, mode.width, mode.height, mode.fmt, bottomUp);
            }
            sample->SetActualDataLength(static_cast<long>(sampleBytes));
            sample->SetSyncPoint(TRUE);
            sample->SetPreroll(FALSE);
            sample->SetDiscontinuity(FALSE);
            REFERENCE_TIME tStart = curPts;
            REFERENCE_TIME tStop = curPts + frameDur;
            sample->SetTime(&tStart, &tStop);
            curPts = tStop;

            hr = memIn->Receive(sample);
            sample->Release();
            if (FAILED(hr)) {
                std::this_thread::sleep_for(std::chrono::milliseconds(16));
            }
        } else {
            sample->Release();
        }

        // Cadence normale (fps négocié en direct, 15 fps hors ligne pour garder 0 % CPU).
        auto stepUs = hasLive
                          ? (1000000LL / std::max(15u, mode.fps))
                          : (1000000LL / 15LL);
        nextTick += std::chrono::microseconds(stepUs);
        auto now = std::chrono::steady_clock::now();
        if (nextTick > now) {
            std::this_thread::sleep_until(nextTick);
        } else if (now - nextTick > std::chrono::milliseconds(100)) {
            nextTick = now;
        }
    }
}

// ---------------------------------------------------------------------------
// IClassFactory + Exports COM (DllRegisterServer / DllUnregisterServer)
// ---------------------------------------------------------------------------

class TwinlaneCamFactory final : public IClassFactory {
public:
    TwinlaneCamFactory() { g_dllRefCount++; }
    ~TwinlaneCamFactory() { g_dllRefCount--; }

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void **ppv) override {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IClassFactory) {
            *ppv = static_cast<IClassFactory *>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return static_cast<ULONG>(++refs_); }
    ULONG STDMETHODCALLTYPE Release() override {
        ULONG r = static_cast<ULONG>(--refs_);
        if (r == 0) delete this;
        return r;
    }

    HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown *pUnkOuter, REFIID riid, void **ppv) override {
        if (!ppv) return E_POINTER;
        if (pUnkOuter) return CLASS_E_NOAGGREGATION;
        auto *filter = new TwinlaneCamFilter();
        HRESULT hr = filter->QueryInterface(riid, ppv);
        filter->Release();
        return hr;
    }
    HRESULT STDMETHODCALLTYPE LockServer(BOOL fLock) override {
        if (fLock) g_dllRefCount++;
        else g_dllRefCount--;
        return S_OK;
    }

private:
    std::atomic<long> refs_{1};
};

HRESULT registerComServer(bool reg) {
    std::wstring clsidKey = std::wstring(L"CLSID\\") + kClsidStr;
    if (!reg) {
        RegDeleteTreeW(HKEY_CLASSES_ROOT, clsidKey.c_str());
        return S_OK;
    }

    wchar_t dllPath[MAX_PATH]{};
    if (GetModuleFileNameW(g_hModule, dllPath, MAX_PATH) == 0) return E_FAIL;

    HKEY hKey = nullptr;
    if (RegCreateKeyExW(HKEY_CLASSES_ROOT, clsidKey.c_str(), 0, nullptr, 0, KEY_WRITE, nullptr, &hKey, nullptr) != ERROR_SUCCESS)
        return E_ACCESSDENIED;
    RegSetValueExW(hKey, nullptr, 0, REG_SZ, reinterpret_cast<const BYTE *>(kFilterName),
                   static_cast<DWORD>((std::wcslen(kFilterName) + 1) * sizeof(wchar_t)));

    HKEY hInproc = nullptr;
    if (RegCreateKeyExW(hKey, L"InprocServer32", 0, nullptr, 0, KEY_WRITE, nullptr, &hInproc, nullptr) == ERROR_SUCCESS) {
        RegSetValueExW(hInproc, nullptr, 0, REG_SZ, reinterpret_cast<const BYTE *>(dllPath),
                       static_cast<DWORD>((std::wcslen(dllPath) + 1) * sizeof(wchar_t)));
        const wchar_t *tm = L"Both";
        RegSetValueExW(hInproc, L"ThreadingModel", 0, REG_SZ, reinterpret_cast<const BYTE *>(tm),
                       static_cast<DWORD>((std::wcslen(tm) + 1) * sizeof(wchar_t)));
        RegCloseKey(hInproc);
    }
    RegCloseKey(hKey);
    return S_OK;
}

} // namespace

extern "C" {

BOOL WINAPI DllMain(HINSTANCE hInst, DWORD reason, LPVOID) {
    if (reason == DLL_PROCESS_ATTACH) {
        g_hModule = hInst;
        DisableThreadLibraryCalls(hInst);
    }
    return TRUE;
}

STDAPI DllCanUnloadNow(void) {
    return g_dllRefCount.load() == 0 ? S_OK : S_FALSE;
}

STDAPI DllGetClassObject(REFCLSID rclsid, REFIID riid, LPVOID *ppv) {
    if (!ppv) return E_POINTER;
    if (rclsid != CLSID_TwinlaneCamera) return CLASS_E_CLASSNOTAVAILABLE;
    auto *factory = new TwinlaneCamFactory();
    HRESULT hr = factory->QueryInterface(riid, ppv);
    factory->Release();
    return hr;
}

STDAPI DllRegisterServer(void) {
    HRESULT hr = registerComServer(true);
    if (FAILED(hr)) return hr;

    bool needUninit = SUCCEEDED(CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED));
    IFilterMapper2 *fm = nullptr;
    hr = CoCreateInstance(CLSID_FilterMapper2, nullptr, CLSCTX_INPROC_SERVER,
                          IID_IFilterMapper2, reinterpret_cast<void **>(&fm));
    if (SUCCEEDED(hr) && fm) {
        REGPINTYPES pinTypes[] = {
            {&MEDIATYPE_Video, &MEDIASUBTYPE_NV12},
            {&MEDIATYPE_Video, &MEDIASUBTYPE_YUY2},
            {&MEDIATYPE_Video, &MEDIASUBTYPE_RGB32},
        };
        REGFILTERPINS2 pin{};
        pin.dwFlags = REG_PINFLAG_B_OUTPUT;
        pin.cInstances = 1;
        pin.nMediaTypes = 3;
        pin.lpMediaType = pinTypes;
        pin.clsPinCategory = &PIN_CATEGORY_CAPTURE;

        REGFILTER2 rf2{};
        rf2.dwVersion = 2;
        rf2.dwMerit = MERIT_DO_NOT_USE;
        rf2.cPins2 = 1;
        rf2.rgPins2 = &pin;

        IMoniker *moniker = nullptr;
        hr = fm->RegisterFilter(CLSID_TwinlaneCamera, kFilterName, &moniker,
                                &CLSID_VideoInputDeviceCategory, kFilterName, &rf2);
        if (moniker) moniker->Release();
        fm->Release();
    }
    if (needUninit) CoUninitialize();
    return hr;
}

STDAPI DllUnregisterServer(void) {
    bool needUninit = SUCCEEDED(CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED));
    IFilterMapper2 *fm = nullptr;
    if (SUCCEEDED(CoCreateInstance(CLSID_FilterMapper2, nullptr, CLSCTX_INPROC_SERVER,
                                   IID_IFilterMapper2, reinterpret_cast<void **>(&fm))) && fm) {
        fm->UnregisterFilter(&CLSID_VideoInputDeviceCategory, kFilterName, CLSID_TwinlaneCamera);
        fm->Release();
    }
    if (needUninit) CoUninitialize();
    registerComServer(false);
    return S_OK;
}

} // extern "C"
