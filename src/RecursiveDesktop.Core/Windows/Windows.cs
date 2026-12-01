using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using RecursiveDesktop.Core.Interop;

namespace RecursiveDesktop.Core;

public sealed class WindowInfo
{
    public IntPtr Handle { get; init; }
    public uint ProcessId { get; init; }
    public string ProcessName { get; init; } = "";
    public string Title { get; init; } = "";
    public string ClassName { get; init; } = "";
    /// <summary>Hidden by the shell; for a normal app window this usually means it's on another virtual desktop.</summary>
    public bool IsCloaked { get; init; }
    public bool IsMinimized { get; init; }
    public bool IsMaximized { get; init; }
    /// <summary>Visible frame in physical pixels (without the invisible resize borders).</summary>
    public RECT Bounds { get; init; }

    public string HandleText => "0x" + Handle.ToInt64().ToString("X");
    public override string ToString() => $"{ProcessName} \"{Title}\" {HandleText}";
}

public static class WindowEnumerator
{
    /// <summary>Top-level app windows in z-order (topmost first), on every virtual desktop.</summary>
    public static List<WindowInfo> GetTopLevelWindows(bool includeUntitled = false)
    {
        var list = new List<WindowInfo>();
        var names = new Dictionary<uint, string>();
        uint self = (uint)Environment.ProcessId;
        NativeMethods.EnumWindowsProc cb = (h, _) =>
        {
            try
            {
                var w = Inspect(h, names, includeUntitled);
                if (w != null && w.ProcessId != self) list.Add(w);
            }
            catch { /* window vanished mid-inspection */ }
            return true;
        };
        NativeMethods.EnumWindows(cb, IntPtr.Zero);
        GC.KeepAlive(cb);
        return list;
    }

    public static WindowInfo? Inspect(IntPtr hwnd) => Inspect(hwnd, new Dictionary<uint, string>(), includeUntitled: true);

    private static WindowInfo? Inspect(IntPtr h, Dictionary<uint, string> names, bool includeUntitled)
    {
        if (!NativeMethods.IsWindowVisible(h)) return null;
        if (NativeMethods.GetWindow(h, NativeMethods.GW_OWNER) != IntPtr.Zero) return null;
        long ex = NativeMethods.GetWindowLongPtr(h, NativeMethods.GWL_EXSTYLE).ToInt64();
        if ((ex & NativeMethods.WS_EX_TOOLWINDOW) != 0) return null;

        NativeMethods.DwmGetWindowAttribute(h, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int));
        // Cloaked by the app itself = an invisible placeholder (e.g. suspended UWP frames). Skip those.
        // Cloaked by the shell = on another virtual desktop. Keep those.
        if ((cloaked & NativeMethods.DWM_CLOAKED_APP) != 0) return null;

        var title = GetTitle(h);
        if (!includeUntitled && title.Length == 0) return null;

        NativeMethods.GetWindowThreadProcessId(h, out var pid);
        if (!names.TryGetValue(pid, out var pname))
        {
            try { using var p = Process.GetProcessById((int)pid); pname = p.ProcessName; }
            catch { pname = ""; }
            names[pid] = pname;
        }

        var cls = new StringBuilder(256);
        NativeMethods.GetClassName(h, cls, cls.Capacity);

        return new WindowInfo
        {
            Handle = h,
            ProcessId = pid,
            ProcessName = pname,
            Title = title,
            ClassName = cls.ToString(),
            IsCloaked = cloaked != 0,
            IsMinimized = NativeMethods.IsIconic(h),
            IsMaximized = NativeMethods.IsZoomed(h),
            Bounds = WindowPlacer.GetVisibleBounds(h),
        };
    }

    private static string GetTitle(IntPtr h)
    {
        int len = NativeMethods.GetWindowTextLength(h);
        if (len <= 0) return "";
        var sb = new StringBuilder(len + 1);
        NativeMethods.GetWindowText(h, sb, sb.Capacity);
        return sb.ToString();
    }
}

public static class WindowMatcher
{
    private static readonly Dictionary<string, Regex?> Cache = new();

    public static bool IsMatch(MatchSpec m, WindowInfo w)
    {
        var proc = StripExe(m.Process);
        if (proc.Length > 0 && !proc.Equals(w.ProcessName, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrWhiteSpace(m.ClassName) && !m.ClassName.Equals(w.ClassName, StringComparison.Ordinal)) return false;
        if (!string.IsNullOrWhiteSpace(m.Title))
        {
            var rx = GetRegex(m.Title);
            if (rx == null || !rx.IsMatch(w.Title)) return false;
        }
        return proc.Length > 0 || !string.IsNullOrWhiteSpace(m.Title);
    }

    public static string StripExe(string? process)
    {
        var p = (process ?? "").Trim();
        return p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? p[..^4] : p;
    }

    private static Regex? GetRegex(string pattern)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue(pattern, out var rx)) return rx;
            try { rx = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)); }
            catch (ArgumentException) { rx = null; }
            Cache[pattern] = rx;
            return rx;
        }
    }
}

/// <summary>Launch details for Microsoft Store (MSIX) apps, whose exe under WindowsApps can't be started directly.</summary>
public static class PackagedApp
{
    /// <summary>The app's AppUserModelID (e.g. "Claude_abc123!Claude"), or null if the process isn't a packaged app.</summary>
    public static string? AppUserModelId(uint pid)
    {
        var h = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            uint len = 0;
            NativeMethods.GetApplicationUserModelId(h, ref len, null); // asks for the length
            if (len == 0 || len > 1024) return null;
            var sb = new StringBuilder((int)len);
            return NativeMethods.GetApplicationUserModelId(h, ref len, sb) == 0 ? sb.ToString() : null;
        }
        catch { return null; }
        finally { NativeMethods.CloseHandle(h); }
    }

    /// <summary>
    /// For a window's process: (command, arguments) that start it the way the Start menu does, if it's a packaged
    /// app ("explorer.exe shell:AppsFolder\&lt;id&gt;"); otherwise null.
    /// </summary>
    public static (string Command, string Arguments)? LaunchFor(uint pid, string? exePath)
    {
        if (exePath != null && !exePath.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase)) return null;
        var id = AppUserModelId(pid);
        return id == null ? null : ("explorer.exe", $@"shell:AppsFolder\{id}");
    }
}

public static class WindowCloser
{
    /// <summary>
    /// Ask a window to close, the same as clicking its X: the app can still ask to save first, and nothing
    /// is force-killed. False if the window is gone or refuses the request (admin windows refuse a normal process).
    /// </summary>
    public static bool RequestClose(IntPtr hwnd) =>
        NativeMethods.IsWindow(hwnd) && NativeMethods.PostMessage(hwnd, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
}

public sealed record PlaceOutcome(bool Ok, bool AccessDenied, string Detail);

public static class WindowPlacer
{
    private const uint MoveFlags = NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOOWNERZORDER;

    public static bool Exists(IntPtr hwnd) => NativeMethods.IsWindow(hwnd);

    /// <summary>Percent-of-work-area rect to physical pixels.</summary>
    public static RECT ToPixels(PercentRect p, MonitorInfo m)
    {
        var wa = m.WorkArea;
        // Round each edge, not the size, so neighbouring windows (e.g. three thirds) meet exactly.
        int l = wa.Left + (int)Math.Round(wa.Width * p.X / 100.0, MidpointRounding.AwayFromZero);
        int t = wa.Top + (int)Math.Round(wa.Height * p.Y / 100.0, MidpointRounding.AwayFromZero);
        int r = wa.Left + (int)Math.Round(wa.Width * (p.X + p.W) / 100.0, MidpointRounding.AwayFromZero);
        int b = wa.Top + (int)Math.Round(wa.Height * (p.Y + p.H) / 100.0, MidpointRounding.AwayFromZero);
        return RECT.FromXYWH(l, t, Math.Max(40, r - l), Math.Max(40, b - t));
    }

    public static PercentRect ToPercent(RECT r, MonitorInfo m)
    {
        var wa = m.WorkArea;
        static double R(double v) => Math.Round(v, 2); // 0.01% ≈ 0.3 px on a 2560 px screen
        return new PercentRect
        {
            X = R((r.Left - wa.Left) * 100.0 / Math.Max(1, wa.Width)),
            Y = R((r.Top - wa.Top) * 100.0 / Math.Max(1, wa.Height)),
            W = R(r.Width * 100.0 / Math.Max(1, wa.Width)),
            H = R(r.Height * 100.0 / Math.Max(1, wa.Height)),
        };
    }

    /// <summary>The frame you can see. Windows 11 windows have ~7px invisible resize borders outside it.</summary>
    public static RECT GetVisibleBounds(IntPtr hwnd)
    {
        if (NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS, out RECT r, Marshal.SizeOf<RECT>()) == 0
            && r.Width > 0 && r.Height > 0)
            return r;
        NativeMethods.GetWindowRect(hwnd, out var wr);
        return wr;
    }

    public static bool IsAt(IntPtr hwnd, RECT target, int tolerance = 8)
    {
        var v = GetVisibleBounds(hwnd);
        return Math.Abs(v.Left - target.Left) <= tolerance && Math.Abs(v.Top - target.Top) <= tolerance
            && Math.Abs(v.Right - target.Right) <= tolerance && Math.Abs(v.Bottom - target.Bottom) <= tolerance;
    }

    /// <summary>Move/resize so the visible frame lands exactly on <paramref name="target"/>, without activating the window.</summary>
    public static PlaceOutcome Place(IntPtr hwnd, RECT target, TargetState state)
    {
        if (!NativeMethods.IsWindow(hwnd)) return new(false, false, "window no longer exists");

        if (NativeMethods.IsIconic(hwnd) || NativeMethods.IsZoomed(hwnd))
        {
            NativeMethods.ShowWindow(hwnd, NativeMethods.SW_SHOWNOACTIVATE);
            Thread.Sleep(80);
        }

        // Twice or three times: moving to a monitor with a different DPI makes the app rescale, and the
        // invisible border width changes with DPI.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            NativeMethods.GetWindowRect(hwnd, out var wr);
            var vis = GetVisibleBounds(hwnd);
            int l = Inset(vis.Left - wr.Left), t = Inset(vis.Top - wr.Top);
            int r = Inset(wr.Right - vis.Right), b = Inset(wr.Bottom - vis.Bottom);

            if (!NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, target.Left - l, target.Top - t,
                    target.Width + l + r, target.Height + t + b, MoveFlags))
            {
                int err = Marshal.GetLastWin32Error();
                return err == 5
                    ? new(false, true, "access denied: the window runs as admin, so it needs the elevated helper")
                    : new(false, false, $"SetWindowPos failed (Win32 error {err})");
            }
            Thread.Sleep(60);
            if (IsAt(hwnd, target)) break;
        }

        switch (state)
        {
            case TargetState.Maximized: NativeMethods.ShowWindow(hwnd, NativeMethods.SW_SHOWMAXIMIZED); break;
            case TargetState.Minimized: NativeMethods.ShowWindow(hwnd, NativeMethods.SW_SHOWMINNOACTIVE); break;
        }

        if (state != TargetState.Normal) return new(true, false, $"placed ({state.ToString().ToLowerInvariant()})");
        return IsAt(hwnd, target)
            ? new(true, false, "placed")
            : new(false, false, $"moved, but it reports {GetVisibleBounds(hwnd)} instead of {target} (it may enforce a minimum size)");
    }

    /// <summary>Plain SetWindowPos in physical pixels; used by the editor's on-screen preview.</summary>
    public static void MoveRaw(IntPtr hwnd, RECT r) =>
        NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, r.Left, r.Top, r.Width, r.Height, NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOZORDER);

    private static int Inset(int v) => v is >= 0 and <= 32 ? v : 0;
}
