using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace FenixLink.Util;

/// <summary>Attente haute précision (minuterie Windows 10 1803+), repli sur Sleep.</summary>
internal sealed class PrecisionTimer : IDisposable
{
    private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x2;
    private const uint TIMER_ALL_ACCESS = 0x1F0003;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWaitableTimerExW(IntPtr attributes, string? name, uint flags, uint access);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(IntPtr timer, ref long dueTime, int period, IntPtr completion, IntPtr arg, bool resume);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint ms);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private readonly IntPtr _handle;
    private readonly TimerResolutionScope? _fallback;

    public PrecisionTimer()
    {
        _handle = CreateWaitableTimerExW(IntPtr.Zero, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
        if (_handle == IntPtr.Zero) _fallback = new TimerResolutionScope(1);
    }

    /// <summary>Attend une durée exprimée en ticks <see cref="Stopwatch"/>.</summary>
    public void Wait(long stopwatchTicks)
    {
        if (stopwatchTicks <= 0) return;
        long hundredNs = stopwatchTicks * 10_000_000 / Stopwatch.Frequency;
        if (hundredNs <= 0) return;
        if (_handle != IntPtr.Zero)
        {
            long due = -hundredNs;
            if (SetWaitableTimer(_handle, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
            {
                WaitForSingleObject(_handle, 0xFFFFFFFF);
                return;
            }
        }
        Thread.Sleep(TimeSpan.FromTicks(hundredNs));
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero) CloseHandle(_handle);
        _fallback?.Dispose();
    }
}

internal sealed class TimerResolutionScope : IDisposable
{
    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);
    private readonly uint _ms;
    public TimerResolutionScope(uint ms) { _ms = ms; timeBeginPeriod(ms); }
    public void Dispose() => timeEndPeriod(_ms);
}

/// <summary>Arbre des processus (PID → PID parent), photographié à un instant donné.</summary>
internal static class ProcessTree
{
    private const uint TH32CS_SNAPPROCESS = 0x2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(IntPtr snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(IntPtr snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

    public static System.Collections.Generic.Dictionary<int, int> Snapshot()
    {
        var map = new System.Collections.Generic.Dictionary<int, int>();
        var snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return map;
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            for (bool ok = Process32FirstW(snap, ref e); ok; ok = Process32NextW(snap, ref e))
                map[(int)e.th32ProcessID] = (int)e.th32ParentProcessID;
        }
        finally { CloseHandle(snap); }
        return map;
    }

    /// <summary>Vrai si <paramref name="ancestor"/> est <paramref name="pid"/> ou l'un de ses parents.</summary>
    public static bool IsInTree(System.Collections.Generic.Dictionary<int, int> tree, int pid, int ancestor)
    {
        for (int depth = 0; depth < 64 && pid > 0; depth++)
        {
            if (pid == ancestor) return true;
            if (!tree.TryGetValue(pid, out var parent) || parent == pid) return false;
            pid = parent;
        }
        return false;
    }
}

/// <summary>Inscrit le thread courant auprès du planificateur multimédia de Windows (MMCSS).</summary>
internal sealed class MmcssScope : IDisposable
{
    [DllImport("avrt.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr AvSetMmThreadCharacteristicsW(string task, ref uint index);
    [DllImport("avrt.dll")]
    private static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);

    private readonly IntPtr _handle;
    private MmcssScope(IntPtr h) => _handle = h;

    public static MmcssScope Enter(string task)
    {
        uint idx = 0;
        IntPtr h;
        try { h = AvSetMmThreadCharacteristicsW(task, ref idx); } catch { h = IntPtr.Zero; }
        return new MmcssScope(h);
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero) AvRevertMmThreadCharacteristics(_handle);
    }
}
