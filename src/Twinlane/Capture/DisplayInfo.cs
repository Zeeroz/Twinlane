using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Vortice.DXGI;

using static Twinlane.Util.Loc;

namespace Twinlane.Capture;

public sealed record DisplayInfo(
    string DeviceName,
    string FriendlyName,
    string AdapterName,
    int Index,
    int Left,
    int Top,
    int Width,
    int Height,
    bool IsPrimary,
    int RefreshHz = 60)
{
    public string Label =>
        $"{Index} · {FriendlyName} · {Width}×{Height}{(IsPrimary ? T(" · principal", " · primary") : "")}";

    public string Spec =>
        RefreshHz > 0 ? $"{Width} × {Height} · {RefreshHz} Hz" : $"{Width} × {Height}";

    public string ShortAdapterName
    {
        get
        {
            var n = AdapterName?.Trim() ?? "";
            foreach (var prefix in new[] { "NVIDIA GeForce ", "NVIDIA ", "AMD Radeon(TM) ", "AMD Radeon ", "Intel(R) " })
            {
                if (n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    n = n[prefix.Length..].Trim();
                    break;
                }
            }
            return n;
        }
    }

    public override string ToString() => Label;
}

public static class DisplayEnumerator
{
    /// <summary>
    /// Retrouve l'écran choisi. Windows renumérote parfois les écrans (pilote mis à jour, écran éteint puis rallumé) :
    /// le nom du moniteur départage. Null si l'écran n'est plus là.
    /// </summary>
    public static DisplayInfo? Match(IReadOnlyList<DisplayInfo> displays, string deviceName, string friendlyName)
    {
        DisplayInfo? byDevice = null, byName = null;
        int sameName = 0;
        bool named = !string.IsNullOrWhiteSpace(friendlyName) && friendlyName is not ("Moniteur" or "Monitor");
        foreach (var d in displays)
        {
            if (string.Equals(d.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase)) byDevice = d;
            if (named && string.Equals(d.FriendlyName, friendlyName, StringComparison.Ordinal)) { byName = d; sameName++; }
        }
        if (byDevice != null && (!named || byDevice.FriendlyName == friendlyName)) return byDevice;
        return sameName == 1 ? byName : byDevice;
    }

    public static List<DisplayInfo> Enumerate()
    {
        var result = new List<DisplayInfo>();
        Dictionary<string, (string Name, int RefreshHz)> friendly;
        try { friendly = MonitorNames.Get(); }
        catch { friendly = new Dictionary<string, (string Name, int RefreshHz)>(StringComparer.OrdinalIgnoreCase); }

        using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        var index = 1;
        for (uint a = 0; factory.EnumAdapters1(a, out IDXGIAdapter1? adapter).Success; a++)
        {
            using (adapter)
            {
                var adesc = adapter!.Description1;
                if ((adesc.Flags & AdapterFlags.Software) != 0) continue;

                for (uint o = 0; adapter.EnumOutputs(o, out IDXGIOutput? output).Success; o++)
                {
                    using (output)
                    {
                        var d = output!.Description;
                        if (!d.AttachedToDesktop) continue;
                        var r = d.DesktopCoordinates;
                        bool hasMeta = friendly.TryGetValue(d.DeviceName, out var meta);
                        var name = hasMeta && !string.IsNullOrWhiteSpace(meta.Name)
                            ? meta.Name
                            : T("Moniteur", "Monitor");
                        int hz = hasMeta && meta.RefreshHz > 0 ? meta.RefreshHz : 60;
                        result.Add(new DisplayInfo(
                            d.DeviceName,
                            name,
                            adesc.Description,
                            index++,
                            r.Left,
                            r.Top,
                            r.Right - r.Left,
                            r.Bottom - r.Top,
                            r.Left == 0 && r.Top == 0,
                            hz));
                    }
                }
            }
        }

        // Principal en premier, puis de gauche à droite.
        result.Sort((x, y) =>
        {
            if (x.IsPrimary != y.IsPrimary) return x.IsPrimary ? -1 : 1;
            return x.Left != y.Left ? x.Left.CompareTo(y.Left) : x.Top.CompareTo(y.Top);
        });
        for (var i = 0; i < result.Count; i++) result[i] = result[i] with { Index = i + 1 };
        return result;
    }
}

/// <summary>Noms commerciaux des moniteurs (ex. « DELL U2720Q ») via l'API DisplayConfig.</summary>
internal static class MonitorNames
{
    private const uint QDC_ONLY_ACTIVE_PATHS = 0x2;
    private const uint DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME = 1;
    private const uint DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PATH_SOURCE_INFO { public LUID adapterId; public uint id; public uint modeInfoIdx; public uint statusFlags; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PATH_TARGET_INFO
    {
        public LUID adapterId; public uint id; public uint modeInfoIdx; public uint outputTechnology;
        public uint rotation; public uint scaling; public uint refreshNum; public uint refreshDen;
        public uint scanLineOrdering; public int targetAvailable; public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PATH_INFO { public PATH_SOURCE_INFO sourceInfo; public PATH_TARGET_INFO targetInfo; public uint flags; }

    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct MODE_INFO { public uint infoType; public uint id; public LUID adapterId; }

    [StructLayout(LayoutKind.Sequential)]
    private struct HEADER { public uint type; public uint size; public LUID adapterId; public uint id; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SOURCE_DEVICE_NAME
    {
        public HEADER header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string viewGdiDeviceName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TARGET_DEVICE_NAME
    {
        public HEADER header;
        public uint flags; public uint outputTechnology; public ushort edidManufactureId; public ushort edidProductCodeId;
        public uint connectorInstance;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string monitorFriendlyDeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string monitorDevicePath;
    }

    [DllImport("user32.dll")] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPaths, out uint numModes);
    [DllImport("user32.dll")] private static extern int QueryDisplayConfig(uint flags, ref uint numPaths, [Out] PATH_INFO[] paths, ref uint numModes, [Out] MODE_INFO[] modes, IntPtr topologyId);
    [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(ref SOURCE_DEVICE_NAME req);
    [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(ref TARGET_DEVICE_NAME req);

    public static Dictionary<string, (string Name, int RefreshHz)> Get()
    {
        var map = new Dictionary<string, (string Name, int RefreshHz)>(StringComparer.OrdinalIgnoreCase);
        if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out var np, out var nm) != 0) return map;
        var paths = new PATH_INFO[np];
        var modes = new MODE_INFO[nm];
        if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref np, paths, ref nm, modes, IntPtr.Zero) != 0) return map;

        for (var i = 0; i < np; i++)
        {
            var src = new SOURCE_DEVICE_NAME
            {
                header = new HEADER
                {
                    type = DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,
                    size = (uint)Marshal.SizeOf<SOURCE_DEVICE_NAME>(),
                    adapterId = paths[i].sourceInfo.adapterId,
                    id = paths[i].sourceInfo.id,
                },
            };
            if (DisplayConfigGetDeviceInfo(ref src) != 0) continue;

            var tgt = new TARGET_DEVICE_NAME
            {
                header = new HEADER
                {
                    type = DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME,
                    size = (uint)Marshal.SizeOf<TARGET_DEVICE_NAME>(),
                    adapterId = paths[i].targetInfo.adapterId,
                    id = paths[i].targetInfo.id,
                },
            };
            if (DisplayConfigGetDeviceInfo(ref tgt) != 0) continue;

            var name = tgt.monitorFriendlyDeviceName;
            if (string.IsNullOrWhiteSpace(name))
                name = tgt.outputTechnology == 0x80000000 ? T("Écran intégré", "Built-in display") : T("Moniteur", "Monitor");
            int hz = paths[i].targetInfo.refreshDen > 0
                ? (int)Math.Round((double)paths[i].targetInfo.refreshNum / paths[i].targetInfo.refreshDen)
                : 0;
            map[src.viewGdiDeviceName] = (name, hz);
        }
        return map;
    }
}
