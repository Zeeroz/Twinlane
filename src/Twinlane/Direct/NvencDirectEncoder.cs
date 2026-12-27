using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Twinlane.Util;
using Vortice.Direct3D11;

namespace Twinlane.Direct;

/// <summary>
/// Encodeur matériel NVIDIA direct via l'API native nvEncodeAPI64.dll (sans passer par Media Foundation) :
/// - Zéro copie CPU (texture ID3D11Texture2D NV12 enregistrée en VRAM).
/// - Preset P1 + Ultra Low Latency + 0 B-frames + VBV 1 frame + Intra-Refresh (pas de pics réseau).
/// - Supporte H.264, HEVC (H.265) et AV1 (RTX 4000+).
/// </summary>
internal sealed unsafe class NvencDirectEncoder : IGpuVideoEncoder
{
    private const string ResourceName = "Twinlane.Assets.native.twinlane-nvenc.dll";
    private const string DllFileName = "twinlane-nvenc.dll";

    private static readonly object LoadGate = new();
    private static IntPtr _lib;
    private static delegate* unmanaged[Cdecl]<IntPtr, uint, uint, uint, uint, int, int, byte*, int, IntPtr> _create;
    private static delegate* unmanaged[Cdecl]<IntPtr, int> _hasIntraRefresh;
    private static delegate* unmanaged[Cdecl]<IntPtr, IntPtr, long, int, byte*, uint, out uint, out int, out int, int> _encode;
    private static delegate* unmanaged[Cdecl]<IntPtr, uint, int> _setBitrate;
    private static delegate* unmanaged[Cdecl]<IntPtr, void> _destroy;

    private readonly MediaFoundationGpuEncoder.FrameEncodedHandler _onFrame;
    private IntPtr _session;
    private byte[] _outBuf = new byte[2 * 1024 * 1024];
    private bool _retryIdrNext;

    public DirectVideoCodec Codec { get; }
    public string EncoderName { get; }
    public bool IntraRefresh { get; }

    private NvencDirectEncoder(IntPtr session, DirectVideoCodec codec, bool intraRefresh, MediaFoundationGpuEncoder.FrameEncodedHandler onFrame)
    {
        _session = session;
        Codec = codec;
        IntraRefresh = intraRefresh;
        EncoderName = intraRefresh ? $"NVENC Direct ({codec} · Intra-Refresh)" : $"NVENC Direct ({codec})";
        _onFrame = onFrame;
    }

    private static bool EnsureLoaded(out string? error)
    {
        lock (LoadGate)
        {
            if (_lib != IntPtr.Zero) { error = null; return true; }

            try
            {
                string? path = ResolveDllPath();
                if (path == null) { error = "twinlane-nvenc.dll introuvable."; return false; }
                if (!NativeLibrary.TryLoad(path, out var h)) { error = "Chargement de twinlane-nvenc.dll refusé."; return false; }

                _create = (delegate* unmanaged[Cdecl]<IntPtr, uint, uint, uint, uint, int, int, byte*, int, IntPtr>)NativeLibrary.GetExport(h, "fl_nvenc_create");
                _hasIntraRefresh = (delegate* unmanaged[Cdecl]<IntPtr, int>)NativeLibrary.GetExport(h, "fl_nvenc_has_intra_refresh");
                _encode = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, long, int, byte*, uint, out uint, out int, out int, int>)NativeLibrary.GetExport(h, "fl_nvenc_encode");
                _setBitrate = (delegate* unmanaged[Cdecl]<IntPtr, uint, int>)NativeLibrary.GetExport(h, "fl_nvenc_set_bitrate");
                _destroy = (delegate* unmanaged[Cdecl]<IntPtr, void>)NativeLibrary.GetExport(h, "fl_nvenc_destroy");
                _lib = h;
                error = null;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
    }

    private static string? ResolveDllPath()
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream(ResourceName);
        if (stream != null)
        {
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            byte[] bytes = ms.ToArray();
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Twinlane", "native");
            Directory.CreateDirectory(dir);
            string target = Path.Combine(dir, DllFileName);

            bool needWrite = !File.Exists(target);
            if (!needWrite)
            {
                try
                {
                    needWrite = !SHA256.HashData(bytes).AsSpan().SequenceEqual(SHA256.HashData(File.ReadAllBytes(target)));
                }
                catch { needWrite = true; }
            }
            if (needWrite)
            {
                try { File.WriteAllBytes(target, bytes); }
                catch
                {
                    target = Path.Combine(dir, $"twinlane-nvenc-{Environment.ProcessId}.dll");
                    File.WriteAllBytes(target, bytes);
                }
            }
            return target;
        }

        string sibling = Path.Combine(AppContext.BaseDirectory, "native", DllFileName);
        return File.Exists(sibling) ? sibling : null;
    }

    public static bool TryCreate(
        ID3D11Device device,
        int width,
        int height,
        int fps,
        int bitrateMbps,
        DirectVideoCodec preferredCodec,
        MediaFoundationGpuEncoder.FrameEncodedHandler onFrame,
        out NvencDirectEncoder? encoder,
        out string? error)
    {
        encoder = null;
        if (!EnsureLoaded(out error)) return false;

        uint bitrateBps = (uint)Math.Clamp(bitrateMbps, 10, 250) * 1_000_000u;
        var candidates = preferredCodec switch
        {
            DirectVideoCodec.Av1 => new[] { DirectVideoCodec.Av1, DirectVideoCodec.Hevc, DirectVideoCodec.H264 },
            DirectVideoCodec.Hevc => new[] { DirectVideoCodec.Hevc, DirectVideoCodec.H264 },
            _ => new[] { DirectVideoCodec.H264 },
        };

        var errBuf = new byte[256];
        foreach (var codec in candidates)
        {
            IntPtr sess;
            fixed (byte* pErr = errBuf)
            {
                sess = _create(device.NativePointer, (uint)width, (uint)height, (uint)fps, bitrateBps, (int)codec, 1, pErr, errBuf.Length);
            }
            if (sess != IntPtr.Zero)
            {
                bool intra = _hasIntraRefresh(sess) != 0;
                encoder = new NvencDirectEncoder(sess, codec, intra, onFrame);
                Log.Info($"NVENC Direct ouvert : {codec}, {width}x{height}@{fps}, {bitrateMbps} Mbps, intra-refresh={intra}");
                error = null;
                return true;
            }
            int zero = Array.IndexOf(errBuf, (byte)0);
            error = Encoding.UTF8.GetString(errBuf, 0, zero < 0 ? errBuf.Length : zero);
            Log.Warn($"NVENC Direct ({codec}) refusé : {error}");
        }
        return false;
    }

    public bool EncodeTexture(ID3D11Texture2D nv12Texture, long timestampUs, bool forceKeyFrame)
    {
        if (_session == IntPtr.Zero) return false;

        uint size;
        int isKey, encUs, rc;
        bool wantIdr = forceKeyFrame || _retryIdrNext;
        fixed (byte* pOut = _outBuf)
        {
            rc = _encode(_session, nv12Texture.NativePointer, timestampUs, wantIdr ? 1 : 0,
                pOut, (uint)_outBuf.Length, out size, out isKey, out encUs);
        }

        if (rc == -6 && size > _outBuf.Length)
        {
            _outBuf = new byte[Math.Max((int)size * 2, _outBuf.Length * 2)];
            _retryIdrNext = true;
            return false;
        }
        if (rc != 0 || size == 0)
        {
            // L'image clé demandée n'est pas partie : on la redemandera à la prochaine image.
            _retryIdrNext |= wantIdr;
            Log.WarnThrottled("nvenc-encode", $"NVENC : encodage refusé (code {rc})", TimeSpan.FromSeconds(10));
            return false;
        }

        _retryIdrNext = false;
        _onFrame(_outBuf.AsSpan(0, (int)size), isKey != 0, isKey != 0, timestampUs, encUs);
        return true;
    }

    public bool TrySetBitrate(int bitrateMbps) =>
        _session != IntPtr.Zero && _setBitrate(_session, (uint)Math.Clamp(bitrateMbps, 10, 250) * 1_000_000u) == 0;

    public void Dispose()
    {
        if (_session != IntPtr.Zero)
        {
            _destroy(_session);
            _session = IntPtr.Zero;
        }
    }
}
