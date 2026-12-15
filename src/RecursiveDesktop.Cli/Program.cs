using RecursiveDesktop.Core;
using RecursiveDesktop.Core.Interop;

namespace RecursiveDesktop.Cli;

internal static class Program
{
    private const string Help = """
        recdesk - stage-by-stage app launcher and window placer

        Usage: recdesk <command> [options]

        Commands
          run        Open the enabled apps stage by stage and place each window.
          apply      Place windows that are already open (launches nothing).
          capture    Copy the current position/desktop of open windows into the config.
          scan       Import every open window on every desktop: adds missing desktops, updates known
                     apps, and adds the rest as new apps in an "Imported" stage.
          tidy       List open windows that aren't part of startup; with --yes, ask them to close
                     (like clicking X: apps can still ask to save; nothing is force-killed).
          snapshot   Write a text list of every open window, by desktop, to <layout folder>\snapshots.
          status     Show which apps are open and whether they're in place.
          preview    Show where every window would go, in pixels.
          windows    List open windows (to help write match rules).
          monitors   List monitors with the names the config can use.
          desktops   List virtual desktops and which backend is in use.
          validate   Check the config for mistakes.
          schedule   Show or set the optional daily start (Windows Task Scheduler). Off unless you set it:
                       recdesk schedule --days weekdays --at 07:30
                       recdesk schedule --days daily --at 07:30
                       recdesk schedule --days mon,wed,fri --at 08:00
                       recdesk schedule --off
          help       Show this text.

        Options
          --config <path>      Layout file (default: layouts-private\default.json next to or above the exe).
          --profile <name>     Use a named subset of apps from "profiles".
          --only <id,id>       Just these apps (even if they're switched off).
          --skip <id,id>       Leave these apps out.
          --no-launch          run: place what's open, don't start anything.
          --dry-run            run/capture: show what would happen, change nothing.
          --wait <seconds>     apply: keep looking for missing windows this long.
          --elevated-only      apply: only apps marked requiresElevation (used by the admin helper task).
          --all                windows: include untitled windows.
          --not-open <what>    scan: what to do with layout apps that aren't open: keep (default), park
                               (untick and move to the editor's "Not open" folder) or remove.
          --out <folder>       snapshot: where to write the file.
          --yes                tidy: actually close the windows (without it, tidy only lists them).
          --days <days>        schedule: weekdays, daily, or day names like mon,tue,fri.
          --at <HH:mm>         schedule: start time, 24-hour (default 07:30, or the current one).
          --off                schedule: turn the scheduled start off.
          --verbose            Show debug output.

        recdeskw.exe is the same program without a console window, for shortcuts and Task Scheduler.
        """;

    [STAThread]
    private static int Main(string[] argv)
    {
        Dpi.EnablePerMonitorV2();
        try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { /* recdeskw.exe has no console */ }

        Args a;
        try { a = Args.Parse(argv); }
        catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); Console.Error.WriteLine("Run 'recdesk help' for usage."); return 2; }

        if (a.Command is "help" or "-h" or "--help" or "/?") { Console.WriteLine(Help); return 0; }

        // Commands that don't need a config.
        if (a.Command == "monitors") { foreach (var m in Monitors.GetAll()) Console.WriteLine(m.Describe()); return 0; }

        var configPath = ConfigLocator.Find(a.Config);
        if (a.Command == "schedule") return Schedule(a, configPath);
        LayoutConfig cfg;
        try
        {
            cfg = File.Exists(configPath) ? ConfigStore.Load(configPath)
                : a.Command is "windows" or "desktops" ? new LayoutConfig()
                : throw new FileNotFoundException($"Config not found: {configPath}");
        }
        catch (Exception ex) { Console.Error.WriteLine($"Can't read config: {ex.Message}"); return 2; }

        string? logFile = null;
        // The admin helper never writes files: the log path comes from a user-editable config.
        if (!string.IsNullOrWhiteSpace(cfg.Settings.LogFile) && a.Command is "run" or "apply" or "capture" or "scan"
            && !Elevation.IsElevated())
            logFile = Path.Combine(Path.GetDirectoryName(configPath)!, cfg.Settings.LogFile);
        var log = new Log(logFile, console: true, verbose: a.Verbose);

        var opts = new RunOptions
        {
            Profile = a.Profile, Only = a.Only, Skip = a.Skip, NoLaunch = a.NoLaunch,
            DryRun = a.DryRun, WaitSeconds = a.Wait, ElevatedOnly = a.ElevatedOnly,
        };

        try
        {
            switch (a.Command)
            {
                case "validate": return Validate(cfg, configPath);
                case "run": return RunLocked(() => { Preflight(cfg, log); return new LayoutEngine(cfg, log).Run(opts); }, log, skipLock: false);
                case "apply": return RunLocked(() => new LayoutEngine(cfg, log).Apply(opts), log, skipLock: a.ElevatedOnly);
                case "capture": return Capture(cfg, configPath, log, opts);
                case "scan": return Scan(cfg, configPath, log, a.DryRun, a.NotOpen);
                case "tidy": return Tidy(cfg, log, opts, a.Yes);
                case "snapshot":
                    var dir = a.Out ?? Path.Combine(Path.GetDirectoryName(configPath)!, "snapshots");
                    Console.WriteLine(new LayoutEngine(cfg, log).WriteSnapshot(dir));
                    return 0;
                case "status": return Status(cfg, log, opts);
                case "preview": return Preview(cfg, log, opts);
                case "windows": return ListWindows(cfg, log, a.All);
                case "desktops": return ListDesktops(cfg, log);
                default:
                    Console.Error.WriteLine($"Unknown command '{a.Command}'. Run 'recdesk help'.");
                    return 2;
            }
        }
        catch (ArgumentException ex) { log.Error(ex.Message); return 2; }
        catch (Exception ex) { log.Error($"{ex.GetType().Name}: {ex.Message}"); log.Debug(ex.ToString()); return 1; }
    }

    /// <summary>One run/apply at a time, so a double-clicked shortcut doesn't launch everything twice.</summary>
    private static int RunLocked(Func<int> body, ILog log, bool skipLock)
    {
        if (skipLock) return body();
        using var mutex = new Mutex(false, @"Local\RecursiveDesktop.Engine");
        bool got;
        try { got = mutex.WaitOne(0); } catch (AbandonedMutexException) { got = true; }
        if (!got) { log.Warn("Another run or apply is already in progress."); return 3; }
        try { return body(); }
        finally { mutex.ReleaseMutex(); }
    }

    private static void Preflight(LayoutConfig cfg, ILog log)
    {
        foreach (var p in ConfigValidator.Validate(cfg))
            if (p.IsError) throw new ArgumentException($"Config problem: {p.Message} (run 'recdesk validate')");
            else log.Debug(p.ToString());
    }

    private static int Validate(LayoutConfig cfg, string path)
    {
        var problems = ConfigValidator.Validate(cfg);
        Console.WriteLine($"{path}: {cfg.Apps.Count} apps, {cfg.Desktops.Count} desktops, {cfg.Stages.Count} stages, {cfg.Profiles.Count} profiles");
        foreach (var p in problems) Console.WriteLine("  " + p);
        if (problems.Count == 0) Console.WriteLine("  No problems found.");
        return problems.Any(p => p.IsError) ? 1 : 0;
    }

    private static int Capture(LayoutConfig cfg, string path, Log log, RunOptions o)
    {
        var changes = new LayoutEngine(cfg, log).Capture(o);
        if (o.DryRun || changes.Count == 0)
        {
            log.Info(changes.Count == 0 ? "Nothing changed." : $"{changes.Count} change(s) found; not saved (dry run).");
            return 0;
        }
        ConfigStore.Save(cfg, path);
        log.Info($"Saved {changes.Count} change(s) to {path} (previous version kept as layout.json.bak).");
        return 0;
    }

    private static int Scan(LayoutConfig cfg, string path, Log log, bool dryRun, NotOpenPolicy notOpen)
    {
        var r = new LayoutEngine(cfg, log).ImportOpenWindows(dryRun, notOpen);
        if (dryRun || (r.DesktopsAdded == 0 && r.Updated.Count == 0 && r.Added.Count == 0 && r.Removed == 0 && r.MovedToNotOpen == 0)) return 0;
        ConfigStore.Save(cfg, path);
        log.Info($"Saved to {path} (previous version kept as layout.json.bak). New apps are in the 'Imported' stage; " +
                 "check their launch commands in the editor.");
        return 0;
    }

    private static int Tidy(LayoutConfig cfg, Log log, RunOptions o, bool yes)
    {
        var extras = new LayoutEngine(cfg, log).FindExtraWindows(o);
        if (extras.Count == 0) { Console.WriteLine("Every open window is part of startup. Nothing to close."); return 0; }
        Table.Print(new[] { "Desktop", "Process", "Title" },
            extras.Select(x => new[] { x.Desktop, x.Window.ProcessName, x.Window.Title }));
        if (!yes)
        {
            Console.WriteLine($"\n{extras.Count} window(s) aren't part of startup. Run 'recdesk tidy --yes' to close them.");
            return 0;
        }
        int closed = 0;
        foreach (var x in extras)
            if (WindowCloser.RequestClose(x.Window.Handle)) closed++;
            else log.Warn($"Couldn't ask {x.Window} to close (it may run as admin).");
        log.Info($"Asked {closed} of {extras.Count} window(s) to close. Apps with unsaved work may ask first.");
        return 0;
    }

    private static int Schedule(Args a, string configPath)
    {
        var current = StartSchedule.Get();
        if (a.Off)
        {
            var (ok, message) = StartSchedule.Remove();
            Console.WriteLine(message);
            return ok ? 0 : 1;
        }
        if (a.Days == null && a.At == null)
        {
            Console.WriteLine(current.Describe());
            if (current.Exists) Console.WriteLine($"  task: {current.TaskName}\n  runs: {current.Command} {current.Arguments}");
            return 0;
        }

        var days = a.Days != null ? StartSchedule.ParseDays(a.Days)
                 : current.Exists && current.Days.Count > 0 ? current.Days.ToArray() : StartSchedule.Weekdays;
        if (days == null) { Console.Error.WriteLine($"--days '{a.Days}' isn't understood. Use weekdays, daily, or names like mon,wed,fri."); return 2; }
        var time = a.At != null ? StartSchedule.ParseTime(a.At) : current.Exists ? current.Time : new TimeOnly(7, 30);
        if (time == null) { Console.Error.WriteLine($"--at '{a.At}' isn't a 24-hour time like 07:30."); return 2; }

        var exe = Path.Combine(AppContext.BaseDirectory, "recdeskw.exe");
        var (done, msg) = StartSchedule.Set(days, time.Value, exe, configPath, a.Profile);
        Console.WriteLine(msg);
        return done ? 0 : 1;
    }

    private static int Status(LayoutConfig cfg, Log log, RunOptions o)
    {
        var rows = new LayoutEngine(cfg, log).Status(o);
        Table.Print(new[] { "App", "Stage", "Status", "Desktop", "Monitor", "Position", "Handle" },
            rows.Select(r => new[]
            {
                r.App.Name, r.App.Stage.ToString(), r.Summary, r.Desktop ?? "", r.Monitor ?? "", r.Rect ?? "", r.Handle ?? "",
            }));
        return 0;
    }

    private static int Preview(LayoutConfig cfg, Log log, RunOptions o)
    {
        var items = new LayoutEngine(cfg, log).Preview(o);
        Table.Print(new[] { "Stage", "App", "Desktop", "Monitor", "Pixels (visible frame)", "State" },
            items.OrderBy(i => i.App.Stage).Select(i => new[]
            {
                i.App.Stage.ToString(), i.App.Name, i.DesktopLabel,
                i.Monitor.Key + (i.MonitorMissing ? $" (wanted '{i.App.Place.Monitor}', not connected)" : ""),
                i.Target.ToString(), i.App.Place.State.ToString(),
            }));
        return 0;
    }

    private static int ListWindows(LayoutConfig cfg, Log log, bool all)
    {
        var vd = VirtualDesktopService.Create(cfg.Settings, log);
        var monitors = Monitors.GetAll();
        var wins = WindowEnumerator.GetTopLevelWindows(includeUntitled: all);
        Table.Print(new[] { "Process", "Desktop", "Monitor", "State", "Handle", "Class", "Title" },
            wins.Select(w =>
            {
                var d = vd.IndexOfWindow(w.Handle);
                return new[]
                {
                    w.ProcessName, d is int i ? (i + 1).ToString() : "?", Monitors.FromWindow(w.Handle, monitors).Index.ToString(),
                    w.IsMinimized ? "min" : w.IsMaximized ? "max" : "", w.HandleText, w.ClassName, w.Title,
                };
            }));
        return 0;
    }

    private static int ListDesktops(LayoutConfig cfg, Log log)
    {
        var vd = VirtualDesktopService.Create(cfg.Settings, new Log(null, console: true, verbose: true));
        Console.WriteLine($"Backend: {vd.BackendName}{(vd.CanMoveWindows ? "" : " (can read desktops but not move windows)")}");
        var current = vd.CurrentIndex();
        foreach (var d in vd.List())
        {
            var cfgName = d.Index < cfg.Desktops.Count ? cfg.Desktops[d.Index].Name : null;
            var note = cfgName == null ? "" : cfgName == d.Name ? "" : $"  (config calls it '{cfgName}')";
            Console.WriteLine($"{(d.Index == current ? "*" : " ")} {d.Index + 1}: {d.Name}{note}");
        }
        for (int i = vd.List().Count; i < cfg.Desktops.Count; i++)
            Console.WriteLine($"  {i + 1}: {cfg.Desktops[i].Name}  (in config, not created yet)");
        return 0;
    }
}

internal sealed class Args
{
    public string Command { get; private set; } = "help";
    public string? Config { get; private set; }
    public string? Profile { get; private set; }
    public HashSet<string>? Only { get; private set; }
    public HashSet<string>? Skip { get; private set; }
    public bool NoLaunch { get; private set; }
    public bool DryRun { get; private set; }
    public bool ElevatedOnly { get; private set; }
    public bool All { get; private set; }
    public bool Verbose { get; private set; }
    public double Wait { get; private set; }
    public string? Out { get; private set; }
    public bool Yes { get; private set; }
    public string? Days { get; private set; }
    public string? At { get; private set; }
    public bool Off { get; private set; }
    public NotOpenPolicy NotOpen { get; private set; } = NotOpenPolicy.Keep;

    public static Args Parse(string[] argv)
    {
        var a = new Args();
        bool haveCommand = false;
        for (int i = 0; i < argv.Length; i++)
        {
            var t = argv[i];
            string Next() => i + 1 < argv.Length ? argv[++i] : throw new ArgumentException($"{t} needs a value.");
            static HashSet<string> Ids(string s) =>
                new(s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);

            switch (t.ToLowerInvariant())
            {
                case "--config": case "-c": a.Config = Next(); break;
                case "--profile": case "-p": a.Profile = Next(); break;
                case "--only": a.Only = Ids(Next()); break;
                case "--skip": a.Skip = Ids(Next()); break;
                case "--no-launch": a.NoLaunch = true; break;
                case "--dry-run": a.DryRun = true; break;
                case "--elevated-only": a.ElevatedOnly = true; break;
                case "--all": a.All = true; break;
                case "--out": a.Out = Next(); break;
                case "--yes": case "-y": a.Yes = true; break;
                case "--days": a.Days = Next(); break;
                case "--at": a.At = Next(); break;
                case "--off": a.Off = true; break;
                case "--not-open":
                    a.NotOpen = Next().ToLowerInvariant() switch
                    {
                        "keep" => NotOpenPolicy.Keep,
                        "park" or "move" => NotOpenPolicy.MoveToNotOpen,
                        "remove" => NotOpenPolicy.Remove,
                        _ => throw new ArgumentException("--not-open takes keep, park or remove."),
                    };
                    break;
                case "--verbose": case "-v": a.Verbose = true; break;
                case "--wait":
                    a.Wait = double.TryParse(Next(), System.Globalization.CultureInfo.InvariantCulture, out var w) && w >= 0
                        ? w : throw new ArgumentException("--wait needs a number of seconds.");
                    break;
                default:
                    if (t.StartsWith('-') && t is not ("-h" or "/?")) throw new ArgumentException($"Unknown option {t}.");
                    if (haveCommand) throw new ArgumentException($"Unexpected '{t}'.");
                    a.Command = t.ToLowerInvariant();
                    haveCommand = true;
                    break;
            }
        }
        return a;
    }
}

internal static class Table
{
    public static void Print(string[] headers, IEnumerable<string[]> rows)
    {
        var all = rows.ToList();
        var widths = headers.Select((h, i) => Math.Min(60, Math.Max(h.Length, all.Count == 0 ? 0 : all.Max(r => (r[i] ?? "").Length)))).ToArray();
        string Fmt(string[] cells) => string.Join("  ", cells.Select((c, i) =>
        {
            c ??= "";
            if (c.Length > widths[i]) c = c[..(widths[i] - 1)] + "…";
            return i == cells.Length - 1 ? c : c.PadRight(widths[i]);
        }));
        Console.WriteLine(Fmt(headers));
        Console.WriteLine(string.Join("  ", widths.Select(w => new string('-', w))));
        foreach (var r in all) Console.WriteLine(Fmt(r));
    }
}
