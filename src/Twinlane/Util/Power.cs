using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Twinlane.Util;

/// <summary>
/// Empêche Windows d'éteindre l'écran ou de mettre le PC en veille pendant qu'un récepteur regarde le flux
/// (cinématique, partie à la manette : Windows croit l'utilisateur absent). Relâché dès que plus personne ne regarde.
/// </summary>
internal sealed class KeepAwake : IDisposable
{
    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct REASON_CONTEXT
    {
        [FieldOffset(0)] public uint Version;
        [FieldOffset(4)] public uint Flags;
        [FieldOffset(8)] public IntPtr SimpleReason;
    }

    private const uint SimpleString = 0x1;
    private const int DisplayRequired = 0;
    private const int SystemRequired = 1;

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr PowerCreateRequest(ref REASON_CONTEXT context);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool PowerSetRequest(IntPtr request, int type);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool PowerClearRequest(IntPtr request, int type);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

    private readonly IntPtr _request;
    public bool Active { get; private set; }

    public KeepAwake(string reason)
    {
        var text = Marshal.StringToHGlobalUni(reason);
        try
        {
            var ctx = new REASON_CONTEXT { Version = 0, Flags = SimpleString, SimpleReason = text };
            _request = PowerCreateRequest(ref ctx);
            if (_request == new IntPtr(-1)) _request = IntPtr.Zero;
        }
        finally { Marshal.FreeHGlobal(text); }
    }

    public void Set(bool on)
    {
        if (on == Active || _request == IntPtr.Zero) return;
        Active = on;
        if (on)
        {
            PowerSetRequest(_request, DisplayRequired);
            PowerSetRequest(_request, SystemRequired);
        }
        else
        {
            PowerClearRequest(_request, DisplayRequired);
            PowerClearRequest(_request, SystemRequired);
        }
    }

    public void Dispose()
    {
        Set(false);
        if (_request != IntPtr.Zero) CloseHandle(_request);
    }
}

internal static class ProcessTuning
{
    [StructLayout(LayoutKind.Sequential)]
    private struct POWER_THROTTLING_STATE { public uint Version, ControlMask, StateMask; }

    private const int ProcessPowerThrottling = 4;
    private const uint ExecutionSpeed = 0x1, IgnoreTimerResolution = 0x4;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(IntPtr process, int infoClass, ref POWER_THROTTLING_STATE info, uint size);

    /// <summary>Windows 11 bride les programmes cachés derrière un jeu (mode efficacité, minuteries imprécises) : on le refuse.</summary>
    public static bool DisableThrottling()
    {
        using var p = Process.GetCurrentProcess();
        var state = new POWER_THROTTLING_STATE { Version = 1, ControlMask = ExecutionSpeed | IgnoreTimerResolution, StateMask = 0 };
        if (SetProcessInformation(p.Handle, ProcessPowerThrottling, ref state, (uint)Marshal.SizeOf<POWER_THROTTLING_STATE>())) return true;
        // Windows 10 ne connaît pas le réglage des minuteries.
        state.ControlMask = ExecutionSpeed;
        return SetProcessInformation(p.Handle, ProcessPowerThrottling, ref state, (uint)Marshal.SizeOf<POWER_THROTTLING_STATE>());
    }

}
