using System;
using System.Runtime.InteropServices;

using static FenixLink.Util.Loc;

namespace FenixLink.Ndi;

/// <summary>Une source NDI® émettrice (vidéo + audio).</summary>
internal sealed unsafe class NdiSender : IDisposable
{
    private IntPtr _instance;
    private IntPtr _name;
    private readonly object _audioGate = new();

    public string Name { get; }

    public NdiSender(string name)
    {
        if (!NdiLib.IsAvailable) throw new InvalidOperationException(T("Runtime NDI non chargé.", "NDI Runtime not loaded."));
        Name = name;
        _name = Marshal.StringToCoTaskMemUTF8(name);
        var create = new NDIlib_send_create_t
        {
            p_ndi_name = _name,
            p_groups = IntPtr.Zero,
            clock_video = 0, // FenixLink cadence lui-même la vidéo
            clock_audio = 0,
        };
        _instance = NdiLib._sendCreate(&create);
        if (_instance == IntPtr.Zero)
        {
            Marshal.FreeCoTaskMem(_name);
            _name = IntPtr.Zero;
            throw new InvalidOperationException(T("Impossible de créer la source NDI.", "Could not create the NDI source."));
        }
    }

    /// <summary>
    /// Envoi asynchrone : le tampon doit rester valide jusqu'au prochain appel
    /// (ou jusqu'à <see cref="FlushVideo"/>).
    /// </summary>
    public void SendVideoAsync(IntPtr data, int width, int height, int stride, uint fourCC, int fpsN, int fpsD)
    {
        if (_instance == IntPtr.Zero) return;
        var frame = new NDIlib_video_frame_v2_t
        {
            xres = width,
            yres = height,
            FourCC = fourCC,
            frame_rate_N = fpsN,
            frame_rate_D = fpsD,
            picture_aspect_ratio = 0f,
            frame_format_type = NdiLib.FrameFormatProgressive,
            timecode = NdiLib.TimecodeSynthesize,
            p_data = data,
            line_stride_in_bytes = stride,
            p_metadata = IntPtr.Zero,
            timestamp = 0,
        };
        NdiLib._sendVideoAsync(_instance, &frame);
    }

    /// <summary>Attend que NDI ait fini d'utiliser le dernier tampon vidéo.</summary>
    public void FlushVideo()
    {
        if (_instance == IntPtr.Zero) return;
        NdiLib._sendVideoAsync(_instance, null);
    }

    /// <summary>Audio flottant planaire (canal 0 puis canal 1...).</summary>
    public void SendAudio(float* planar, int samples, int channels, int sampleRate)
    {
        lock (_audioGate)
        {
            if (_instance == IntPtr.Zero) return;
            var frame = new NDIlib_audio_frame_v2_t
            {
                sample_rate = sampleRate,
                no_channels = channels,
                no_samples = samples,
                timecode = NdiLib.TimecodeSynthesize,
                p_data = (IntPtr)planar,
                channel_stride_in_bytes = samples * sizeof(float),
                p_metadata = IntPtr.Zero,
                timestamp = 0,
            };
            NdiLib._sendAudio(_instance, &frame);
        }
    }

    public int GetConnections()
    {
        lock (_audioGate)
        {
            return _instance == IntPtr.Zero ? 0 : NdiLib._getConnections(_instance, 0);
        }
    }

    public void Dispose()
    {
        lock (_audioGate)
        {
            if (_instance != IntPtr.Zero)
            {
                NdiLib._sendVideoAsync(_instance, null);
                NdiLib._sendDestroy(_instance);
                _instance = IntPtr.Zero;
            }
            if (_name != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(_name);
                _name = IntPtr.Zero;
            }
        }
    }
}
