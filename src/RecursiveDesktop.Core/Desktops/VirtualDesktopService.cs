using System.Diagnostics;
using System.Runtime.InteropServices;
using RecursiveDesktop.Core.Interop;

namespace RecursiveDesktop.Core;

public interface IVirtualDesktopBackend
{
    string Name { get; }
    int Count();
    bool Create();
    bool SetName(int index, string name);
    bool MoveWindow(IntPtr hwnd, int index);
    bool SwitchTo(int index);
    int? CurrentIndex();
}

public sealed record DesktopEntry(int Index, Guid Id, string Name);

/// <summary>Uses the shell's internal COM interfaces (see VirtualDesktopCom.cs).</summary>
public sealed class ComVirtualDesktopBackend : IVirtualDesktopBackend
{
    private readonly IVdmi _vdm;
    private readonly IApplicationViewCollection _views;
    public string Name { get; }

    private ComVirtualDesktopBackend(IVdmi vdm, IApplicationViewCollection views, string name)
    {
        _vdm = vdm; _views = views; Name = name;
    }

    public static ComVirtualDesktopBackend? TryCreate(Action<string> diag)
    {
        IServiceProvider10 shell;
        try
        {
            var type = Type.GetTypeFromCLSID(VdGuids.CLSID_ImmersiveShell, throwOnError: true)!;
            shell = (IServiceProvider10)Activator.CreateInstance(type)!;
        }
        catch (Exception ex) { diag($"virtual desktops: can't reach the shell ({ex.Message})"); return null; }

        var views = Query<IApplicationViewCollection>(shell, typeof(IApplicationViewCollection).GUID);
        if (views == null) { diag("virtual desktops: IApplicationViewCollection not available"); return null; }

        var candidates = new List<(string Name, Func<IVdmi?> Make)>
        {
            ("com (Windows 11 24H2/25H2)", () => Query<IVirtualDesktopManagerInternal24H2>(shell, VdGuids.CLSID_VirtualDesktopManagerInternal) is { } c ? new Vdmi24H2(c) : null),
            ("com (Windows 11 23H2)",      () => Query<IVirtualDesktopManagerInternal23H2>(shell, VdGuids.CLSID_VirtualDesktopManagerInternal) is { } c ? new Vdmi23H2(c) : null),
        };

        foreach (var (name, make) in candidates)
        {
            try
            {
                var vdm = make();
                if (vdm == null) continue;
                var backend = new ComVirtualDesktopBackend(vdm, views, name);
                // Sanity check: the count must agree with the registry, and fetching a desktop must work.
                int count = backend.Count();
                var regCount = VirtualDesktopRegistry.ReadIds().Count;
                if (count < 1 || (regCount > 0 && regCount != count))
                {
                    diag($"virtual desktops: {name} reported {count} desktops but the registry has {regCount}; not trusting it");
                    continue;
                }
                Marshal.Release(backend.DesktopAt(0));
                return backend;
            }
            catch (Exception ex) { diag($"virtual desktops: {name} failed ({ex.Message})"); }
        }
        diag("virtual desktops: no COM interface version matched this Windows build");
        return null;
    }

    private static T? Query<T>(IServiceProvider10 sp, Guid service) where T : class
    {
        var iid = typeof(T).GUID;
        int hr = sp.QueryService(ref service, ref iid, out var p);
        if (hr < 0 || p == IntPtr.Zero) return null;
        try { return (T)Marshal.GetTypedObjectForIUnknown(p, typeof(T)); }
        finally { Marshal.Release(p); }
    }

    public int Count()
    {
        Marshal.ThrowExceptionForHR(_vdm.GetCount(out var c));
        return c;
    }

    /// <summary>Returns an AddRef'd IVirtualDesktop pointer; caller must Marshal.Release it.</summary>
    internal IntPtr DesktopAt(int index)
    {
        Marshal.ThrowExceptionForHR(_vdm.GetDesktops(out var arrPtr));
        try
        {
            var arr = (IObjectArray)Marshal.GetTypedObjectForIUnknown(arrPtr, typeof(IObjectArray));
            var iid = VdGuids.IID_IVirtualDesktop;
            Marshal.ThrowExceptionForHR(arr.GetAt(index, ref iid, out var d));
            return d;
        }
        finally { Marshal.Release(arrPtr); }
    }

    public bool Create()
    {
        int hr = _vdm.CreateDesktop(out var d);
        if (d != IntPtr.Zero) Marshal.Release(d);
        return hr >= 0;
    }

    public bool SetName(int index, string name)
    {
        var d = DesktopAt(index);
        IntPtr hs = IntPtr.Zero;
        try
        {
            if (NativeMethods.WindowsCreateString(name, (uint)name.Length, out hs) < 0) return false;
            return _vdm.SetDesktopName(d, hs) >= 0;
        }
        finally
        {
            if (hs != IntPtr.Zero) NativeMethods.WindowsDeleteString(hs);
            Marshal.Release(d);
        }
    }

    public bool MoveWindow(IntPtr hwnd, int index)
    {
        if (_views.GetViewForHwnd(hwnd, out var view) < 0 || view == IntPtr.Zero) return false;
        var d = IntPtr.Zero;
        try
        {
            d = DesktopAt(index);
            return _vdm.MoveViewToDesktop(view, d) >= 0;
        }
        finally
        {
            Marshal.Release(view);
            if (d != IntPtr.Zero) Marshal.Release(d);
        }
    }

    public bool SwitchTo(int index)
    {
        var d = DesktopAt(index);
        try { return _vdm.SwitchDesktop(d) >= 0; }
        finally { Marshal.Release(d); }
    }

    public int? CurrentIndex()
    {
        try
        {
            Marshal.ThrowExceptionForHR(_vdm.GetCurrentDesktop(out var cur));
            Guid curId;
            try { curId = IdOf(cur); } finally { Marshal.Release(cur); }
            var ids = VirtualDesktopRegistry.ReadIds();
            var i = ids.IndexOf(curId);
            if (i >= 0) return i;
            for (int j = 0, n = Count(); j < n; j++)
            {
                var d = DesktopAt(j);
                try { if (IdOf(d) == curId) return j; } finally { Marshal.Release(d); }
            }
        }
        catch { /* fall through to the registry */ }
        return null;
    }

    private static Guid IdOf(IntPtr desktop)
    {
        var vd = (IVirtualDesktop)Marshal.GetTypedObjectForIUnknown(desktop, typeof(IVirtualDesktop));
        Marshal.ThrowExceptionForHR(vd.GetId(out var id));
        return id;
    }
}

/// <summary>
/// Shells out to MScholtes' VirtualDesktop11-24H2.exe (download it from his GitHub releases).
/// Use this if the built-in COM backend stops working after a Windows update.
/// </summary>
public sealed class CliVirtualDesktopBackend(string exePath) : IVirtualDesktopBackend
{
    public string Name => $"cli ({Path.GetFileName(exePath)})";

    private bool Exec(string args)
    {
        try
        {
            var psi = new ProcessStartInfo(exePath, args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            if (!p.WaitForExit(10_000)) { try { p.Kill(); } catch { } return false; }
            // The tool's exit code is the desktop number for some commands, so look for an error message instead.
            return !output.Contains("rror", StringComparison.Ordinal);
        }
        catch { return false; }
    }

    public int Count() => Math.Max(1, VirtualDesktopRegistry.ReadIds().Count);
    public bool Create() => Exec("/New");
    public bool SetName(int index, string name) => Exec($"/GetDesktop:{index} \"/Name:{name.Replace("\"", "")}\"");
    public bool MoveWindow(IntPtr hwnd, int index) => Exec($"/GetDesktop:{index} /MoveWindowHandle:{hwnd.ToInt64()}");
    public bool SwitchTo(int index) => Exec($"/GetDesktop:{index} /Switch");

    public int? CurrentIndex()
    {
        var cur = VirtualDesktopRegistry.ReadCurrent();
        if (cur == null) return null;
        var i = VirtualDesktopRegistry.ReadIds().IndexOf(cur.Value);
        return i >= 0 ? i : null;
    }
}

/// <summary>Everything the engine and editor need to know about virtual desktops.</summary>
public sealed class VirtualDesktopService
{
    private readonly IVirtualDesktopBackend? _backend;
    private readonly ILog _log;
    private IVirtualDesktopManagerPublic? _public;

    private VirtualDesktopService(IVirtualDesktopBackend? backend, ILog log) { _backend = backend; _log = log; }

    public string BackendName => _backend?.Name ?? "none";
    public bool CanMoveWindows => _backend != null;

    public static VirtualDesktopService Create(LayoutSettings s, ILog log)
    {
        var mode = (s.VirtualDesktopBackend ?? "auto").Trim().ToLowerInvariant();
        var cliPath = string.IsNullOrWhiteSpace(s.VirtualDesktopCliPath)
            ? null : Environment.ExpandEnvironmentVariables(s.VirtualDesktopCliPath);
        IVirtualDesktopBackend? cli = cliPath != null && File.Exists(cliPath) ? new CliVirtualDesktopBackend(cliPath) : null;
        // Never run an exe named in a user-editable config file with admin rights.
        if (cli != null && Elevation.IsElevated())
        {
            log.Debug("virtual desktops: running as admin, so the external CLI backend is disabled.");
            cli = null;
        }

        IVirtualDesktopBackend? backend = mode switch
        {
            "none" => null,
            "cli" => cli,
            "com" => ComVirtualDesktopBackend.TryCreate(log.Debug),
            _ => (IVirtualDesktopBackend?)ComVirtualDesktopBackend.TryCreate(log.Debug) ?? cli,
        };

        if (backend == null && mode != "none")
        {
            log.Warn(mode == "cli" && cli == null
                ? $"virtual desktops: virtualDesktopCliPath '{cliPath}' not found. Windows will open where they open."
                : "virtual desktops: no working backend, so windows can't be moved between desktops. " +
                  "Set settings.virtualDesktopCliPath to VirtualDesktop11-24H2.exe, or run 'recdesk desktops' for details.");
        }
        return new VirtualDesktopService(backend, log);
    }

    public IReadOnlyList<DesktopEntry> List()
    {
        var ids = VirtualDesktopRegistry.ReadIds();
        if (ids.Count == 0)
        {
            int n = 1;
            try { n = _backend?.Count() ?? 1; } catch { }
            return Enumerable.Range(0, n).Select(i => new DesktopEntry(i, Guid.Empty, $"Desktop {i + 1}")).ToList();
        }
        return ids.Select((id, i) => new DesktopEntry(i, id, VirtualDesktopRegistry.ReadName(id) ?? $"Desktop {i + 1}")).ToList();
    }

    public int? IndexOfWindow(IntPtr hwnd)
    {
        try
        {
            _public ??= (IVirtualDesktopManagerPublic)Activator.CreateInstance(
                Type.GetTypeFromCLSID(VdGuids.CLSID_VirtualDesktopManager, throwOnError: true)!)!;
            if (_public.GetWindowDesktopId(hwnd, out var id) < 0 || id == Guid.Empty) return null;
            var i = VirtualDesktopRegistry.ReadIds().IndexOf(id);
            return i >= 0 ? i : (List().Count == 1 ? 0 : null);
        }
        catch { return null; }
    }

    public int? CurrentIndex()
    {
        try
        {
            var i = _backend?.CurrentIndex();
            if (i != null) return i;
        }
        catch { }
        var cur = VirtualDesktopRegistry.ReadCurrent();
        if (cur == null) return List().Count == 1 ? 0 : null;
        var j = VirtualDesktopRegistry.ReadIds().IndexOf(cur.Value);
        return j >= 0 ? j : null;
    }

    /// <summary>Desktop spec (name or 1-based number) to 0-based index. Null = not specified or not found.</summary>
    public int? Resolve(string? spec, LayoutConfig cfg)
    {
        if (string.IsNullOrWhiteSpace(spec)) return null;
        spec = spec.Trim();
        if (int.TryParse(spec, out var n)) return n >= 1 ? n - 1 : null;
        for (int i = 0; i < cfg.Desktops.Count; i++)
            if (cfg.Desktops[i].Name.Equals(spec, StringComparison.OrdinalIgnoreCase)) return i;
        var hit = List().FirstOrDefault(d => d.Name.Equals(spec, StringComparison.OrdinalIgnoreCase));
        return hit?.Index;
    }

    public string NameOf(int index, LayoutConfig cfg)
    {
        if (index >= 0 && index < cfg.Desktops.Count) return cfg.Desktops[index].Name;
        return List().ElementAtOrDefault(index)?.Name ?? (index + 1).ToString();
    }

    /// <summary>Create missing desktops and give them the configured names.</summary>
    public void Ensure(LayoutConfig cfg)
    {
        if (cfg.Desktops.Count == 0) return;
        if (_backend == null)
        {
            if (cfg.Desktops.Count > 1) _log.Warn("virtual desktops: can't create or rename desktops without a backend.");
            return;
        }
        try
        {
            int have = _backend.Count();
            while (have < cfg.Desktops.Count && cfg.Settings.CreateMissingDesktops)
            {
                if (!_backend.Create()) { _log.Warn("virtual desktops: couldn't create a desktop."); break; }
                have++;
                _log.Info($"Created desktop {have}.");
            }
            if (!cfg.Settings.RenameDesktops) return;
            var current = List();
            for (int i = 0; i < cfg.Desktops.Count && i < have; i++)
            {
                var want = cfg.Desktops[i].Name;
                var now = current.ElementAtOrDefault(i)?.Name;
                if (string.IsNullOrWhiteSpace(want) || string.Equals(want, now, StringComparison.Ordinal)) continue;
                if (_backend.SetName(i, want)) _log.Info($"Named desktop {i + 1} '{want}'.");
                else _log.Warn($"virtual desktops: couldn't rename desktop {i + 1} to '{want}'.");
            }
        }
        catch (Exception ex) { _log.Warn($"virtual desktops: {ex.Message}"); }
    }

    public bool Move(IntPtr hwnd, int index)
    {
        if (_backend == null) return false;
        if (IndexOfWindow(hwnd) == index) return true;
        try
        {
            int have = _backend.Count();
            if (index >= have) { _log.Warn($"virtual desktops: desktop {index + 1} doesn't exist (there are {have})."); return false; }
            return _backend.MoveWindow(hwnd, index);
        }
        catch (Exception ex) { _log.Warn($"virtual desktops: move failed ({ex.Message})"); return false; }
    }

    public bool SwitchTo(int index)
    {
        if (_backend == null) return false;
        try { return _backend.SwitchTo(index); }
        catch (Exception ex) { _log.Warn($"virtual desktops: switch failed ({ex.Message})"); return false; }
    }
}
