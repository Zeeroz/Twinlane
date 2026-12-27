#pragma once
#include <cstdint>
#include <vector>
#include "../Twinlane.ObsPlugin/fl_protocol.hpp"

struct IMFTransform;
struct IMFSample;
struct ID3D11Device;
struct ID3D11DeviceContext;
struct ID3D11Texture2D;
struct IMFDXGIDeviceManager;

namespace twinlane {

/// Décodeur Media Foundation H.264 / HEVC / AV1 vers NV12 en mémoire CPU
/// (accélération matérielle D3D11VA + lecture staging, avec repli logiciel automatique).
class Nv12Decoder {
public:
    Nv12Decoder();
    ~Nv12Decoder();

    Nv12Decoder(const Nv12Decoder &) = delete;
    Nv12Decoder &operator=(const Nv12Decoder &) = delete;

    void reset();
    /// Libère aussi la carte graphique (pilote réinitialisé) ; tout est recréé à la prochaine image.
    void resetDevice();
    /// Vrai si le dernier decodeToNv12() attend simplement plus de données.
    bool needsMoreInput() const { return needsMoreInput_; }
    bool deviceLost() const;

    /// Décode une trame Annex-B complète. En cas de succès, remplit `outNv12` (Y puis UV, stride = outWidth).
    bool decodeToNv12(const uint8_t *data,
                      size_t size,
                      FlVideoCodec codec,
                      int64_t timestampUs,
                      std::vector<uint8_t> &outNv12,
                      uint32_t &outWidth,
                      uint32_t &outHeight);

private:
    bool initD3D11();
    bool ensureMft(FlVideoCodec codec);
    bool configureOutputType();
    bool readOutputDimensions();
    bool extractNv12FromSample(::IMFSample *sample, std::vector<uint8_t> &outNv12);
    void releaseMft();

    bool needsMoreInput_ = false;
    bool mfStarted_ = false;
    bool hwAccel_ = false;
    FlVideoCodec activeCodec_ = static_cast<FlVideoCodec>(0);
    uint32_t width_ = 0;
    uint32_t height_ = 0;

    ID3D11Device *device_ = nullptr;
    ID3D11DeviceContext *ctx_ = nullptr;
    IMFDXGIDeviceManager *dxgiMgr_ = nullptr;
    uint32_t resetToken_ = 0;
    IMFTransform *mft_ = nullptr;

    ID3D11Texture2D *stagingTex_ = nullptr;
    uint32_t stagingW_ = 0;
    uint32_t stagingH_ = 0;
};

} // namespace twinlane
