using System;
using Vortice.Direct3D11;

namespace Twinlane.Direct;

internal interface IGpuVideoEncoder : IDisposable
{
    DirectVideoCodec Codec { get; }
    string EncoderName { get; }
    bool IntraRefresh { get; }
    /// <summary>Change le débit sans couper le flux. Retourne false si l'encodeur ne le permet pas.</summary>
    bool TrySetBitrate(int bitrateMbps);
    bool EncodeTexture(ID3D11Texture2D nv12Texture, long timestampUs, bool forceKeyFrame);
}

internal static class GpuEncoderFactory
{
    /// <summary>
    /// Crée le meilleur encodeur matériel GPU disponible :
    /// 1) API NVENC directe (nvEncodeAPI64.dll) sur GPU NVIDIA : latence minimale + intra-refresh + AV1 (RTX 4000+).
    /// 2) Repli automatique sur Windows Media Foundation matériel (AMD AMF / Intel QSV / NVIDIA).
    /// </summary>
    public static IGpuVideoEncoder Create(
        ID3D11Device device,
        string adapterName,
        int width,
        int height,
        int fps,
        int bitrateMbps,
        DirectVideoCodec preferredCodec,
        MediaFoundationGpuEncoder.FrameEncodedHandler onFrame)
    {
        if (adapterName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
        {
            if (NvencDirectEncoder.TryCreate(device, width, height, fps, bitrateMbps, preferredCodec, onFrame, out var nvenc, out var nvErr))
                return nvenc!;
            if (!string.IsNullOrEmpty(nvErr))
                Util.Log.Warn("NVENC direct indisponible, repli sur Media Foundation : " + nvErr);
        }

        // Media Foundation ne gère ici que H.264 et HEVC.
        var mfCodec = preferredCodec == DirectVideoCodec.Av1 ? DirectVideoCodec.H264 : preferredCodec;
        return new MediaFoundationGpuEncoder(device, adapterName, width, height, fps, bitrateMbps, mfCodec, onFrame);
    }
}
