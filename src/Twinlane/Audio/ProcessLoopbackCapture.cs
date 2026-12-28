using System;
using System.Runtime.InteropServices;
using System.Threading;
using NAudio.Wave;

using static Twinlane.Util.Loc;

namespace Twinlane.Audio;

/// <summary>
/// Capture du son de tout le PC en incluant ou en excluant un processus et ses enfants
/// (API « process loopback », Windows 10 2004 et plus récent).
/// Sert à ne pas recapturer ce que Twinlane joue lui-même (anti-écho),
/// ou à ne pas renvoyer le son d'OBS au PC de jeu.
/// Format de sortie : PCM 16 bits stéréo 48 kHz.
/// </summary>
public sealed unsafe class ProcessLoopbackCapture : IWaveIn
{
    private const string VirtualDevice = "VAD\\Process_Loopback";
    private const uint StreamFlagsLoopback = 0x00020000;
    private const uint StreamFlagsEventCallback = 0x00040000;
    private const uint StreamFlagsAutoConvertPcm = 0x80000000;
    private const uint StreamFlagsSrcDefaultQuality = 0x08000000;
    private const uint BufferFlagsSilent = 0x2;
    private const int BytesPerFrame = 4;

    private static readonly Guid IidAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    private static readonly Guid IidAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");

    private readonly IPlAudioClient _client;
    private readonly IPlAudioCaptureClient _captureClient;
    private readonly AutoResetEvent _event = new(false);
    private Thread? _thread;
    private volatile bool _running;
    private byte[] _buffer = new byte[48000 * BytesPerFrame / 10];

    public WaveFormat WaveFormat { get; set; } = new(48000, 16, 2);
    public event EventHandler<WaveInEventArgs>? DataAvailable;
    public event EventHandler<StoppedEventArgs>? RecordingStopped;

    private ProcessLoopbackCapture(IPlAudioClient client, IPlAudioCaptureClient captureClient)
    {
        _client = client;
        _captureClient = captureClient;
    }

    /// <summary>
    /// Crée la capture. <paramref name="exclude"/> = vrai : tout le son du PC sauf ce processus ;
    /// faux : uniquement ce processus. Renvoie faux si Windows ne le permet pas.
    /// </summary>
    public static bool TryCreate(int processId, bool exclude, out ProcessLoopbackCapture? capture, out string? error)
    {
        // L'objet audio de ce périphérique virtuel ne se marshale pas entre appartements COM :
        // on le crée et on l'utilise uniquement depuis des threads MTA (pool et thread de capture).
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.MTA)
        {
            var t = System.Threading.Tasks.Task.Run(() =>
            {
                bool ok = TryCreate(processId, exclude, out var c, out var e);
                return (ok, c, e);
            });
            var (ok, c, e) = t.GetAwaiter().GetResult();
            capture = c;
            error = e;
            return ok;
        }

        capture = null;
        error = null;
        IntPtr activation = IntPtr.Zero, propVariant = IntPtr.Zero, format = IntPtr.Zero;
        try
        {
            // AUDIOCLIENT_ACTIVATION_PARAMS { ActivationType, { TargetProcessId, ProcessLoopbackMode } }
            activation = Marshal.AllocHGlobal(12);
            Marshal.WriteInt32(activation, 0, 1); // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
            Marshal.WriteInt32(activation, 4, processId);
            Marshal.WriteInt32(activation, 8, exclude ? 1 : 0);

            // PROPVARIANT de type VT_BLOB pointant sur les paramètres.
            propVariant = Marshal.AllocHGlobal(24);
            new Span<byte>((void*)propVariant, 24).Clear();
            Marshal.WriteInt16(propVariant, 0, 65); // VT_BLOB
            Marshal.WriteInt32(propVariant, 8, 12);
            Marshal.WriteIntPtr(propVariant, 16, activation);

            var handler = new ActivationHandler();
            var iid = IidAudioClient;
            int hr = ActivateAudioInterfaceAsync(VirtualDevice, ref iid, propVariant, handler, out _);
            if (hr < 0) { error = T("Activation refusée", "Activation refused") + $" (0x{hr:X8})."; return false; }
            if (!handler.Done.Wait(5000)) { error = "Activation trop longue."; return false; }
            if (handler.Result < 0 || handler.Client == null)
            {
                error = $"Capture par processus indisponible (0x{handler.Result:X8}).";
                return false;
            }

            var client = handler.Client;
            // WAVEFORMATEX PCM 16 bits stéréo 48 kHz.
            format = Marshal.AllocHGlobal(18);
            Marshal.WriteInt16(format, 0, 1);
            Marshal.WriteInt16(format, 2, 2);
            Marshal.WriteInt32(format, 4, 48000);
            Marshal.WriteInt32(format, 8, 48000 * BytesPerFrame);
            Marshal.WriteInt16(format, 12, BytesPerFrame);
            Marshal.WriteInt16(format, 14, 16);
            Marshal.WriteInt16(format, 16, 0);

            hr = client.Initialize(0, StreamFlagsLoopback | StreamFlagsEventCallback | StreamFlagsAutoConvertPcm | StreamFlagsSrcDefaultQuality,
                100_000, 0, format, IntPtr.Zero); // tampon basse latence de 10 ms
            if (hr < 0) { error = $"Initialisation impossible (0x{hr:X8})."; Marshal.ReleaseComObject(client); return false; }

            var iidCapture = IidAudioCaptureClient;
            hr = client.GetService(ref iidCapture, out var svc);
            if (hr < 0 || svc is not IPlAudioCaptureClient cc)
            {
                error = $"Service de capture indisponible (0x{hr:X8}).";
                Marshal.ReleaseComObject(client);
                return false;
            }

            capture = new ProcessLoopbackCapture(client, cc);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            if (format != IntPtr.Zero) Marshal.FreeHGlobal(format);
            if (propVariant != IntPtr.Zero) Marshal.FreeHGlobal(propVariant);
            if (activation != IntPtr.Zero) Marshal.FreeHGlobal(activation);
        }
    }

    public void StartRecording()
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(Run) { IsBackground = true, Name = "Twinlane capture processus", Priority = ThreadPriority.Highest };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    private void Run()
    {
        Exception? failure = null;
        try
        {
            _client.SetEventHandle(_event.SafeWaitHandle.DangerousGetHandle());
            int startHr = _client.Start();
            if (startHr < 0) throw new InvalidOperationException(T("Démarrage de la capture impossible", "Could not start capture") + $" (0x{startHr:X8}).");

            while (_running)
            {
                _event.WaitOne(100);
                while (_running)
                {
                    // Une erreur ici (service audio redémarré) doit arrêter la capture : le mélangeur la rouvre.
                    int hr = _captureClient.GetNextPacketSize(out uint packet);
                    if (hr < 0) throw new InvalidOperationException($"Capture audio interrompue (0x{hr:X8}).");
                    if (packet == 0) break;
                    hr = _captureClient.GetBuffer(out IntPtr data, out uint frames, out uint flags, out _, out _);
                    if (hr < 0) throw new InvalidOperationException($"Lecture audio impossible (0x{hr:X8}).");
                    int bytes = (int)frames * BytesPerFrame;
                    if (_buffer.Length < bytes) _buffer = new byte[bytes];
                    if ((flags & BufferFlagsSilent) != 0 || data == IntPtr.Zero) Array.Clear(_buffer, 0, bytes);
                    else Marshal.Copy(data, _buffer, 0, bytes);
                    _captureClient.ReleaseBuffer(frames);
                    if (bytes > 0) DataAvailable?.Invoke(this, new WaveInEventArgs(_buffer, bytes));
                }
            }
        }
        catch (Exception ex) { failure = ex; }
        finally
        {
            try { _client.Stop(); } catch { /* ignoré */ }
            _running = false;
            RecordingStopped?.Invoke(this, new StoppedEventArgs(failure));
        }
    }

    private void ReleaseCom()
    {
        try { Marshal.ReleaseComObject(_captureClient); } catch { /* ignoré */ }
        try { Marshal.ReleaseComObject(_client); } catch { /* ignoré */ }
    }

    public void StopRecording()
    {
        _running = false;
        _event.Set();
        _thread?.Join(500);
        _thread = null;
    }

    public void Dispose()
    {
        StopRecording();
        // Libération depuis un thread MTA, comme la création.
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA) ReleaseCom();
        else System.Threading.Tasks.Task.Run(ReleaseCom).Wait(1000);
        _event.Dispose();
    }

    // Interop

    [DllImport("Mmdevapi.dll", ExactSpelling = true)]
    private static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        ref Guid riid,
        IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation operation);

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IActivateAudioInterfaceCompletionHandler
    {
        [PreserveSig] int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation);
    }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig] int GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object? activatedInterface);
    }

    [ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAgileObject { }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IPlAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint frames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IPlAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }

    public sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly ManualResetEventSlim Done = new(false);
        public int Result = -1;
        public IPlAudioClient? Client;

        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
        {
            try
            {
                int hr = operation.GetActivateResult(out int result, out var iface);
                Result = hr < 0 ? hr : result;
                if (Result >= 0) Client = iface as IPlAudioClient;
            }
            catch (Exception ex) { Result = ex.HResult; }
            finally { Done.Set(); }
            return 0;
        }
    }
}
