#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3d11.h>
#include <chrono>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <unordered_map>
#include <vector>

#include "include/nvEncodeAPI.h"

namespace {

typedef NVENCSTATUS(NVENCAPI *PNvEncodeAPICreateInstance)(NV_ENCODE_API_FUNCTION_LIST *);
typedef NVENCSTATUS(NVENCAPI *PNvEncodeAPIGetMaxSupportedVersion)(uint32_t *);

struct NvencSession {
    HMODULE dll = nullptr;
    NV_ENCODE_API_FUNCTION_LIST fn{};
    void *encoder = nullptr;
    NV_ENC_OUTPUT_PTR bitstream = nullptr;
    std::unordered_map<void *, NV_ENC_REGISTERED_PTR> registered;
    uint32_t width = 0;
    uint32_t height = 0;
    uint32_t fps = 60;
    int codec = 1; // 1=H264, 2=HEVC, 3=AV1
    uint64_t frameIdx = 0;
    bool intraRefreshActive = false;
    NV_ENC_CONFIG cfg{};              // conservés pour changer le débit en direct
    NV_ENC_INITIALIZE_PARAMS init{};
    char lastError[256] = {};

    void setError(const char *msg, NVENCSTATUS st = NV_ENC_SUCCESS) {
        if (st != NV_ENC_SUCCESS)
            std::snprintf(lastError, sizeof(lastError), "%s (NVENCSTATUS=%d)", msg, static_cast<int>(st));
        else
            std::snprintf(lastError, sizeof(lastError), "%s", msg);
    }

    ~NvencSession() {
        if (encoder && fn.nvEncDestroyEncoder) {
            NV_ENC_PIC_PARAMS eos{};
            eos.version = NV_ENC_PIC_PARAMS_VER;
            eos.encodePicFlags = NV_ENC_PIC_FLAG_EOS;
            fn.nvEncEncodePicture(encoder, &eos);

            for (auto &kv : registered) {
                if (kv.second) fn.nvEncUnregisterResource(encoder, kv.second);
            }
            registered.clear();

            if (bitstream) {
                fn.nvEncDestroyBitstreamBuffer(encoder, bitstream);
                bitstream = nullptr;
            }
            fn.nvEncDestroyEncoder(encoder);
            encoder = nullptr;
        }
        if (dll) {
            FreeLibrary(dll);
            dll = nullptr;
        }
    }
};

static bool guidEquals(const GUID &a, const GUID &b) {
    return std::memcmp(&a, &b, sizeof(GUID)) == 0;
}

static bool codecSupported(NvencSession *s, const GUID &codecGuid) {
    uint32_t count = 0;
    if (s->fn.nvEncGetEncodeGUIDCount(s->encoder, &count) != NV_ENC_SUCCESS || count == 0)
        return false;
    std::vector<GUID> guids(count);
    uint32_t actual = 0;
    if (s->fn.nvEncGetEncodeGUIDs(s->encoder, guids.data(), count, &actual) != NV_ENC_SUCCESS)
        return false;
    for (uint32_t i = 0; i < actual; ++i) {
        if (guidEquals(guids[i], codecGuid)) return true;
    }
    return false;
}

static int getCap(NvencSession *s, const GUID &codecGuid, NV_ENC_CAPS cap) {
    NV_ENC_CAPS_PARAM p{};
    p.version = NV_ENC_CAPS_PARAM_VER;
    p.capsToQuery = cap;
    int val = 0;
    if (s->fn.nvEncGetEncodeCaps(s->encoder, codecGuid, &p, &val) == NV_ENC_SUCCESS)
        return val;
    return 0;
}

} // namespace

extern "C" {

__declspec(dllexport) void *fl_nvenc_create(
    void *d3d11Device,
    uint32_t width,
    uint32_t height,
    uint32_t fps,
    uint32_t bitrateBps,
    int codec,
    int enableIntraRefresh,
    char *errOut,
    int errCap)
{
    auto writeErr = [&](const char *msg) {
        if (errOut && errCap > 0) {
            std::snprintf(errOut, static_cast<size_t>(errCap), "%s", msg ? msg : "");
        }
    };

    if (!d3d11Device || width < 64 || height < 64 || fps < 1) {
        writeErr("Paramètres NVENC invalides.");
        return nullptr;
    }

    auto *s = new NvencSession();
    s->width = width;
    s->height = height;
    s->fps = fps;
    s->codec = codec;

    s->dll = LoadLibraryA("nvEncodeAPI64.dll");
    if (!s->dll) {
        writeErr("nvEncodeAPI64.dll introuvable (GPU non NVIDIA).");
        delete s;
        return nullptr;
    }

    auto getMaxVer = reinterpret_cast<PNvEncodeAPIGetMaxSupportedVersion>(
        GetProcAddress(s->dll, "NvEncodeAPIGetMaxSupportedVersion"));
    auto createInst = reinterpret_cast<PNvEncodeAPICreateInstance>(
        GetProcAddress(s->dll, "NvEncodeAPICreateInstance"));
    if (!createInst) {
        writeErr("NvEncodeAPICreateInstance introuvable.");
        delete s;
        return nullptr;
    }

    if (getMaxVer) {
        uint32_t driverVer = 0;
        if (getMaxVer(&driverVer) == NV_ENC_SUCCESS) {
            uint32_t required = (NVENCAPI_MAJOR_VERSION << 4) | NVENCAPI_MINOR_VERSION;
            if (driverVer < required) {
                char buf[128];
                std::snprintf(buf, sizeof(buf), "Pilote NVIDIA trop ancien (NVENC %u.%u < %u.%u).",
                              driverVer >> 4, driverVer & 0xF, NVENCAPI_MAJOR_VERSION, NVENCAPI_MINOR_VERSION);
                writeErr(buf);
                delete s;
                return nullptr;
            }
        }
    }

    s->fn.version = NV_ENCODE_API_FUNCTION_LIST_VER;
    NVENCSTATUS st = createInst(&s->fn);
    if (st != NV_ENC_SUCCESS) {
        s->setError("NvEncodeAPICreateInstance a échoué", st);
        writeErr(s->lastError);
        delete s;
        return nullptr;
    }

    NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS openParams{};
    openParams.version = NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS_VER;
    openParams.deviceType = NV_ENC_DEVICE_TYPE_DIRECTX;
    openParams.device = d3d11Device;
    openParams.apiVersion = NVENCAPI_VERSION;

    st = s->fn.nvEncOpenEncodeSessionEx(&openParams, &s->encoder);
    if (st != NV_ENC_SUCCESS || !s->encoder) {
        s->setError("nvEncOpenEncodeSessionEx a échoué", st);
        writeErr(s->lastError);
        delete s;
        return nullptr;
    }

    GUID codecGuid = (codec == 3) ? NV_ENC_CODEC_AV1_GUID
                   : (codec == 2) ? NV_ENC_CODEC_HEVC_GUID
                                  : NV_ENC_CODEC_H264_GUID;

    if (!codecSupported(s, codecGuid)) {
        writeErr(codec == 3 ? "AV1 NVENC non supporté sur ce GPU (RTX 4000+ requis)."
                            : "Codec NVENC non supporté sur ce GPU.");
        delete s;
        return nullptr;
    }

    NV_ENC_PRESET_CONFIG presetCfg{};
    presetCfg.version = NV_ENC_PRESET_CONFIG_VER;
    presetCfg.presetCfg.version = NV_ENC_CONFIG_VER;
    st = s->fn.nvEncGetEncodePresetConfigEx(
        s->encoder, codecGuid, NV_ENC_PRESET_P1_GUID, NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY, &presetCfg);
    if (st != NV_ENC_SUCCESS) {
        s->setError("nvEncGetEncodePresetConfigEx a échoué", st);
        writeErr(s->lastError);
        delete s;
        return nullptr;
    }

    NV_ENC_CONFIG &cfg = s->cfg;
    cfg = presetCfg.presetCfg;
    cfg.version = NV_ENC_CONFIG_VER;
    cfg.frameIntervalP = 1; // Zéro B-frame (latence minimale)

    bool useIntra = enableIntraRefresh && getCap(s, codecGuid, NV_ENC_CAPS_SUPPORT_INTRA_REFRESH) != 0;
    s->intraRefreshActive = useIntra;
    cfg.gopLength = useIntra ? NVENC_INFINITE_GOPLENGTH : (fps * 2);

    cfg.rcParams.version = NV_ENC_RC_PARAMS_VER;
    cfg.rcParams.rateControlMode = NV_ENC_PARAMS_RC_CBR;
    cfg.rcParams.multiPass = NV_ENC_MULTI_PASS_DISABLED; // 1 seule passe : divise par ~2 le temps d'encodage GPU
    cfg.rcParams.averageBitRate = bitrateBps;
    cfg.rcParams.maxBitRate = bitrateBps;
    cfg.rcParams.vbvBufferSize = bitrateBps / fps; // Tampon VBV d'1 seule image = zéro burst réseau
    cfg.rcParams.vbvInitialDelay = cfg.rcParams.vbvBufferSize;
    cfg.rcParams.lowDelayKeyFrameScale = 1;
    cfg.rcParams.zeroReorderDelay = 1;
    cfg.rcParams.enableLookahead = 0;
    cfg.rcParams.enableAQ = 0;
    cfg.rcParams.enableTemporalAQ = 0;

    if (codec == 1) { // H.264
        auto &h = cfg.encodeCodecConfig.h264Config;
        h.chromaFormatIDC = 1;
        h.repeatSPSPPS = 1;
        h.disableSPSPPS = 0;
        h.outputAUD = 0;
        h.idrPeriod = cfg.gopLength;
        h.maxNumRefFrames = 1;
        h.h264VUIParameters.videoSignalTypePresentFlag = 1;
        h.h264VUIParameters.videoFullRangeFlag = 0;
        h.h264VUIParameters.colourDescriptionPresentFlag = 1;
        h.h264VUIParameters.colourPrimaries = NV_ENC_VUI_COLOR_PRIMARIES_BT709;
        h.h264VUIParameters.transferCharacteristics = NV_ENC_VUI_TRANSFER_CHARACTERISTIC_BT709;
        h.h264VUIParameters.colourMatrix = NV_ENC_VUI_MATRIX_COEFFS_BT709;
        if (useIntra) {
            h.enableIntraRefresh = 1;
            h.intraRefreshPeriod = fps * 2;
            h.intraRefreshCnt = 15;
        }
    } else if (codec == 2) { // HEVC
        auto &h = cfg.encodeCodecConfig.hevcConfig;
        h.chromaFormatIDC = 1;
        h.repeatSPSPPS = 1;
        h.disableSPSPPS = 0;
        h.outputAUD = 0;
        h.idrPeriod = cfg.gopLength;
        h.maxNumRefFramesInDPB = 1;
        h.hevcVUIParameters.videoSignalTypePresentFlag = 1;
        h.hevcVUIParameters.videoFullRangeFlag = 0;
        h.hevcVUIParameters.colourDescriptionPresentFlag = 1;
        h.hevcVUIParameters.colourPrimaries = NV_ENC_VUI_COLOR_PRIMARIES_BT709;
        h.hevcVUIParameters.transferCharacteristics = NV_ENC_VUI_TRANSFER_CHARACTERISTIC_BT709;
        h.hevcVUIParameters.colourMatrix = NV_ENC_VUI_MATRIX_COEFFS_BT709;
        if (useIntra) {
            h.enableIntraRefresh = 1;
            h.intraRefreshPeriod = fps * 2;
            h.intraRefreshCnt = 15;
        }
    } else if (codec == 3) { // AV1
        auto &a = cfg.encodeCodecConfig.av1Config;
        a.chromaFormatIDC = 1;
        a.repeatSeqHdr = 1;
        a.idrPeriod = cfg.gopLength;
        a.colorPrimaries = NV_ENC_VUI_COLOR_PRIMARIES_BT709;
        a.transferCharacteristics = NV_ENC_VUI_TRANSFER_CHARACTERISTIC_BT709;
        a.matrixCoefficients = NV_ENC_VUI_MATRIX_COEFFS_BT709;
        a.colorRange = 0;
        if (useIntra) {
            a.enableIntraRefresh = 1;
            a.intraRefreshPeriod = fps * 2;
            a.intraRefreshCnt = 15;
        }
    }

    NV_ENC_INITIALIZE_PARAMS &initParams = s->init;
    initParams.version = NV_ENC_INITIALIZE_PARAMS_VER;
    initParams.encodeGUID = codecGuid;
    initParams.presetGUID = NV_ENC_PRESET_P1_GUID;
    initParams.tuningInfo = NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY;
    initParams.encodeWidth = width;
    initParams.encodeHeight = height;
    initParams.darWidth = width;
    initParams.darHeight = height;
    initParams.frameRateNum = fps;
    initParams.frameRateDen = 1;
    initParams.enablePTD = 1;
    initParams.enableEncodeAsync = 0; // Synchrone : zéro latence de changement de thread
    initParams.encodeConfig = &cfg;

    st = s->fn.nvEncInitializeEncoder(s->encoder, &initParams);
    if (st != NV_ENC_SUCCESS) {
        s->setError("nvEncInitializeEncoder a échoué", st);
        writeErr(s->lastError);
        delete s;
        return nullptr;
    }

    NV_ENC_CREATE_BITSTREAM_BUFFER bsParams{};
    bsParams.version = NV_ENC_CREATE_BITSTREAM_BUFFER_VER;
    st = s->fn.nvEncCreateBitstreamBuffer(s->encoder, &bsParams);
    if (st != NV_ENC_SUCCESS || !bsParams.bitstreamBuffer) {
        s->setError("nvEncCreateBitstreamBuffer a échoué", st);
        writeErr(s->lastError);
        delete s;
        return nullptr;
    }
    s->bitstream = bsParams.bitstreamBuffer;
    return s;
}

__declspec(dllexport) int fl_nvenc_has_intra_refresh(void *handle) {
    auto *s = static_cast<NvencSession *>(handle);
    return (s && s->intraRefreshActive) ? 1 : 0;
}

/// Change le débit sans recréer l'encodeur ni produire d'image clé. Retourne 0 si le pilote accepte.
__declspec(dllexport) int fl_nvenc_set_bitrate(void *handle, uint32_t bitrateBps) {
    auto *s = static_cast<NvencSession *>(handle);
    if (!s || !s->encoder || !s->fn.nvEncReconfigureEncoder || bitrateBps == 0) return -1;

    const NV_ENC_RC_PARAMS previous = s->cfg.rcParams;
    s->cfg.rcParams.averageBitRate = bitrateBps;
    s->cfg.rcParams.maxBitRate = bitrateBps;
    s->cfg.rcParams.vbvBufferSize = bitrateBps / s->fps;
    s->cfg.rcParams.vbvInitialDelay = s->cfg.rcParams.vbvBufferSize;

    NV_ENC_RECONFIGURE_PARAMS rp{};
    rp.version = NV_ENC_RECONFIGURE_PARAMS_VER;
    rp.reInitEncodeParams = s->init;
    rp.reInitEncodeParams.encodeConfig = &s->cfg;
    rp.resetEncoder = 0;
    rp.forceIDR = 0;
    NVENCSTATUS st = s->fn.nvEncReconfigureEncoder(s->encoder, &rp);
    if (st != NV_ENC_SUCCESS) {
        s->cfg.rcParams = previous;
        return static_cast<int>(st);
    }
    return 0;
}

__declspec(dllexport) int fl_nvenc_encode(
    void *handle,
    void *d3d11Texture,
    int64_t timestampUs,
    int forceIdr,
    uint8_t *outBuf,
    uint32_t outCap,
    uint32_t *outSize,
    int *outIsKey,
    int *outEncodeUs)
{
    auto *s = static_cast<NvencSession *>(handle);
    if (!s || !d3d11Texture || !outBuf || !outSize) return -1;
    *outSize = 0;
    if (outIsKey) *outIsKey = 0;
    if (outEncodeUs) *outEncodeUs = 0;

    auto t0 = std::chrono::steady_clock::now();

    // Enregistrement de la texture NV12 en cache (1 seule fois par texture de l'anneau VRAM).
    NV_ENC_REGISTERED_PTR regPtr = nullptr;
    auto it = s->registered.find(d3d11Texture);
    if (it != s->registered.end()) {
        regPtr = it->second;
    } else {
        NV_ENC_REGISTER_RESOURCE reg{};
        reg.version = NV_ENC_REGISTER_RESOURCE_VER;
        reg.resourceType = NV_ENC_INPUT_RESOURCE_TYPE_DIRECTX;
        reg.resourceToRegister = d3d11Texture;
        reg.width = s->width;
        reg.height = s->height;
        reg.bufferFormat = NV_ENC_BUFFER_FORMAT_NV12;
        reg.bufferUsage = NV_ENC_INPUT_IMAGE;
        NVENCSTATUS st = s->fn.nvEncRegisterResource(s->encoder, &reg);
        if (st != NV_ENC_SUCCESS || !reg.registeredResource) return -2;
        regPtr = reg.registeredResource;
        s->registered[d3d11Texture] = regPtr;
    }

    NV_ENC_MAP_INPUT_RESOURCE map{};
    map.version = NV_ENC_MAP_INPUT_RESOURCE_VER;
    map.registeredResource = regPtr;
    NVENCSTATUS st = s->fn.nvEncMapInputResource(s->encoder, &map);
    if (st != NV_ENC_SUCCESS) return -3;

    NV_ENC_PIC_PARAMS pic{};
    pic.version = NV_ENC_PIC_PARAMS_VER;
    pic.inputWidth = s->width;
    pic.inputHeight = s->height;
    pic.inputPitch = s->width;
    pic.inputBuffer = map.mappedResource;
    pic.outputBitstream = s->bitstream;
    pic.bufferFmt = map.mappedBufferFmt;
    pic.pictureStruct = NV_ENC_PIC_STRUCT_FRAME;
    pic.inputTimeStamp = static_cast<uint64_t>(timestampUs);
    pic.frameIdx = static_cast<uint32_t>(s->frameIdx++);

    if (forceIdr || pic.frameIdx == 0) {
        pic.encodePicFlags = NV_ENC_PIC_FLAG_FORCEIDR | NV_ENC_PIC_FLAG_OUTPUT_SPSPPS;
    }

    st = s->fn.nvEncEncodePicture(s->encoder, &pic);
    if (st != NV_ENC_SUCCESS) {
        s->fn.nvEncUnmapInputResource(s->encoder, map.mappedResource);
        return -4;
    }

    NV_ENC_LOCK_BITSTREAM lock{};
    lock.version = NV_ENC_LOCK_BITSTREAM_VER;
    lock.outputBitstream = s->bitstream;
    st = s->fn.nvEncLockBitstream(s->encoder, &lock);
    if (st != NV_ENC_SUCCESS) {
        s->fn.nvEncUnmapInputResource(s->encoder, map.mappedResource);
        return -5;
    }

    int rc = 0;
    if (lock.bitstreamSizeInBytes <= outCap && lock.bitstreamBufferPtr) {
        std::memcpy(outBuf, lock.bitstreamBufferPtr, lock.bitstreamSizeInBytes);
        *outSize = lock.bitstreamSizeInBytes;
        if (outIsKey) {
            *outIsKey = (lock.pictureType == NV_ENC_PIC_TYPE_IDR || lock.pictureType == NV_ENC_PIC_TYPE_I) ? 1 : 0;
        }
    } else {
        *outSize = lock.bitstreamSizeInBytes;
        rc = -6; // Tampon trop petit
    }

    s->fn.nvEncUnlockBitstream(s->encoder, s->bitstream);
    s->fn.nvEncUnmapInputResource(s->encoder, map.mappedResource);

    auto t1 = std::chrono::steady_clock::now();
    if (outEncodeUs) {
        *outEncodeUs = static_cast<int>(std::chrono::duration_cast<std::chrono::microseconds>(t1 - t0).count());
    }
    return rc;
}

__declspec(dllexport) void fl_nvenc_destroy(void *handle) {
    delete static_cast<NvencSession *>(handle);
}

} // extern "C"
