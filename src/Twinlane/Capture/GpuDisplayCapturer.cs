using System;
using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

using static Twinlane.Util.Loc;

namespace Twinlane.Capture;

/// <summary>
/// Capture d'écran 100 % GPU (zéro copie RAM) pour le mode Twinlane Direct :
/// - DXGI Desktop Duplication pilotée par événement (réveil immédiat à l'arrivée d'une image du jeu).
/// - Incrustation du curseur en HLSL (uniquement si visible).
/// - Mise à l'échelle + conversion BGRA → NV12 (BT.709) matérielle via ID3D11VideoProcessor.
/// - Sortie directe dans un anneau de textures NV12 en VRAM prêtes pour l'encodeur GPU (NVENC/AMF/QSV).
/// </summary>
public sealed unsafe class GpuDisplayCapturer : IDisposable
{
    private const int PoolSize = 4;
    private const uint ShapeMonochrome = 1, ShapeColor = 2, ShapeMaskedColor = 4;

    private const string BgraCursorShader = @"
cbuffer Params : register(b0)
{
    float4 curRect; // x, y, w, h (pixels source)
    float4 srcInfo; // srcW, srcH, cursorVisible, 0
};
Texture2D srcTex : register(t0);
Texture2D curTex : register(t1);
SamplerState smp : register(s0);

float4 VS(uint id : SV_VertexID) : SV_POSITION
{
    float2 uv = float2((id << 1) & 2, id & 2);
    return float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
}

float4 PS(float4 pos : SV_POSITION) : SV_TARGET
{
    float2 uv = pos.xy / srcInfo.xy;
    float4 c = srcTex.SampleLevel(smp, uv, 0);
    if (srcInfo.z > 0.5)
    {
        float2 cp = pos.xy - curRect.xy;
        if (cp.x >= 0 && cp.y >= 0 && cp.x < curRect.z && cp.y < curRect.w)
        {
            float4 k = curTex.Load(int3(int2(cp), 0));
            if (k.a < 0.002 && k.r > 0.5) c.rgb = 1.0 - c.rgb;
            else c.rgb = lerp(c.rgb, k.rgb, k.a);
        }
    }
    return float4(saturate(c.rgb), 1.0);
}
";

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorShaderParams
    {
        public float CurX, CurY, CurW, CurH;
        public float SrcW, SrcH, CursorVisible, Pad;
    }

    private readonly bool _showCursor;
    private readonly string _deviceName;
    private ID3D11Device _device = null!;
    private ID3D11DeviceContext _ctx = null!;
    private ID3D11VideoDevice _videoDev = null!;
    private ID3D11VideoContext _videoCtx = null!;
    private ID3D11VideoProcessorEnumerator _vpEnum = null!;
    private ID3D11VideoProcessor _vp = null!;
    private IDXGIOutputDuplication? _dup;

    private ID3D11Texture2D _frameTex = null!;
    private ID3D11ShaderResourceView _frameSrv = null!;
    private ID3D11VideoProcessorInputView _frameVpIn = null!;

    private ID3D11Texture2D _compTex = null!;
    private ID3D11RenderTargetView _compRtv = null!;
    private ID3D11VideoProcessorInputView _compVpIn = null!;

    private readonly ID3D11Texture2D[] _nv12Pool = new ID3D11Texture2D[PoolSize];
    private readonly ID3D11VideoProcessorOutputView[] _nv12OutViews = new ID3D11VideoProcessorOutputView[PoolSize];
    private readonly VideoProcessorStream[] _vpStreams = new VideoProcessorStream[1];
    private int _poolIdx;

    private ID3D11VertexShader _vs = null!;
    private ID3D11PixelShader _ps = null!;
    private ID3D11SamplerState _sampler = null!;
    private ID3D11Buffer _cbuffer = null!;

    private ID3D11Texture2D? _cursorTex;
    private ID3D11ShaderResourceView? _cursorSrv;
    private int _cursorW, _cursorH, _cursorX, _cursorY;
    private bool _cursorVisible;
    private byte[] _shapeBuffer = new byte[64 * 64 * 4];
    private bool _hasDesktopImage;

    public ID3D11Device Device => _device;
    public ID3D11DeviceContext Context => _ctx;
    public int SourceWidth { get; private set; }
    public int SourceHeight { get; private set; }
    public int OutputWidth { get; private set; }
    public int OutputHeight { get; private set; }
    public string AdapterName { get; private set; } = "";
    public int GpuPriority { get; private set; }

    public GpuDisplayCapturer(DisplayInfo display, int targetHeight, bool showCursor, bool lowGpuPriority = false)
    {
        _showCursor = showCursor;
        _deviceName = display.DeviceName;
        try
        {
            Initialize(display, targetHeight);
            if (lowGpuPriority) LowerGpuPriority();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void Initialize(DisplayInfo display, int targetHeight)
    {
        using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        IDXGIAdapter1? foundAdapter = null;
        IDXGIOutput? foundOutput = null;

        for (uint a = 0; foundOutput == null && factory.EnumAdapters1(a, out IDXGIAdapter1? adapter).Success; a++)
        {
            for (uint o = 0; adapter!.EnumOutputs(o, out IDXGIOutput? output).Success; o++)
            {
                if (string.Equals(output!.Description.DeviceName, display.DeviceName, StringComparison.OrdinalIgnoreCase))
                {
                    foundAdapter = adapter;
                    foundOutput = output;
                    break;
                }
                output.Dispose();
            }
            if (foundOutput == null) adapter.Dispose();
        }

        if (foundAdapter == null || foundOutput == null)
            throw new CaptureLostException(T($"Écran {display.DeviceName} introuvable.", $"Display {display.DeviceName} not found."));

        using (foundAdapter)
        using (foundOutput)
        {
            AdapterName = foundAdapter.Description1.Description;
            var levels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 };
            // VideoSupport requis pour ID3D11VideoProcessor et le partage DXGI avec Media Foundation.
            D3D11.D3D11CreateDevice(foundAdapter, DriverType.Unknown,
                DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                levels, out ID3D11Device? device, out ID3D11DeviceContext? ctx).CheckError();
            _device = device!;
            _ctx = ctx!;

            // Indispensable : l'encodeur GPU Media Foundation accède au périphérique D3D11 depuis ses propres threads.
            using (var mt = _device.QueryInterface<ID3D11Multithread>())
                mt.SetMultithreadProtected(true);

            using IDXGIOutput1 output1 = foundOutput.QueryInterface<IDXGIOutput1>();
            try
            {
                _dup = output1.DuplicateOutput(_device);
            }
            catch (SharpGen.Runtime.SharpGenException ex) when (ex.ResultCode == Vortice.DXGI.ResultCode.NotCurrentlyAvailable)
            {
                throw new InvalidOperationException(T("Trop d'applications capturent déjà cet écran.", "Too many applications are already capturing this display."), ex);
            }
            catch (SharpGen.Runtime.SharpGenException ex) when (ex.ResultCode == Vortice.DXGI.ResultCode.Unsupported)
            {
                throw new InvalidOperationException(
                    T("Capture non supportée sur cet écran (PC portable hybride ? Force Twinlane sur le GPU qui pilote l'écran).", "Capture is not supported on this display (hybrid laptop? Assign Twinlane to the GPU driving the display)."), ex);
            }
            catch (SharpGen.Runtime.SharpGenException ex)
            {
                throw new CaptureLostException(T("Écran momentanément indisponible : ", "Display temporarily unavailable: ") + ex.Message);
            }
        }

        var dd = _dup.Description;
        SourceWidth = (int)dd.ModeDescription.Width;
        SourceHeight = (int)dd.ModeDescription.Height;

        int outH = SourceHeight, outW = SourceWidth;
        if (targetHeight > 0 && targetHeight < SourceHeight)
        {
            outH = targetHeight;
            outW = (int)Math.Round(SourceWidth * (double)targetHeight / SourceHeight);
        }
        // NV12 exige largeur et hauteur paires.
        outW &= ~1;
        outH &= ~1;
        OutputWidth = Math.Max(outW, 16);
        OutputHeight = Math.Max(outH, 16);

        CreateDeviceResources();
        CreateInputAndProcessorResources();
        AcquireDesktop(250);
    }

    /// <summary>
    /// Réacquiert la capture DXGI sur le même périphérique D3D11 (ex. bascule plein écran / 4:3 étiré en jeu)
    /// sans recréer les textures NV12 de sortie ni l'encodeur GPU : la sortie reste à taille fixe pour OBS.
    /// </summary>
    public bool TryReacquireInPlace()
    {
        try
        {
            _dup?.Dispose();
            _dup = null;
            _hasDesktopImage = false;

            using var dxgiDev = _device.QueryInterface<IDXGIDevice>();
            using var adapter = dxgiDev.GetAdapter();
            IDXGIOutput? found = null;
            for (uint o = 0; adapter.EnumOutputs(o, out IDXGIOutput? output).Success; o++)
            {
                if (string.Equals(output!.Description.DeviceName, _deviceName, StringComparison.OrdinalIgnoreCase))
                {
                    found = output;
                    break;
                }
                output.Dispose();
            }
            if (found == null) return false;

            using (found)
            using (var output1 = found.QueryInterface<IDXGIOutput1>())
            {
                _dup = output1.DuplicateOutput(_device);
            }

            var dd = _dup.Description;
            int newW = (int)dd.ModeDescription.Width;
            int newH = (int)dd.ModeDescription.Height;
            if (newW <= 0 || newH <= 0) return false;

            if (newW != SourceWidth || newH != SourceHeight)
            {
                int oldW = SourceWidth, oldH = SourceHeight;
                SourceWidth = newW;
                SourceHeight = newH;
                CreateInputAndProcessorResources();
                Util.Log.Info($"Résolution écran adaptée à la volée : {oldW}x{oldH} → {newW}x{newH} (sortie maintenue en {OutputWidth}x{OutputHeight})");
            }

            AcquireDesktop(150);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void LowerGpuPriority()
    {
        try
        {
            using var dxgi = _device.QueryInterface<IDXGIDevice>();
            dxgi.SetGPUThreadPriority(-7);
            dxgi.GetGPUThreadPriority(out int p);
            GpuPriority = p;
        }
        catch { /* ignoré */ }
    }

    private void CreateDeviceResources()
    {
        _videoDev = _device.QueryInterface<ID3D11VideoDevice>();
        _videoCtx = _ctx.QueryInterface<ID3D11VideoContext>();

        var nv12Desc = new Texture2DDescription
        {
            Width = (uint)OutputWidth,
            Height = (uint)OutputHeight,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.NV12,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
        };
        for (int i = 0; i < PoolSize; i++)
            _nv12Pool[i] = _device.CreateTexture2D(nv12Desc);

        var vsCode = Compiler.Compile(BgraCursorShader, "VS", "cursor.hlsl", "vs_5_0");
        var psCode = Compiler.Compile(BgraCursorShader, "PS", "cursor.hlsl", "ps_5_0");
        _vs = _device.CreateVertexShader(vsCode.Span);
        _ps = _device.CreatePixelShader(psCode.Span);
        _sampler = _device.CreateSamplerState(SamplerDescription.PointClamp);
        _cbuffer = _device.CreateBuffer(new BufferDescription(
            (uint)((Marshal.SizeOf<CursorShaderParams>() + 15) & ~15), BindFlags.ConstantBuffer, ResourceUsage.Default));
    }

    private void DisposeInputAndProcessorResources()
    {
        for (int i = 0; i < PoolSize; i++)
        {
            _nv12OutViews[i]?.Dispose();
            _nv12OutViews[i] = null!;
        }
        _compVpIn?.Dispose(); _compVpIn = null!;
        _frameVpIn?.Dispose(); _frameVpIn = null!;
        _vp?.Dispose(); _vp = null!;
        _vpEnum?.Dispose(); _vpEnum = null!;
        _compRtv?.Dispose(); _compRtv = null!;
        _compTex?.Dispose(); _compTex = null!;
        _frameSrv?.Dispose(); _frameSrv = null!;
        _frameTex?.Dispose(); _frameTex = null!;
    }

    private void CreateInputAndProcessorResources()
    {
        DisposeInputAndProcessorResources();

        var bgraDesc = new Texture2DDescription
        {
            Width = (uint)SourceWidth,
            Height = (uint)SourceHeight,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
        };
        _frameTex = _device.CreateTexture2D(bgraDesc);
        _frameSrv = _device.CreateShaderResourceView(_frameTex);

        _compTex = _device.CreateTexture2D(bgraDesc);
        _compRtv = _device.CreateRenderTargetView(_compTex);

        var vpDesc = new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputWidth = (uint)SourceWidth,
            InputHeight = (uint)SourceHeight,
            OutputWidth = (uint)OutputWidth,
            OutputHeight = (uint)OutputHeight,
            Usage = VideoUsage.PlaybackNormal,
        };
        _vpEnum = _videoDev.CreateVideoProcessorEnumerator(vpDesc);
        _vp = _videoDev.CreateVideoProcessor(_vpEnum, 0);

        // Conversion BGRA pleine plage → NV12 BT.709 plage limitée (standard H.264/HEVC).
        _videoCtx.VideoProcessorSetStreamColorSpace(_vp, 0, new VideoProcessorColorSpace
        {
            Usage = 0,         // Lecture
            RGB_Range = 0,     // 0..255 pleine plage en entrée
            YCbCr_Matrix = 1,  // BT.709
            YCbCr_xvYCC = 0,
            Nominal_Range = 2, // 0..255
        });
        _videoCtx.VideoProcessorSetOutputColorSpace(_vp, new VideoProcessorColorSpace
        {
            Usage = 0,
            RGB_Range = 0,
            YCbCr_Matrix = 1,  // BT.709
            YCbCr_xvYCC = 0,
            Nominal_Range = 1, // 16..235 plage limitée vidéo
        });
        _videoCtx.VideoProcessorSetStreamAutoProcessingMode(_vp, 0, false);

        var inViewDesc = new VideoProcessorInputViewDescription
        {
            FourCC = 0,
            ViewDimension = VideoProcessorInputViewDimension.Texture2D,
            Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = 0 },
        };
        _frameVpIn = _videoDev.CreateVideoProcessorInputView(_frameTex, _vpEnum, inViewDesc);
        _compVpIn = _videoDev.CreateVideoProcessorInputView(_compTex, _vpEnum, inViewDesc);

        var outViewDesc = new VideoProcessorOutputViewDescription
        {
            ViewDimension = VideoProcessorOutputViewDimension.Texture2D,
            Texture2D = new Texture2DVideoProcessorOutputView { MipSlice = 0 },
        };
        for (int i = 0; i < PoolSize; i++)
            _nv12OutViews[i] = _videoDev.CreateVideoProcessorOutputView(_nv12Pool[i], _vpEnum, outViewDesc);
    }

    private bool AcquireDesktop(uint timeoutMs)
    {
        if (_dup == null) throw new CaptureLostException("Duplication inactive.");
        var hr = _dup.AcquireNextFrame(timeoutMs, out OutduplFrameInfo info, out IDXGIResource? resource);
        if (hr == Vortice.DXGI.ResultCode.WaitTimeout) return false;
        if (hr == Vortice.DXGI.ResultCode.AccessLost || hr == Vortice.DXGI.ResultCode.DeviceRemoved || hr == Vortice.DXGI.ResultCode.DeviceReset)
            throw new CaptureLostException(T("Accès à l'écran perdu.", "Lost access to the display."));
        hr.CheckError();

        bool changed = false;
        try
        {
            if (info.LastPresentTime != 0 || !_hasDesktopImage)
            {
                using var tex = resource!.QueryInterface<ID3D11Texture2D>();
                _ctx.CopyResource(_frameTex, tex);
                _hasDesktopImage = true;
                changed = true;
            }
            if (_showCursor)
            {
                changed |= info.LastMouseUpdateTime != 0 || info.PointerShapeBufferSize != 0;
                UpdateCursor(info);
            }
        }
        finally
        {
            resource?.Dispose();
            _dup.ReleaseFrame();
        }
        return changed;
    }

    /// <summary>
    /// Attend au plus <paramref name="waitTimeoutMs"/> qu'une nouvelle image apparaisse à l'écran,
    /// puis produit la texture NV12 directement en VRAM.
    /// Retourne false si rien n'a changé et <paramref name="forceProduce"/> est faux.
    /// </summary>
    public bool CaptureNv12(uint waitTimeoutMs, bool forceProduce, out ID3D11Texture2D nv12Texture, out bool changed)
    {
        changed = AcquireDesktop(waitTimeoutMs);
        if (!changed && !forceProduce)
        {
            nv12Texture = null!;
            return false;
        }
        if (!_hasDesktopImage)
        {
            nv12Texture = null!;
            return false;
        }

        bool drawCursor = _showCursor && _cursorVisible && _cursorSrv != null;
        ID3D11VideoProcessorInputView vpInput = _frameVpIn;

        if (drawCursor)
        {
            var p = new CursorShaderParams
            {
                CurX = _cursorX,
                CurY = _cursorY,
                CurW = _cursorW,
                CurH = _cursorH,
                SrcW = SourceWidth,
                SrcH = SourceHeight,
                CursorVisible = 1f,
            };
            _ctx.UpdateSubresource(in p, _cbuffer);
            _ctx.OMSetRenderTargets(_compRtv);
            _ctx.RSSetViewport(new Viewport(0, 0, SourceWidth, SourceHeight));
            _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            _ctx.IASetInputLayout(null);
            _ctx.VSSetShader(_vs);
            _ctx.PSSetShader(_ps);
            _ctx.PSSetConstantBuffer(0, _cbuffer);
            _ctx.PSSetSampler(0, _sampler);
            _ctx.PSSetShaderResource(0, _frameSrv);
            _ctx.PSSetShaderResource(1, _cursorSrv!);
            _ctx.Draw(3, 0);
            _ctx.PSSetShaderResource(0, null!);
            _ctx.PSSetShaderResource(1, null!);
            _ctx.OMSetRenderTargets((ID3D11RenderTargetView)null!);
            vpInput = _compVpIn;
        }

        int slot = _poolIdx;
        _poolIdx = (_poolIdx + 1) % PoolSize;

        _vpStreams[0] = new VideoProcessorStream
        {
            Enable = true,
            InputSurface = vpInput,
        };
        _videoCtx.VideoProcessorBlt(_vp, _nv12OutViews[slot], 0, 1, _vpStreams);
        _ctx.Flush();

        nv12Texture = _nv12Pool[slot];
        return true;
    }

    private void UpdateCursor(in OutduplFrameInfo info)
    {
        if (info.LastMouseUpdateTime != 0)
        {
            _cursorVisible = info.PointerPosition.Visible;
            if (_cursorVisible)
            {
                _cursorX = info.PointerPosition.Position.X;
                _cursorY = info.PointerPosition.Position.Y;
            }
        }
        if (info.PointerShapeBufferSize == 0) return;
        if (_shapeBuffer.Length < info.PointerShapeBufferSize) _shapeBuffer = new byte[info.PointerShapeBufferSize];

        OutduplPointerShapeInfo shape;
        fixed (byte* p = _shapeBuffer)
        {
            var hr = _dup!.GetFramePointerShape((uint)_shapeBuffer.Length, (IntPtr)p, out _, out shape);
            if (hr.Failure) return;
        }
        BuildCursorTexture(shape);
    }

    private void BuildCursorTexture(in OutduplPointerShapeInfo shape)
    {
        int w = (int)shape.Width;
        int h = shape.Type == ShapeMonochrome ? (int)shape.Height / 2 : (int)shape.Height;
        int pitch = (int)shape.Pitch;
        if (w <= 0 || h <= 0) return;

        var rgba = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                byte r = 0, g = 0, b = 0, a = 0;
                if (shape.Type == ShapeColor)
                {
                    int s = y * pitch + x * 4;
                    b = _shapeBuffer[s]; g = _shapeBuffer[s + 1]; r = _shapeBuffer[s + 2]; a = _shapeBuffer[s + 3];
                }
                else if (shape.Type == ShapeMaskedColor)
                {
                    int s = y * pitch + x * 4;
                    byte sb = _shapeBuffer[s], sg = _shapeBuffer[s + 1], sr = _shapeBuffer[s + 2], mask = _shapeBuffer[s + 3];
                    if (mask == 0) { r = sr; g = sg; b = sb; a = 255; }
                    else if ((sr | sg | sb) != 0) { r = 255; a = 0; }
                }
                else
                {
                    int bit = 0x80 >> (x & 7);
                    bool andBit = (_shapeBuffer[y * pitch + (x >> 3)] & bit) != 0;
                    bool xorBit = (_shapeBuffer[(y + h) * pitch + (x >> 3)] & bit) != 0;
                    if (!andBit) { byte v = xorBit ? (byte)255 : (byte)0; r = g = b = v; a = 255; }
                    else if (xorBit) { r = 255; a = 0; }
                }
                rgba[o] = r; rgba[o + 1] = g; rgba[o + 2] = b; rgba[o + 3] = a;
            }
        }

        _cursorSrv?.Dispose();
        _cursorTex?.Dispose();
        fixed (byte* p = rgba)
        {
            _cursorTex = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)w,
                Height = (uint)h,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.R8G8B8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Immutable,
                BindFlags = BindFlags.ShaderResource,
            }, new SubresourceData((IntPtr)p, (uint)(w * 4)));
        }
        _cursorSrv = _device.CreateShaderResourceView(_cursorTex);
        _cursorW = w;
        _cursorH = h;
    }

    public void Dispose()
    {
        _cursorSrv?.Dispose();
        _cursorTex?.Dispose();
        _cbuffer?.Dispose();
        _sampler?.Dispose();
        _ps?.Dispose();
        _vs?.Dispose();
        foreach (var v in _nv12OutViews) v?.Dispose();
        foreach (var t in _nv12Pool) t?.Dispose();
        _compVpIn?.Dispose();
        _compRtv?.Dispose();
        _compTex?.Dispose();
        _frameVpIn?.Dispose();
        _frameSrv?.Dispose();
        _frameTex?.Dispose();
        _vp?.Dispose();
        _vpEnum?.Dispose();
        _videoCtx?.Dispose();
        _videoDev?.Dispose();
        _dup?.Dispose();
        _dup = null;
        _ctx?.ClearState();
        _ctx?.Dispose();
        _device?.Dispose();
    }
}
