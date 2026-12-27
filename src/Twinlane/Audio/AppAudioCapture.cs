using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Twinlane.Util;

namespace Twinlane.Audio;

/// <summary>
/// Capture le son d'une ou plusieurs applications choisies (ex. « cs2.exe, spotify.exe »)
/// via WASAPI process-tree loopback (PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE).
/// Scanne les processus chaque seconde : une application lancée après le début du direct ou
/// redémarrée en cours de partie est automatiquement capturée, sans couper le flux.
/// </summary>
internal sealed class AppAudioCapture : IDisposable
{
    private readonly HashSet<string> _targetNames;
    private readonly object _gate = new();
    private int _scanning;
    private readonly Dictionary<int, AudioCaptureSource> _active = new();
    private readonly Timer _scanTimer;
    private volatile bool _disposed;
    private volatile float _volume = 1f;
    private volatile float _peak;

    public string FilterSpec { get; }
    public string DeviceName { get; }
    public float Volume
    {
        get => _volume;
        set
        {
            _volume = value;
            lock (_gate)
            {
                foreach (var src in _active.Values) src.Volume = value;
            }
        }
    }
    public float Peak => _peak;
    public int ActiveProcessCount { get { lock (_gate) return _active.Count; } }

    public AppAudioCapture(string filterSpec)
    {
        FilterSpec = filterSpec.Trim();
        _targetNames = ParseNames(filterSpec);
        DeviceName = "Apps: " + string.Join(", ", _targetNames.OrderBy(n => n));

        ScanNow();
        _scanTimer = new Timer(_ => { try { ScanNow(); } catch { /* ignoré */ } }, null, 1000, 1000);
    }

    public static HashSet<string> ParseNames(string? spec)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(spec)) return set;
        foreach (var raw in spec.Split(new[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var n = raw.Trim();
            if (n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) n = n[..^4];
            if (!string.IsNullOrWhiteSpace(n)) set.Add(n);
        }
        return set;
    }

    public void MixInto(float[] left, float[] right, int frames)
    {
        float maxPeak = 0f;
        lock (_gate)
        {
            foreach (var src in _active.Values)
            {
                src.MixInto(left, right, frames);
                if (src.Peak > maxPeak) maxPeak = src.Peak;
            }
        }
        _peak = maxPeak;
    }

    private void ScanNow()
    {
        if (_disposed || _targetNames.Count == 0) return;
        if (Interlocked.Exchange(ref _scanning, 1) != 0) return; // ouverture précédente encore en cours
        try { ScanCore(); }
        finally { Interlocked.Exchange(ref _scanning, 0); }
    }

    private void ScanCore()
    {
        var roots = FindMatchingRootPids(_targetNames);
        var toDispose = new List<AudioCaptureSource>();
        var toOpen = new List<(int Pid, string Name)>();

        lock (_gate)
        {
            if (_disposed) return;

            // Ferme les processus terminés ou en erreur.
            foreach (var kv in _active.ToList())
            {
                if (!roots.ContainsKey(kv.Key) || kv.Value.Error != null)
                {
                    _active.Remove(kv.Key);
                    toDispose.Add(kv.Value);
                }
            }
            foreach (var (pid, name) in roots)
                if (!_active.ContainsKey(pid) && pid != Environment.ProcessId) toOpen.Add((pid, name));
        }
        foreach (var src in toDispose)
        {
            try { src.Dispose(); } catch { /* ignoré */ }
        }

        // Ouvre les nouveaux processus hors du verrou : le mixage ne doit jamais attendre Windows.
        foreach (var (pid, name) in toOpen)
        {
            if (!ProcessLoopbackCapture.TryCreate(pid, exclude: false, out var pl, out var err) || pl == null)
            {
                if (err != null)
                    Log.WarnThrottled($"app-audio-open-{name}", $"Capture audio {name} indisponible : {err}", TimeSpan.FromMinutes(1));
                continue;
            }
            AudioCaptureSource src;
            try { src = new AudioCaptureSource(pl, $"{name} ({pid})") { Volume = _volume }; }
            catch (Exception ex)
            {
                pl.Dispose();
                Log.WarnThrottled($"app-audio-{pid}", $"Capture audio {name} ({pid}) refusée : {ex.Message}", TimeSpan.FromMinutes(1));
                continue;
            }
            bool kept;
            lock (_gate)
            {
                kept = !_disposed;
                if (kept) { src.Volume = _volume; _active[pid] = src; }
            }
            if (!kept) { src.Dispose(); return; }
            Log.Info($"Capture audio par application : {name} (PID {pid})");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _scanTimer.Dispose();
        List<AudioCaptureSource> list;
        lock (_gate)
        {
            list = _active.Values.ToList();
            _active.Clear();
        }
        foreach (var src in list)
        {
            try { src.Dispose(); } catch { /* ignoré */ }
        }
    }

    // Snapshot Win32 rapide pour remonter au processus racine d'un même exécutable (sans WMI ni exceptions).

    private const uint TH32CS_SNAPPROCESS = 0x00000002;
    private static readonly IntPtr InvalidHandle = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public UIntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32W entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32W entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private static Dictionary<int, string> FindMatchingRootPids(HashSet<string> targets)
    {
        var all = new Dictionary<int, (int Parent, string Name)>();
        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == InvalidHandle || snap == IntPtr.Zero) return new Dictionary<int, string>();

        try
        {
            var pe = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (Process32FirstW(snap, ref pe))
            {
                do
                {
                    int pid = (int)pe.th32ProcessID;
                    int ppid = (int)pe.th32ParentProcessID;
                    var name = pe.szExeFile ?? "";
                    if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
                    all[pid] = (ppid, name);
                } while (Process32NextW(snap, ref pe));
            }
        }
        finally
        {
            CloseHandle(snap);
        }

        var roots = new Dictionary<int, string>();
        foreach (var (pid, info) in all)
        {
            if (!targets.Contains(info.Name)) continue;
            // Remonte au plus haut ancêtre portant le même nom (évite de capturer 8 sous-processus Chrome/Electron).
            int cur = pid;
            int guard = 0;
            while (guard++ < 32 && all.TryGetValue(cur, out var curInfo)
                   && curInfo.Parent != cur
                   && all.TryGetValue(curInfo.Parent, out var parentInfo)
                   && string.Equals(parentInfo.Name, info.Name, StringComparison.OrdinalIgnoreCase))
            {
                cur = curInfo.Parent;
            }
            roots[cur] = info.Name;
        }
        return roots;
    }
}
