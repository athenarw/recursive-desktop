using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using RecursiveDesktop.Core.Interop;

namespace RecursiveDesktop.Core;

public enum LogLevel { Debug, Info, Warn, Error }

public interface ILog
{
    void Write(LogLevel level, string message);
}

public static class LogExtensions
{
    public static void Debug(this ILog log, string m) => log.Write(LogLevel.Debug, m);
    public static void Info(this ILog log, string m) => log.Write(LogLevel.Info, m);
    public static void Warn(this ILog log, string m) => log.Write(LogLevel.Warn, m);
    public static void Error(this ILog log, string m) => log.Write(LogLevel.Error, m);
}

/// <summary>Console and/or file log. Raises <see cref="Line"/> for the editor.</summary>
public sealed class Log : ILog
{
    private readonly string? _file;
    private readonly bool _console;
    private readonly bool _verbose;
    private readonly object _gate = new();

    public event Action<LogLevel, string>? Line;
    public int Warnings { get; private set; }
    public int Errors { get; private set; }

    public Log(string? filePath, bool console, bool verbose)
    {
        _file = filePath;
        _console = console;
        _verbose = verbose;
        if (_file != null)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                var fi = new FileInfo(_file);
                if (fi.Exists && fi.Length > 1_000_000) File.Move(_file, _file + ".old", overwrite: true);
            }
            catch { _file = null; }
        }
    }

    public void Write(LogLevel level, string message)
    {
        lock (_gate)
        {
            if (level == LogLevel.Warn) Warnings++;
            if (level == LogLevel.Error) Errors++;
            var prefix = level switch { LogLevel.Warn => "WARN  ", LogLevel.Error => "ERROR ", LogLevel.Debug => "debug ", _ => "" };
            var line = $"{DateTime.Now:HH:mm:ss} {prefix}{message}";

            if (_file != null)
            {
                try { File.AppendAllText(_file, $"{DateTime.Now:yyyy-MM-dd} {line}{Environment.NewLine}"); } catch { }
            }
            if (level == LogLevel.Debug && !_verbose) return;
            if (_console)
            {
                if (level >= LogLevel.Warn) Console.Error.WriteLine(line);
                else Console.WriteLine(line);
            }
            Line?.Invoke(level, line);
        }
    }
}

public sealed record LaunchResult(bool Ok, int? ProcessId, string Detail);

public static class Launcher
{
    public static string Expand(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = Environment.ExpandEnvironmentVariables(s);
        if (s == "~" || s.StartsWith("~\\") || s.StartsWith("~/"))
            s = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + s[1..];
        return s;
    }

    /// <summary>
    /// CreateProcess first (lets us start at below-normal priority, which child processes inherit),
    /// then ShellExecute for things CreateProcess can't start: elevated apps, .cmd, .lnk, URIs.
    /// </summary>
    public static LaunchResult Launch(LaunchSpec spec, bool belowNormal)
    {
        var cmd = Expand(spec.Command).Trim();
        if (cmd.Length == 0) return new(false, null, "no launch command");
        var args = Expand(spec.Arguments);
        string? cwd = string.IsNullOrWhiteSpace(spec.WorkingDirectory) ? null : Expand(spec.WorkingDirectory);
        if (cwd != null && !Directory.Exists(cwd)) cwd = null;

        if (!spec.UseShellExecute)
        {
            var exe = cmd.Trim('"');
            var cmdLine = new StringBuilder(exe.Contains(' ') ? $"\"{exe}\"" : exe);
            if (args.Length > 0) cmdLine.Append(' ').Append(args);

            var si = new STARTUPINFO { cb = System.Runtime.InteropServices.Marshal.SizeOf<STARTUPINFO>() };
            uint flags = NativeMethods.CREATE_NEW_CONSOLE | (belowNormal ? NativeMethods.BELOW_NORMAL_PRIORITY_CLASS : 0);
            if (NativeMethods.CreateProcess(null, cmdLine, IntPtr.Zero, IntPtr.Zero, false, flags, IntPtr.Zero, cwd, ref si, out var pi))
            {
                NativeMethods.CloseHandle(pi.hThread);
                NativeMethods.CloseHandle(pi.hProcess);
                return new(true, pi.dwProcessId, belowNormal ? "started (below-normal priority)" : "started");
            }
            int err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            // 2/3 = not found (e.g. "code" is code.cmd), 193 = not an exe, 740 = needs elevation.
            if (err is not (2 or 3 or 193 or 740))
                return new(false, null, $"CreateProcess failed for '{exe}' (Win32 error {err})");
        }

        try
        {
            var psi = new ProcessStartInfo(cmd.Trim('"'), args) { UseShellExecute = true, WorkingDirectory = cwd ?? "" };
            using var p = Process.Start(psi);
            int? id = null;
            try { id = p?.Id; } catch { }
            return new(true, id, "started via the shell");
        }
        catch (Exception ex) { return new(false, null, $"couldn't start '{cmd}': {ex.Message}"); }
    }
}

public static class LoadMonitor
{
    /// <summary>Whole-machine CPU use over the sample window, 0 to 100.</summary>
    public static double SampleCpu(int milliseconds = 500)
    {
        NativeMethods.GetSystemTimes(out var i1, out var k1, out var u1);
        Thread.Sleep(milliseconds);
        NativeMethods.GetSystemTimes(out var i2, out var k2, out var u2);
        long total = (k2 - k1) + (u2 - u1); // kernel time includes idle time
        long idle = i2 - i1;
        return total <= 0 ? 0 : Math.Clamp((1.0 - (double)idle / total) * 100.0, 0, 100);
    }

    /// <summary>Wait until CPU stays under the threshold for a while. Gives up (and returns false) after maxSeconds.</summary>
    public static bool WaitForCalm(double thresholdPercent, double forSeconds, double maxSeconds, ILog log)
    {
        var sw = Stopwatch.StartNew();
        TimeSpan? calmSince = null;
        double last = 0;
        while (sw.Elapsed.TotalSeconds < maxSeconds)
        {
            last = SampleCpu(500);
            if (last < thresholdPercent)
            {
                calmSince ??= sw.Elapsed;
                if ((sw.Elapsed - calmSince.Value).TotalSeconds >= forSeconds)
                {
                    log.Info($"  CPU settled at {last:0}% after {sw.Elapsed.TotalSeconds:0.0}s");
                    return true;
                }
            }
            else calmSince = null;
        }
        log.Warn($"  CPU still at {last:0}% after {maxSeconds:0}s; continuing anyway");
        return false;
    }
}

/// <summary>Lowers launched apps to below-normal priority, then restores them.</summary>
public sealed class PriorityManager
{
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
    public bool Any => _names.Count > 0;

    public void Lower(string processName)
    {
        var name = WindowMatcher.StripExe(processName);
        if (name.Length == 0) return;
        _names.Add(name);
        foreach (var p in Process.GetProcessesByName(name))
        {
            try { if (p.PriorityClass == ProcessPriorityClass.Normal) p.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch { /* elevated or exited */ }
            finally { p.Dispose(); }
        }
    }

    public int Restore()
    {
        int n = 0;
        foreach (var name in _names)
            foreach (var p in Process.GetProcessesByName(name))
            {
                try
                {
                    if (p.PriorityClass == ProcessPriorityClass.BelowNormal) { p.PriorityClass = ProcessPriorityClass.Normal; n++; }
                }
                catch { }
                finally { p.Dispose(); }
            }
        return n;
    }
}

public static class Elevation
{
    public static bool IsElevated()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static bool TaskExists(string taskName) => Schtasks($"/Query /TN \"{taskName}\"") == 0;
    public static bool RunTask(string taskName) => Schtasks($"/Run /TN \"{taskName}\"") == 0;

    private static int Schtasks(string args)
    {
        try
        {
            // Full path, so a schtasks.exe planted earlier on PATH can't be picked up.
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using var p = Process.Start(psi)!;
            p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit(10_000);
            return p.HasExited ? p.ExitCode : -1;
        }
        catch { return -1; }
    }
}

public sealed class RunOptions
{
    public string? Profile { get; set; }
    /// <summary>Only these app ids (includes disabled ones, since you asked for them by name).</summary>
    public HashSet<string>? Only { get; set; }
    public HashSet<string>? Skip { get; set; }
    public bool IncludeDisabled { get; set; }
    public bool ElevatedOnly { get; set; }
    public bool NoLaunch { get; set; }
    public bool DryRun { get; set; }
    /// <summary>apply: keep looking for missing windows for this long.</summary>
    public double WaitSeconds { get; set; }
    /// <summary>capture: read this exact window (e.g. the one picked in the editor) instead of the first match.</summary>
    public IntPtr? PreferHandle { get; set; }
}

public static class AppSelector
{
    public static List<AppEntry> Select(LayoutConfig cfg, RunOptions o, ILog log)
    {
        IEnumerable<AppEntry> apps = cfg.Apps;

        if (o.Only is { Count: > 0 })
        {
            foreach (var id in o.Only.Where(id => !cfg.Apps.Any(a => a.Id.Equals(id, StringComparison.OrdinalIgnoreCase))))
                log.Warn($"No app with id '{id}'.");
            apps = apps.Where(a => o.Only.Contains(a.Id));
        }
        else
        {
            if (!o.IncludeDisabled) apps = apps.Where(a => a.Enabled && DesktopEnabled(cfg, a));
            if (!string.IsNullOrWhiteSpace(o.Profile))
            {
                var entry = cfg.Profiles.FirstOrDefault(p => p.Key.Equals(o.Profile, StringComparison.OrdinalIgnoreCase));
                if (entry.Value == null) throw new ArgumentException($"No profile named '{o.Profile}'. Profiles: {string.Join(", ", cfg.Profiles.Keys)}");
                var ids = new HashSet<string>(entry.Value, StringComparer.OrdinalIgnoreCase);
                apps = apps.Where(a => ids.Contains(a.Id));
            }
        }
        if (o.Skip is { Count: > 0 }) apps = apps.Where(a => !o.Skip.Contains(a.Id));
        if (o.ElevatedOnly) apps = apps.Where(a => a.RequiresElevation);
        return apps.ToList();
    }

    /// <summary>The app's desktop is switched on (or it has none / an unknown one).</summary>
    public static bool DesktopEnabled(LayoutConfig cfg, AppEntry a) => DesktopFor(cfg, a)?.Enabled ?? true;

    /// <summary>The config desktop an app is assigned to, by name or 1-based number. Null if none or unknown.</summary>
    public static DesktopDef? DesktopFor(LayoutConfig cfg, AppEntry a)
    {
        var spec = a.Place.Desktop;
        if (string.IsNullOrWhiteSpace(spec)) return null;
        if (int.TryParse(spec, out var n)) return n >= 1 && n <= cfg.Desktops.Count ? cfg.Desktops[n - 1] : null;
        return cfg.Desktops.FirstOrDefault(d => d.Name.Equals(spec.Trim(), StringComparison.OrdinalIgnoreCase));
    }
}
