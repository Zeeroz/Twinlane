using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Twinlane.Util;
using Vortice.Direct3D11;

namespace Twinlane.Direct;

/// <summary>
/// Encodeur vidéo matériel 100 % GPU (NVENC / AMD AMF / Intel QSV) via Windows Media Foundation
/// en zéro-copie directe depuis une texture ID3D11Texture2D NV12 en VRAM.
/// Réglé pour la latence minimale : AVLowLatencyMode=true, 0 B-frames, IDR à la demande.
/// </summary>
internal sealed unsafe class MediaFoundationGpuEncoder : IGpuVideoEncoder
{
    private const uint MF_VERSION = 0x00020070;
    private const uint MFSTARTUP_NOSOCKET = 1;

    private const uint MFT_ENUM_FLAG_SYNCMFT = 0x00000001;
    private const uint MFT_ENUM_FLAG_ASYNCMFT = 0x00000002;
    private const uint MFT_ENUM_FLAG_HARDWARE = 0x00000004;
    private const uint MFT_ENUM_FLAG_SORTANDFILTER = 0x00000040;

    private const uint MFT_MESSAGE_COMMAND_FLUSH = 0x0;
    private const uint MFT_MESSAGE_SET_D3D_MANAGER = 0x2;
    private const uint MFT_MESSAGE_NOTIFY_BEGIN_STREAMING = 0x10000000;
    private const uint MFT_MESSAGE_NOTIFY_END_OF_STREAM = 0x10000002;
    private const uint MFT_MESSAGE_NOTIFY_START_OF_STREAM = 0x10000003;

    private const uint MFT_OUTPUT_STREAM_PROVIDES_SAMPLES = 0x100;
    private const uint MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES = 0x200;

    private const uint METransformNeedInput = 601;
    private const uint METransformHaveOutput = 602;

    private const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);
    private const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
    private const int MF_E_SHUTDOWN = unchecked((int)0xC00D3E85);

    private static readonly Guid MFT_CATEGORY_VIDEO_ENCODER = new(0xf79eac7d, 0xe545, 0x4387, 0xbd, 0xee, 0xd6, 0x47, 0xd7, 0xbd, 0xe4, 0x2a);
    private static readonly Guid MFMediaType_Video = new(0x73646976, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71);
    private static readonly Guid MFVideoFormat_NV12 = new(0x3231564E, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71);
    private static readonly Guid MFVideoFormat_H264 = new(0x34363248, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71);
    private static readonly Guid MFVideoFormat_HEVC = new(0x43564548, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71);

    private static readonly Guid MF_MT_MAJOR_TYPE = new(0x48eba18e, 0xf8c9, 0x4687, 0xbf, 0x11, 0x0a, 0x74, 0xc9, 0xf9, 0x6a, 0x8f);
    private static readonly Guid MF_MT_SUBTYPE = new(0xf7e34c9a, 0x42e8, 0x4714, 0xb7, 0x4b, 0xcb, 0x29, 0xd7, 0x2c, 0x35, 0xe5);
    private static readonly Guid MF_MT_FRAME_SIZE = new(0x1652c33d, 0xd6b2, 0x4012, 0xb8, 0x34, 0x72, 0x03, 0x08, 0x49, 0xa3, 0x7d);
    private static readonly Guid MF_MT_FRAME_RATE = new(0xc459a2e8, 0x3d2c, 0x4e44, 0xb1, 0x32, 0xfe, 0xe5, 0x15, 0x6c, 0x7b, 0xb0);
    private static readonly Guid MF_MT_INTERLACE_MODE = new(0xe2724bb8, 0xe676, 0x4806, 0xb4, 0xb2, 0xa8, 0xd6, 0xef, 0xb4, 0x4c, 0xcd);
    private static readonly Guid MF_MT_YUV_MATRIX = new(0x3e23d450, 0x2c75, 0x4d25, 0xa0, 0x0e, 0xb9, 0x16, 0x70, 0xd1, 0x23, 0x27);
    private static readonly Guid MF_MT_VIDEO_NOMINAL_RANGE = new(0xc21b8ee5, 0xb956, 0x4071, 0x8d, 0xaf, 0x32, 0x5e, 0xdf, 0x5c, 0xab, 0x11);
    private static readonly Guid MF_MT_AVG_BITRATE = new(0x20332624, 0xfb0d, 0x4d9e, 0xbd, 0x0d, 0xcb, 0xf6, 0x78, 0x6c, 0x10, 0x2e);
    private static readonly Guid MF_MT_MPEG2_PROFILE = new(0xad76a80b, 0x2d5c, 0x4e0b, 0xb3, 0x75, 0x64, 0xe5, 0x20, 0x13, 0x70, 0x36);
    private static readonly Guid MF_TRANSFORM_ASYNC = new(0xf81a699a, 0x649a, 0x497d, 0x8c, 0x73, 0x29, 0xf8, 0xfe, 0xd6, 0xad, 0x7a);
    private static readonly Guid MF_TRANSFORM_ASYNC_UNLOCK = new(0xe5666d6b, 0x3422, 0x4eb6, 0xa4, 0x21, 0xda, 0x7d, 0xb1, 0xf8, 0xe2, 0x07);
    private static readonly Guid MFT_FRIENDLY_NAME_Attribute = new(0x314ffbae, 0x5b41, 0x4c95, 0x9c, 0x19, 0x4e, 0x7d, 0x58, 0x6f, 0xac, 0xe3);
    private static readonly Guid MFSampleExtension_CleanPoint = new(0x9cdf01d8, 0xa0f0, 0x43ba, 0xb0, 0x77, 0xea, 0xa0, 0x6c, 0xbd, 0x72, 0x8a);

    private static readonly Guid CODECAPI_AVLowLatencyMode = new(0x9c27891a, 0xed7a, 0x40e1, 0x88, 0xe8, 0xb2, 0x27, 0x27, 0xa0, 0x24, 0xee);
    private static readonly Guid CODECAPI_AVEncMPVDefaultBPictureCount = new(0x8d390aac, 0xdc5c, 0x4200, 0xb5, 0x7f, 0x81, 0x4d, 0x04, 0xba, 0xba, 0xb2);
    private static readonly Guid CODECAPI_AVEncCommonRateControlMode = new(0x1c0608e9, 0x370c, 0x4710, 0x8a, 0x58, 0xcb, 0x61, 0x81, 0xc4, 0x24, 0x23);
    private static readonly Guid CODECAPI_AVEncCommonMeanBitRate = new(0xf7222374, 0x2144, 0x4815, 0xb5, 0x50, 0xa3, 0x7f, 0x8e, 0x12, 0xee, 0x52);
    private static readonly Guid CODECAPI_AVEncCommonMaxBitRate = new(0x9651eae4, 0x39b9, 0x4ebf, 0x85, 0xef, 0xd7, 0xf4, 0x44, 0xec, 0x74, 0x65);
    private static readonly Guid CODECAPI_AVEncCommonQualityVsSpeed = new(0x98332df8, 0x03cd, 0x476b, 0x89, 0xfa, 0x3f, 0x9e, 0x44, 0x2d, 0xec, 0x9f);
    private static readonly Guid CODECAPI_AVEncVideoForceKeyFrame = new(0x398c1b98, 0x8353, 0x475a, 0x9e, 0xf2, 0x8f, 0x26, 0x5d, 0x26, 0x03, 0x45);
    private static readonly Guid CODECAPI_AVEncMPVGOPSize = new(0x95f31b26, 0x95a4, 0x41aa, 0x93, 0x03, 0x24, 0x6a, 0x7f, 0xc6, 0xee, 0xf1);

    private static readonly Guid IID_IMFTransform = new(0xbf94c121, 0x5b05, 0x4e6f, 0x80, 0x00, 0xba, 0x59, 0x89, 0x61, 0x41, 0x4d);
    private static readonly Guid IID_IMFMediaEventGenerator = new(0x2cd0bd52, 0xbcd5, 0x4b89, 0xb6, 0x2c, 0xea, 0xdc, 0x0c, 0x03, 0x1e, 0x7d);
    private static readonly Guid IID_ICodecAPI = new(0x901db4c7, 0x31ce, 0x41a2, 0x85, 0xdc, 0x8f, 0xa0, 0xbf, 0x41, 0xb8, 0xda);
    private static readonly Guid IID_IMFShutdown = new(0x97ec2ea4, 0x0dc1, 0x4939, 0x89, 0x80, 0x46, 0x70, 0xc9, 0x93, 0xc3, 0x33);
    private static readonly Guid IID_ID3D11Texture2D = new(0x6f15aaf2, 0xd208, 0x4e89, 0x9a, 0xb4, 0x48, 0x95, 0x35, 0xd3, 0x4f, 0x9c);

    [StructLayout(LayoutKind.Sequential)]
    private struct MFT_REGISTER_TYPE_INFO { public Guid guidMajorType, guidSubtype; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MFT_OUTPUT_STREAM_INFO { public uint dwFlags, cbSize, cbAlignment; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MFT_OUTPUT_DATA_BUFFER
    {
        public uint dwStreamID;
        public IntPtr pSample;
        public uint dwStatus;
        public IntPtr pEvents;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct VARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public short boolVal;
        [FieldOffset(8)] public uint ulVal;
    }

    [DllImport("mfplat.dll")] private static extern int MFStartup(uint version, uint dwFlags);
    [DllImport("mfplat.dll")] private static extern int MFShutdown();
    [DllImport("mfplat.dll")] private static extern int MFCreateDXGIDeviceManager(out uint resetToken, out IntPtr ppDeviceManager);
    [DllImport("mfplat.dll")] private static extern int MFTEnumEx(Guid guidCategory, uint flags, MFT_REGISTER_TYPE_INFO* pInputType, MFT_REGISTER_TYPE_INFO* pOutputType, out IntPtr* pppMFTActivate, out uint pcMFTActivate);
    [DllImport("mfplat.dll")] private static extern int MFCreateMediaType(out IntPtr ppMFType);
    [DllImport("mfplat.dll")] private static extern int MFCreateSample(out IntPtr ppIMFSample);
    [DllImport("mfplat.dll")] private static extern int MFCreateMemoryBuffer(uint cbMaxLength, out IntPtr ppBuffer);
    [DllImport("mfplat.dll")] private static extern int MFCreateDXGISurfaceBuffer(ref Guid riid, IntPtr punkSurface, uint uSubresourceIndex, int fBottomUpWhenLinear, out IntPtr ppBuffer);
    [DllImport("ole32.dll")] private static extern void CoTaskMemFree(IntPtr pv);

    public delegate void FrameEncodedHandler(ReadOnlySpan<byte> annexB, bool isKeyFrame, bool hasConfig, long timestampUs, int encodeUs);

    private readonly FrameEncodedHandler _onFrame;
    private readonly int _width, _height, _fps;
    private readonly long _frameDuration100ns;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly ConcurrentDictionary<long, long> _submitTicks = new();
    private readonly SemaphoreSlim _needInput = new(0);
    private readonly object _submitGate = new();

    private IntPtr _dxgiMgr;
    private IntPtr _mft;
    private IntPtr _eventGen;
    private IntPtr _codecApi;
    private bool _isAsync;
    private bool _providesSamples;
    private uint _outputBufSize;
    private bool _mfStarted;
    private volatile bool _running;
    private Thread? _eventThread;

    private byte[] _copyBuf = new byte[512 * 1024];
    private byte[] _prependBuf = new byte[512 * 1024];
    private byte[]? _cachedParamSets;
    private long _frameIndex;

    public DirectVideoCodec Codec { get; private set; }
    public string EncoderName { get; private set; } = "";
    public bool IntraRefresh => false;
    public bool IsHardware { get; private set; }

    public MediaFoundationGpuEncoder(
        ID3D11Device device,
        string adapterName,
        int width,
        int height,
        int fps,
        int bitrateMbps,
        DirectVideoCodec preferredCodec,
        FrameEncodedHandler onFrame)
    {
        _width = width;
        _height = height;
        _fps = Math.Clamp(fps, 10, 240);
        _frameDuration100ns = 10_000_000L / _fps;
        _onFrame = onFrame;

        int hr = MFStartup(MF_VERSION, MFSTARTUP_NOSOCKET);
        if (hr < 0) throw new InvalidOperationException($"MFStartup a échoué (0x{hr:X8}).");
        _mfStarted = true;

        try
        {
            hr = MFCreateDXGIDeviceManager(out uint resetToken, out _dxgiMgr);
            if (hr < 0) throw new InvalidOperationException($"MFCreateDXGIDeviceManager a échoué (0x{hr:X8}).");
            hr = DxgiMgrResetDevice(_dxgiMgr, device.NativePointer, resetToken);
            if (hr < 0) throw new InvalidOperationException($"IMFDXGIDeviceManager.ResetDevice a échoué (0x{hr:X8}).");

            // Essaie le codec préféré (ex. HEVC), puis bascule sur H.264 si indisponible sur ce GPU.
            var codecs = preferredCodec == DirectVideoCodec.Hevc
                ? new[] { DirectVideoCodec.Hevc, DirectVideoCodec.H264 }
                : new[] { DirectVideoCodec.H264, DirectVideoCodec.Hevc };

            Exception? lastEx = null;
            bool opened = false;
            foreach (var c in codecs)
            {
                try
                {
                    if (TryOpenHardwareEncoder(c, adapterName, (uint)Math.Clamp(bitrateMbps, 10, 250) * 1_000_000u))
                    {
                        Codec = c;
                        opened = true;
                        break;
                    }
                }
                catch (Exception ex)
                {
                    lastEx = ex;
                    ReleaseEncoder();
                }
            }

            if (!opened)
                throw new InvalidOperationException("Aucun encodeur vidéo matériel GPU compatible trouvé.", lastEx);

            _running = true;
            if (_isAsync)
            {
                _eventThread = new Thread(AsyncEventLoop)
                {
                    IsBackground = true,
                    Name = "Twinlane encodeur GPU",
                    Priority = ThreadPriority.Highest,
                };
                _eventThread.Start();
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private bool TryOpenHardwareEncoder(DirectVideoCodec codec, string adapterName, uint bitrateBps)
    {
        Guid subType = codec == DirectVideoCodec.Hevc ? MFVideoFormat_HEVC : MFVideoFormat_H264;
        var inInfo = new MFT_REGISTER_TYPE_INFO { guidMajorType = MFMediaType_Video, guidSubtype = MFVideoFormat_NV12 };
        var outInfo = new MFT_REGISTER_TYPE_INFO { guidMajorType = MFMediaType_Video, guidSubtype = subType };

        uint flags = MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER;
        int hr = MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER, flags, &inInfo, &outInfo, out IntPtr* activates, out uint count);
        if (hr < 0 || count == 0 || activates == null) return false;

        try
        {
            // Trie pour favoriser l'encodeur correspondant au constructeur du GPU capturé (NVIDIA / AMD / Intel).
            string vendor = adapterName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ? "NVIDIA"
                : adapterName.Contains("AMD", StringComparison.OrdinalIgnoreCase) || adapterName.Contains("Radeon", StringComparison.OrdinalIgnoreCase) ? "AMD"
                : adapterName.Contains("Intel", StringComparison.OrdinalIgnoreCase) ? "Intel"
                : "";

            int[] order = new int[count];
            for (int i = 0; i < count; i++) order[i] = i;
            if (vendor.Length > 0)
            {
                Array.Sort(order, (a, b) =>
                {
                    bool ma = GetFriendlyName(activates[a]).Contains(vendor, StringComparison.OrdinalIgnoreCase);
                    bool mb = GetFriendlyName(activates[b]).Contains(vendor, StringComparison.OrdinalIgnoreCase);
                    return mb.CompareTo(ma);
                });
            }

            foreach (int idx in order)
            {
                IntPtr act = activates[idx];
                string name = GetFriendlyName(act);
                Guid iidMft = IID_IMFTransform;
                if (ActivateObject(act, ref iidMft, out IntPtr mft) < 0 || mft == IntPtr.Zero) continue;

                try
                {
                    if (ConfigureMft(mft, name, codec, subType, bitrateBps))
                    {
                        EncoderName = name;
                        IsHardware = true;
                        Log.Info($"Encodeur GPU ouvert : {name} ({codec}, {_width}x{_height}@{_fps}, {bitrateBps / 1_000_000} Mbps, async={_isAsync})");
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn($"Encodeur {name} ({codec}) refusé : {ex.Message}");
                }
                ReleaseEncoder();
                if (_mft == IntPtr.Zero && mft != IntPtr.Zero) ComRelease(mft);
            }
            return false;
        }
        finally
        {
            for (uint i = 0; i < count; i++) ComRelease(activates[i]);
            CoTaskMemFree((IntPtr)activates);
        }
    }

    private bool ConfigureMft(IntPtr mft, string name, DirectVideoCodec codec, Guid outSubType, uint bitrateBps)
    {
        _mft = mft;

        // Déverrouillage MFT asynchrone (requis pour NVENC / AMD AMF / Intel QSV).
        if (MftGetAttributes(mft, out IntPtr attrs) >= 0 && attrs != IntPtr.Zero)
        {
            try
            {
                if (AttrGetUint32(attrs, MF_TRANSFORM_ASYNC, out uint asyncVal) >= 0 && asyncVal != 0)
                {
                    _isAsync = true;
                    AttrSetUint32(attrs, MF_TRANSFORM_ASYNC_UNLOCK, 1);
                }
            }
            finally { ComRelease(attrs); }
        }

        // Partage du périphérique D3D11 (zéro copie VRAM -> RAM).
        int hr = MftProcessMessage(mft, MFT_MESSAGE_SET_D3D_MANAGER, (nuint)_dxgiMgr);
        if (hr < 0)
        {
            Log.Warn($"{name} : MFT_MESSAGE_SET_D3D_MANAGER refusé (0x{hr:X8})");
            return false;
        }

        // Configuration basse latence via ICodecAPI avant de figer les types média.
        Guid iidCodec = IID_ICodecAPI;
        if (ComQueryInterface(mft, ref iidCodec, out _codecApi) >= 0 && _codecApi != IntPtr.Zero)
        {
            ApplyLowLatencyCodecSettings(bitrateBps);
        }

        // 1. Type de sortie (H.264 ou HEVC)
        hr = MFCreateMediaType(out IntPtr outType);
        if (hr < 0) return false;
        try
        {
            AttrSetGuid(outType, MF_MT_MAJOR_TYPE, MFMediaType_Video);
            AttrSetGuid(outType, MF_MT_SUBTYPE, outSubType);
            AttrSetUint32(outType, MF_MT_AVG_BITRATE, bitrateBps);
            AttrSetUint32(outType, MF_MT_INTERLACE_MODE, 2); // MFVideoInterlace_Progressive
            AttrSetUint64(outType, MF_MT_FRAME_SIZE, PackU64((uint)_width, (uint)_height));
            AttrSetUint64(outType, MF_MT_FRAME_RATE, PackU64((uint)_fps, 1));
            AttrSetUint32(outType, MF_MT_MPEG2_PROFILE, codec == DirectVideoCodec.Hevc ? 1u : 100u); // HEVC Main / H264 High

            hr = MftSetOutputType(mft, 0, outType, 0);
            if (hr < 0)
            {
                // Repli profil Main pour H.264 si High est refusé.
                if (codec == DirectVideoCodec.H264)
                {
                    AttrSetUint32(outType, MF_MT_MPEG2_PROFILE, 77u);
                    hr = MftSetOutputType(mft, 0, outType, 0);
                }
                if (hr < 0) return false;
            }
        }
        finally { ComRelease(outType); }

        // 2. Type d'entrée (NV12 BT.709)
        hr = MFCreateMediaType(out IntPtr inType);
        if (hr < 0) return false;
        try
        {
            AttrSetGuid(inType, MF_MT_MAJOR_TYPE, MFMediaType_Video);
            AttrSetGuid(inType, MF_MT_SUBTYPE, MFVideoFormat_NV12);
            AttrSetUint32(inType, MF_MT_INTERLACE_MODE, 2);
            AttrSetUint64(inType, MF_MT_FRAME_SIZE, PackU64((uint)_width, (uint)_height));
            AttrSetUint64(inType, MF_MT_FRAME_RATE, PackU64((uint)_fps, 1));
            AttrSetUint32(inType, MF_MT_YUV_MATRIX, 2);           // MFVideoTransferMatrix_BT709
            AttrSetUint32(inType, MF_MT_VIDEO_NOMINAL_RANGE, 2);  // MFNominalRange_16_235

            hr = MftSetInputType(mft, 0, inType, 0);
            if (hr < 0) return false;
        }
        finally { ComRelease(inType); }

        // Ré-applique les paramètres basse latence après négociation (certains pilotes les réinitialisent au SetInputType).
        if (_codecApi != IntPtr.Zero) ApplyLowLatencyCodecSettings(bitrateBps);

        MftGetOutputStreamInfo(mft, 0, out MFT_OUTPUT_STREAM_INFO outStreamInfo);
        _providesSamples = (outStreamInfo.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
        _outputBufSize = Math.Max(outStreamInfo.cbSize, 1024u * 1024u);

        if (_isAsync)
        {
            Guid iidEg = IID_IMFMediaEventGenerator;
            hr = ComQueryInterface(mft, ref iidEg, out _eventGen);
            if (hr < 0 || _eventGen == IntPtr.Zero) return false;
        }

        hr = MftProcessMessage(mft, MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
        if (hr < 0) return false;
        hr = MftProcessMessage(mft, MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
        if (hr < 0) return false;

        return true;
    }

    private void ApplyLowLatencyCodecSettings(uint bitrateBps)
    {
        CodecSetBool(_codecApi, CODECAPI_AVLowLatencyMode, true);
        CodecSetUint32(_codecApi, CODECAPI_AVEncMPVDefaultBPictureCount, 0);
        CodecSetUint32(_codecApi, CODECAPI_AVEncCommonRateControlMode, 0); // CBR (zéro lissage multi-secondes)
        CodecSetUint32(_codecApi, CODECAPI_AVEncCommonMeanBitRate, bitrateBps);
        CodecSetUint32(_codecApi, CODECAPI_AVEncCommonMaxBitRate, bitrateBps);
        CodecSetUint32(_codecApi, CODECAPI_AVEncCommonQualityVsSpeed, 15); // Priorité vitesse / latence
        CodecSetUint32(_codecApi, CODECAPI_AVEncMPVGOPSize, (uint)(_fps * 2));
    }

    public bool TrySetBitrate(int bitrateMbps)
    {
        lock (_submitGate)
        {
            if (!_running || _codecApi == IntPtr.Zero) return false;
            uint bps = (uint)Math.Clamp(bitrateMbps, 10, 250) * 1_000_000u;
            CodecSetUint32(_codecApi, CODECAPI_AVEncCommonMaxBitRate, bps);
            return CodecSetUint32(_codecApi, CODECAPI_AVEncCommonMeanBitRate, bps) >= 0;
        }
    }

    public void ForceKeyFrame()
    {
        if (_codecApi != IntPtr.Zero)
            CodecSetUint32(_codecApi, CODECAPI_AVEncVideoForceKeyFrame, 1);
    }

    /// <summary>
    /// Soumet une texture NV12 déjà en VRAM à l'encodeur GPU sans aucune copie CPU.
    /// </summary>
    public bool EncodeTexture(ID3D11Texture2D nv12Texture, long timestampUs, bool forceKeyFrame)
    {
        if (!_running || _mft == IntPtr.Zero) return false;

        if (_isAsync)
        {
            // Attend que l'encodeur GPU signale qu'il accepte une image (quasi instantané en régime établi).
            if (!_needInput.Wait(50)) return false;
        }

        lock (_submitGate)
        {
            if (!_running || _mft == IntPtr.Zero) return false;
            if (forceKeyFrame) ForceKeyFrame();

            int hr = MFCreateSample(out IntPtr sample);
            if (hr < 0) return false;
            IntPtr dxgiBuf = IntPtr.Zero;
            try
            {
                Guid iidTex = IID_ID3D11Texture2D;
                hr = MFCreateDXGISurfaceBuffer(ref iidTex, nv12Texture.NativePointer, 0, 0, out dxgiBuf);
                if (hr < 0) return false;
                if (BufferGetMaxLength(dxgiBuf, out uint maxLen) >= 0 && maxLen > 0)
                    BufferSetCurrentLength(dxgiBuf, maxLen);

                SampleAddBuffer(sample, dxgiBuf);
                long sampleTime100ns = timestampUs * 10L;
                SampleSetTime(sample, sampleTime100ns);
                SampleSetDuration(sample, _frameDuration100ns);

                _submitTicks[sampleTime100ns] = _clock.ElapsedTicks;
                _frameIndex++;

                hr = MftProcessInput(_mft, 0, sample, 0);
                if (hr < 0)
                {
                    _submitTicks.TryRemove(sampleTime100ns, out _);
                    return false;
                }
            }
            finally
            {
                if (dxgiBuf != IntPtr.Zero) ComRelease(dxgiBuf);
                ComRelease(sample);
            }
        }

        if (!_isAsync) DrainSyncOutput();
        return true;
    }

    private void AsyncEventLoop()
    {
        // Une exception dans ce thread fermerait Twinlane : l'encodeur s'arrête et le moteur vidéo le recrée.
        try { PumpEvents(); }
        catch (Exception ex) { if (_running) Log.Error("Encodeur GPU : thread interrompu", ex); }
    }

    private void PumpEvents()
    {
        while (_running)
        {
            IntPtr evt = IntPtr.Zero;
            int hr = EventGenGetEvent(_eventGen, 0, out evt);
            if (hr == MF_E_SHUTDOWN || hr < 0 || evt == IntPtr.Zero)
            {
                if (_running) Log.Warn($"Encodeur GPU : fin d'événement (0x{hr:X8})");
                break;
            }
            try
            {
                EventGetType(evt, out uint evtType);
                if (evtType == METransformNeedInput)
                {
                    _needInput.Release();
                }
                else if (evtType == METransformHaveOutput)
                {
                    PullOneOutput();
                }
            }
            finally
            {
                ComRelease(evt);
            }
        }
    }

    private void DrainSyncOutput()
    {
        while (_running)
        {
            if (!PullOneOutput()) break;
        }
    }

    private bool PullOneOutput()
    {
        IntPtr allocSample = IntPtr.Zero;
        IntPtr allocBuf = IntPtr.Zero;
        try
        {
            var outData = new MFT_OUTPUT_DATA_BUFFER { dwStreamID = 0 };
            if (!_providesSamples)
            {
                if (MFCreateSample(out allocSample) < 0) return false;
                if (MFCreateMemoryBuffer(_outputBufSize, out allocBuf) < 0) return false;
                SampleAddBuffer(allocSample, allocBuf);
                outData.pSample = allocSample;
            }

            int hr = MftProcessOutput(_mft, 0, 1, &outData, out _);
            if (outData.pEvents != IntPtr.Zero) ComRelease(outData.pEvents);

            if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT) return false;
            if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
            {
                // Renégocie le type de sortie si le pilote l'exige.
                if (MftGetOutputAvailableType(_mft, 0, 0, out IntPtr newType) >= 0 && newType != IntPtr.Zero)
                {
                    MftSetOutputType(_mft, 0, newType, 0);
                    ComRelease(newType);
                }
                return true;
            }
            if (hr < 0 || outData.pSample == IntPtr.Zero) return false;

            IntPtr sample = outData.pSample;
            try
            {
                SampleGetTime(sample, out long sampleTime100ns);
                int encodeUs = 0;
                if (_submitTicks.TryRemove(sampleTime100ns, out long t0))
                {
                    encodeUs = (int)((_clock.ElapsedTicks - t0) * 1_000_000L / Stopwatch.Frequency);
                }
                if (_submitTicks.Count > 32) _submitTicks.Clear();

                bool cleanPoint = AttrGetUint32(sample, MFSampleExtension_CleanPoint, out uint cp) >= 0 && cp != 0;

                if (SampleConvertToContiguousBuffer(sample, out IntPtr contig) >= 0 && contig != IntPtr.Zero)
                {
                    try
                    {
                        if (BufferLock(contig, out IntPtr ptr, out _, out uint len) >= 0 && len > 0)
                        {
                            try
                            {
                                if (_copyBuf.Length < (int)len) _copyBuf = new byte[Math.Max((int)len, _copyBuf.Length * 2)];
                                new ReadOnlySpan<byte>((void*)ptr, (int)len).CopyTo(_copyBuf);
                                if (_running) EmitAnnexB(_copyBuf.AsSpan(0, (int)len), cleanPoint, sampleTime100ns / 10L, encodeUs);
                            }
                            finally { BufferUnlock(contig); }
                        }
                    }
                    finally { ComRelease(contig); }
                }
            }
            finally
            {
                if (_providesSamples) ComRelease(sample);
            }
            return true;
        }
        finally
        {
            if (allocBuf != IntPtr.Zero) ComRelease(allocBuf);
            if (allocSample != IntPtr.Zero) ComRelease(allocSample);
        }
    }

    private void EmitAnnexB(ReadOnlySpan<byte> frame, bool cleanPoint, long timestampUs, int encodeUs)
    {
        AnalyzeAnnexB(frame, Codec, out bool hasParamSets, out bool hasIdr, out int paramSetsEnd);
        bool isKey = cleanPoint || hasIdr;

        if (hasParamSets && paramSetsEnd > 0)
        {
            _cachedParamSets = frame.Slice(0, paramSetsEnd).ToArray();
        }

        // Garantit qu'une image clé contient toujours VPS/SPS/PPS pour qu'un nouvel OBS décode dès la 1re image.
        if (isKey && !hasParamSets && _cachedParamSets != null)
        {
            int total = _cachedParamSets.Length + frame.Length;
            if (_prependBuf.Length < total) _prependBuf = new byte[total];
            _cachedParamSets.CopyTo(_prependBuf, 0);
            frame.CopyTo(_prependBuf.AsSpan(_cachedParamSets.Length));
            _onFrame(_prependBuf.AsSpan(0, total), true, true, timestampUs, encodeUs);
            return;
        }

        _onFrame(frame, isKey, hasParamSets, timestampUs, encodeUs);
    }

    private static void AnalyzeAnnexB(ReadOnlySpan<byte> data, DirectVideoCodec codec, out bool hasParamSets, out bool hasIdr, out int paramSetsEnd)
    {
        hasParamSets = false;
        hasIdr = false;
        paramSetsEnd = 0;

        int i = 0;
        while (i + 4 < data.Length)
        {
            int scLen = 0;
            if (data[i] == 0 && data[i + 1] == 0)
            {
                if (data[i + 2] == 1) scLen = 3;
                else if (i + 3 < data.Length && data[i + 2] == 0 && data[i + 3] == 1) scLen = 4;
            }
            if (scLen == 0) { i++; continue; }

            int nalStart = i;
            int hdrIdx = i + scLen;
            if (hdrIdx >= data.Length) break;

            int next = FindNextStartCode(data, hdrIdx + 1);

            if (codec == DirectVideoCodec.H264)
            {
                int nalType = data[hdrIdx] & 0x1F;
                if (nalType == 7 || nalType == 8) { hasParamSets = true; paramSetsEnd = next; }
                else if (nalType == 5) hasIdr = true;
            }
            else
            {
                int nalType = (data[hdrIdx] >> 1) & 0x3F;
                if (nalType is 32 or 33 or 34) { hasParamSets = true; paramSetsEnd = next; }
                else if (nalType is 19 or 20 or 21) hasIdr = true;
            }
            i = next;
        }
    }

    private static int FindNextStartCode(ReadOnlySpan<byte> data, int start)
    {
        for (int i = start; i + 3 < data.Length; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0 && (data[i + 2] == 1 || (data[i + 2] == 0 && data[i + 3] == 1)))
                return i;
        }
        return data.Length;
    }

    private static ulong PackU64(uint hi, uint lo) => ((ulong)hi << 32) | lo;

    private static string GetFriendlyName(IntPtr attrs)
    {
        if (AttrGetAllocatedString(attrs, MFT_FRIENDLY_NAME_Attribute, out IntPtr pwsz, out _) >= 0 && pwsz != IntPtr.Zero)
        {
            try { return Marshal.PtrToStringUni(pwsz) ?? "GPU"; }
            finally { CoTaskMemFree(pwsz); }
        }
        return "GPU";
    }

    private void ReleaseEncoder()
    {
        if (_codecApi != IntPtr.Zero) { ComRelease(_codecApi); _codecApi = IntPtr.Zero; }
        if (_eventGen != IntPtr.Zero) { ComRelease(_eventGen); _eventGen = IntPtr.Zero; }
        if (_mft != IntPtr.Zero) { ComRelease(_mft); _mft = IntPtr.Zero; }
        _isAsync = false;
    }

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _running = false;
        if (_mft != IntPtr.Zero)
        {
            try
            {
                MftProcessMessage(_mft, MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
                MftProcessMessage(_mft, MFT_MESSAGE_COMMAND_FLUSH, 0);
                Guid iidShutdown = IID_IMFShutdown;
                if (ComQueryInterface(_mft, ref iidShutdown, out IntPtr shutdown) >= 0 && shutdown != IntPtr.Zero)
                {
                    try { ((delegate* unmanaged[Stdcall]<IntPtr, int>)Vtbl(shutdown)[3])(shutdown); }
                    finally { ComRelease(shutdown); }
                }
            }
            catch { /* ignoré */ }
        }
        if (_eventThread != null && !_eventThread.Join(1000))
        {
            // Pilote bloqué : libérer ce qu'il utilise encore ferait planter Twinlane. On préfère perdre un peu de mémoire.
            Log.Warn("Encodeur GPU : le pilote ne rend pas la main, ressources abandonnées");
            return;
        }
        _eventThread = null;
        ReleaseEncoder();
        if (_dxgiMgr != IntPtr.Zero) { ComRelease(_dxgiMgr); _dxgiMgr = IntPtr.Zero; }
        if (_mfStarted) { MFShutdown(); _mfStarted = false; }
        _needInput.Dispose();
    }

    // Appels directs aux tables virtuelles COM (zéro marshaling RCW, thread-safe MTA).

    private static IntPtr* Vtbl(IntPtr p) => *(IntPtr**)p;

    private static int ComQueryInterface(IntPtr p, ref Guid iid, out IntPtr ppv) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, out IntPtr, int>)Vtbl(p)[0])(p, (Guid*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref iid), out ppv);

    private static uint ComRelease(IntPtr p) =>
        p == IntPtr.Zero ? 0 : ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Vtbl(p)[2])(p);

    private static int DxgiMgrResetDevice(IntPtr mgr, IntPtr dev, uint token) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int>)Vtbl(mgr)[7])(mgr, dev, token);

    private static int AttrGetUint32(IntPtr a, Guid key, out uint val) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, out uint, int>)Vtbl(a)[7])(a, &key, out val);

    private static int AttrGetAllocatedString(IntPtr a, Guid key, out IntPtr pwsz, out uint len) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, out IntPtr, out uint, int>)Vtbl(a)[13])(a, &key, out pwsz, out len);

    private static int AttrSetUint32(IntPtr a, Guid key, uint val) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, uint, int>)Vtbl(a)[21])(a, &key, val);

    private static int AttrSetUint64(IntPtr a, Guid key, ulong val) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, ulong, int>)Vtbl(a)[22])(a, &key, val);

    private static int AttrSetGuid(IntPtr a, Guid key, Guid val) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, Guid*, int>)Vtbl(a)[24])(a, &key, &val);

    private static int ActivateObject(IntPtr act, ref Guid riid, out IntPtr ppv) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, out IntPtr, int>)Vtbl(act)[33])(act, (Guid*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref riid), out ppv);

    private static int MftGetOutputStreamInfo(IntPtr mft, uint id, out MFT_OUTPUT_STREAM_INFO info) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, out MFT_OUTPUT_STREAM_INFO, int>)Vtbl(mft)[7])(mft, id, out info);

    private static int MftGetAttributes(IntPtr mft, out IntPtr attrs) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)Vtbl(mft)[8])(mft, out attrs);

    private static int MftGetOutputAvailableType(IntPtr mft, uint id, uint idx, out IntPtr type) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, out IntPtr, int>)Vtbl(mft)[14])(mft, id, idx, out type);

    private static int MftSetInputType(IntPtr mft, uint id, IntPtr type, uint flags) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint, int>)Vtbl(mft)[15])(mft, id, type, flags);

    private static int MftSetOutputType(IntPtr mft, uint id, IntPtr type, uint flags) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint, int>)Vtbl(mft)[16])(mft, id, type, flags);

    private static int MftProcessMessage(IntPtr mft, uint msg, nuint param) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, nuint, int>)Vtbl(mft)[23])(mft, msg, param);

    private static int MftProcessInput(IntPtr mft, uint id, IntPtr sample, uint flags) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint, int>)Vtbl(mft)[24])(mft, id, sample, flags);

    private static int MftProcessOutput(IntPtr mft, uint flags, uint count, MFT_OUTPUT_DATA_BUFFER* bufs, out uint status) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, MFT_OUTPUT_DATA_BUFFER*, out uint, int>)Vtbl(mft)[25])(mft, flags, count, bufs, out status);

    private static int EventGenGetEvent(IntPtr eg, uint flags, out IntPtr evt) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)Vtbl(eg)[3])(eg, flags, out evt);

    private static int EventGetType(IntPtr evt, out uint type) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, out uint, int>)Vtbl(evt)[33])(evt, out type);

    private static int SampleGetTime(IntPtr s, out long time) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, out long, int>)Vtbl(s)[35])(s, out time);

    private static int SampleSetTime(IntPtr s, long time) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, long, int>)Vtbl(s)[36])(s, time);

    private static int SampleSetDuration(IntPtr s, long dur) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, long, int>)Vtbl(s)[38])(s, dur);

    private static int SampleConvertToContiguousBuffer(IntPtr s, out IntPtr buf) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)Vtbl(s)[41])(s, out buf);

    private static int SampleAddBuffer(IntPtr s, IntPtr buf) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Vtbl(s)[42])(s, buf);

    private static int BufferLock(IntPtr b, out IntPtr ptr, out uint maxLen, out uint curLen) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, out uint, out uint, int>)Vtbl(b)[3])(b, out ptr, out maxLen, out curLen);

    private static int BufferUnlock(IntPtr b) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, int>)Vtbl(b)[4])(b);

    private static int BufferSetCurrentLength(IntPtr b, uint len) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)Vtbl(b)[6])(b, len);

    private static int BufferGetMaxLength(IntPtr b, out uint maxLen) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, out uint, int>)Vtbl(b)[7])(b, out maxLen);

    private static int CodecSetBool(IntPtr api, Guid param, bool val)
    {
        var v = new VARIANT { vt = 11 /* VT_BOOL */, boolVal = val ? (short)-1 : (short)0 };
        return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, VARIANT*, int>)Vtbl(api)[9])(api, &param, &v);
    }

    private static int CodecSetUint32(IntPtr api, Guid param, uint val)
    {
        var v = new VARIANT { vt = 19 /* VT_UI4 */, ulVal = val };
        return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, VARIANT*, int>)Vtbl(api)[9])(api, &param, &v);
    }
}
