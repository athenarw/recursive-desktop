using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RecursiveDesktop.Core;

/// <summary>Base class so the editor can bind straight to the config objects.</summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}

public enum TargetState { Normal, Maximized, Minimized }

public enum AppStatusKind { Unknown, NotOpen, InPlace, Moved, WrongDesktop }

/// <summary>What a scan does with programs in the layout that aren't open right now.</summary>
public enum NotOpenPolicy { Keep, MoveToNotOpen, Remove }

/// <summary>Which matching windows to place: the first one found, or every one.</summary>
public enum PickMode { First, All }

/// <summary>Root of config/layout.json.</summary>
public sealed class LayoutConfig
{
    public int Version { get; set; } = 1;
    public LayoutSettings Settings { get; set; } = new();

    /// <summary>Virtual desktops in order. Index 0 is "Desktop 1" in Windows.</summary>
    public ObservableCollection<DesktopDef> Desktops { get; set; } = new();

    /// <summary>Launch stages in order. An app's "stage" is an index into this list.</summary>
    public ObservableCollection<StageDef> Stages { get; set; } = new();

    /// <summary>Named subsets of app ids, e.g. "light": ["powershell", "slack"].</summary>
    public Dictionary<string, List<string>> Profiles { get; set; } = new();

    public ObservableCollection<AppEntry> Apps { get; set; } = new();
}

public sealed class LayoutSettings
{
    public int PollMilliseconds { get; set; } = 400;
    public int DefaultTimeoutSeconds { get; set; } = 60;

    // Gate between stages: wait until total CPU is below the threshold for a while.
    public double CpuIdleThresholdPercent { get; set; } = 35;
    public double CpuIdleForSeconds { get; set; } = 4;
    public double StageMaxWaitSeconds { get; set; } = 60;
    public double MinStageGapSeconds { get; set; } = 2;

    // Launch apps at below-normal priority, then put them back to normal.
    public bool LaunchBelowNormal { get; set; } = true;
    public double RestoreNormalPriorityAfterSeconds { get; set; } = 45;

    // Re-check placed windows (some apps move themselves back after restoring their session).
    public double VerifyDelaySeconds { get; set; } = 3;
    public int VerifyPasses { get; set; } = 2;

    /// <summary>"auto" (COM, then CLI), "com", "cli" or "none".</summary>
    public string VirtualDesktopBackend { get; set; } = "auto";
    /// <summary>Path to MScholtes' VirtualDesktop11-24H2.exe, used by the "cli" backend.</summary>
    public string? VirtualDesktopCliPath { get; set; }
    public bool CreateMissingDesktops { get; set; } = true;
    /// <summary>
    /// Bring a window on another desktop to the current one while it's resized, then send it back. Stops GPU-drawn
    /// apps (Slack, Firefox, VS Code) freezing at their old picture. Windows briefly flash past; set false to skip.
    /// </summary>
    public bool ResizeHiddenWindowsVisibly { get; set; } = true;
    public bool RenameDesktops { get; set; } = true;
    /// <summary>Desktop to switch to once everything is placed (name or 1-based number). Null = stay.</summary>
    public string? SwitchToDesktopWhenDone { get; set; }

    /// <summary>Scheduled task that runs "apply --elevated-only" with admin rights (for Task Manager).</summary>
    public string? ElevatedTaskName { get; set; } = @"\RecursiveDesktop\ElevatedApply";

    /// <summary>Log file, relative to the config file's folder. Null = no file log.</summary>
    public string? LogFile { get; set; } = @"logs\layout.log";
}

public sealed class DesktopDef : ObservableObject
{
    private string _name = "";
    private bool _enabled = true;
    public string Name { get => _name; set => Set(ref _name, value ?? ""); }
    /// <summary>Off = every app on this desktop is left out of run/apply (but kept in the config).</summary>
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }
    public override string ToString() => Name;
}

public sealed class StageDef : ObservableObject
{
    private string _name = "";
    public string Name { get => _name; set => Set(ref _name, value ?? ""); }
    public override string ToString() => Name;
}

public static class StageHelper
{
    /// <summary>Make sure there's a named stage for every stage number an app uses.</summary>
    public static void Normalize(LayoutConfig cfg)
    {
        foreach (var a in cfg.Apps) if (a.Stage < 0) a.Stage = 0;
        int needed = cfg.Apps.Count == 0 ? 1 : cfg.Apps.Max(a => a.Stage) + 1;
        while (cfg.Stages.Count < needed) cfg.Stages.Add(new StageDef { Name = $"Stage {cfg.Stages.Count + 1}" });
    }

    public static string NameOf(LayoutConfig cfg, int stage) =>
        stage >= 0 && stage < cfg.Stages.Count && !string.IsNullOrWhiteSpace(cfg.Stages[stage].Name)
            ? cfg.Stages[stage].Name : $"Stage {stage + 1}";
}

public sealed class AppEntry : ObservableObject
{
    private string _id = "";
    private string _name = "";
    private bool _enabled = true;
    private int _stage;
    private int? _timeoutSeconds;
    private double _settleSeconds = 1.5;
    private bool _requiresElevation;
    private bool? _launchBelowNormal;
    private bool _skipLaunchIfRunning = true;
    private bool _notOpenAtLastScan;
    private string? _notes;
    private string? _liveStatus;
    private AppStatusKind _liveKind;

    public string Id { get => _id; set => Set(ref _id, value ?? ""); }
    public string Name { get => _name; set => Set(ref _name, value ?? ""); }
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }
    /// <summary>Index into the stages list. Stages open in order; apps in a stage open together, in list order.</summary>
    public int Stage { get => _stage; set => Set(ref _stage, value); }

    public LaunchSpec Launch { get; set; } = new();
    public MatchSpec Match { get; set; } = new();
    public PlaceSpec Place { get; set; } = new();

    /// <summary>How long to wait for the window. Null = settings.defaultTimeoutSeconds.</summary>
    public int? TimeoutSeconds { get => _timeoutSeconds; set => Set(ref _timeoutSeconds, value); }
    /// <summary>The window title must stop changing for this long before it is placed.</summary>
    public double SettleSeconds { get => _settleSeconds; set => Set(ref _settleSeconds, value); }
    /// <summary>The app runs as admin (Task Manager); placement is handed to the elevated helper task.</summary>
    public bool RequiresElevation { get => _requiresElevation; set => Set(ref _requiresElevation, value); }
    /// <summary>Null = settings.launchBelowNormal.</summary>
    public bool? LaunchBelowNormal { get => _launchBelowNormal; set => Set(ref _launchBelowNormal, value); }
    /// <summary>If a matching window is already open, place it instead of launching another.</summary>
    public bool SkipLaunchIfRunning { get => _skipLaunchIfRunning; set => Set(ref _skipLaunchIfRunning, value); }
    public string? Notes { get => _notes; set => Set(ref _notes, value); }
    /// <summary>Set by a scan when this program wasn't open; the editor shows it in a "Not open" folder.</summary>
    public bool NotOpenAtLastScan { get => _notOpenAtLastScan; set => Set(ref _notOpenAtLastScan, value); }

    /// <summary>Editor-only status text; never saved.</summary>
    [JsonIgnore]
    public string? LiveStatus { get => _liveStatus; set => Set(ref _liveStatus, value); }

    /// <summary>Editor-only status; never saved.</summary>
    [JsonIgnore]
    public AppStatusKind LiveKind { get => _liveKind; set => Set(ref _liveKind, value); }

    public AppEntry Clone()
    {
        var json = JsonSerializer.Serialize(this, ConfigStore.Options);
        return JsonSerializer.Deserialize<AppEntry>(json, ConfigStore.Options)!;
    }

    public override string ToString() => string.IsNullOrWhiteSpace(Name) ? Id : Name;
}

public sealed class LaunchSpec : ObservableObject
{
    private string _command = "";
    private string _arguments = "";
    private string? _workingDirectory;
    private bool _useShellExecute;
    private bool _waitOnly;

    /// <summary>
    /// Don't launch anything; just wait for the window, because another program opens it
    /// (e.g. the second Firefox window, which Firefox's session restore reopens).
    /// </summary>
    public bool WaitOnly { get => _waitOnly; set => Set(ref _waitOnly, value); }

    /// <summary>Executable path or name. %ENV% variables and a leading ~ are expanded.</summary>
    public string Command { get => _command; set => Set(ref _command, value ?? ""); }
    public string Arguments { get => _arguments; set => Set(ref _arguments, value ?? ""); }
    public string? WorkingDirectory { get => _workingDirectory; set => Set(ref _workingDirectory, value); }
    /// <summary>Start through the shell (needed for elevated apps, .lnk, .cmd and URIs). Can't lower priority.</summary>
    public bool UseShellExecute { get => _useShellExecute; set => Set(ref _useShellExecute, value); }
}

public sealed class MatchSpec : ObservableObject
{
    private string _process = "";
    private string? _title;
    private string? _className;
    private PickMode _pick = PickMode.First;

    /// <summary>Process name without ".exe", e.g. "Code", "firefox", "WindowsTerminal".</summary>
    public string Process { get => _process; set => Set(ref _process, value ?? ""); }
    /// <summary>Regular expression tested against the window title (case-insensitive).</summary>
    public string? Title { get => _title; set => Set(ref _title, value); }
    /// <summary>Exact window class name (optional).</summary>
    public string? ClassName { get => _className; set => Set(ref _className, value); }
    public PickMode Pick { get => _pick; set => Set(ref _pick, value); }
}

public sealed class PlaceSpec : ObservableObject
{
    private string? _desktop;
    private string _monitor = "primary";
    private TargetState _state = TargetState.Normal;

    /// <summary>Desktop name (from the desktops list) or 1-based number. Null = leave where it opens.</summary>
    public string? Desktop { get => _desktop; set => Set(ref _desktop, string.IsNullOrWhiteSpace(value) ? null : value); }
    /// <summary>"primary", a 1-based number (left to right), a monitor name like "DELL U2723QE" or "\\.\DISPLAY2",
    /// or "All monitors" to treat them as one big screen.</summary>
    public string Monitor { get => _monitor; set => Set(ref _monitor, string.IsNullOrWhiteSpace(value) ? "primary" : value); }
    /// <summary>Position and size as percentages of the monitor's work area (the area without the taskbar).</summary>
    public PercentRect Rect { get; set; } = new();
    public TargetState State { get => _state; set => Set(ref _state, value); }
}

public sealed class PercentRect : ObservableObject
{
    private double _x;
    private double _y;
    private double _w = 50;
    private double _h = 50;

    public double X { get => _x; set => Set(ref _x, value); }
    public double Y { get => _y; set => Set(ref _y, value); }
    public double W { get => _w; set => Set(ref _w, value); }
    public double H { get => _h; set => Set(ref _h, value); }

    public override string ToString() => $"{X:0.##}%,{Y:0.##}% {W:0.##}%x{H:0.##}%";
}
