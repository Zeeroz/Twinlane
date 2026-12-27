#define WIN32_LEAN_AND_MEAN
#include "nv12_decoder.hpp"

#include <d3d11.h>
#include <dxgi.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mferror.h>
#include <mftransform.h>
#include <codecapi.h>
#include <algorithm>
#include <cstring>

namespace twinlane {

namespace {

constexpr GUID kClsidH264Dec = {0x62CE7E72, 0x4C71, 0x4D20, {0xB1, 0x5D, 0x45, 0x28, 0x31, 0xA8, 0x7D, 0x9D}};
constexpr GUID kMFVideoFormatNV12 = {0x3231564E, 0x0000, 0x0010, {0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71}};
constexpr GUID kMFVideoFormatH264 = {0x34363248, 0x0000, 0x0010, {0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71}};
constexpr GUID kMFVideoFormatHEVC = {0x43564548, 0x0000, 0x0010, {0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71}};
constexpr GUID kMFVideoFormatAV1  = {0x31305641, 0x0000, 0x0010, {0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71}};

constexpr GUID kMFTCategoryVideoDecoder = {0xD6C02D4B, 0x6833, 0x45B4, {0x97, 0x1A, 0x05, 0xA4, 0xB0, 0x4B, 0xAB, 0x91}};
constexpr GUID kMFAttrD3D11Aware = {0x206B4FC8, 0xFCF9, 0x4C51, {0xAF, 0xE3, 0x97, 0x64, 0x36, 0x9E, 0x33, 0xA0}};
constexpr GUID kMFAttrLowLatency = {0x9C27891A, 0xED7A, 0x40E1, {0x88, 0xE8, 0xB2, 0x27, 0x27, 0xA0, 0x24, 0xEE}};
constexpr GUID kMFAttrFrameSize = {0x1652C33D, 0xD6B2, 0x4012, {0xB8, 0x34, 0x72, 0x03, 0x08, 0x49, 0xA3, 0x7D}};
constexpr GUID kMFAttrMinDisplayAperture = {0xD7388766, 0x18FE, 0x48C6, {0xA1, 0x77, 0xEE, 0x89, 0x48, 0x67, 0xC8, 0xC4}};

constexpr GUID kIidIMFDXGIBuffer = {0xE7174CFA, 0x1C9E, 0x48B1, {0x88, 0x66, 0x62, 0x62, 0x26, 0xBF, 0xC2, 0x58}};
constexpr GUID kIidIMF2DBuffer = {0x7DC9D5F9, 0x9ED9, 0x44EC, {0x9B, 0xBF, 0x06, 0x00, 0xBB, 0x58, 0x9F, 0xBB}};

template <typename T>
void safeRelease(T *&p) {
    if (p) {
        p->Release();
        p = nullptr;
    }
}

GUID codecSubtype(FlVideoCodec c) {
    if (c == FlVideoCodec::Hevc) return kMFVideoFormatHEVC;
    if (c == FlVideoCodec::Av1) return kMFVideoFormatAV1;
    return kMFVideoFormatH264;
}

} // namespace

Nv12Decoder::Nv12Decoder() {
    if (SUCCEEDED(MFStartup(MF_VERSION, MFSTARTUP_LITE))) {
        mfStarted_ = true;
    }
    initD3D11();
}

Nv12Decoder::~Nv12Decoder() {
    reset();
    safeRelease(stagingTex_);
    safeRelease(dxgiMgr_);
    safeRelease(ctx_);
    safeRelease(device_);
    if (mfStarted_) {
        MFShutdown();
        mfStarted_ = false;
    }
}

bool Nv12Decoder::initD3D11() {
    if (device_) return true;
    D3D_FEATURE_LEVEL levels[] = {D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0};
    D3D_FEATURE_LEVEL chosen{};
    UINT flags = D3D11_CREATE_DEVICE_VIDEO_SUPPORT | D3D11_CREATE_DEVICE_BGRA_SUPPORT;
    HRESULT hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, flags,
                                   levels, 2, D3D11_SDK_VERSION, &device_, &chosen, &ctx_);
    if (FAILED(hr)) return false;

    ID3D10Multithread *mt = nullptr;
    if (SUCCEEDED(device_->QueryInterface(__uuidof(ID3D10Multithread), reinterpret_cast<void **>(&mt))) && mt) {
        mt->SetMultithreadProtected(TRUE);
        mt->Release();
    }

    if (SUCCEEDED(MFCreateDXGIDeviceManager(&resetToken_, &dxgiMgr_)) && dxgiMgr_) {
        dxgiMgr_->ResetDevice(device_, resetToken_);
    }
    return true;
}

void Nv12Decoder::releaseMft() {
    if (mft_) {
        mft_->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
        mft_->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
        mft_->Release();
        mft_ = nullptr;
    }
    activeCodec_ = static_cast<FlVideoCodec>(0);
    hwAccel_ = false;
    width_ = 0;
    height_ = 0;
}

void Nv12Decoder::reset() {
    releaseMft();
}

void Nv12Decoder::resetDevice() {
    releaseMft();
    safeRelease(stagingTex_);
    stagingW_ = stagingH_ = 0;
    safeRelease(dxgiMgr_);
    safeRelease(ctx_);
    safeRelease(device_);
}

bool Nv12Decoder::deviceLost() const {
    return device_ && device_->GetDeviceRemovedReason() != S_OK;
}

bool Nv12Decoder::ensureMft(FlVideoCodec codec) {
    if (mft_ && activeCodec_ == codec) return true;
    releaseMft();
    if (!mfStarted_) return false;
    initD3D11(); // recrée la carte graphique après resetDevice() ; sans elle, décodage logiciel

    GUID subtype = codecSubtype(codec);

    MFT_REGISTER_TYPE_INFO inInfo{MFMediaType_Video, subtype};
    MFT_REGISTER_TYPE_INFO outInfo{MFMediaType_Video, kMFVideoFormatNV12};
    IMFActivate **activates = nullptr;
    UINT32 count = 0;
    // Uniquement des MFT synchrones (inclut les décodeurs Microsoft D3D11VA H.264/HEVC/AV1).
    UINT32 flags = MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER;

    auto tryActivate = [&](IMFTransform *cand) -> bool {
        if (!cand) return false;
        bool hw = false;
        IMFAttributes *attrs = nullptr;
        if (SUCCEEDED(cand->GetAttributes(&attrs)) && attrs) {
            UINT32 isAsync = 0;
            if (SUCCEEDED(attrs->GetUINT32(MF_TRANSFORM_ASYNC, &isAsync)) && isAsync) {
                attrs->Release();
                return false;
            }
            attrs->SetUINT32(kMFAttrLowLatency, 1);
            UINT32 d3dAware = 0;
            if (dxgiMgr_ && SUCCEEDED(attrs->GetUINT32(kMFAttrD3D11Aware, &d3dAware)) && d3dAware) {
                if (SUCCEEDED(cand->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, reinterpret_cast<ULONG_PTR>(dxgiMgr_)))) {
                    hw = true;
                }
            }
            attrs->Release();
        }

        IMFMediaType *inType = nullptr;
        if (FAILED(MFCreateMediaType(&inType)) || !inType) return false;
        inType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
        inType->SetGUID(MF_MT_SUBTYPE, subtype);
        // Les extensions HEVC et AV1 du Microsoft Store refusent de s'ouvrir sans taille d'image.
        // La vraie taille est lue dans le flux, qui déclenche une renégociation si elle diffère.
        if (codec != FlVideoCodec::H264) inType->SetUINT64(kMFAttrFrameSize, (1920ull << 32) | 1080ull);
        HRESULT hr = cand->SetInputType(0, inType, 0);
        inType->Release();
        if (FAILED(hr)) return false;

        mft_ = cand;
        if (!configureOutputType()) {
            mft_ = nullptr;
            return false;
        }
        mft_->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
        mft_->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
        activeCodec_ = codec;
        hwAccel_ = hw;
        return true;
    };

    if (SUCCEEDED(MFTEnumEx(kMFTCategoryVideoDecoder, flags, &inInfo, &outInfo, &activates, &count))) {
        for (UINT32 i = 0; i < count; ++i) {
            if (!mft_) {
                IMFTransform *cand = nullptr;
                if (SUCCEEDED(activates[i]->ActivateObject(__uuidof(IMFTransform), reinterpret_cast<void **>(&cand))) && cand) {
                    if (!tryActivate(cand)) {
                        cand->Release();
                    }
                }
            }
            activates[i]->Release();
        }
        CoTaskMemFree(activates);
    }

    if (!mft_ && codec == FlVideoCodec::H264) {
        IMFTransform *cand = nullptr;
        if (SUCCEEDED(CoCreateInstance(kClsidH264Dec, nullptr, CLSCTX_INPROC_SERVER,
                                       __uuidof(IMFTransform), reinterpret_cast<void **>(&cand))) && cand) {
            if (!tryActivate(cand)) {
                cand->Release();
            }
        }
    }

    return mft_ != nullptr;
}

bool Nv12Decoder::configureOutputType() {
    if (!mft_) return false;
    for (DWORD i = 0; i < 32; ++i) {
        IMFMediaType *outType = nullptr;
        HRESULT hr = mft_->GetOutputAvailableType(0, i, &outType);
        if (FAILED(hr) || !outType) break;
        GUID sub{};
        if (SUCCEEDED(outType->GetGUID(MF_MT_SUBTYPE, &sub)) && sub == kMFVideoFormatNV12) {
            hr = mft_->SetOutputType(0, outType, 0);
            outType->Release();
            if (SUCCEEDED(hr)) {
                readOutputDimensions();
                return true;
            }
            continue;
        }
        outType->Release();
    }
    return false;
}

bool Nv12Decoder::readOutputDimensions() {
    if (!mft_) return false;
    IMFMediaType *cur = nullptr;
    if (FAILED(mft_->GetOutputCurrentType(0, &cur)) || !cur) return false;
    UINT64 fs = 0;
    bool ok = false;
    if (SUCCEEDED(cur->GetUINT64(kMFAttrFrameSize, &fs))) {
        uint32_t w = static_cast<uint32_t>(fs >> 32);
        uint32_t h = static_cast<uint32_t>(fs & 0xFFFFFFFFu);
        if (w > 0 && h > 0) {
            width_ = w;
            height_ = h;
            ok = true;
        }
    }
    MFVideoArea area{};
    UINT32 blobSize = 0;
    if (SUCCEEDED(cur->GetBlob(kMFAttrMinDisplayAperture, reinterpret_cast<UINT8 *>(&area), sizeof(area), &blobSize)) &&
        blobSize >= sizeof(area) && area.Area.cx > 0 && area.Area.cy > 0) {
        width_ = static_cast<uint32_t>(area.Area.cx);
        height_ = static_cast<uint32_t>(area.Area.cy);
        ok = true;
    } else if (width_ == 1920 && height_ == 1088) {
        height_ = 1080;
    }
    cur->Release();
    return ok;
}

bool Nv12Decoder::extractNv12FromSample(::IMFSample *sample, std::vector<uint8_t> &outNv12) {
    if (!sample || width_ == 0 || height_ == 0) return false;
    IMFMediaBuffer *buf = nullptr;
    // Priorité à GetBufferByIndex(0) pour conserver l'IMFDXGIBuffer sans copie superflue.
    if (FAILED(sample->GetBufferByIndex(0, &buf)) || !buf) {
        if (FAILED(sample->ConvertToContiguousBuffer(&buf)) || !buf) return false;
    }

    const size_t ySize = static_cast<size_t>(width_) * height_;
    const size_t uvSize = ySize / 2;
    outNv12.resize(ySize + uvSize);

    bool ok = false;

    // Chemin 1 : tampon D3D11 (accélération matérielle D3D11VA) -> copie staging rapide vers NV12 CPU
    IMFDXGIBuffer *dxgiBuf = nullptr;
    if (device_ && ctx_ && SUCCEEDED(buf->QueryInterface(kIidIMFDXGIBuffer, reinterpret_cast<void **>(&dxgiBuf))) && dxgiBuf) {
        ID3D11Texture2D *srcTex = nullptr;
        UINT subIdx = 0;
        if (SUCCEEDED(dxgiBuf->GetResource(__uuidof(ID3D11Texture2D), reinterpret_cast<void **>(&srcTex))) && srcTex) {
            dxgiBuf->GetSubresourceIndex(&subIdx);
            D3D11_TEXTURE2D_DESC sd{};
            srcTex->GetDesc(&sd);
            if (sd.Format == DXGI_FORMAT_NV12) {
                if (!stagingTex_ || stagingW_ != sd.Width || stagingH_ != sd.Height) {
                    safeRelease(stagingTex_);
                    D3D11_TEXTURE2D_DESC st{};
                    st.Width = sd.Width;
                    st.Height = sd.Height;
                    st.MipLevels = 1;
                    st.ArraySize = 1;
                    st.Format = DXGI_FORMAT_NV12;
                    st.SampleDesc.Count = 1;
                    st.Usage = D3D11_USAGE_STAGING;
                    st.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
                    if (SUCCEEDED(device_->CreateTexture2D(&st, nullptr, &stagingTex_))) {
                        stagingW_ = sd.Width;
                        stagingH_ = sd.Height;
                    }
                }
                if (stagingTex_) {
                    ctx_->CopySubresourceRegion(stagingTex_, 0, 0, 0, 0, srcTex, subIdx, nullptr);
                    D3D11_MAPPED_SUBRESOURCE mapped{};
                    if (SUCCEEDED(ctx_->Map(stagingTex_, 0, D3D11_MAP_READ, 0, &mapped))) {
                        const uint8_t *src = static_cast<const uint8_t *>(mapped.pData);
                        uint32_t copyW = std::min(width_, sd.Width);
                        uint32_t copyH = std::min(height_, sd.Height);
                        for (uint32_t row = 0; row < copyH; ++row) {
                            std::memcpy(outNv12.data() + static_cast<size_t>(row) * width_,
                                        src + static_cast<size_t>(row) * mapped.RowPitch, copyW);
                        }
                        const uint8_t *srcUv = src + static_cast<size_t>(sd.Height) * mapped.RowPitch;
                        for (uint32_t row = 0; row < copyH / 2; ++row) {
                            std::memcpy(outNv12.data() + ySize + static_cast<size_t>(row) * width_,
                                        srcUv + static_cast<size_t>(row) * mapped.RowPitch, copyW);
                        }
                        ctx_->Unmap(stagingTex_, 0);
                        ok = true;
                    }
                }
            }
            srcTex->Release();
        }
        dxgiBuf->Release();
    }

    // Chemin 2 : IMF2DBuffer (stride explicite)
    if (!ok) {
        IMF2DBuffer *b2d = nullptr;
        if (SUCCEEDED(buf->QueryInterface(kIidIMF2DBuffer, reinterpret_cast<void **>(&b2d))) && b2d) {
            BYTE *scan0 = nullptr;
            LONG pitch = 0;
            if (SUCCEEDED(b2d->Lock2D(&scan0, &pitch)) && scan0 && pitch > 0) {
                DWORD curLen = 0;
                buf->GetCurrentLength(&curLen);
                uint32_t alignedH = height_;
                // Si le tampon est aligné à 16 pixels (ex. 1088 pour 1080p), le plan UV commence après alignedH.
                uint32_t h16 = (height_ + 15u) & ~15u;
                if (curLen >= static_cast<DWORD>(pitch) * (h16 + h16 / 2)) {
                    alignedH = h16;
                }
                if (curLen == 0 || curLen >= static_cast<DWORD>(pitch) * (alignedH + height_ / 2)) {
                    for (uint32_t row = 0; row < height_; ++row) {
                        std::memcpy(outNv12.data() + static_cast<size_t>(row) * width_,
                                    scan0 + static_cast<size_t>(row) * pitch, width_);
                    }
                    const uint8_t *srcUv = scan0 + static_cast<size_t>(alignedH) * pitch;
                    for (uint32_t row = 0; row < height_ / 2; ++row) {
                        std::memcpy(outNv12.data() + ySize + static_cast<size_t>(row) * width_,
                                    srcUv + static_cast<size_t>(row) * pitch, width_);
                    }
                    ok = true;
                }
                b2d->Unlock2D();
            }
            b2d->Release();
        }
    }

    // Chemin 3 : Lock linéaire standard
    if (!ok) {
        BYTE *ptr = nullptr;
        DWORD maxLen = 0, curLen = 0;
        if (SUCCEEDED(buf->Lock(&ptr, &maxLen, &curLen))) {
            if (ptr && curLen >= ySize + uvSize) {
                std::memcpy(outNv12.data(), ptr, ySize + uvSize);
                ok = true;
            }
            buf->Unlock();
        }
    }

    buf->Release();
    return ok;
}

bool Nv12Decoder::decodeToNv12(const uint8_t *data,
                               size_t size,
                               FlVideoCodec codec,
                               int64_t timestampUs,
                               std::vector<uint8_t> &outNv12,
                               uint32_t &outWidth,
                               uint32_t &outHeight) {
    needsMoreInput_ = false;
    if (!data || size == 0) return false;
    if (!ensureMft(codec)) return false;

    auto drainOutputs = [&]() -> bool {
        bool gotFrame = false;
        for (int attempt = 0; attempt < 8; ++attempt) {
            MFT_OUTPUT_STREAM_INFO osi{};
            mft_->GetOutputStreamInfo(0, &osi);
            bool mftProvides = (osi.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;

            MFT_OUTPUT_DATA_BUFFER outBuf{};
            if (!mftProvides) {
                IMFSample *allocSample = nullptr;
                IMFMediaBuffer *allocMb = nullptr;
                DWORD need = std::max<DWORD>(osi.cbSize, 1920u * 1088u * 3u / 2u);
                if (SUCCEEDED(MFCreateSample(&allocSample)) && SUCCEEDED(MFCreateMemoryBuffer(need, &allocMb))) {
                    allocSample->AddBuffer(allocMb);
                    allocMb->Release();
                    outBuf.pSample = allocSample;
                } else {
                    safeRelease(allocSample);
                    break;
                }
            }

            DWORD status = 0;
            HRESULT ohr = mft_->ProcessOutput(0, 1, &outBuf, &status);
            if (outBuf.pEvents) outBuf.pEvents->Release();

            if (ohr == MF_E_TRANSFORM_STREAM_CHANGE) {
                safeRelease(outBuf.pSample);
                if (!configureOutputType()) break;
                continue;
            }
            if (ohr == MF_E_TRANSFORM_NEED_MORE_INPUT) {
                needsMoreInput_ = true;
                safeRelease(outBuf.pSample);
                break;
            }
            if (SUCCEEDED(ohr) && outBuf.pSample) {
                if (width_ == 0 || height_ == 0) readOutputDimensions();
                if (extractNv12FromSample(outBuf.pSample, outNv12)) {
                    outWidth = width_;
                    outHeight = height_;
                    gotFrame = true;
                }
                outBuf.pSample->Release();
                if (gotFrame) break;
            } else {
                safeRelease(outBuf.pSample);
                break;
            }
        }
        return gotFrame;
    };

    IMFSample *inSample = nullptr;
    IMFMediaBuffer *inBuf = nullptr;
    if (FAILED(MFCreateSample(&inSample))) return false;
    if (FAILED(MFCreateMemoryBuffer(static_cast<DWORD>(size), &inBuf))) {
        inSample->Release();
        return false;
    }
    BYTE *dst = nullptr;
    if (SUCCEEDED(inBuf->Lock(&dst, nullptr, nullptr))) {
        std::memcpy(dst, data, size);
        inBuf->Unlock();
        inBuf->SetCurrentLength(static_cast<DWORD>(size));
    }
    inSample->AddBuffer(inBuf);
    inBuf->Release();
    inSample->SetSampleTime(timestampUs * 10);

    HRESULT hr = mft_->ProcessInput(0, inSample, 0);
    if (hr == MF_E_NOTACCEPTING) {
        drainOutputs();
        hr = mft_->ProcessInput(0, inSample, 0);
    }
    inSample->Release();
    if (FAILED(hr)) return false;

    return drainOutputs();
}

} // namespace twinlane
