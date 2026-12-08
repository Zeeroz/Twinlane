using System;
using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

using static FenixLink.Util.Loc;

namespace FenixLink.Capture;

/// <summary>L'accès à l'écran a été perdu (changement de mode, UAC, plein écran exclusif…).</summary>
public sealed class CaptureLostException : Exception
{
    public CaptureLostException(string message) : base(message) { }
}

/// <summary>
/// Capture un écran avec DXGI Desktop Duplication, puis met à l'échelle, incruste le curseur
/// et convertit en UYVY sur le GPU. Trois textures « staging » en anneau permettent de lire
/// l'image N-1 pendant que le GPU produit l'image N : aucun blocage CPU/GPU.
/// </summary>
public sealed unsafe class DisplayCapturer : IDisposable
{
    private const int StagingCount = 3;
    private const uint ShapeMonochrome = 1, ShapeColor = 2, ShapeMaskedColor = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct ShaderParams
    {
        public float OutW, OutH, InvOutW, InvOutH;
        public float CurX, CurY, CurW, CurH;
        public float SrcW, SrcH, CursorVisible, BoxFilter;
    }

    private readonly bool _showCursor;
    private readonly bool _lowLatency;
    private ID3D11Device _device = null!;
    private ID3D11DeviceContext _ctx = null!;
    private IDXGIOutputDuplication? _dup;

    private ID3D11Texture2D _frameTex = null!;
    private ID3D11ShaderResourceView _frameSrv = null!;
    private ID3D11Texture2D _outTex = null!;
    private ID3D11RenderTargetView _outRtv = null!;
    private readonly ID3D11Texture2D[] _staging = new ID3D11Texture2D[StagingCount];
    private readonly bool[] _mapped = new bool[StagingCount];
    private ID3D11VertexShader _vs = null!;
    private ID3D11PixelShader _ps = null!;
    private ID3D11SamplerState _sampler = null!;
    private ID3D11Buffer _cbuffer = null!;

    private ID3D11Texture2D? _cursorTex;
    private ID3D11ShaderResourceView? _cursorSrv;
    private int _cursorW, _cursorH;
    private int _cursorX, _cursorY;
    private bool _cursorVisible;
    private byte[] _shapeBuffer = new byte[64 * 64 * 4];

    private long _frameCounter;
    private bool _hasDesktopImage;
    // Image inchangée : on renvoie la dernière sans retravailler sur le GPU (bureau immobile, jeu en pause…).
    private int _idleTicks;
    private IntPtr _lastData;
    private int _lastStride;

    public int SourceWidth { get; private set; }
    public int SourceHeight { get; private set; }
    public int OutputWidth { get; private set; }
    public int OutputHeight { get; private set; }
    public string AdapterName { get; private set; } = "";
    /// <summary>La dernière image rendue est identique à la précédente (rien n'a bougé à l'écran).</summary>
    public bool LastWasRepeat { get; private set; }

    /// <summary>Priorité GPU obtenue (-7 = la plus basse, 0 = normale).</summary>
    public int GpuPriority { get; private set; }

    /// <param name="lowGpuPriority">Passe le travail GPU de FenixLink derrière celui du jeu.</param>
    /// <param name="lowLatency">Mappe directement l'image N au lieu de N-1 (supprime 1 image de retard).</param>
    public DisplayCapturer(DisplayInfo display, int targetHeight, bool showCursor, bool lowGpuPriority = false, bool lowLatency = true)
    {
        _showCursor = showCursor;
        _lowLatency = lowLatency;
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
            D3D11.D3D11CreateDevice(foundAdapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
                levels, out ID3D11Device? device, out ID3D11DeviceContext? ctx).CheckError();
            _device = device!;
            _ctx = ctx!;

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
                    T("Capture non supportée sur cet écran (PC portable hybride ? Force FenixLink sur le GPU qui pilote l'écran dans Paramètres Windows > Affichage > Graphiques).", "Capture is not supported on this display (hybrid laptop? Assign FenixLink to the GPU driving the display in Windows Settings > Display > Graphics)."), ex);
            }
            catch (SharpGen.Runtime.SharpGenException ex)
            {
                // E_ACCESSDENIED pendant l'écran sécurisé (UAC, Ctrl+Alt+Suppr) : on réessaiera.
                throw new CaptureLostException(T("Écran momentanément indisponible : ", "Display temporarily unavailable: ") + ex.Message);
            }
        }

        var dd = _dup.Description;
        SourceWidth = (int)dd.ModeDescription.Width;
        SourceHeight = (int)dd.ModeDescription.Height;

        // Taille de sortie : on ne fait que réduire, jamais agrandir. Largeur paire (UYVY).
        int outH = SourceHeight, outW = SourceWidth;
        if (targetHeight > 0 && targetHeight < SourceHeight)
        {
            outH = targetHeight;
            outW = (int)Math.Round(SourceWidth * (double)targetHeight / SourceHeight);
        }
        outW &= ~1;
        outH &= ~1;
        OutputWidth = Math.Max(outW, 2);
        OutputHeight = Math.Max(outH, 2);

        CreateResources();
        // Première image (bloque au plus 250 ms).
        AcquireDesktop(250);
    }

    /// <summary>
    /// Demande au planificateur GPU de Windows de faire passer le jeu avant FenixLink.
    /// Si le GPU est saturé, c'est l'image envoyée à OBS qui attend, pas le jeu.
    /// </summary>
    private void LowerGpuPriority()
    {
        try
        {
            using var dxgi = _device.QueryInterface<IDXGIDevice>();
            dxgi.SetGPUThreadPriority(-7);
            dxgi.GetGPUThreadPriority(out int priority);
            GpuPriority = priority;
        }
        catch { /* pilote ou Windows qui ne le gère pas : priorité normale */ }
    }

    private void CreateResources()
    {
        _frameTex = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)SourceWidth,
            Height = (uint)SourceHeight,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource,
        });
        _frameSrv = _device.CreateShaderResourceView(_frameTex);

        var outDesc = new Texture2DDescription
        {
            Width = (uint)(OutputWidth / 2),
            Height = (uint)OutputHeight,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.R8G8B8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget,
        };
        _outTex = _device.CreateTexture2D(outDesc);
        _outRtv = _device.CreateRenderTargetView(_outTex);

        outDesc.Usage = ResourceUsage.Staging;
        outDesc.BindFlags = BindFlags.None;
        outDesc.CPUAccessFlags = CpuAccessFlags.Read;
        for (var i = 0; i < StagingCount; i++) _staging[i] = _device.CreateTexture2D(outDesc);

        var vsCode = Compiler.Compile(Shaders.Source, "VS", "fenixlink.hlsl", "vs_5_0");
        var psCode = Compiler.Compile(Shaders.Source, "PS", "fenixlink.hlsl", "ps_5_0");
        _vs = _device.CreateVertexShader(vsCode.Span);
        _ps = _device.CreatePixelShader(psCode.Span);
        _sampler = _device.CreateSamplerState(SamplerDescription.LinearClamp);
        _cbuffer = _device.CreateBuffer(new BufferDescription(
            (uint)((Marshal.SizeOf<ShaderParams>() + 15) & ~15), BindFlags.ConstantBuffer, ResourceUsage.Default));
    }

    /// <summary>Récupère la dernière image du bureau si elle a changé. Retourne vrai si l'image ou le curseur ont bougé.</summary>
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

    /// <summary>
    /// Convertit la forme du curseur en texture RGBA non prémultipliée.
    /// Convention : alpha = 0 et rouge = 1 → pixel à inverser (curseurs XOR, ex. barre de texte).
    /// </summary>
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
                    int s = y * pitch + x * 4; // BGRA
                    b = _shapeBuffer[s]; g = _shapeBuffer[s + 1]; r = _shapeBuffer[s + 2]; a = _shapeBuffer[s + 3];
                }
                else if (shape.Type == ShapeMaskedColor)
                {
                    int s = y * pitch + x * 4;
                    byte sb = _shapeBuffer[s], sg = _shapeBuffer[s + 1], sr = _shapeBuffer[s + 2], mask = _shapeBuffer[s + 3];
                    if (mask == 0) { r = sr; g = sg; b = sb; a = 255; }
                    else if ((sr | sg | sb) != 0) { r = 255; a = 0; } // XOR ≈ inversion
                }
                else // Monochrome : masque AND puis masque XOR, 1 bit par pixel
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

    /// <summary>
    /// Produit une image : capture + rendu GPU dans l'anneau, puis expose l'image précédente.
    /// Retourne false tant qu'aucune image n'est prête (premier appel).
    /// Le pointeur reste valide jusqu'à l'appel de <see cref="ReleaseOldest"/> suivant.
    /// </summary>
    public bool Capture(out IntPtr data, out int stride, uint waitTimeoutMs = 0)
    {
        data = IntPtr.Zero;
        stride = 0;

        if (AcquireDesktop(waitTimeoutMs)) _idleTicks = 0;
        else _idleTicks++;
        // En mode basse latence, 1 tour sans changement suffit car l'image N a déjà été envoyée.
        int idleThreshold = _lowLatency ? 1 : 2;
        LastWasRepeat = _idleTicks >= idleThreshold && _lastData != IntPtr.Zero;
        if (LastWasRepeat)
        {
            data = _lastData;
            stride = _lastStride;
            return true;
        }

        bool cursor = _showCursor && _cursorVisible && _cursorSrv != null;
        var p = new ShaderParams
        {
            OutW = OutputWidth,
            OutH = OutputHeight,
            InvOutW = 1f / OutputWidth,
            InvOutH = 1f / OutputHeight,
            CurX = _cursorX,
            CurY = _cursorY,
            CurW = _cursorW,
            CurH = _cursorH,
            SrcW = SourceWidth,
            SrcH = SourceHeight,
            CursorVisible = cursor ? 1f : 0f,
            BoxFilter = SourceHeight >= OutputHeight * 1.5 ? 1f : 0f,
        };
        _ctx.UpdateSubresource(in p, _cbuffer);

        _ctx.OMSetRenderTargets(_outRtv);
        _ctx.RSSetViewport(new Viewport(0, 0, OutputWidth / 2, OutputHeight));
        _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        _ctx.IASetInputLayout(null);
        _ctx.VSSetShader(_vs);
        _ctx.PSSetShader(_ps);
        _ctx.PSSetConstantBuffer(0, _cbuffer);
        _ctx.PSSetSampler(0, _sampler);
        _ctx.PSSetShaderResource(0, _frameSrv);
        _ctx.PSSetShaderResource(1, cursor ? _cursorSrv! : null!);
        _ctx.Draw(3, 0);
        _ctx.PSSetShaderResource(0, null!);
        _ctx.PSSetShaderResource(1, null!);

        long n = _frameCounter++;
        int cur = (int)(n % StagingCount);
        _ctx.CopyResource(_staging[cur], _outTex);
        _ctx.Flush();

        if (!_lowLatency && n == 0) return false;

        int readSlot = _lowLatency ? cur : (int)((n - 1) % StagingCount);
        var mapped = _ctx.Map(_staging[readSlot], 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        _mapped[readSlot] = true;
        data = _lastData = mapped.DataPointer;
        stride = _lastStride = (int)mapped.RowPitch;
        return true;
    }

    /// <summary>
    /// À appeler après l'envoi NDI asynchrone : libère l'image envoyée au tour précédent
    /// (NDI n'en a plus besoin dès qu'une nouvelle image lui a été remise).
    /// </summary>
    public void ReleaseOldest()
    {
        long n = _frameCounter - 1;
        long lag = _lowLatency ? 1 : 2;
        if (n < lag) return;
        int old = (int)((n - lag) % StagingCount);
        if (_mapped[old])
        {
            _ctx.Unmap(_staging[old], 0);
            _mapped[old] = false;
        }
    }

    /// <summary>Libère toutes les textures mappées (après un flush NDI).</summary>
    public void UnmapAll()
    {
        _lastData = IntPtr.Zero;
        for (var i = 0; i < StagingCount; i++)
        {
            if (_mapped[i] && _ctx != null)
            {
                _ctx.Unmap(_staging[i], 0);
                _mapped[i] = false;
            }
        }
    }

    public void Dispose()
    {
        try { UnmapAll(); } catch { /* périphérique perdu */ }
        _cursorSrv?.Dispose();
        _cursorTex?.Dispose();
        _cbuffer?.Dispose();
        _sampler?.Dispose();
        _ps?.Dispose();
        _vs?.Dispose();
        foreach (var s in _staging) s?.Dispose();
        _outRtv?.Dispose();
        _outTex?.Dispose();
        _frameSrv?.Dispose();
        _frameTex?.Dispose();
        _dup?.Dispose();
        _dup = null;
        _ctx?.ClearState();
        _ctx?.Dispose();
        _device?.Dispose();
    }
}
