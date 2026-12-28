#include "mf_d3d11_decoder.hpp"

#include <atomic>
#include <dxgi.h>
#include <mferror.h>
#include <codecapi.h>
#include <chrono>
#include <cstring>
#include <algorithm>

namespace twinlane {

namespace {

// GUIDs explicites pour éviter tout problème de liaison entre toolchains MinGW/MSVC.
static const GUID kMF_LOW_LATENCY = {0x9c27891a, 0xed7a, 0x40e1, {0x88, 0xe8, 0xb2, 0x27, 0x27, 0xa0, 0x24, 0xee}};
static const GUID kMF_SA_D3D11_AWARE = {0x206b4fc8, 0xfcf9, 0x4c51, {0xaf, 0xe3, 0x97, 0x64, 0x36, 0x9e, 0x33, 0xa0}};
static const GUID kMF_TRANSFORM_ASYNC = {0xf81a699a, 0x649a, 0x497d, {0x8c, 0x73, 0x29, 0xf8, 0xfe, 0xd6, 0xad, 0x7a}};
static const GUID kMFT_FRIENDLY_NAME = {0x314ffbae, 0x5b41, 0x4c95, {0x9c, 0x19, 0x4e, 0x7d, 0x58, 0x6f, 0xac, 0xe3}};
static const GUID kMFT_CATEGORY_VIDEO_DECODER = {0xd6c02d4b, 0x6833, 0x45b4, {0x97, 0x1a, 0x05, 0xa4, 0xb0, 0x4b, 0xab, 0x91}};
static const GUID kMFMediaType_Video = {0x73646976, 0x0000, 0x0010, {0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71}};
static const GUID kMFVideoFormat_H264 = {0x34363248, 0x0000, 0x0010, {0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71}};
static const GUID kMFVideoFormat_HEVC = {0x43564548, 0x0000, 0x0010, {0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71}};
static const GUID kMFVideoFormat_AV1  = {0x31305641, 0x0000, 0x0010, {0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71}}; // FCC('AV01')
static const GUID kMFVideoFormat_NV12 = {0x3231564E, 0x0000, 0x0010, {0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71}};
static const GUID kMF_MT_MAJOR_TYPE = {0x48eba18e, 0xf8c9, 0x4687, {0xbf, 0x11, 0x0a, 0x74, 0xc9, 0xf9, 0x6a, 0x8f}};
static const GUID kMF_MT_SUBTYPE = {0xf7e34c9a, 0x42e8, 0x4714, {0xb7, 0x4b, 0xcb, 0x29, 0xd7, 0x2c, 0x35, 0xe5}};
static const GUID kMF_MT_FRAME_SIZE = {0x1652c33d, 0xd6b2, 0x4012, {0xb8, 0x34, 0x72, 0x03, 0x08, 0x49, 0xa3, 0x7d}};
static const GUID kMF_MT_MINIMUM_DISPLAY_APERTURE = {0xd7388766, 0x18fe, 0x48c6, {0xa1, 0x77, 0xee, 0x89, 0x48, 0x67, 0xc8, 0xc4}};
static const GUID kIID_IMFDXGIBuffer = {0xe7174cfa, 0x1c9e, 0x48b1, {0x88, 0x66, 0x62, 0x62, 0x26, 0xbf, 0xc2, 0x58}};
static const GUID kIID_ID3D11Texture2D = {0x6f15aaf2, 0xd208, 0x4e89, {0x9a, 0xb4, 0x48, 0x95, 0x35, 0xd3, 0x4f, 0x9c}};
static const GUID kIID_ID3D11VideoDevice = {0x10EC4D5B, 0x975A, 0x4689, {0xB9, 0xE4, 0xD0, 0xAA, 0xC3, 0x0F, 0xE3, 0x33}};
static const GUID kIID_ID3D11VideoContext = {0x61f21c45, 0x3c0e, 0x4a74, {0x9c, 0xea, 0x67, 0x10, 0x0d, 0x9a, 0xd5, 0xe4}};
static const GUID kIID_ID3D10Multithread = {0x9B7E4E00, 0x342C, 0x4106, {0xA1, 0x9F, 0x4F, 0x27, 0x04, 0xF6, 0x89, 0xF0}};
static const GUID kIID_IDXGIResource = {0x035f3ab4, 0x482e, 0x4e50, {0xb4, 0x1f, 0x8a, 0x7f, 0x8b, 0xd8, 0x96, 0x0b}};
static const GUID kIID_IDXGIFactory1 = {0x770aae78, 0xf26f, 0x4dba, {0xa8, 0x29, 0x25, 0x3c, 0x83, 0xd1, 0xb3, 0x87}};
static const GUID kIID_IMFTransform = {0xbf94c121, 0x5b05, 0x4e6f, {0x80, 0x00, 0xba, 0x59, 0x89, 0x61, 0x41, 0x4d}};

template <typename T>
void safeRelease(T *&ptr) {
    if (ptr) {
        ptr->Release();
        ptr = nullptr;
    }
}

std::string wideToUtf8(const wchar_t *wstr) {
    if (!wstr || !*wstr) return {};
    int len = WideCharToMultiByte(CP_UTF8, 0, wstr, -1, nullptr, 0, nullptr, nullptr);
    if (len <= 1) return {};
    std::string out(static_cast<size_t>(len - 1), '\0');
    WideCharToMultiByte(CP_UTF8, 0, wstr, -1, out.data(), len, nullptr, nullptr);
    return out;
}

} // namespace

MfD3D11Decoder::MfD3D11Decoder() = default;

MfD3D11Decoder::~MfD3D11Decoder() {
    reset();
}

bool MfD3D11Decoder::initDevice() {
    if (device_) return true;

    if (!mfStarted_) {
        if (FAILED(MFStartup(MF_VERSION, MFSTARTUP_NOSOCKET))) return false;
        mfStarted_ = true;
    }

    D3D_FEATURE_LEVEL levels[] = {D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0};
    D3D_FEATURE_LEVEL gotLevel = D3D_FEATURE_LEVEL_11_0;
    UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT;

    // Les textures partagées ne s'ouvrent que sur la même carte graphique : on prend celle d'OBS.
    IDXGIAdapter1 *adapter = nullptr;
    if (hasAdapterLuid_) {
        IDXGIFactory1 *factory = nullptr;
        if (SUCCEEDED(CreateDXGIFactory1(kIID_IDXGIFactory1, reinterpret_cast<void **>(&factory))) && factory) {
            IDXGIAdapter1 *cand = nullptr;
            for (UINT i = 0; !adapter && factory->EnumAdapters1(i, &cand) == S_OK; ++i) {
                DXGI_ADAPTER_DESC1 desc{};
                if (SUCCEEDED(cand->GetDesc1(&desc)) && desc.AdapterLuid.LowPart == adapterLuid_.LowPart &&
                    desc.AdapterLuid.HighPart == adapterLuid_.HighPart) {
                    adapter = cand;
                } else {
                    cand->Release();
                }
                cand = nullptr;
            }
            factory->Release();
        }
    }

    HRESULT hr = D3D11CreateDevice(adapter, adapter ? D3D_DRIVER_TYPE_UNKNOWN : D3D_DRIVER_TYPE_HARDWARE, nullptr, flags,
                                   levels, 2, D3D11_SDK_VERSION, &device_, &gotLevel, &ctx_);
    safeRelease(adapter);
    if (FAILED(hr) || !device_ || !ctx_) return false;

    D3D11_QUERY_DESC qd{D3D11_QUERY_EVENT, 0};
    device_->CreateQuery(&qd, &doneQuery_);

    ID3D10Multithread *mt = nullptr;
    if (SUCCEEDED(device_->QueryInterface(kIID_ID3D10Multithread, reinterpret_cast<void **>(&mt))) && mt) {
        mt->SetMultithreadProtected(TRUE);
        mt->Release();
    }

    device_->QueryInterface(kIID_ID3D11VideoDevice, reinterpret_cast<void **>(&videoDev_));
    ctx_->QueryInterface(kIID_ID3D11VideoContext, reinterpret_cast<void **>(&videoCtx_));

    if (SUCCEEDED(MFCreateDXGIDeviceManager(&resetToken_, &dxgiMgr_)) && dxgiMgr_) {
        dxgiMgr_->ResetDevice(device_, resetToken_);
    }

    return videoDev_ != nullptr && videoCtx_ != nullptr;
}

bool MfD3D11Decoder::openCodec(FlVideoCodec codec) {
    if (!initDevice()) return false;
    if (codecOpen_ && activeCodec_ == codec) return true;
    closeCodec();

    const GUID subType = (codec == FlVideoCodec::Av1)  ? kMFVideoFormat_AV1
                       : (codec == FlVideoCodec::Hevc) ? kMFVideoFormat_HEVC
                                                       : kMFVideoFormat_H264;
    MFT_REGISTER_TYPE_INFO inInfo{kMFMediaType_Video, subType};

    IMFActivate **activates = nullptr;
    UINT32 count = 0;
    // Préfère d'abord les décodeurs synchrones/matériels standards (Microsoft H.264 / HEVC MFT avec D3D11VA).
    UINT32 flags = MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER;
    HRESULT hr = MFTEnumEx(kMFT_CATEGORY_VIDEO_DECODER, flags, &inInfo, nullptr, &activates, &count);
    if (FAILED(hr) || count == 0 || !activates) return false;

    bool opened = false;
    for (UINT32 i = 0; i < count && !opened; ++i) {
        IMFTransform *cand = nullptr;
        if (FAILED(activates[i]->ActivateObject(kIID_IMFTransform, reinterpret_cast<void **>(&cand))) || !cand)
            continue;

        LPWSTR wname = nullptr;
        UINT32 wlen = 0;
        std::string name = "MF Decoder";
        if (SUCCEEDED(activates[i]->GetAllocatedString(kMFT_FRIENDLY_NAME, &wname, &wlen)) && wname) {
            name = wideToUtf8(wname);
            CoTaskMemFree(wname);
        }

        bool hw = false;
        IMFAttributes *attrs = nullptr;
        if (SUCCEEDED(cand->GetAttributes(&attrs)) && attrs) {
            UINT32 isAsync = 0;
            if (SUCCEEDED(attrs->GetUINT32(kMF_TRANSFORM_ASYNC, &isAsync)) && isAsync) {
                // On ignore les MFT purement asynchrones ici si un MFT synchrone D3D11VA existe.
                attrs->Release();
                cand->Release();
                continue;
            }
            // Active le mode zéro-buffering (zéro image en file d'attente dans le décodeur).
            attrs->SetUINT32(kMF_LOW_LATENCY, 1);

            UINT32 d3dAware = 0;
            if (dxgiMgr_ && SUCCEEDED(attrs->GetUINT32(kMF_SA_D3D11_AWARE, &d3dAware)) && d3dAware) {
                if (SUCCEEDED(cand->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, reinterpret_cast<ULONG_PTR>(dxgiMgr_)))) {
                    hw = true;
                }
            }
            attrs->Release();
        }

        IMFMediaType *inType = nullptr;
        if (SUCCEEDED(MFCreateMediaType(&inType)) && inType) {
            inType->SetGUID(kMF_MT_MAJOR_TYPE, kMFMediaType_Video);
            inType->SetGUID(kMF_MT_SUBTYPE, subType);
            // Les extensions HEVC et AV1 du Microsoft Store refusent de s'ouvrir sans taille d'image.
            // La vraie taille est lue dans le flux, qui déclenche une renégociation si elle diffère.
            if (codec != FlVideoCodec::H264) inType->SetUINT64(kMF_MT_FRAME_SIZE, (1920ull << 32) | 1080ull);
            hr = cand->SetInputType(0, inType, 0);
            inType->Release();
        } else {
            hr = E_FAIL;
        }

        if (SUCCEEDED(hr)) {
            mft_ = cand;
            if (negotiateOutputType()) {
                mft_->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
                mft_->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
                activeCodec_ = codec;
                codecOpen_ = true;
                isHardware_ = hw;
                decoderName_ = name;
                opened = true;
            } else {
                mft_->Release();
                mft_ = nullptr;
            }
        } else {
            cand->Release();
        }
    }

    for (UINT32 i = 0; i < count; ++i) activates[i]->Release();
    CoTaskMemFree(activates);
    return opened;
}

bool MfD3D11Decoder::negotiateOutputType() {
    if (!mft_) return false;
    for (DWORD idx = 0;; ++idx) {
        IMFMediaType *outType = nullptr;
        HRESULT hr = mft_->GetOutputAvailableType(0, idx, &outType);
        if (FAILED(hr) || !outType) break;

        GUID sub{};
        if (SUCCEEDED(outType->GetGUID(kMF_MT_SUBTYPE, &sub)) && IsEqualGUID(sub, kMFVideoFormat_NV12)) {
            hr = mft_->SetOutputType(0, outType, 0);
            if (SUCCEEDED(hr)) {
                UINT64 sz = 0;
                if (SUCCEEDED(outType->GetUINT64(kMF_MT_FRAME_SIZE, &sz))) {
                    codedW_ = static_cast<uint32_t>(sz >> 32);
                    codedH_ = static_cast<uint32_t>(sz & 0xFFFFFFFFu);
                    displayW_ = codedW_;
                    displayH_ = codedH_;
                }
                MFVideoArea area{};
                UINT32 blobSize = 0;
                if (SUCCEEDED(outType->GetBlob(kMF_MT_MINIMUM_DISPLAY_APERTURE,
                                               reinterpret_cast<UINT8 *>(&area), sizeof(area), &blobSize)) &&
                    blobSize >= sizeof(area) && area.Area.cx > 0 && area.Area.cy > 0) {
                    displayW_ = static_cast<uint32_t>(area.Area.cx);
                    displayH_ = static_cast<uint32_t>(area.Area.cy);
                }

                MFT_OUTPUT_STREAM_INFO osi{};
                mft_->GetOutputStreamInfo(0, &osi);
                providesSamples_ = (osi.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
                outputBufSize_ = osi.cbSize > 0 ? osi.cbSize : (codedW_ * codedH_ * 3 / 2);

                outType->Release();
                return true;
            }
        }
        outType->Release();
    }
    return false;
}

bool MfD3D11Decoder::decodeFrame(const uint8_t *data, size_t size, FlVideoCodec codec, int64_t timestampUs, DecodedGpuFrame &out) {
    needsMoreInput_ = false;
    if (!data || size == 0) return false;
    if (!codecOpen_ || activeCodec_ != codec) {
        if (!openCodec(codec)) return false;
    }

    auto t0 = std::chrono::steady_clock::now();

    IMFSample *inSample = nullptr;
    IMFMediaBuffer *inBuf = nullptr;
    if (FAILED(MFCreateSample(&inSample)) || FAILED(MFCreateMemoryBuffer(static_cast<DWORD>(size), &inBuf))) {
        safeRelease(inBuf);
        safeRelease(inSample);
        return false;
    }

    BYTE *dst = nullptr;
    if (SUCCEEDED(inBuf->Lock(&dst, nullptr, nullptr)) && dst) {
        std::memcpy(dst, data, size);
        inBuf->Unlock();
        inBuf->SetCurrentLength(static_cast<DWORD>(size));
    }
    inSample->AddBuffer(inBuf);
    inSample->SetSampleTime(timestampUs * 10LL);
    inBuf->Release();

    HRESULT hr = mft_->ProcessInput(0, inSample, 0);
    inSample->Release();
    if (FAILED(hr)) return false;

    bool produced = false;
    for (int iter = 0; iter < 8; ++iter) {
        MFT_OUTPUT_DATA_BUFFER odb{};
        odb.dwStreamID = 0;

        IMFSample *allocSample = nullptr;
        IMFMediaBuffer *allocBuf = nullptr;
        if (!providesSamples_) {
            if (FAILED(MFCreateSample(&allocSample)) || FAILED(MFCreateMemoryBuffer(std::max<uint32_t>(outputBufSize_, 4096u), &allocBuf))) {
                safeRelease(allocBuf);
                safeRelease(allocSample);
                break;
            }
            allocSample->AddBuffer(allocBuf);
            odb.pSample = allocSample;
        }

        DWORD status = 0;
        hr = mft_->ProcessOutput(0, 1, &odb, &status);
        if (odb.pEvents) odb.pEvents->Release();

        if (hr == MF_E_TRANSFORM_STREAM_CHANGE) {
            safeRelease(allocBuf);
            safeRelease(allocSample);
            if (!negotiateOutputType()) break;
            continue;
        }
        if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT || FAILED(hr) || !odb.pSample) {
            needsMoreInput_ = hr == MF_E_TRANSFORM_NEED_MORE_INPUT && !produced;
            if (providesSamples_ && odb.pSample) odb.pSample->Release();
            safeRelease(allocBuf);
            safeRelease(allocSample);
            break;
        }

        IMFSample *outSample = odb.pSample;
        IMFMediaBuffer *buf = nullptr;
        if (SUCCEEDED(outSample->GetBufferByIndex(0, &buf)) && buf) {
            IMFDXGIBuffer *dxgiBuf = nullptr;
            if (SUCCEEDED(buf->QueryInterface(kIID_IMFDXGIBuffer, reinterpret_cast<void **>(&dxgiBuf))) && dxgiBuf) {
                ID3D11Texture2D *srcTex = nullptr;
                UINT subSlice = 0;
                if (SUCCEEDED(dxgiBuf->GetResource(kIID_ID3D11Texture2D, reinterpret_cast<void **>(&srcTex))) && srcTex) {
                    dxgiBuf->GetSubresourceIndex(&subSlice);
                    D3D11_TEXTURE2D_DESC td{};
                    srcTex->GetDesc(&td);
                    uint32_t outW = displayW_ > 0 ? std::min(displayW_, td.Width) : td.Width;
                    uint32_t outH = displayH_ > 0 ? std::min(displayH_, td.Height) : td.Height;
                    if (blitNv12ToShared(srcTex, subSlice, td.Width, td.Height, outW, outH, out)) {
                        out.hardwareAccelerated = true;
                        out.zeroCopy = true;
                        produced = true;
                    }
                    srcTex->Release();
                }
                dxgiBuf->Release();
            } else if (codedW_ > 0 && codedH_ > 0) {
                // Repli logiciel : copie le tampon NV12 CPU dans une texture GPU puis utilise le même VideoProcessor.
                BYTE *raw = nullptr;
                DWORD rawLen = 0;
                if (SUCCEEDED(buf->Lock(&raw, nullptr, &rawLen)) && raw && rawLen >= codedW_ * codedH_ * 3 / 2) {
                    if (ensureVideoProcessor(codedW_, codedH_, displayW_ ? displayW_ : codedW_, displayH_ ? displayH_ : codedH_) && swUploadTex_) {
                        ctx_->UpdateSubresource(swUploadTex_, 0, nullptr, raw, codedW_, 0);
                        uint32_t outW = displayW_ ? displayW_ : codedW_;
                        uint32_t outH = displayH_ ? displayH_ : codedH_;
                        if (blitNv12ToShared(swUploadTex_, 0, codedW_, codedH_, outW, outH, out)) {
                            out.hardwareAccelerated = false;
                            out.zeroCopy = false;
                            produced = true;
                        }
                    }
                    buf->Unlock();
                }
            }
            buf->Release();
        }

        if (providesSamples_) outSample->Release();
        safeRelease(allocBuf);
        safeRelease(allocSample);

        if (produced) {
            auto t1 = std::chrono::steady_clock::now();
            out.decodeUs = static_cast<int>(std::chrono::duration_cast<std::chrono::microseconds>(t1 - t0).count());
        }
    }
    return produced;
}

bool MfD3D11Decoder::ensureVideoProcessor(uint32_t inW, uint32_t inH, uint32_t outW, uint32_t outH) {
    if (vp_ && vpInW_ == inW && vpInH_ == inH && vpOutW_ == outW && vpOutH_ == outH)
        return true;

    releaseVideoProcessor();
    if (!device_ || !videoDev_ || !videoCtx_) return false;

    D3D11_VIDEO_PROCESSOR_CONTENT_DESC desc{};
    desc.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
    desc.InputWidth = inW;
    desc.InputHeight = inH;
    desc.OutputWidth = outW;
    desc.OutputHeight = outH;
    desc.Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;

    if (FAILED(videoDev_->CreateVideoProcessorEnumerator(&desc, &vpEnum_)) || !vpEnum_) return false;
    if (FAILED(videoDev_->CreateVideoProcessor(vpEnum_, 0, &vp_)) || !vp_) {
        releaseVideoProcessor();
        return false;
    }

    D3D11_VIDEO_PROCESSOR_COLOR_SPACE inCs{};
    inCs.YCbCr_Matrix = 1; // BT.709
    inCs.Nominal_Range = 1; // 16..235
    videoCtx_->VideoProcessorSetStreamColorSpace(vp_, 0, &inCs);

    D3D11_VIDEO_PROCESSOR_COLOR_SPACE outCs{};
    outCs.RGB_Range = 0; // 0..255 pleine plage
    outCs.YCbCr_Matrix = 1;
    outCs.Nominal_Range = 2; // 0..255
    videoCtx_->VideoProcessorSetOutputColorSpace(vp_, &outCs);
    videoCtx_->VideoProcessorSetStreamAutoProcessingMode(vp_, 0, FALSE);

    RECT srcRect{0, 0, static_cast<LONG>(outW), static_cast<LONG>(outH)};
    RECT dstRect{0, 0, static_cast<LONG>(outW), static_cast<LONG>(outH)};
    videoCtx_->VideoProcessorSetStreamSourceRect(vp_, 0, TRUE, &srcRect);
    videoCtx_->VideoProcessorSetStreamDestRect(vp_, 0, TRUE, &dstRect);
    videoCtx_->VideoProcessorSetOutputTargetRect(vp_, TRUE, &dstRect);

    D3D11_TEXTURE2D_DESC td{};
    td.Width = outW;
    td.Height = outH;
    td.MipLevels = 1;
    td.ArraySize = 1;
    td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    td.SampleDesc.Count = 1;
    td.Usage = D3D11_USAGE_DEFAULT;
    td.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
    td.MiscFlags = D3D11_RESOURCE_MISC_SHARED;

    D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC ovd{};
    ovd.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
    ovd.Texture2D.MipSlice = 0;

    for (uint32_t i = 0; i < kSharedSlots; ++i) {
        if (FAILED(device_->CreateTexture2D(&td, nullptr, &sharedTex_[i])) || !sharedTex_[i]) {
            releaseVideoProcessor();
            return false;
        }
        if (FAILED(videoDev_->CreateVideoProcessorOutputView(sharedTex_[i], vpEnum_, &ovd, &outView_[i]))) {
            releaseVideoProcessor();
            return false;
        }
        IDXGIResource *res = nullptr;
        HANDLE hShared = nullptr;
        if (SUCCEEDED(sharedTex_[i]->QueryInterface(kIID_IDXGIResource, reinterpret_cast<void **>(&res))) && res) {
            res->GetSharedHandle(&hShared);
            res->Release();
        }
        sharedHandles_[i] = static_cast<uint32_t>(reinterpret_cast<uintptr_t>(hShared));
        if (sharedHandles_[i] == 0) {
            releaseVideoProcessor();
            return false;
        }
    }

    D3D11_TEXTURE2D_DESC swDesc{};
    swDesc.Width = inW;
    swDesc.Height = inH;
    swDesc.MipLevels = 1;
    swDesc.ArraySize = 1;
    swDesc.Format = DXGI_FORMAT_NV12;
    swDesc.SampleDesc.Count = 1;
    swDesc.Usage = D3D11_USAGE_DEFAULT;
    device_->CreateTexture2D(&swDesc, nullptr, &swUploadTex_);

    vpInW_ = inW;
    vpInH_ = inH;
    vpOutW_ = outW;
    vpOutH_ = outH;
    // Compteur commun à tous les décodeurs : un nouveau décodeur ne reprend jamais un numéro déjà vu par OBS
    // (sinon OBS garderait ouverte l'ancienne texture, donc une image figée).
    static std::atomic<uint64_t> nextGeneration{0};
    generation_ = ++nextGeneration;
    nextSlot_ = 0;
    return true;
}

bool MfD3D11Decoder::blitNv12ToShared(ID3D11Texture2D *srcTex, uint32_t srcSlice, uint32_t inW, uint32_t inH,
                                      uint32_t outW, uint32_t outH, DecodedGpuFrame &out) {
    if (!ensureVideoProcessor(inW, inH, outW, outH)) return false;

    D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC ivd{};
    ivd.FourCC = 0;
    ivd.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
    ivd.Texture2D.MipSlice = 0;
    ivd.Texture2D.ArraySlice = srcSlice;

    ID3D11VideoProcessorInputView *inView = nullptr;
    if (FAILED(videoDev_->CreateVideoProcessorInputView(srcTex, vpEnum_, &ivd, &inView)) || !inView)
        return false;

    uint32_t slot = nextSlot_;
    nextSlot_ = (nextSlot_ + 1u) % kSharedSlots;

    D3D11_VIDEO_PROCESSOR_STREAM stream{};
    stream.Enable = TRUE;
    stream.pInputSurface = inView;

    HRESULT hr = videoCtx_->VideoProcessorBlt(vp_, outView_[slot], 0, 1, &stream);
    inView->Release();
    if (FAILED(hr)) return false;

    // OBS lit cette texture depuis un autre périphérique D3D11 : on ne la publie qu'une fois réellement écrite.
    waitForGpu();

    out.sharedHandle = sharedHandles_[slot];
    out.slotIndex = slot;
    out.width = outW;
    out.height = outH;
    out.generation = generation_;
    return true;
}

void MfD3D11Decoder::waitForGpu() {
    if (!doneQuery_) {
        ctx_->Flush();
        return;
    }
    ctx_->End(doneQuery_);
    ctx_->Flush();
    // En pratique bien moins d'une milliseconde ; borné pour ne jamais bloquer la réception.
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(12);
    BOOL done = FALSE;
    while (ctx_->GetData(doneQuery_, &done, sizeof(done), D3D11_ASYNC_GETDATA_DONOTFLUSH) == S_FALSE) {
        if (std::chrono::steady_clock::now() >= deadline) break;
        SwitchToThread();
    }
}

bool MfD3D11Decoder::deviceLost() const {
    return device_ && device_->GetDeviceRemovedReason() != S_OK;
}

void MfD3D11Decoder::releaseVideoProcessor() {
    safeRelease(swUploadTex_);
    for (uint32_t i = 0; i < kSharedSlots; ++i) {
        safeRelease(outView_[i]);
        safeRelease(sharedTex_[i]);
        sharedHandles_[i] = 0;
    }
    safeRelease(vp_);
    safeRelease(vpEnum_);
    vpInW_ = vpInH_ = vpOutW_ = vpOutH_ = 0;
}

void MfD3D11Decoder::flush() {
    if (mft_) mft_->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
}

void MfD3D11Decoder::closeCodec() {
    if (mft_) {
        mft_->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
        mft_->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
        mft_->Release();
        mft_ = nullptr;
    }
    codecOpen_ = false;
    isHardware_ = false;
    codedW_ = codedH_ = displayW_ = displayH_ = 0;
}

void MfD3D11Decoder::reset() {
    closeCodec();
    releaseVideoProcessor();
    safeRelease(doneQuery_);
    safeRelease(dxgiMgr_);
    safeRelease(videoCtx_);
    safeRelease(videoDev_);
    safeRelease(ctx_);
    safeRelease(device_);
    if (mfStarted_) {
        MFShutdown();
        mfStarted_ = false;
    }
}

} // namespace twinlane
