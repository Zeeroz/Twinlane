#pragma once
#include "fl_protocol.hpp"
#include <cstdint>
#include <cstddef>
#include <string>
#include <d3d11.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mftransform.h>

namespace twinlane {

/// Textures partagées avec OBS : assez pour ne jamais réécrire celle qu'OBS est en train de lire.
constexpr uint32_t kSharedSlots = 4;

struct DecodedGpuFrame {
    uint32_t sharedHandle = 0;
    uint32_t slotIndex = 0;
    uint32_t width = 0;
    uint32_t height = 0;
    uint64_t generation = 0;
    bool hardwareAccelerated = false;
    bool zeroCopy = false;
    int decodeUs = 0;
};

/// Décodeur vidéo matériel D3D11VA (H.264 / HEVC) via Windows Media Foundation
/// avec sortie Zero-Copy vers une texture partagée D3D11 ouvrable par OBS (gs_texture_open_shared).
class MfD3D11Decoder {
public:
    MfD3D11Decoder();
    ~MfD3D11Decoder();

    /// Carte graphique à utiliser (celle d'OBS) ; à appeler avant la première image. Sans appel : carte par défaut.
    void setAdapterLuid(LUID luid) { adapterLuid_ = luid; hasAdapterLuid_ = true; }
    bool initDevice();
    bool openCodec(FlVideoCodec codec);
    void flush();
    void reset();

    bool decodeFrame(const uint8_t *data, size_t size, FlVideoCodec codec, int64_t timestampUs, DecodedGpuFrame &out);

    FlVideoCodec activeCodec() const { return activeCodec_; }
    /// Vrai si le dernier decodeFrame() a échoué parce que le décodeur attend simplement plus de données.
    bool needsMoreInput() const { return needsMoreInput_; }
    /// Vrai si le pilote graphique a été réinitialisé : il faut appeler reset().
    bool deviceLost() const;
    bool isHardware() const { return isHardware_; }
    const std::string &decoderName() const { return decoderName_; }

private:
    bool ensureVideoProcessor(uint32_t inW, uint32_t inH, uint32_t outW, uint32_t outH);
    void releaseVideoProcessor();
    bool negotiateOutputType();
    void closeCodec();
    bool blitNv12ToShared(ID3D11Texture2D *srcTex, uint32_t srcSlice, uint32_t inW, uint32_t inH,
                          uint32_t outW, uint32_t outH, DecodedGpuFrame &out);

    void waitForGpu();

    LUID adapterLuid_{};
    bool hasAdapterLuid_ = false;
    bool needsMoreInput_ = false;
    bool mfStarted_ = false;
    ID3D11Device *device_ = nullptr;
    ID3D11DeviceContext *ctx_ = nullptr;
    ID3D11VideoDevice *videoDev_ = nullptr;
    ID3D11VideoContext *videoCtx_ = nullptr;
    IMFDXGIDeviceManager *dxgiMgr_ = nullptr;
    UINT resetToken_ = 0;

    IMFTransform *mft_ = nullptr;
    FlVideoCodec activeCodec_ = FlVideoCodec::H264;
    bool codecOpen_ = false;
    bool isHardware_ = false;
    bool providesSamples_ = false;
    uint32_t outputBufSize_ = 0;
    std::string decoderName_;

    uint32_t codedW_ = 0;
    uint32_t codedH_ = 0;
    uint32_t displayW_ = 0;
    uint32_t displayH_ = 0;

    // Pipeline D3D11VideoProcessor -> anneau de textures partagées (Zero-Copy OBS)
    ID3D11VideoProcessorEnumerator *vpEnum_ = nullptr;
    ID3D11VideoProcessor *vp_ = nullptr;
    ID3D11Texture2D *sharedTex_[kSharedSlots] = {};
    ID3D11VideoProcessorOutputView *outView_[kSharedSlots] = {};
    uint32_t sharedHandles_[kSharedSlots] = {};
    ID3D11Query *doneQuery_ = nullptr;
    ID3D11Texture2D *swUploadTex_ = nullptr;
    uint32_t vpInW_ = 0, vpInH_ = 0, vpOutW_ = 0, vpOutH_ = 0;
    uint64_t generation_ = 0;
    uint32_t nextSlot_ = 0;
};

} // namespace twinlane
