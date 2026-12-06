using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

using static FenixLink.Util.Loc;

namespace FenixLink.Ndi;

// Structures C de l'API NDI (Processing.NDI.Lib.h). Disposition naturelle x64.

[StructLayout(LayoutKind.Sequential)]
internal struct NDIlib_send_create_t
{
    public IntPtr p_ndi_name;
    public IntPtr p_groups;
    public byte clock_video;
    public byte clock_audio;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NDIlib_video_frame_v2_t
{
    public int xres;
    public int yres;
    public uint FourCC;
    public int frame_rate_N;
    public int frame_rate_D;
    public float picture_aspect_ratio;
    public int frame_format_type;
    public long timecode;
    public IntPtr p_data;
    public int line_stride_in_bytes;
    public IntPtr p_metadata;
    public long timestamp;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NDIlib_audio_frame_v2_t
{
    public int sample_rate;
    public int no_channels;
    public int no_samples;
    public long timecode;
    public IntPtr p_data;
    public int channel_stride_in_bytes;
    public IntPtr p_metadata;
    public long timestamp;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NDIlib_recv_create_v3_t
{
    public IntPtr p_ndi_name;       // source_to_connect_to.p_ndi_name
    public IntPtr p_url_address;    // source_to_connect_to.p_url_address
    public int color_format;
    public int bandwidth;
    public byte allow_video_fields;
    public IntPtr p_ndi_recv_name;
}

/// <summary>
/// Chargement dynamique du runtime NDI® (gratuit, installé séparément).
/// Aucune DLL NDI n'est redistribuée avec FenixLink.
/// </summary>
internal static unsafe class NdiLib
{
    public const string DllName = "Processing.NDI.Lib.x64.dll";
    public const string RuntimeDownloadUrl = "https://ndi.video/tools/ndi-core-suite/";
    public const string RuntimeDirectUrl = "https://downloads.ndi.tv/SDK/NDI_SDK/NDI%206%20Runtime.exe";

    public const long TimecodeSynthesize = long.MaxValue;
    public const int FrameFormatProgressive = 1;

    public static uint FourCC(char a, char b, char c, char d) =>
        (uint)a | ((uint)b << 8) | ((uint)c << 16) | ((uint)d << 24);

    public static readonly uint FourCC_UYVY = FourCC('U', 'Y', 'V', 'Y');
    public static readonly uint FourCC_BGRX = FourCC('B', 'G', 'R', 'X');

    private static readonly object Gate = new();
    private static IntPtr _lib;
    private static bool _initialized;

    internal static delegate* unmanaged[Cdecl]<byte> _initialize;
    internal static delegate* unmanaged[Cdecl]<void> _destroy;
    internal static delegate* unmanaged[Cdecl]<IntPtr> _version;
    internal static delegate* unmanaged[Cdecl]<NDIlib_send_create_t*, IntPtr> _sendCreate;
    internal static delegate* unmanaged[Cdecl]<IntPtr, void> _sendDestroy;
    internal static delegate* unmanaged[Cdecl]<IntPtr, NDIlib_video_frame_v2_t*, void> _sendVideoAsync;
    internal static delegate* unmanaged[Cdecl]<IntPtr, NDIlib_audio_frame_v2_t*, void> _sendAudio;
    internal static delegate* unmanaged[Cdecl]<IntPtr, uint, int> _getConnections;
    // Réception (diagnostic de performance uniquement).
    internal static delegate* unmanaged[Cdecl]<NDIlib_recv_create_v3_t*, IntPtr> _recvCreate;
    internal static delegate* unmanaged[Cdecl]<IntPtr, void> _recvDestroy;
    internal static delegate* unmanaged[Cdecl]<IntPtr, NDIlib_video_frame_v2_t*, IntPtr, IntPtr, uint, int> _recvCapture;
    internal static delegate* unmanaged[Cdecl]<IntPtr, NDIlib_video_frame_v2_t*, void> _recvFreeVideo;

    public static string? LoadedPath { get; private set; }
    public static string? Version { get; private set; }
    public static string? LastError { get; private set; }

    public static bool IsAvailable => _initialized;

    /// <summary>Emplacements possibles de la DLL, par ordre de priorité.</summary>
    public static IEnumerable<string> CandidatePaths()
    {
        yield return Path.Combine(AppContext.BaseDirectory, DllName);
        foreach (var v in new[] { "NDI_RUNTIME_DIR_V6", "NDI_RUNTIME_DIR_V5", "NDI_RUNTIME_DIR_V4" })
        {
            var dir = Environment.GetEnvironmentVariable(v);
            if (string.IsNullOrWhiteSpace(dir))
            {
                // La variable peut avoir été créée après le lancement de la session.
                dir = Environment.GetEnvironmentVariable(v, EnvironmentVariableTarget.Machine);
            }
            if (!string.IsNullOrWhiteSpace(dir)) yield return Path.Combine(dir, DllName);
        }

        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var ndiRoot = Path.Combine(pf, "NDI");
        if (Directory.Exists(ndiRoot))
        {
            string[] found;
            try { found = Directory.GetFiles(ndiRoot, DllName, SearchOption.AllDirectories); }
            catch { found = Array.Empty<string>(); }
            foreach (var f in found) yield return f;
        }
    }

    public static bool TryInitialize()
    {
        lock (Gate)
        {
            if (_initialized) return true;
            LastError = null;

            foreach (var path in CandidatePaths())
            {
                if (!File.Exists(path)) continue;
                try
                {
                    if (!NativeLibrary.TryLoad(path, out var handle)) continue;
                    _lib = handle;
                    Bind();
                    if (_initialize() == 0)
                    {
                        LastError = T("Le processeur ne supporte pas NDI (SSE4.2 requis).", "This processor does not support NDI (SSE4.2 required).");
                        NativeLibrary.Free(_lib);
                        _lib = IntPtr.Zero;
                        return false;
                    }
                    LoadedPath = path;
                    Version = Marshal.PtrToStringUTF8(_version()) ?? "?";
                    _initialized = true;
                    return true;
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    if (_lib != IntPtr.Zero) { NativeLibrary.Free(_lib); _lib = IntPtr.Zero; }
                }
            }

            LastError ??= "Runtime NDI introuvable.";
            return false;
        }
    }

    private static void Bind()
    {
        _initialize = (delegate* unmanaged[Cdecl]<byte>)NativeLibrary.GetExport(_lib, "NDIlib_initialize");
        _destroy = (delegate* unmanaged[Cdecl]<void>)NativeLibrary.GetExport(_lib, "NDIlib_destroy");
        _version = (delegate* unmanaged[Cdecl]<IntPtr>)NativeLibrary.GetExport(_lib, "NDIlib_version");
        _sendCreate = (delegate* unmanaged[Cdecl]<NDIlib_send_create_t*, IntPtr>)NativeLibrary.GetExport(_lib, "NDIlib_send_create");
        _sendDestroy = (delegate* unmanaged[Cdecl]<IntPtr, void>)NativeLibrary.GetExport(_lib, "NDIlib_send_destroy");
        _sendVideoAsync = (delegate* unmanaged[Cdecl]<IntPtr, NDIlib_video_frame_v2_t*, void>)NativeLibrary.GetExport(_lib, "NDIlib_send_send_video_async_v2");
        _sendAudio = (delegate* unmanaged[Cdecl]<IntPtr, NDIlib_audio_frame_v2_t*, void>)NativeLibrary.GetExport(_lib, "NDIlib_send_send_audio_v2");
        _getConnections = (delegate* unmanaged[Cdecl]<IntPtr, uint, int>)NativeLibrary.GetExport(_lib, "NDIlib_send_get_no_connections");
        _recvCreate = (delegate* unmanaged[Cdecl]<NDIlib_recv_create_v3_t*, IntPtr>)NativeLibrary.GetExport(_lib, "NDIlib_recv_create_v3");
        _recvDestroy = (delegate* unmanaged[Cdecl]<IntPtr, void>)NativeLibrary.GetExport(_lib, "NDIlib_recv_destroy");
        _recvCapture = (delegate* unmanaged[Cdecl]<IntPtr, NDIlib_video_frame_v2_t*, IntPtr, IntPtr, uint, int>)NativeLibrary.GetExport(_lib, "NDIlib_recv_capture_v2");
        _recvFreeVideo = (delegate* unmanaged[Cdecl]<IntPtr, NDIlib_video_frame_v2_t*, void>)NativeLibrary.GetExport(_lib, "NDIlib_recv_free_video_v2");
    }

    /// <summary>Récepteur minimal : reçoit et jette les images, retourne le nombre reçu.</summary>
    public static long ReceiveFor(string sourceName, TimeSpan duration)
    {
        var name = Marshal.StringToCoTaskMemUTF8(sourceName);
        var recvName = Marshal.StringToCoTaskMemUTF8("FenixLink mesure");
        try
        {
            var create = new NDIlib_recv_create_v3_t
            {
                p_ndi_name = name,
                color_format = 100, // le plus rapide (UYVY)
                bandwidth = 100,    // pleine qualité
                p_ndi_recv_name = recvName,
            };
            var recv = _recvCreate(&create);
            if (recv == IntPtr.Zero) return -1;
            long frames = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.Elapsed < duration)
            {
                NDIlib_video_frame_v2_t frame;
                if (_recvCapture(recv, &frame, IntPtr.Zero, IntPtr.Zero, 500) == 1) // vidéo
                {
                    frames++;
                    _recvFreeVideo(recv, &frame);
                }
            }
            _recvDestroy(recv);
            return frames;
        }
        finally
        {
            Marshal.FreeCoTaskMem(name);
            Marshal.FreeCoTaskMem(recvName);
        }
    }

    public static void Shutdown()
    {
        lock (Gate)
        {
            if (!_initialized) return;
            _destroy();
            _initialized = false;
        }
    }
}
