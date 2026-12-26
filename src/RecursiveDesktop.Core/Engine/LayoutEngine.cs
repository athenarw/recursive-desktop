using System.Diagnostics;
using System.Text.RegularExpressions;
using RecursiveDesktop.Core.Interop;

namespace RecursiveDesktop.Core;

public sealed record CaptureChange(AppEntry App, string Description);

public sealed record ExtraWindow(WindowInfo Window, int? DesktopIndex, string Desktop, string Monitor);

public sealed record ImportResult(int DesktopsAdded, List<AppEntry> Updated, List<AppEntry> Added,
    List<AppEntry> NotOpen, int Removed, int MovedToNotOpen);

public sealed record AppStatus(AppEntry App, string Summary, int WindowCount, string? Handle, string? Desktop,
    string? Monitor, string? Rect, bool? InPlace, AppStatusKind Kind = AppStatusKind.Unknown);

public sealed record PreviewItem(AppEntry App, MonitorInfo Monitor, bool MonitorMissing, RECT Target, int? DesktopIndex, string DesktopLabel);

/// <summary>Launches, finds and places windows. One instance per command; not thread-safe.</summary>
public sealed class LayoutEngine
{
    private readonly LayoutConfig _cfg;
    private readonly ILog _log;
    private readonly IReadOnlyList<MonitorInfo> _monitors;
    private readonly HashSet<IntPtr> _claimed = new();
    private readonly bool _elevated;
    private int _failures;

    public VirtualDesktopService Desktops { get; }

    public LayoutEngine(LayoutConfig cfg, ILog log, VirtualDesktopService? desktops = null)
    {
        _cfg = cfg;
        _log = log;
        Desktops = desktops ?? VirtualDesktopService.Create(cfg.Settings, log);
        _monitors = Monitors.GetAll();
        _elevated = Elevation.IsElevated();
    }

    private sealed class Pending(AppEntry app)
    {
        public AppEntry App { get; } = app;
        public HashSet<IntPtr> Before { get; } = new();
        public Stopwatch Clock { get; } = Stopwatch.StartNew();
        public Dictionary<IntPtr, (string Title, TimeSpan Since)> Seen { get; } = new();
        public bool Done { get; set; }
        public bool LoweredPriority { get; set; }
    }

    private sealed record Placed(AppEntry App, IntPtr Hwnd, RECT Target);

    // ------------------------------------------------------------------ run

    /// <summary>Open everything stage by stage, placing each window as it appears.</summary>
    public int Run(RunOptions o)
    {
        var apps = AppSelector.Select(_cfg, o, _log);
        if (apps.Count == 0) { _log.Warn("Nothing to run: no enabled apps match."); return 0; }

        var stages = apps.GroupBy(a => a.Stage).OrderBy(g => g.Key).ToList();
        _log.Info($"Run: {apps.Count} app(s) in {stages.Count} stage(s). Desktops: {Desktops.BackendName}. " +
                  $"Monitors: {string.Join(", ", _monitors.Select(m => m.Key))}.{(o.DryRun ? " DRY RUN." : "")}");

        if (!o.DryRun) Desktops.Ensure(_cfg);

        var priority = new PriorityManager();
        var launchedSessionApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var placed = new List<Placed>();
        var deferred = new List<AppEntry>();
        var s = _cfg.Settings;

        for (int si = 0; si < stages.Count; si++)
        {
            var stage = stages[si];
            if (si > 0 && !o.DryRun)
            {
                Thread.Sleep(TimeSpan.FromSeconds(Math.Max(0, s.MinStageGapSeconds)));
                LoadMonitor.WaitForCalm(s.CpuIdleThresholdPercent, s.CpuIdleForSeconds, s.StageMaxWaitSeconds, _log);
            }
            _log.Info($"Stage {stage.Key + 1} ({StageHelper.NameOf(_cfg, stage.Key)}): {string.Join(", ", stage.Select(a => a.Name))}");

            var snapshot = WindowEnumerator.GetTopLevelWindows();
            var pending = new List<Pending>();
            // Windows already spoken for by an earlier app in this stage. Two apps with the same rule
            // (e.g. two "Windows PowerShell" terminals) must not both count one open window as theirs.
            var reserved = new HashSet<IntPtr>();
            foreach (var app in stage)
            {
                var p = new Pending(app);
                var allExisting = Matches(app, snapshot).ToList();
                var existing = allExisting.Where(w => !reserved.Contains(w.Handle)).ToList();
                if (existing.Count > 0 && app.SkipLaunchIfRunning)
                {
                    foreach (var w in app.Match.Pick == PickMode.All ? existing : existing.Take(1)) reserved.Add(w.Handle);
                    _log.Info($"  {app.Name}: already open, placing the existing window");
                }
                else if (app.Launch.WaitOnly && !o.NoLaunch)
                {
                    _log.Info($"  {app.Name}: waiting for it to be reopened by another program (session restore)");
                }
                else if (o.NoLaunch || string.IsNullOrWhiteSpace(app.Launch.Command))
                {
                    if (existing.Count == 0)
                    {
                        _log.Warn($"  {app.Name}: not open{(o.NoLaunch ? "" : " and has no launch command")}; skipping");
                        p.Done = true;
                    }
                }
                else if (IsRepeatSessionLaunch(app, snapshot, launchedSessionApps))
                {
                    // Starting Firefox (or VS Code with no folder) again while it's running opens a blank extra
                    // window. Its own session restore brings this window back, so wait for it instead.
                    _log.Info($"  {app.Name}: {WindowMatcher.StripExe(app.Match.Process)} is already starting or running; waiting for its session restore");
                }
                else
                {
                    if (IsSessionApp(app)) launchedSessionApps.Add(WindowMatcher.StripExe(app.Match.Process));
                    foreach (var w in allExisting) p.Before.Add(w.Handle); // wait for a window that wasn't open before
                    bool low = (app.LaunchBelowNormal ?? s.LaunchBelowNormal) && !app.RequiresElevation;
                    var r = o.DryRun ? new LaunchResult(true, null, "would launch") : Launcher.Launch(app.Launch, low);
                    if (r.Ok)
                    {
                        _log.Info($"  {app.Name}: {r.Detail}");
                        if (low && !o.DryRun) { priority.Lower(app.Match.Process); p.LoweredPriority = true; }
                    }
                    else
                    {
                        _log.Error($"  {app.Name}: {r.Detail}");
                        _failures++;
                        p.Done = true;
                    }
                }
                pending.Add(p);
            }

            if (o.DryRun) continue;
            WaitAndPlace(pending, placed, deferred);
            // Catch helper processes (Electron renderers etc.) that started after the launch.
            foreach (var p in pending.Where(p => p.LoweredPriority))
                priority.Lower(p.App.Match.Process);
        }

        if (o.DryRun) return 0;

        Verify(placed, s.VerifyPasses, s.VerifyDelaySeconds);
        HandOffElevated(deferred);
        SwitchToFinalDesktop();

        if (priority.Any)
        {
            _log.Info($"Waiting {s.RestoreNormalPriorityAfterSeconds:0}s before restoring normal priority...");
            Thread.Sleep(TimeSpan.FromSeconds(Math.Max(0, s.RestoreNormalPriorityAfterSeconds)));
            _log.Info($"Restored normal priority on {priority.Restore()} process(es).");
        }

        _log.Info(_failures == 0 ? "Done." : $"Done with {_failures} problem(s); see above.");
        return _failures == 0 ? 0 : 1;
    }

    private void WaitAndPlace(List<Pending> pending, List<Placed> placed, List<AppEntry> deferred)
    {
        int poll = Math.Max(100, _cfg.Settings.PollMilliseconds);
        while (pending.Any(p => !p.Done))
        {
            var snap = WindowEnumerator.GetTopLevelWindows();
            // Most specific match rules first, so "[Research] … Firefox" isn't grabbed by a plain "Firefox" entry.
            foreach (var p in pending.Where(p => !p.Done).OrderByDescending(p => Specificity(p.App)))
            {
                var app = p.App;
                var timeout = TimeSpan.FromSeconds(app.TimeoutSeconds ?? _cfg.Settings.DefaultTimeoutSeconds);
                var now = p.Clock.Elapsed;
                var candidates = Matches(app, snap).Where(w => !p.Before.Contains(w.Handle)).ToList();

                // A window is ready once its title has stopped changing for SettleSeconds.
                var ready = new List<WindowInfo>();
                foreach (var w in candidates)
                {
                    if (!p.Seen.TryGetValue(w.Handle, out var seen) || seen.Title != w.Title)
                        p.Seen[w.Handle] = (w.Title, now);
                    else if ((now - seen.Since).TotalSeconds >= app.SettleSeconds)
                        ready.Add(w);
                }

                bool timedOut = now > timeout;
                bool go = app.Match.Pick == PickMode.First
                    ? ready.Count > 0
                    : ready.Count > 0 && (ready.Count == candidates.Count || timedOut);
                if (go)
                {
                    PlaceApp(app, app.Match.Pick == PickMode.First ? ready.Take(1).ToList() : ready, placed, deferred);
                    p.Done = true;
                }
                else if (timedOut)
                {
                    _log.Error($"  {app.Name}: no window matching {Describe(app.Match)} after {timeout.TotalSeconds:0}s");
                    _failures++;
                    p.Done = true;
                }
            }
            if (pending.Any(p => !p.Done)) Thread.Sleep(poll);
        }
    }

    // ------------------------------------------------------------------ apply

    /// <summary>Place windows that are already open. Launches nothing.</summary>
    public int Apply(RunOptions o)
    {
        var apps = AppSelector.Select(_cfg, o, _log);
        if (apps.Count == 0) { _log.Warn("Nothing to apply."); return 0; }
        _log.Info($"Apply: {apps.Count} app(s). Desktops: {Desktops.BackendName}.{(_elevated ? " Elevated." : "")}");
        if (!o.ElevatedOnly) Desktops.Ensure(_cfg);

        var remaining = apps.ToList();
        var placed = new List<Placed>();
        var deferred = new List<AppEntry>();
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var snap = WindowEnumerator.GetTopLevelWindows();
            foreach (var app in remaining.OrderByDescending(Specificity).ToList())
            {
                var m = Matches(app, snap).ToList();
                if (m.Count == 0) continue;
                PlaceApp(app, app.Match.Pick == PickMode.First ? m.Take(1).ToList() : m, placed, deferred);
                remaining.Remove(app);
            }
            if (remaining.Count == 0 || sw.Elapsed.TotalSeconds >= o.WaitSeconds) break;
            Thread.Sleep(Math.Max(100, _cfg.Settings.PollMilliseconds));
        }
        foreach (var app in remaining) _log.Info($"  {app.Name}: not open");

        Verify(placed, passes: 1, delaySeconds: 1);
        if (!_elevated) HandOffElevated(deferred);
        _log.Info(_failures == 0 ? "Done." : $"Done with {_failures} problem(s).");
        return _failures == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------ capture

    /// <summary>Copy the current position, monitor, state and desktop of open windows into the config.</summary>
    public List<CaptureChange> Capture(RunOptions o)
    {
        var apps = AppSelector.Select(_cfg, new RunOptions
        {
            Only = o.Only, Skip = o.Skip, Profile = o.Profile, IncludeDisabled = true,
        }, _log);
        var snap = WindowEnumerator.GetTopLevelWindows();
        var changes = new List<CaptureChange>();

        foreach (var app in apps)
        {
            var w = (o.PreferHandle is IntPtr ph ? snap.FirstOrDefault(x => x.Handle == ph) : null)
                    ?? Matches(app, snap).FirstOrDefault();
            if (w == null) { _log.Info($"  {app.Name}: not open, unchanged"); continue; }
            _claimed.Add(w.Handle);
            var text = CaptureInto(app, w, o.DryRun);
            _log.Info($"  {app.Name}: {text ?? "already matches"}");
            if (text != null) changes.Add(new CaptureChange(app, text));
        }
        return changes;
    }

    /// <summary>Copy one window's monitor, state, rect and desktop into an app. Returns what changed, or null.</summary>
    private string? CaptureInto(AppEntry app, WindowInfo w, bool dryRun)
    {
        var parts = new List<string>();
        var place = app.Place;

        if (!w.IsMinimized)
        {
            var mon = Monitors.FromWindow(w.Handle, _monitors);
            // A window stretched over several monitors stays that way in the layout.
            if (!w.IsMaximized && Monitors.ForRect(WindowPlacer.GetVisibleBounds(w.Handle), place.Monitor, _monitors) is var span && Monitors.IsAll(span.Key))
                mon = span;
            var monSpec = Monitors.SpecFor(mon, place.Monitor);
            if (!monSpec.Equals(place.Monitor, StringComparison.OrdinalIgnoreCase))
            {
                parts.Add($"monitor {place.Monitor} -> {monSpec}");
                if (!dryRun) place.Monitor = monSpec;
            }

            var state = w.IsMaximized ? TargetState.Maximized : TargetState.Normal;
            if (state != place.State)
            {
                parts.Add($"state {place.State} -> {state}");
                if (!dryRun) place.State = state;
            }

            if (!w.IsMaximized)
            {
                var pct = WindowPlacer.ToPercent(WindowPlacer.GetVisibleBounds(w.Handle), mon);
                if (pct.ToString() != place.Rect.ToString())
                {
                    parts.Add($"rect {place.Rect} -> {pct}");
                    if (!dryRun) { place.Rect.X = pct.X; place.Rect.Y = pct.Y; place.Rect.W = pct.W; place.Rect.H = pct.H; }
                }
            }
        }

        var di = Desktops.IndexOfWindow(w.Handle);
        if (di is int d)
        {
            if (!dryRun) EnsureConfigDesktops(d + 1);
            var deskName = Desktops.NameOf(d, _cfg);
            if (!string.Equals(deskName, place.Desktop, StringComparison.OrdinalIgnoreCase))
            {
                parts.Add($"desktop {place.Desktop ?? "(none)"} -> {deskName}");
                if (!dryRun) place.Desktop = deskName;
            }
        }
        return parts.Count == 0 ? null : string.Join("; ", parts);
    }

    /// <summary>Add config desktops (named as in Windows) until there are at least <paramref name="count"/>.</summary>
    private int EnsureConfigDesktops(int count)
    {
        int added = 0;
        var windows = Desktops.List();
        while (_cfg.Desktops.Count < count)
        {
            var name = windows.ElementAtOrDefault(_cfg.Desktops.Count)?.Name ?? $"Desktop {_cfg.Desktops.Count + 1}";
            if (_cfg.Desktops.Any(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                name = $"Desktop {_cfg.Desktops.Count + 1}";
            _cfg.Desktops.Add(new DesktopDef { Name = name });
            added++;
        }
        return added;
    }

    // ------------------------------------------------------------------ scan / import

    private static readonly HashSet<string> IgnoredProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost", "SearchApp", "TextInputHost",
        "LockApp", "ShellHost", "Widgets", "WidgetService", "PhoneExperienceHost", "SystemSettingsAdminFlows",
        "recdesk", "recdeskw", "RecursiveDesktop", "NVIDIA Overlay", "GameBar",
    };

    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.Ordinal)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Windows.UI.Core.CoreWindow",
        "XamlExplorerHostIslandWindow", "TopLevelWindowForOverflowXamlIsland",
    };

    /// <summary>Apps that reopen their own windows on start (session restore). Only one entry needs to launch them.</summary>
    private static readonly HashSet<string> SessionRestorers = new(StringComparer.OrdinalIgnoreCase)
    {
        "firefox", "chrome", "msedge", "brave", "vivaldi", "opera", "Code", "Cursor",
    };

    private const string SessionRestoreNote = " The app reopens this window itself (session restore), so Recursive Desktop waits for it instead of launching another copy.";

    /// <summary>Open app windows on every desktop, minus shell parts and hidden helpers.</summary>
    private List<WindowInfo> ScanWindows(out Dictionary<IntPtr, int?> desk)
    {
        var snap = WindowEnumerator.GetTopLevelWindows()
            .Where(w => !IgnoredProcesses.Contains(w.ProcessName) && !IgnoredClasses.Contains(w.ClassName)
                        && w.Bounds.Width > 20 && w.Bounds.Height > 20 && !string.IsNullOrWhiteSpace(w.Title))
            .ToList();
        var d = snap.ToDictionary(w => w.Handle, w => Desktops.IndexOfWindow(w.Handle));
        desk = d;
        // A cloaked window that isn't on any desktop is a hidden helper, not something you'd want to restore.
        return snap.Where(w => !(w.IsCloaked && d[w.Handle] == null)).ToList();
    }

    /// <summary>
    /// Read every open window on every virtual desktop. Desktops that exist in Windows are added to the
    /// config; windows that match an existing app update that app's position; every other window becomes
    /// a new app (in a stage called "Imported") with a launch command and match rule filled in.
    /// <paramref name="notOpen"/> says what to do with layout apps that have no open window.
    /// </summary>
    public ImportResult ImportOpenWindows(bool dryRun, NotOpenPolicy notOpen = NotOpenPolicy.Keep)
    {
        var snap = ScanWindows(out var desk);
        var explorerPaths = ExplorerFolders();

        int desktopsAdded = 0;
        int windowsDesktops = Desktops.List().Count;
        if (!dryRun) desktopsAdded = EnsureConfigDesktops(windowsDesktops);

        var updated = new List<AppEntry>();
        var added = new List<AppEntry>();
        var notOpenApps = new List<AppEntry>();

        // 0. Rules saved by older scans that matched a whole "[Label] …" title now match just the label.
        if (!dryRun) SimplifyLabelPatterns(_cfg, _log);

        // 1. Existing apps keep their identity; just refresh where they are. Most specific rules first.
        foreach (var app in _cfg.Apps.OrderByDescending(Specificity).ToList())
        {
            var w = Matches(app, snap).FirstOrDefault();
            if (w == null) { notOpenApps.Add(app); continue; }
            _claimed.Add(w.Handle);
            var text = CaptureInto(app, w, dryRun);
            if (app.NotOpenAtLastScan)
            {
                if (!dryRun) { app.NotOpenAtLastScan = false; app.Enabled = true; } // same as dragging it back in the editor
                text = (text == null ? "" : text + "; ") + "open again";
            }
            if (text != null) { updated.Add(app); _log.Info($"  {app.Name}: {text}"); }
        }

        // 2. Everything else becomes a new app.
        int importStage = -1;
        foreach (var w in snap.Where(w => !_claimed.Contains(w.Handle)))
        {
            bool shared = snap.Count(x => x.ProcessName.Equals(w.ProcessName, StringComparison.OrdinalIgnoreCase)) > 1
                          || _cfg.Apps.Any(a => a.Match.Process.Equals(w.ProcessName, StringComparison.OrdinalIgnoreCase));
            var app = NewAppFor(w, shared, explorerPaths);

            // A second window of a session-restoring app is reopened by the first one, so wait instead of launching.
            if (SessionRestorers.Contains(w.ProcessName) &&
                _cfg.Apps.Concat(added).Any(a => WindowMatcher.StripExe(a.Match.Process).Equals(w.ProcessName, StringComparison.OrdinalIgnoreCase)
                                                 && !a.Launch.WaitOnly && !string.IsNullOrWhiteSpace(a.Launch.Command)))
            {
                app.Launch.WaitOnly = true;
                app.Notes += SessionRestoreNote;
            }

            if (!dryRun)
            {
                if (importStage < 0)
                {
                    importStage = _cfg.Stages.ToList().FindIndex(s => s.Name.Equals("Imported", StringComparison.OrdinalIgnoreCase));
                    if (importStage < 0) { _cfg.Stages.Add(new StageDef { Name = "Imported" }); importStage = _cfg.Stages.Count - 1; }
                }
                app.Stage = importStage;
                _cfg.Apps.Add(app);
                CaptureInto(app, w, dryRun: false);
            }
            _claimed.Add(w.Handle);
            added.Add(app);
            _log.Info($"  new: {app.Name}  ({w.ProcessName}, desktop {(desk[w.Handle] is int d ? (d + 1).ToString() : "?")}{(app.Launch.WaitOnly ? ", waits for session restore" : "")})");
        }

        // 3. Programs in the layout that aren't open.
        int removed = 0, parked = 0;
        if (!dryRun)
        {
            foreach (var app in notOpenApps)
            {
                switch (notOpen)
                {
                    case NotOpenPolicy.Remove:
                        _cfg.Apps.Remove(app);
                        foreach (var list in _cfg.Profiles.Values) list?.RemoveAll(id => id.Equals(app.Id, StringComparison.OrdinalIgnoreCase));
                        removed++;
                        break;
                    case NotOpenPolicy.MoveToNotOpen:
                        app.NotOpenAtLastScan = true;
                        app.Enabled = false;
                        parked++;
                        break;
                }
            }
            EnsureOneLauncherPerSessionApp();
        }

        _log.Info($"Scan: {snap.Count} window(s) on {windowsDesktops} desktop(s); {desktopsAdded} desktop(s) added, " +
                  $"{updated.Count} updated, {added.Count} new, {notOpenApps.Count} not open" +
                  (removed > 0 ? $" ({removed} removed)" : parked > 0 ? $" ({parked} moved to 'Not open')" : "") +
                  (dryRun ? " (dry run, nothing changed)." : "."));
        return new ImportResult(desktopsAdded, updated, added, notOpenApps, removed, parked);
    }

    /// <summary>
    /// If every switched-on window of a session-restoring app is set to wait, nothing would ever start the app.
    /// Make the first one (in launch order) the launcher.
    /// </summary>
    private void EnsureOneLauncherPerSessionApp()
    {
        foreach (var group in _cfg.Apps.Where(a => a.Enabled && SessionRestorers.Contains(WindowMatcher.StripExe(a.Match.Process)))
                     .GroupBy(a => WindowMatcher.StripExe(a.Match.Process), StringComparer.OrdinalIgnoreCase))
        {
            if (group.Any(a => !a.Launch.WaitOnly && !string.IsNullOrWhiteSpace(a.Launch.Command))) continue;
            var first = group.Where(a => !string.IsNullOrWhiteSpace(a.Launch.Command))
                             .OrderBy(a => a.Stage).ThenBy(a => _cfg.Apps.IndexOf(a)).FirstOrDefault();
            if (first == null) continue;
            first.Launch.WaitOnly = false;
            first.Notes = first.Notes?.Replace(SessionRestoreNote, "").TrimEnd();
            _log.Info($"  {first.Name} now launches {group.Key}; its other windows wait for session restore.");
        }
    }

    /// <summary>Folder path of each open File Explorer window, by window handle (via Shell.Application).</summary>
    private static Dictionary<IntPtr, string> ExplorerFolders()
    {
        var map = new Dictionary<IntPtr, string>();
        try
        {
            var t = Type.GetTypeFromProgID("Shell.Application");
            if (t == null) return map;
            dynamic shell = Activator.CreateInstance(t)!;
            dynamic windows = shell.Windows();
            int n = windows.Count;
            for (int i = 0; i < n; i++)
            {
                try
                {
                    dynamic w = windows.Item(i);
                    if (w == null) continue;
                    long hwnd = Convert.ToInt64(w.HWND);
                    string? path = null;
                    try { path = (string)w.Document.Folder.Self.Path; } catch { }
                    if (!string.IsNullOrWhiteSpace(path)) map[new IntPtr(hwnd)] = path;
                }
                catch { /* a window closed mid-scan */ }
            }
        }
        catch { /* Shell.Application not available */ }
        return map;
    }

    private AppEntry NewAppFor(WindowInfo w, bool needsTitle, Dictionary<IntPtr, string> explorerPaths)
    {
        string? exe = null;
        string? description = null;
        try
        {
            using var p = Process.GetProcessById((int)w.ProcessId);
            exe = p.MainModule?.FileName;
            if (exe != null) description = FileVersionInfo.GetVersionInfo(exe).FileDescription;
        }
        catch { /* elevated or protected process */ }

        var app = new AppEntry
        {
            Id = UniqueId(w.ProcessName.ToLowerInvariant().Replace(' ', '-')),
            Enabled = true,
            SettleSeconds = 1.5,
            Match = { Process = w.ProcessName, Title = needsTitle || IsBracketTitle(w.Title) ? TitlePattern(w.Title) : null },
        };

        var baseName = string.IsNullOrWhiteSpace(description) ? w.ProcessName : description.Trim();
        app.Name = needsTitle ? $"{baseName}: {ShortTitle(w.Title)}" : baseName;
        var notes = new List<string> { $"Imported from \"{w.Title}\"." };

        switch (w.ProcessName.ToLowerInvariant())
        {
            case "windowsterminal":
                app.Launch.Command = "wt.exe";
                app.Launch.Arguments = $"-w rd-{app.Id} new-tab --title \"{w.Title.Replace("\"", "")}\" --suppressApplicationTitle";
                app.Match.Title = "^" + Regex.Escape(w.Title) + "$";
                notes.Add("Opens your default Windows Terminal profile; add -p \"Profile name\" after new-tab for another.");
                break;
            case "explorer":
                app.Launch.Command = "explorer.exe";
                app.Match.ClassName = w.ClassName;
                app.Match.Title = "^" + Regex.Escape(w.Title) + "$";
                if (explorerPaths.TryGetValue(w.Handle, out var folder))
                {
                    app.Launch.Arguments = $"\"{folder}\"";
                    app.Name = $"File Explorer: {w.Title}";
                }
                else notes.Add("Put the folder path in arguments.");
                break;
            case "mintty":
                // Git Bash's terminal. Start it the way the Start menu does: git-bash.exe in the Git folder.
                var gitBash = exe == null ? null : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(exe)!, @"..\..\git-bash.exe"));
                if (gitBash != null && File.Exists(gitBash))
                {
                    app.Launch.Command = Shorten(gitBash);
                    app.Launch.Arguments = "--cd-to-home";
                    app.Name = needsTitle ? $"Git Bash: {ShortTitle(w.Title)}" : "Git Bash";
                }
                else if (exe != null) app.Launch.Command = Shorten(exe);
                // mintty's title follows the current folder, so match on the process only unless there are several.
                if (!needsTitle) app.Match.Title = null;
                break;
            case "applicationframehost":
                notes.Add("A Store/UWP app; set the launch command by hand (e.g. explorer.exe shell:AppsFolder\\<AppUserModelId>).");
                break;
            case "taskmgr":
                app.Launch.Command = "taskmgr.exe";
                app.Launch.UseShellExecute = true;
                app.RequiresElevation = true;
                break;
            case "code":
                app.Launch.Command = Shorten(exe ?? @"%LOCALAPPDATA%\Programs\Microsoft VS Code\Code.exe");
                notes.Add("Started with no folder, VS Code reopens your previous windows. To open a specific folder, add it: " +
                          "--new-window C:\\path, --remote wsl+<distro> /path or --remote ssh-remote+<host> /path.");
                break;
            default:
                if (PackagedApp.LaunchFor(w.ProcessId, exe) is { } packaged)
                {
                    // Store (MSIX) apps can't be started from their exe; start them the way the Start menu does.
                    app.Launch.Command = packaged.Command;
                    app.Launch.Arguments = packaged.Arguments;
                    notes.Add("Store app, started through its Start-menu entry.");
                }
                else if (exe != null)
                {
                    app.Launch.Command = Shorten(exe);
                    if (exe.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase))
                        notes.Add("Store app: its exe may not start directly; try the Start-menu shortcut via shell:AppsFolder.");
                }
                else notes.Add("Couldn't read its program path (it may run as admin); fill in the command.");
                break;
        }
        app.Notes = string.Join(" ", notes);
        return app;
    }

    // ------------------------------------------------------------------ tidy

    /// <summary>
    /// Every open window that no switched-on startup program accounts for: what "Close extra windows"
    /// offers to close. Each startup program claims the windows it would place (one, or all with pick "all"),
    /// most specific rules first, exactly as a run would. Shell parts and hidden helpers are never listed.
    /// </summary>
    public List<ExtraWindow> FindExtraWindows(RunOptions o)
    {
        var snap = ScanWindows(out var desk);
        foreach (var app in AppSelector.Select(_cfg, o, _log).OrderByDescending(Specificity))
        {
            var m = Matches(app, snap).ToList();
            foreach (var w in app.Match.Pick == PickMode.All ? m : m.Take(1)) _claimed.Add(w.Handle);
        }
        return snap.Where(w => !_claimed.Contains(w.Handle))
            .Select(w => new ExtraWindow(w, desk[w.Handle],
                desk[w.Handle] is int d ? $"{d + 1}. {Desktops.NameOf(d, _cfg)}" : "?",
                Monitors.FromWindow(w.Handle, _monitors).Key))
            .OrderBy(x => x.DesktopIndex ?? int.MaxValue).ThenBy(x => x.Window.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // ------------------------------------------------------------------ snapshot

    /// <summary>
    /// Write a readable list of every open window, grouped by virtual desktop, to <paramref name="directory"/>.
    /// Window titles can be personal (email subjects, shop pages), so keep snapshots out of git.
    /// </summary>
    public string WriteSnapshot(string directory)
    {
        var snap = ScanWindows(out var desk);
        var explorer = ExplorerFolders();
        var winDesktops = Desktops.List();
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"snapshot-{DateTime.Now:yyyyMMdd-HHmmss}.txt");

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Recursive Desktop snapshot, {DateTime.Now:yyyy-MM-dd HH:mm}");
        sb.AppendLine($"Monitors: {string.Join("; ", _monitors.Select(m => $"{m.Index} {m.Key} {m.Bounds.Width}x{m.Bounds.Height} @{m.ScalePercent}%"))}");
        sb.AppendLine();

        foreach (var g in snap.GroupBy(w => desk[w.Handle]).OrderBy(g => g.Key ?? int.MaxValue))
        {
            if (g.Key is int i)
            {
                var winName = winDesktops.ElementAtOrDefault(i)?.Name ?? $"Desktop {i + 1}";
                var cfgName = i < _cfg.Desktops.Count ? _cfg.Desktops[i].Name : null;
                sb.AppendLine($"## Desktop {i + 1}: {winName}{(cfgName != null && cfgName != winName ? $"  (layout calls it '{cfgName}')" : "")}");
            }
            else sb.AppendLine("## Desktop unknown");

            foreach (var w in g)
            {
                var mon = Monitors.FromWindow(w.Handle, _monitors);
                var where = w.IsMinimized ? "minimized" : w.IsMaximized ? $"maximized on {mon.Key}" : $"{WindowPlacer.ToPercent(w.Bounds, mon)} of {mon.Key}";
                var extra = explorer.TryGetValue(w.Handle, out var folder) ? $"  [{folder}]" : "";
                sb.AppendLine($"- {w.ProcessName}: {w.Title}  ({where}){extra}");
            }
            sb.AppendLine();
        }
        File.WriteAllText(path, sb.ToString());
        _log.Info($"Snapshot of {snap.Count} window(s) written to {path}");
        return path;
    }

    private readonly HashSet<string> _issuedIds = new(StringComparer.OrdinalIgnoreCase);

    private string UniqueId(string stem)
    {
        if (string.IsNullOrWhiteSpace(stem)) stem = "app";
        bool Taken(string id) => _issuedIds.Contains(id) || _cfg.Apps.Any(a => a.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        var result = stem;
        for (int n = 2; Taken(result); n++) result = $"{stem}-{n}";
        _issuedIds.Add(result);
        return result;
    }

    private static readonly string[] TitleSeparators = { " - ", " — ", " – ", " | " };

    /// <summary>
    /// A title regex that survives the parts that change. "main.py - project - Visual Studio Code" becomes
    /// "project - Visual Studio Code$" (the open file is dropped); short titles are matched exactly.
    /// </summary>
    public static string TitlePattern(string title)
    {
        // Windows labelled by Ninetails or similar tools: "[Research] page title — Mozilla Firefox".
        var bracket = Regex.Match(title, @"^\[[^\]]+\]");
        if (bracket.Success) return "^" + Regex.Escape(bracket.Value);

        foreach (var sep in TitleSeparators)
        {
            var parts = title.Split(sep);
            if (parts.Length >= 2)
                // Keep the last two parts (e.g. "folder - Visual Studio Code"), anchored to the start of a
                // segment, so an open-file prefix can come and go and "project" doesn't match "my-project".
                return "(^|" + Regex.Escape(sep) + ")" + Regex.Escape(string.Join(sep, parts[^Math.Min(2, parts.Length)..])) + "$";
        }
        return "^" + Regex.Escape(title) + "$";
    }

    private static bool IsBracketTitle(string title) => Regex.IsMatch(title, @"^\[[^\]]+\]");

    private static string ShortTitle(string title)
    {
        var bracket = Regex.Match(title, @"^\[([^\]]+)\]");
        if (bracket.Success) return bracket.Groups[1].Value;
        foreach (var sep in TitleSeparators)
        {
            var parts = title.Split(sep);
            if (parts.Length >= 3) return parts[^2].Trim();
            if (parts.Length == 2) return parts[0].Trim();
        }
        return title.Length > 40 ? title[..40] + "…" : title;
    }

    public static string Shorten(string path)
    {
        foreach (var v in new[] { "PARTHENON_ROOT", "LOCALAPPDATA", "APPDATA", "USERPROFILE" })
        {
            var val = Environment.GetEnvironmentVariable(v);
            if (!string.IsNullOrEmpty(val) && path.StartsWith(val, StringComparison.OrdinalIgnoreCase))
                return $"%{v}%" + path[val.Length..];
        }
        return path;
    }

    // ------------------------------------------------------------------ status / preview

    public List<AppStatus> Status(RunOptions o)
    {
        var apps = AppSelector.Select(_cfg, new RunOptions
        {
            Only = o.Only, Skip = o.Skip, Profile = o.Profile, IncludeDisabled = true,
        }, _log);
        var snap = WindowEnumerator.GetTopLevelWindows();
        var result = new List<AppStatus>();

        foreach (var app in apps.OrderByDescending(Specificity))
        {
            var matches = Matches(app, snap).ToList();
            if (matches.Count == 0)
            {
                result.Add(new AppStatus(app, app.Enabled ? "not open" : "off, not open", 0, null, null, null, null, null, AppStatusKind.NotOpen));
                continue;
            }
            var w = matches[0];
            _claimed.Add(w.Handle);
            var mon = Monitors.FromWindow(w.Handle, _monitors);
            var di = Desktops.IndexOfWindow(w.Handle);
            var target = Target(app, out _);
            int? wantDesk = Desktops.Resolve(app.Place.Desktop, _cfg);

            bool rectOk = StateOn(app, target.monitor) switch
            {
                TargetState.Maximized => w.IsMaximized && mon.Key == target.monitor.Key,
                TargetState.Minimized => w.IsMinimized,
                _ => !w.IsMinimized && !w.IsMaximized && WindowPlacer.IsAt(w.Handle, target.rect),
            };
            bool deskOk = wantDesk == null || di == null || di == wantDesk;
            bool inPlace = rectOk && deskOk;

            var summary = (app.Enabled ? "" : "off, ") + (inPlace ? "open, in place" : deskOk ? "open, moved" : "open, wrong desktop");
            if (matches.Count > 1) summary += $" ({matches.Count} windows)";
            result.Add(new AppStatus(app, summary, matches.Count, w.HandleText,
                di is int d ? Desktops.NameOf(d, _cfg) : null, mon.Key,
                w.IsMinimized ? "minimized" : w.IsMaximized ? "maximized" : WindowPlacer.ToPercent(w.Bounds, mon).ToString(),
                inPlace, inPlace ? AppStatusKind.InPlace : deskOk ? AppStatusKind.Moved : AppStatusKind.WrongDesktop));
        }
        return result.OrderBy(r => apps.IndexOf(r.App)).ToList();
    }

    public List<PreviewItem> Preview(RunOptions o)
    {
        var apps = AppSelector.Select(_cfg, o, _log);
        return apps.Select(a =>
        {
            var t = Target(a, out bool missing);
            var di = Desktops.Resolve(a.Place.Desktop, _cfg);
            var label = a.Place.Desktop == null ? "(where it opens)" : di is int d ? $"{d + 1}: {Desktops.NameOf(d, _cfg)}" : $"{a.Place.Desktop} (not found)";
            return new PreviewItem(a, t.monitor, missing, t.rect, di, label);
        }).ToList();
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>A session-restoring app started with no arguments (plain "firefox.exe", "Code.exe").</summary>
    internal static bool IsSessionApp(AppEntry a) =>
        SessionRestorers.Contains(WindowMatcher.StripExe(a.Match.Process)) && string.IsNullOrWhiteSpace(a.Launch.Arguments);

    private static bool IsRepeatSessionLaunch(AppEntry a, List<WindowInfo> snapshot, HashSet<string> launched)
    {
        if (!IsSessionApp(a)) return false;
        var proc = WindowMatcher.StripExe(a.Match.Process);
        return launched.Contains(proc) || snapshot.Any(w => w.ProcessName.Equals(proc, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Old scans saved a whole title for windows labelled "[Label] …" (Ninetails' Firefox labels), so a tab
    /// change made the window look closed. Shorten those rules to just the label. Returns how many changed.
    /// </summary>
    public static int SimplifyLabelPatterns(LayoutConfig cfg, ILog? log = null)
    {
        int n = 0;
        foreach (var a in cfg.Apps)
        {
            var t = a.Match.Title;
            if (string.IsNullOrEmpty(t)) continue;
            // An escaped "^\[Label]" followed by more of the title.
            var m = Regex.Match(t, @"^\^\\\[((?:[^\]\\]|\\.)+)\]");
            if (!m.Success || m.Length == t.Length) continue;
            a.Match.Title = m.Value;
            var label = Regex.Unescape(m.Groups[1].Value);
            if (a.Name.Contains($"[{label}]") && a.Name.IndexOf($"[{label}]", StringComparison.Ordinal) + label.Length + 2 < a.Name.Length)
                a.Name = a.Name[..(a.Name.IndexOf($"[{label}]", StringComparison.Ordinal) + label.Length + 2)];
            log?.Info($"  {a.Name}: now matches any window labelled [{label}]");
            n++;
        }
        return n;
    }

    /// <summary>Rough measure of how specific a match rule is: a title pattern beats process-only, a class adds a bit.</summary>
    private static int Specificity(AppEntry a) =>
        (string.IsNullOrWhiteSpace(a.Match.Title) ? 0 : 100 + a.Match.Title.Length) + (string.IsNullOrWhiteSpace(a.Match.ClassName) ? 0 : 10);

    private IEnumerable<WindowInfo> Matches(AppEntry app, List<WindowInfo> snapshot) =>
        snapshot.Where(w => !_claimed.Contains(w.Handle) && WindowMatcher.IsMatch(app.Match, w));

    private (MonitorInfo monitor, RECT rect) Target(AppEntry app, out bool monitorMissing)
    {
        var mon = Monitors.Resolve(app.Place.Monitor, _monitors);
        monitorMissing = mon == null;
        mon ??= Monitors.Primary(_monitors);
        bool stretched = StateOn(app, mon) != app.Place.State;
        return (mon, stretched ? mon.WorkArea : WindowPlacer.ToPixels(app.Place.Rect, mon));
    }

    /// <summary>Windows can only maximize on one monitor, so "maximized" on all of them means sized to fill them.</summary>
    private static TargetState StateOn(AppEntry app, MonitorInfo mon) =>
        app.Place.State == TargetState.Maximized && Monitors.IsAll(mon.Key) ? TargetState.Normal : app.Place.State;

    private void PlaceApp(AppEntry app, List<WindowInfo> windows, List<Placed> placed, List<AppEntry> deferred)
    {
        var (mon, target) = Target(app, out bool missing);
        if (missing) _log.Warn($"  {app.Name}: monitor '{app.Place.Monitor}' isn't connected; using {mon.Key}");

        int? desk = Desktops.Resolve(app.Place.Desktop, _cfg);
        if (app.Place.Desktop != null && desk == null)
            _log.Warn($"  {app.Name}: desktop '{app.Place.Desktop}' not found; leaving it where it is");

        foreach (var w in windows)
        {
            _claimed.Add(w.Handle);
            if (app.RequiresElevation && !_elevated)
            {
                _log.Info($"  {app.Name}: found {w.HandleText}; it runs as admin, so the elevated helper will place it");
                if (!deferred.Contains(app)) deferred.Add(app);
                continue;
            }

            var r = PlaceVisibly(w.Handle, target, StateOn(app, mon), out int? cameFrom);
            if (r.AccessDenied)
            {
                _log.Info($"  {app.Name}: {r.Detail}");
                if (!deferred.Contains(app)) deferred.Add(app);
                continue;
            }

            string deskText = "";
            int? goTo = desk ?? cameFrom; // no desktop set: put it back where it was
            if (goTo is int d)
            {
                bool ok = Desktops.Move(w.Handle, d);
                if (desk != null)
                {
                    deskText = ok ? $", desktop {d + 1} ({Desktops.NameOf(d, _cfg)})" : ", couldn't move it to its desktop";
                    if (!ok) _failures++;
                }
            }

            if (r.Ok) _log.Info($"  {app.Name}: {r.Detail} on {mon.Key} at {target}{deskText}");
            else { _log.Warn($"  {app.Name}: {r.Detail}{deskText}"); }
            placed.Add(new Placed(app, w.Handle, target));
        }
    }

    /// <summary>
    /// Resize a window while it's visible. Apps that draw with the GPU (Slack, Firefox, VS Code, Chrome and other
    /// Electron/Chromium apps) stop drawing while their window is on another virtual desktop; resizing them
    /// there can leave them frozen at the old picture until they're resized again. So a window on another
    /// desktop is brought to the current desktop for the move, then sent on its way by the caller.
    /// <paramref name="cameFrom"/> is the desktop it was on, if it was moved here.
    /// </summary>
    private PlaceOutcome PlaceVisibly(IntPtr hwnd, RECT target, TargetState state, out int? cameFrom)
    {
        cameFrom = null;
        if (_cfg.Settings.ResizeHiddenWindowsVisibly && Desktops.CanMoveWindows)
        {
            var now = WindowEnumerator.Inspect(hwnd);
            if (now is { IsCloaked: true })
            {
                var from = Desktops.IndexOfWindow(hwnd);
                var here = _currentDesktop ??= Desktops.CurrentIndex();
                if (from is int f && here is int h && f != h && Desktops.Move(hwnd, h))
                {
                    cameFrom = f;
                    Thread.Sleep(120); // let the app notice it's visible and start drawing again
                }
            }
        }
        var r = WindowPlacer.Place(hwnd, target, state);
        if (cameFrom != null) Thread.Sleep(150); // let it repaint at the new size before it's hidden again
        return r;
    }

    private int? _currentDesktop;

    /// <summary>Some apps (Firefox, VS Code) move themselves after restoring their session. Put them back.</summary>
    private void Verify(List<Placed> placed, int passes, double delaySeconds)
    {
        var normal = placed.Where(p => StateOn(p.App, Target(p.App, out _).monitor) == TargetState.Normal).ToList();
        for (int pass = 0; pass < passes && normal.Count > 0; pass++)
        {
            Thread.Sleep(TimeSpan.FromSeconds(Math.Max(0.2, delaySeconds)));
            int fixedCount = 0;
            foreach (var p in normal)
            {
                if (!WindowPlacer.Exists(p.Hwnd) || WindowPlacer.IsAt(p.Hwnd, p.Target)) continue;
                _log.Info($"  {p.App.Name}: moved itself to {WindowPlacer.GetVisibleBounds(p.Hwnd)}; putting it back");
                PlaceVisibly(p.Hwnd, p.Target, TargetState.Normal, out var cameFrom);
                if (cameFrom is int back) Desktops.Move(p.Hwnd, back);
                fixedCount++;
            }
            if (fixedCount == 0) break;
        }
    }

    private void HandOffElevated(List<AppEntry> deferred)
    {
        if (deferred.Count == 0) return;
        var names = string.Join(", ", deferred.Select(a => a.Name));
        var task = _cfg.Settings.ElevatedTaskName;
        if (string.IsNullOrWhiteSpace(task) || !Elevation.TaskExists(task))
        {
            _log.Warn($"{names} run(s) as admin and can't be moved from a normal process. " +
                      "Run scripts\\install-tasks.ps1 (as admin) to add the elevated helper task.");
            return;
        }
        if (Elevation.RunTask(task)) _log.Info($"Handed {names} to the elevated helper task.");
        else { _log.Warn($"Couldn't start the elevated helper task '{task}'."); _failures++; }
    }

    private void SwitchToFinalDesktop()
    {
        var spec = _cfg.Settings.SwitchToDesktopWhenDone;
        if (string.IsNullOrWhiteSpace(spec)) return;
        var i = Desktops.Resolve(spec, _cfg);
        if (i is int d && Desktops.SwitchTo(d)) _log.Info($"Switched to desktop {d + 1} ({Desktops.NameOf(d, _cfg)}).");
    }

    private static string Describe(MatchSpec m)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(m.Process)) parts.Add($"process '{m.Process}'");
        if (!string.IsNullOrWhiteSpace(m.Title)) parts.Add($"title /{m.Title}/");
        if (!string.IsNullOrWhiteSpace(m.ClassName)) parts.Add($"class '{m.ClassName}'");
        return string.Join(" + ", parts);
    }
}
