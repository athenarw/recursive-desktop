using System.Runtime.InteropServices;
using RecursiveDesktop.Core.Interop;

namespace RecursiveDesktop.Core;

/// <param name="Key">What the config uses to refer to it: the friendly name, with "#2" etc. for identical models.</param>
/// <param name="Index">1-based, ordered left to right, then top to bottom.</param>
/// <param name="Dpi">Effective DPI; 96 = 100% scaling, 144 = 150%.</param>
public sealed record MonitorInfo(string DeviceName, string FriendlyName, string Key, int Index, bool IsPrimary, RECT Bounds, RECT WorkArea, int Dpi = 96)
{
    public int ScalePercent => (int)Math.Round(Dpi * 100.0 / 96);

    public string Describe() =>
        $"{Index}: {Key}  [{DeviceName}]  {Bounds.Width}x{Bounds.Height} at {Bounds.Left},{Bounds.Top}, " +
        $"usable {WorkArea.Width}x{WorkArea.Height}, scale {ScalePercent}%{(IsPrimary ? "  (primary)" : "")}";
}

public static class Monitors
{
    /// <summary>Config value (and name) for every monitor treated as one big screen.</summary>
    public const string AllKey = "All monitors";

    public static bool IsAll(string? spec) => AllKey.Equals(spec?.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// All monitors as one screen. Side by side, it's the full width and the height they all share, so nothing ends
    /// up off the edge of a shorter monitor; stacked, the same the other way round. Monitors that line up neither way
    /// give the rectangle around all of them. With a single monitor, it's just that monitor.
    /// </summary>
    public static MonitorInfo Combined(IReadOnlyList<MonitorInfo> all)
    {
        if (all.Count < 2) return Primary(all);
        var wa = all.Select(m => m.WorkArea).ToList();
        int left = wa.Min(r => r.Left), top = wa.Min(r => r.Top), right = wa.Max(r => r.Right), bottom = wa.Max(r => r.Bottom);
        int sharedTop = wa.Max(r => r.Top), sharedBottom = wa.Min(r => r.Bottom);
        int sharedLeft = wa.Max(r => r.Left), sharedRight = wa.Min(r => r.Right);
        var area = sharedBottom - sharedTop >= wa.Min(r => r.Height) / 2 ? new RECT(left, sharedTop, right, sharedBottom)
            : sharedRight - sharedLeft >= wa.Min(r => r.Width) / 2 ? new RECT(sharedLeft, top, sharedRight, bottom)
            : new RECT(left, top, right, bottom);
        return new MonitorInfo("", AllKey, AllKey, 0, false, area, area, Primary(all).Dpi);
    }

    /// <summary>The monitor a rectangle lies within (give or take a few pixels), or null if it crosses monitors.</summary>
    public static MonitorInfo? Containing(RECT r, IReadOnlyList<MonitorInfo> all, int tolerance = 8) =>
        all.FirstOrDefault(m => r.Left >= m.Bounds.Left - tolerance && r.Top >= m.Bounds.Top - tolerance
                                && r.Right <= m.Bounds.Right + tolerance && r.Bottom <= m.Bounds.Bottom + tolerance);

    /// <summary>The monitor under the middle of a rectangle.</summary>
    public static MonitorInfo AtCentre(RECT r, IReadOnlyList<MonitorInfo> all) =>
        FromPoint(r.Left + r.Width / 2, r.Top + r.Height / 2, all);

    /// <summary>What a moved window belongs to: still "All monitors" if it was and it crosses monitors, else the one at its centre.</summary>
    public static MonitorInfo ForRect(RECT r, string? previousSpec, IReadOnlyList<MonitorInfo> all) =>
        all.Count > 1 && IsAll(previousSpec) && Containing(r, all) == null ? Combined(all) : AtCentre(r, all);

    public static IReadOnlyList<MonitorInfo> GetAll()
    {
        var raw = new List<(string Device, RECT Bounds, RECT Work, bool Primary, int Dpi)>();
        NativeMethods.MonitorEnumProc cb = (IntPtr h, IntPtr hdc, ref RECT rc, IntPtr data) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>(), szDevice = "" };
            if (NativeMethods.GetMonitorInfo(h, ref mi))
            {
                int dpi = 96;
                try { if (NativeMethods.GetDpiForMonitor(h, 0, out var dx, out _) == 0 && dx > 0) dpi = (int)dx; } catch { }
                raw.Add((mi.szDevice, mi.rcMonitor, mi.rcWork, (mi.dwFlags & NativeMethods.MONITORINFOF_PRIMARY) != 0, dpi));
            }
            return true;
        };
        NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, cb, IntPtr.Zero);
        GC.KeepAlive(cb);

        var friendly = GetFriendlyNames();
        var ordered = raw.OrderBy(r => r.Bounds.Left).ThenBy(r => r.Bounds.Top).ToList();
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var result = new List<MonitorInfo>();
        for (int i = 0; i < ordered.Count; i++)
        {
            var r = ordered[i];
            var name = friendly.TryGetValue(r.Device, out var n) && !string.IsNullOrWhiteSpace(n) ? n.Trim() : $"Display {i + 1}";
            var count = seen.GetValueOrDefault(name) + 1;
            seen[name] = count;
            var key = count == 1 ? name : $"{name}#{count}";
            result.Add(new MonitorInfo(r.Device, name, key, i + 1, r.Primary, r.Bounds, r.Work, r.Dpi));
        }
        return result;
    }

    public static MonitorInfo Primary(IReadOnlyList<MonitorInfo> all) =>
        all.FirstOrDefault(m => m.IsPrimary) ?? all.FirstOrDefault()
        ?? new MonitorInfo("", "Unknown", "Unknown", 1, true, new RECT(0, 0, 1920, 1080), new RECT(0, 0, 1920, 1040));

    /// <summary>Null when the spec names a monitor that isn't connected.</summary>
    public static MonitorInfo? Resolve(string? spec, IReadOnlyList<MonitorInfo> all)
    {
        if (all.Count == 0) return null;
        if (string.IsNullOrWhiteSpace(spec) || spec.Trim().Equals("primary", StringComparison.OrdinalIgnoreCase))
            return Primary(all);
        spec = spec.Trim();
        if (IsAll(spec)) return Combined(all);
        if (int.TryParse(spec, out var idx)) return all.FirstOrDefault(m => m.Index == idx);
        return all.FirstOrDefault(m => m.Key.Equals(spec, StringComparison.OrdinalIgnoreCase))
               ?? all.FirstOrDefault(m => m.DeviceName.Equals(spec, StringComparison.OrdinalIgnoreCase))
               ?? all.FirstOrDefault(m => m.FriendlyName.Contains(spec, StringComparison.OrdinalIgnoreCase));
    }

    public static MonitorInfo FromWindow(IntPtr hwnd, IReadOnlyList<MonitorInfo> all)
    {
        var h = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>(), szDevice = "" };
        if (h != IntPtr.Zero && NativeMethods.GetMonitorInfo(h, ref mi))
        {
            var m = all.FirstOrDefault(x => x.DeviceName.Equals(mi.szDevice, StringComparison.OrdinalIgnoreCase));
            if (m != null) return m;
        }
        return Primary(all);
    }

    /// <summary>The monitor containing the point, or the nearest one.</summary>
    public static MonitorInfo FromPoint(int x, int y, IReadOnlyList<MonitorInfo> all)
    {
        var hit = all.FirstOrDefault(m => m.Bounds.Contains(x, y));
        if (hit != null) return hit;
        return all.OrderBy(m => DistanceSq(m.Bounds, x, y)).FirstOrDefault() ?? Primary(all);
    }

    /// <summary>The config value to store for a monitor: "primary" stays "primary" if it's still the primary.</summary>
    public static string SpecFor(MonitorInfo m, string? previousSpec) =>
        m.IsPrimary && (string.IsNullOrWhiteSpace(previousSpec) || previousSpec.Equals("primary", StringComparison.OrdinalIgnoreCase))
            ? "primary" : m.Key;

    private static long DistanceSq(RECT r, int x, int y)
    {
        long dx = x < r.Left ? r.Left - x : x >= r.Right ? x - r.Right : 0;
        long dy = y < r.Top ? r.Top - y : y >= r.Bottom ? y - r.Bottom : 0;
        return dx * dx + dy * dy;
    }

    /// <summary>Map GDI device name (\\.\DISPLAY1) to the monitor's EDID name.</summary>
    private static Dictionary<string, string> GetFriendlyNames()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (NativeMethods.GetDisplayConfigBufferSizes(NativeMethods.QDC_ONLY_ACTIVE_PATHS, out var np, out var nm) != 0) return map;
            var paths = new DISPLAYCONFIG_PATH_INFO[np];
            var modes = new DISPLAYCONFIG_MODE_INFO[nm];
            if (NativeMethods.QueryDisplayConfig(NativeMethods.QDC_ONLY_ACTIVE_PATHS, ref np, paths, ref nm, modes, IntPtr.Zero) != 0) return map;

            for (int i = 0; i < np; i++)
            {
                var p = paths[i];
                var src = new DISPLAYCONFIG_SOURCE_DEVICE_NAME
                {
                    header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                    {
                        type = NativeMethods.DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,
                        size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SOURCE_DEVICE_NAME>(),
                        adapterId = p.sourceInfo.adapterId,
                        id = p.sourceInfo.id,
                    },
                    viewGdiDeviceName = "",
                };
                if (NativeMethods.DisplayConfigGetDeviceInfo(ref src) != 0) continue;

                var tgt = new DISPLAYCONFIG_TARGET_DEVICE_NAME
                {
                    header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                    {
                        type = NativeMethods.DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME,
                        size = (uint)Marshal.SizeOf<DISPLAYCONFIG_TARGET_DEVICE_NAME>(),
                        adapterId = p.targetInfo.adapterId,
                        id = p.targetInfo.id,
                    },
                    monitorFriendlyDeviceName = "",
                    monitorDevicePath = "",
                };
                if (NativeMethods.DisplayConfigGetDeviceInfo(ref tgt) != 0) continue;

                var name = string.IsNullOrWhiteSpace(tgt.monitorFriendlyDeviceName)
                    ? (tgt.outputTechnology == 0x80000000 ? "Built-in display" : "")
                    : tgt.monitorFriendlyDeviceName;
                if (!string.IsNullOrWhiteSpace(name)) map.TryAdd(src.viewGdiDeviceName, name);
            }
        }
        catch { /* friendly names are cosmetic; fall back to "Display N" */ }
        return map;
    }
}
