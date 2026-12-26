using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using RecursiveDesktop.Core;
using RecursiveDesktop.Core.Interop;

namespace RecursiveDesktop.Editor;

public partial class MainWindow : Window
{
    private const string AllProfiles = "(all switched on)";
    /// <summary>Tag of the "No desktop set" folder in the desktop tree.</summary>
    private static readonly object Unassigned = new();
    /// <summary>Tag of the "Not open at last scan" folder in the desktop tree.</summary>
    private static readonly object NotOpenFolder = new();

    /// <summary>All windows of one program within one stage (Stages tab, "Group" on).</summary>
    private sealed record StageGroup(int Stage, string Process, List<AppEntry> Apps)
    {
        public string Key => $"group:{Stage}:{Process.ToLowerInvariant()}";
    }

    // Jewel tones, picked per program id so each keeps its colour.
    private static readonly Color[] Jewels =
    {
        Color.FromRgb(0x0F, 0x9D, 0x74), // emerald
        Color.FromRgb(0x22, 0x51, 0xC9), // sapphire
        Color.FromRgb(0xC2, 0x18, 0x5B), // ruby
        Color.FromRgb(0x8E, 0x3B, 0xC9), // amethyst
        Color.FromRgb(0xD9, 0x84, 0x0B), // topaz
        Color.FromRgb(0x0E, 0x8C, 0x99), // tourmaline
        Color.FromRgb(0x9E, 0x2A, 0x2B), // garnet
        Color.FromRgb(0xB8, 0x94, 0x08), // citrine
        Color.FromRgb(0x5E, 0x8C, 0x1A), // peridot
        Color.FromRgb(0x4B, 0x3F, 0xBF), // tanzanite
        Color.FromRgb(0x1C, 0x7F, 0xB5), // aquamarine
        Color.FromRgb(0xA8, 0x36, 0x8C), // rhodolite
    };

    private static readonly Brush HighlightFill = Freeze(new SolidColorBrush(Color.FromArgb(0x55, 0x3B, 0x82, 0xF6)));
    private static readonly Brush HighlightEdge = Freeze(new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6)));

    private string _configPath;
    private bool _untitled;
    private DateTime? _loadedWriteTime;
    private readonly Log _log;
    private readonly EditorPrefs _prefs = EditorPrefs.Load();
    private LayoutConfig _cfg = new();
    private VirtualDesktopService? _desktops;
    private IReadOnlyList<MonitorInfo> _monitors = Array.Empty<MonitorInfo>();

    private bool _loading;
    private bool _dirty;
    private bool _dragging;
    private bool _running;
    private bool _updatingUi;
    private bool _rebuildQueued;
    private bool _bulkScopeSelected;
    private bool _revealAfterRebuild;

    /// <summary>What's selected: AppEntry, DesktopDef, StageDef, StageGroup, a folder marker, or null.</summary>
    private object? _selection;
    /// <summary>Which desktop the canvas shows (0-based).</summary>
    private int _canvasDesktop;

    // Canvas mapping: canvas = offset + pixels * scale
    private double _scale = 1, _offX, _offY;
    private readonly Dictionary<AppEntry, Thumb> _boxes = new();
    private readonly List<Thumb> _handles = new();
    private readonly Dictionary<string, Rectangle> _targetFrames = new(); // monitor key -> its "arranging this one" outline

    // Tree state
    private readonly HashSet<object> _collapsed = new();
    private readonly Dictionary<DesktopDef, string> _desktopNames = new();
    private Point _dragStart;
    private object? _dragCandidate;

    public MainWindow(string configPath)
    {
        InitializeComponent();
        _configPath = configPath;
        _log = new Log(null, console: false, verbose: false);
        _log.Line += (_, line) => Dispatcher.InvokeAsync(() => AppendLog(line));
        PickCombo.ItemsSource = Enum.GetValues<PickMode>();
        StateCombo.ItemsSource = Enum.GetValues<TargetState>();
        UpdateThemeMenu();
        BuildBulkMenu(CheckMenu, check: true);
        BuildBulkMenu(UncheckMenu, check: false);
        BuildPresetButtons();
        BuildScheduleMenu();

        SourceInitialized += (_, _) => EditorTheme.ApplyTitleBar(this);
        // Tunnels before an item's own handler, so a stale drag candidate never survives a new press.
        DesktopTree.PreviewMouseLeftButtonDown += (_, _) => _dragCandidate = null;
        StageTree.PreviewMouseLeftButtonDown += (_, _) => _dragCandidate = null;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        Closed += (_, _) => Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
    }

    private static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) =>
        Dispatcher.InvokeAsync(() => { RefreshMonitors(); AppendLog("Display settings changed; monitors re-detected."); });

    // ================================================================ layout files

    private void Window_Loaded(object sender, RoutedEventArgs e) => LoadConfig();

    /// <summary>Read _configPath (or start empty if it doesn't exist yet) and show it.</summary>
    private void LoadConfig()
    {
        LayoutConfig cfg;
        _untitled = false;
        _loadedWriteTime = null;
        if (System.IO.File.Exists(_configPath))
        {
            try { cfg = ConfigStore.Load(_configPath); _loadedWriteTime = System.IO.File.GetLastWriteTimeUtc(_configPath); }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Couldn't read {_configPath}:\n\n{ex.Message}\n\nStarting with an empty layout; saving will overwrite the file.",
                    "Recursive Desktop", MessageBoxButton.OK, MessageBoxImage.Warning);
                cfg = NewEmptyLayout();
            }
            _prefs.Remember(_configPath);
        }
        else
        {
            AppendLog($"No layout at {_configPath} yet; it will be created when you save. Try 'Scan open windows' to start from what's open now.");
            cfg = NewEmptyLayout();
        }
        Show(cfg);
    }

    private static LayoutConfig NewEmptyLayout()
    {
        var cfg = new LayoutConfig();
        cfg.Desktops.Add(new DesktopDef { Name = "Main" });
        cfg.Stages.Add(new StageDef { Name = "Stage 1" });
        return cfg;
    }

    /// <summary>Put a layout on screen.</summary>
    private void Show(LayoutConfig cfg)
    {
        _loading = true;
        try
        {
            _cfg = cfg;
            if (_cfg.Desktops.Count == 0) _cfg.Desktops.Add(new DesktopDef { Name = "Main" });
            StageHelper.Normalize(_cfg);
            _desktops = VirtualDesktopService.Create(_cfg.Settings, _log); // each layout has its own desktop settings
            RefreshMonitors(redraw: false);
            RefreshProfiles();
            HookModel();
            _collapsed.Clear();
            _selection = _cfg.Desktops.FirstOrDefault();
            _canvasDesktop = 0;
        }
        finally { _loading = false; }

        SetDirty(false);
        RebuildRecentMenu();
        RebuildTrees();
        ShowDetails();
        Redraw();
        RefreshStatus(quiet: true);
        AppendLog($"{System.IO.Path.GetFileName(_configPath)}: {_cfg.Apps.Count} programs on {_cfg.Desktops.Count} desktops in {_cfg.Stages.Count} stages. " +
                  $"Windows has {_desktops!.List().Count} desktop(s). Desktop backend: {_desktops.BackendName}.");
    }

    private bool Save()
    {
        if (_untitled) return SaveAs();
        CommitEdits();
        var problems = ConfigValidator.Validate(_cfg);
        foreach (var p in problems) AppendLog(p.ToString());
        if (problems.Any(p => p.IsError) &&
            MessageBox.Show(this, "The layout has errors (see the log at the bottom). Save anyway?", "Save",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return false;
        // Someone (a scan from the command line, another editor, a text editor) changed the file since it was
        // opened: saving now would silently throw those changes away.
        if (_loadedWriteTime is DateTime loaded && System.IO.File.Exists(_configPath)
            && System.IO.File.GetLastWriteTimeUtc(_configPath) > loaded.AddSeconds(1))
        {
            var answer = MessageBox.Show(this,
                $"{System.IO.Path.GetFileName(_configPath)} was changed outside the editor since you opened it.\n\n" +
                "Yes: overwrite it with what's in the editor (the other changes are lost; a .bak copy is kept).\n" +
                "No: don't save. Use File > Reload from disk to see the other changes (yours here are lost).",
                "Layout changed on disk", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return false;
        }
        try
        {
            ConfigStore.Save(_cfg, _configPath);
            _loadedWriteTime = System.IO.File.GetLastWriteTimeUtc(_configPath);
            _prefs.Remember(_configPath);
            RebuildRecentMenu();
            SetDirty(false);
            SetStatus($"Saved {System.IO.Path.GetFileName(_configPath)} at {DateTime.Now:HH:mm:ss}");
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Couldn't save", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private bool SaveAs()
    {
        CommitEdits();
        var dir = System.IO.Path.GetDirectoryName(_configPath);
        if (string.IsNullOrEmpty(dir) || _untitled) dir = ConfigLocator.PrivateDirectory();
        System.IO.Directory.CreateDirectory(dir);
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save layout as",
            Filter = "Layouts (*.json)|*.json",
            DefaultExt = ".json",
            InitialDirectory = dir,
            FileName = _untitled ? "my-layout.json" : System.IO.Path.GetFileName(_configPath),
        };
        if (dlg.ShowDialog(this) != true) return false;
        var previous = (_configPath, _untitled);
        _configPath = dlg.FileName;
        _untitled = false;
        _loadedWriteTime = null; // the save dialog already asked about overwriting
        if (Save())
        {
            AppendLog($"Saved as {_configPath}. The logon task runs whichever file you give install-tasks.ps1 -Config.");
            return true;
        }
        (_configPath, _untitled) = previous;
        SetDirty(_dirty);
        return false;
    }

    /// <summary>Offer to save unsaved changes. False = the user cancelled.</summary>
    private bool ConfirmDiscard()
    {
        CommitEdits();
        if (!_dirty) return true;
        var r = MessageBox.Show(this, $"Save changes to {System.IO.Path.GetFileName(_configPath)} first?", "Unsaved changes",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        return r == MessageBoxResult.No || (r == MessageBoxResult.Yes && Save());
    }

    /// <summary>Apply and Run read the file, so offer to save first.</summary>
    private bool EnsureSaved()
    {
        CommitEdits();
        if (!_dirty && !_untitled) return true;
        var r = MessageBox.Show(this, "Save your changes first? Apply and Run use the saved file.", "Unsaved changes",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        return r switch
        {
            MessageBoxResult.Yes => Save(),
            MessageBoxResult.No => !_untitled,
            _ => false,
        };
    }

    private void NewLayout_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscard()) return;
        var dir = ConfigLocator.PrivateDirectory();
        _configPath = System.IO.Path.Combine(dir, "untitled.json");
        Show(NewEmptyLayout());
        _untitled = true;
        SetDirty(false);
        AppendLog("New layout. Click 'Scan open windows' to fill it from what's open, then File > Save as.");
    }

    private void OpenLayout_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscard()) return;
        var dir = System.IO.Path.GetDirectoryName(_configPath);
        if (string.IsNullOrEmpty(dir) || !System.IO.Directory.Exists(dir)) dir = ConfigLocator.PrivateDirectory();
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Open layout", Filter = "Layouts (*.json)|*.json|All files (*.*)|*.*", InitialDirectory = dir };
        if (dlg.ShowDialog(this) != true) return;
        OpenPath(dlg.FileName);
    }

    private void OpenPath(string path)
    {
        _configPath = path;
        LoadConfig();
    }

    private void RebuildRecentMenu()
    {
        RecentMenu.Items.Clear();
        foreach (var path in _prefs.Recent.Where(System.IO.File.Exists))
        {
            var item = new MenuItem { Header = path.Replace("_", "__"), IsChecked = string.Equals(path, _configPath, StringComparison.OrdinalIgnoreCase) };
            item.Click += (_, _) => { if (ConfirmDiscard()) OpenPath(path); };
            RecentMenu.Items.Add(item);
        }
        RecentMenu.IsEnabled = RecentMenu.Items.Count > 0;
    }

    private void Reload_Click(object sender, RoutedEventArgs e)
    {
        if (_dirty && MessageBox.Show(this, "Discard your unsaved changes?", "Reload", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        if (_untitled)
        {
            // Nothing on disk yet; "reloading" means starting the new layout over.
            Show(NewEmptyLayout());
            _untitled = true;
            SetDirty(false);
            return;
        }
        LoadConfig();
    }

    private void Save_Click(object sender, RoutedEventArgs e) => Save();
    private void SaveAs_Click(object sender, RoutedEventArgs e) => SaveAs();
    private void Exit_Click(object sender, RoutedEventArgs e) => Close();

    private void ShowFolder_Click(object sender, RoutedEventArgs e)
    {
        var dir = System.IO.Path.GetDirectoryName(_configPath) ?? ConfigLocator.PrivateDirectory();
        System.IO.Directory.CreateDirectory(dir);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }

    private void Snapshot_Click(object sender, RoutedEventArgs e)
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(_configPath) ?? ConfigLocator.PrivateDirectory(), "snapshots");
        try
        {
            var path = new LayoutEngine(_cfg, _log, _desktops).WriteSnapshot(dir);
            SetStatus($"Snapshot saved: {path}");
            if (MessageBox.Show(this, $"Saved a list of every open window to:\n\n{path}\n\nWindow titles can be personal; this folder is kept out of git. Open it now?",
                    "Snapshot", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) { AppendLog($"Snapshot failed: {ex.Message}"); }
    }

    /// <summary>Push the focused box's value into the model (several fields update on lost focus).</summary>
    private void CommitEdits()
    {
        // The toolbar is its own focus scope, so ask for this window's logical focus first.
        switch (FocusManager.GetFocusedElement(this) ?? Keyboard.FocusedElement)
        {
            case TextBox tb when ReferenceEquals(tb, PxLeft) || ReferenceEquals(tb, PxTop) || ReferenceEquals(tb, PxWidth) || ReferenceEquals(tb, PxHeight):
                CommitPx();
                break;
            case TextBox tb:
                tb.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
                if (FindAncestor<ComboBox>(tb) is { } combo) CommitCombo(combo);
                break;
        }
    }

    private void SetDirty(bool dirty)
    {
        _dirty = dirty;
        Title = $"Recursive Desktop · {System.IO.Path.GetFileName(_configPath)}{(_untitled ? " (not saved yet)" : "")}{(dirty ? " *" : "")}";
        ConfigPathText.Text = _configPath;
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!ConfirmDiscard()) e.Cancel = true;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.S) { Save(); e.Handled = true; }
        else if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.S) { SaveAs(); e.Handled = true; }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.O) { OpenLayout_Click(this, new RoutedEventArgs()); e.Handled = true; }
    }

    // ================================================================ theme

    private void Theme_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string theme }) return;
        EditorTheme.Apply(theme);
        _prefs.Theme = theme;
        _prefs.Save();
        UpdateThemeMenu();
    }

    private void UpdateThemeMenu()
    {
        ThemeDark.IsChecked = EditorTheme.Current == "dark";
        ThemeLight.IsChecked = EditorTheme.Current == "light";
        ThemeSystem.IsChecked = EditorTheme.Current == "system";
    }

    // ================================================================ Check / Uncheck menus

    private void BuildBulkMenu(MenuItem root, bool check)
    {
        var verb = check ? "Tick" : "Untick";
        var filters = new (string Label, Func<AppEntry, bool> Match)[]
        {
            ("All programs", _ => true),
            ("Open (in place or not)", a => a.LiveKind is AppStatusKind.InPlace or AppStatusKind.Moved or AppStatusKind.WrongDesktop),
            ("Not open", a => a.LiveKind == AppStatusKind.NotOpen),
            ("Open and in place", a => a.LiveKind == AppStatusKind.InPlace),
            ("Open but moved", a => a.LiveKind == AppStatusKind.Moved),
            ("Open on the wrong desktop", a => a.LiveKind == AppStatusKind.WrongDesktop),
            ("Not open at the last scan", a => a.NotOpenAtLastScan),
            ("In the 'Imported' stage", a => StageHelper.NameOf(_cfg, a.Stage).Equals("Imported", StringComparison.OrdinalIgnoreCase)),
            ("Waiting for session restore", a => a.Launch.WaitOnly),
        };
        foreach (var (label, match) in filters)
        {
            var item = new MenuItem { Header = label, ToolTip = $"{verb} every program that is: {label.ToLowerInvariant()}" };
            item.Click += (_, _) => BulkSet(match, check, label);
            root.Items.Add(item);
        }
        root.Items.Add(new Separator());
        var scope = new MenuItem { Header = "Only inside the selected folder", IsCheckable = true, ToolTip = "Limit to the desktop, stage or group selected on the left" };
        scope.Click += (_, _) => { _bulkScopeSelected = scope.IsChecked; SyncScopeItems(); };
        root.Items.Add(scope);
    }

    private void SyncScopeItems()
    {
        foreach (var menu in new[] { CheckMenu, UncheckMenu })
            foreach (var mi in menu.Items.OfType<MenuItem>().Where(m => m.IsCheckable)) mi.IsChecked = _bulkScopeSelected;
    }

    private void BulkSet(Func<AppEntry, bool> match, bool value, string label)
    {
        CommitEdits();
        RefreshStatus(quiet: true); // statuses must be current
        var scope = _bulkScopeSelected ? AppsInSelectedFolder() : _cfg.Apps.ToList();
        int n = 0;
        foreach (var a in scope.Where(match))
            if (a.Enabled != value) { a.Enabled = value; n++; }
        var where = _bulkScopeSelected ? " in the selected folder" : "";
        SetStatus($"{(value ? "Ticked" : "Unticked")} {n} program(s): {label.ToLowerInvariant()}{where}.");
    }

    /// <summary>Programs in the folder that holds the selection (desktop, stage or group).</summary>
    private List<AppEntry> AppsInSelectedFolder()
    {
        bool stageTab = SidebarTabs.SelectedIndex == 1;
        return _selection switch
        {
            DesktopDef d => _cfg.Apps.Where(a => ReferenceEquals(AppSelector.DesktopFor(_cfg, a), d) && !a.NotOpenAtLastScan).ToList(),
            StageDef s => _cfg.Apps.Where(a => a.Stage == _cfg.Stages.IndexOf(s)).ToList(),
            StageGroup g => g.Apps.ToList(),
            AppEntry a when stageTab => _cfg.Apps.Where(x => x.Stage == a.Stage).ToList(),
            AppEntry a when a.NotOpenAtLastScan => _cfg.Apps.Where(x => x.NotOpenAtLastScan).ToList(),
            AppEntry a => _cfg.Apps.Where(x => ReferenceEquals(AppSelector.DesktopFor(_cfg, x), AppSelector.DesktopFor(_cfg, a)) && !x.NotOpenAtLastScan).ToList(),
            var t when ReferenceEquals(t, NotOpenFolder) => _cfg.Apps.Where(a => a.NotOpenAtLastScan).ToList(),
            var t when ReferenceEquals(t, Unassigned) => _cfg.Apps.Where(a => AppSelector.DesktopFor(_cfg, a) == null).ToList(),
            _ => new List<AppEntry>(),
        };
    }

    // ================================================================ change tracking

    private void HookModel()
    {
        _desktopNames.Clear();
        _cfg.Apps.CollectionChanged += (_, e) =>
        {
            if (e.NewItems != null) foreach (AppEntry a in e.NewItems) HookApp(a);
            QueueRebuild();
            OnModelChanged();
        };
        _cfg.Desktops.CollectionChanged += (_, e) =>
        {
            if (e.NewItems != null) foreach (DesktopDef d in e.NewItems) HookDesktop(d);
            QueueRebuild();
            OnModelChanged();
        };
        _cfg.Stages.CollectionChanged += (_, e) =>
        {
            if (e.NewItems != null) foreach (StageDef s in e.NewItems) HookStage(s);
            QueueRebuild();
            OnModelChanged();
        };
        foreach (var a in _cfg.Apps) HookApp(a);
        foreach (var d in _cfg.Desktops) HookDesktop(d);
        foreach (var s in _cfg.Stages) HookStage(s);
    }

    private void HookApp(AppEntry a)
    {
        a.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(AppEntry.LiveStatus) or nameof(AppEntry.LiveKind)) return;
            // Ticking/unticking only re-dims the trees; rebuilding them would jump the scroll position.
            if (e.PropertyName == nameof(AppEntry.Enabled)) UpdateTreeDimming();
            if (e.PropertyName is nameof(AppEntry.Stage) or nameof(AppEntry.NotOpenAtLastScan)) QueueRebuild();
            // Group labels use the part of the name before ':'; only rebuild if that could change a label.
            if (e.PropertyName == nameof(AppEntry.Name) && GroupsCheck.IsChecked == true && a.Name.Contains(':')) QueueRebuild();
            OnModelChanged();
        };
        a.Place.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PlaceSpec.Desktop)) QueueRebuild();
            OnModelChanged();
        };
        a.Launch.PropertyChanged += (_, _) => OnModelChanged();
        a.Match.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MatchSpec.Process) && GroupsCheck.IsChecked == true) QueueRebuild();
            OnModelChanged();
        };
        a.Place.Rect.PropertyChanged += (_, _) => OnModelChanged();
    }

    private void HookDesktop(DesktopDef d)
    {
        _desktopNames[d] = d.Name;
        d.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DesktopDef.Enabled))
            {
                UpdateTreeDimming();
                OnModelChanged();
                return;
            }
            if (e.PropertyName == nameof(DesktopDef.Name))
            {
                var old = _desktopNames.GetValueOrDefault(d);
                // Only follow names that are complete and unique, so a blank or duplicate name never
                // strips the programs' desktop or merges two desktops.
                bool usable = !string.IsNullOrWhiteSpace(d.Name) &&
                              !_cfg.Desktops.Any(o => !ReferenceEquals(o, d) && o.Name.Equals(d.Name, StringComparison.OrdinalIgnoreCase));
                if (usable)
                {
                    _desktopNames[d] = d.Name;
                    if (!string.IsNullOrEmpty(old) && old != d.Name)
                        foreach (var a in _cfg.Apps.Where(a => string.Equals(a.Place.Desktop, old, StringComparison.OrdinalIgnoreCase)))
                            a.Place.Desktop = d.Name;
                }
                else AppendLog($"Desktop name '{d.Name}' is blank or already used; its programs keep '{old}' until you pick a unique name.");
            }
            QueueRebuild();
            OnModelChanged();
        };
    }

    private void HookStage(StageDef s) => s.PropertyChanged += (_, _) => { QueueRebuild(); OnModelChanged(); };

    private void OnModelChanged()
    {
        if (_loading) return;
        SetDirty(true);
        if (!_dragging) Redraw();
        if (_selection is AppEntry) UpdatePixelPanel();
    }

    /// <summary>Rebuild the trees once, after the current burst of changes.</summary>
    private void QueueRebuild()
    {
        if (_loading || _rebuildQueued) return;
        _rebuildQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _rebuildQueued = false;
            RebuildTrees();
            ShowDetails(refreshOnly: true);
        }));
    }

    private void RefreshProfiles()
    {
        var current = ProfileCombo.SelectedItem as string;
        var items = new List<string> { AllProfiles };
        items.AddRange(_cfg.Profiles.Keys.OrderBy(k => k));
        ProfileCombo.ItemsSource = items;
        ProfileCombo.SelectedItem = current != null && items.Contains(current) ? current : AllProfiles;
    }

    private string? SelectedProfile => ProfileCombo.SelectedItem is string s && s != AllProfiles ? s : null;
    private AppEntry? SelectedApp => _selection as AppEntry;

    // ================================================================ trees

    private TreeView ActiveTree => SidebarTabs.SelectedIndex == 1 ? StageTree : DesktopTree;

    private void SidebarTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, SidebarTabs)) return; // ignore bubbling from inner controls
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => RestoreTreeSelection(bringIntoView: true)));
    }

    private void GroupsCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        RebuildTrees();
    }

    private void RebuildTrees()
    {
        // Keep each tree's scroll position, so ticking or moving a program never jumps the list.
        var desktopScroll = FindDescendant<ScrollViewer>(DesktopTree)?.VerticalOffset ?? 0;
        var stageScroll = FindDescendant<ScrollViewer>(StageTree)?.VerticalOffset ?? 0;

        _updatingUi = true;
        try
        {
            // Desktops: one folder per desktop, programs underneath.
            DesktopTree.Items.Clear();
            for (int i = 0; i < _cfg.Desktops.Count; i++)
            {
                var d = _cfg.Desktops[i];
                int num = i + 1; // copy: the tooltip lambda runs later
                var apps = _cfg.Apps.Where(a => ReferenceEquals(AppSelector.DesktopFor(_cfg, a), d) && !a.NotOpenAtLastScan).ToList();
                var folder = MakeFolder(d, "", $"{num}. {d.Name}", apps.Count, d, nameof(DesktopDef.Enabled), () => FolderTip($"Desktop {num}: {d.Name}", apps, d.Enabled));
                foreach (var a in apps) folder.Items.Add(MakeAppItem(a));
                DesktopTree.Items.Add(folder);
            }
            var loose = _cfg.Apps.Where(a => AppSelector.DesktopFor(_cfg, a) == null && !a.NotOpenAtLastScan).ToList();
            if (loose.Count > 0)
            {
                var folder = MakeFolder(Unassigned, "", "No desktop set", loose.Count, null, null, () => FolderTip("No desktop set", loose, true));
                foreach (var a in loose) folder.Items.Add(MakeAppItem(a));
                DesktopTree.Items.Add(folder);
            }
            var parked = _cfg.Apps.Where(a => a.NotOpenAtLastScan).ToList();
            if (parked.Count > 0)
            {
                var folder = MakeFolder(NotOpenFolder, "", "Not open at last scan", parked.Count, null, null,
                    () => "Programs in the layout that weren't open at the last scan. They're unticked. Drag one onto a desktop to bring it back.");
                foreach (var a in parked) folder.Items.Add(MakeAppItem(a));
                DesktopTree.Items.Add(folder);
            }

            // Stages: one folder per stage, in launch order; optionally grouped by program.
            StageTree.Items.Clear();
            bool group = GroupsCheck.IsChecked == true;
            for (int i = 0; i < _cfg.Stages.Count; i++)
            {
                int stage = i;
                var apps = _cfg.Apps.Where(a => a.Stage == stage).ToList();
                var folder = MakeFolder(_cfg.Stages[i], "", $"{i + 1}. {StageHelper.NameOf(_cfg, i)}", apps.Count, null, null,
                    () => FolderTip($"Stage {stage + 1}: {StageHelper.NameOf(_cfg, stage)} (launches {(stage == 0 ? "first" : $"after stage {stage}")})", apps, true));
                if (group)
                {
                    foreach (var g in apps.GroupBy(a => WindowMatcher.StripExe(a.Match.Process).ToLowerInvariant()))
                    {
                        var members = g.ToList();
                        if (members.Count < 2 || string.IsNullOrEmpty(g.Key)) { foreach (var a in members) folder.Items.Add(MakeAppItem(a)); continue; }
                        var sg = new StageGroup(stage, g.Key, members);
                        var gi = MakeGroupItem(sg);
                        foreach (var a in members) gi.Items.Add(MakeAppItem(a));
                        folder.Items.Add(gi);
                    }
                }
                else foreach (var a in apps) folder.Items.Add(MakeAppItem(a));
                StageTree.Items.Add(folder);
            }
        }
        finally { _updatingUi = false; }

        // A selected group is a snapshot of its members; swap it for the rebuilt one (or its stage if groups are off).
        // (Named "stale", not "sg": a pattern variable here is in scope for the whole method, and the
        // stage loop above already declares an "sg".)
        if (_selection is StageGroup stale)
            _selection = FindItem(StageTree.Items, stale)?.Tag ?? (stale.Stage < _cfg.Stages.Count ? _cfg.Stages[stale.Stage] : null);

        bool reveal = _revealAfterRebuild;
        _revealAfterRebuild = false;
        UpdateTreeDimming();
        RestoreTreeSelection(bringIntoView: reveal);
        UpdateTreeHighlight();
        UpdateCanvasTitle();

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            // Keep the scroll position, except in the active tree when a new item should be shown.
            if (!(reveal && ReferenceEquals(ActiveTree, DesktopTree))) FindDescendant<ScrollViewer>(DesktopTree)?.ScrollToVerticalOffset(desktopScroll);
            if (!(reveal && ReferenceEquals(ActiveTree, StageTree))) FindDescendant<ScrollViewer>(StageTree)?.ScrollToVerticalOffset(stageScroll);
        }));
    }

    private string FolderTip(string title, List<AppEntry> apps, bool enabled)
    {
        int open = apps.Count(a => a.LiveKind is AppStatusKind.InPlace or AppStatusKind.Moved or AppStatusKind.WrongDesktop);
        int inPlace = apps.Count(a => a.LiveKind == AppStatusKind.InPlace);
        int on = apps.Count(a => a.Enabled);
        return $"{title}\n{apps.Count} program(s): {open} open ({inPlace} in place), {apps.Count - open} not open\n" +
               $"{on} ticked, {apps.Count - on} unticked" + (enabled ? "" : "\nThis desktop is switched off, so none of its programs start.");
    }

    private string AppTip(AppEntry a)
    {
        var desk = AppSelector.DesktopFor(_cfg, a);
        var lines = new List<string>
        {
            a.Name,
            $"{(string.IsNullOrWhiteSpace(a.Match.Process) ? "(no process)" : a.Match.Process)} · {a.LiveStatus ?? "status not checked yet"}",
            $"Desktop: {(desk == null ? a.Place.Desktop ?? "(none)" : $"{_cfg.Desktops.IndexOf(desk) + 1}. {desk.Name}")} · Stage {a.Stage + 1}: {StageHelper.NameOf(_cfg, a.Stage)}",
            a.Enabled ? (AppSelector.DesktopEnabled(_cfg, a) ? "In startup" : "Ticked, but its desktop is switched off") : "Left out of startup",
        };
        if (a.Launch.WaitOnly) lines.Add("Waits for session restore (not launched itself)");
        if (a.NotOpenAtLastScan) lines.Add("Not open at the last scan");
        if (!string.IsNullOrWhiteSpace(a.Match.Title)) lines.Add($"Title pattern: {a.Match.Title}");
        return string.Join("\n", lines);
    }

    /// <summary>Header wrapper: a Border we can highlight, with a tooltip built when it opens (so it's never stale).</summary>
    private static Border MakeHeader(UIElement content, Func<string> tip)
    {
        var border = new Border { Child = content, Padding = new Thickness(5, 2, 8, 2), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), BorderBrush = Brushes.Transparent, Background = Brushes.Transparent };
        border.ToolTip = "";
        border.ToolTipOpening += (_, _) => border.ToolTip = tip();
        ToolTipService.SetInitialShowDelay(border, 350);
        return border;
    }

    private TreeViewItem MakeFolder(object tag, string glyph, string label, int count, ObservableObject? checkSource, string? checkPath, Func<string> tip)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        if (checkSource != null && checkPath != null)
        {
            var cb = new CheckBox { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0), ToolTip = "Include in startup", Focusable = false };
            cb.SetBinding(ToggleButton.IsCheckedProperty, new Binding(checkPath) { Source = checkSource, Mode = BindingMode.TwoWay });
            panel.Children.Add(cb);
        }
        panel.Children.Add(new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        panel.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(new TextBlock { Text = $"  ({count})", Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center });

        var item = new TreeViewItem { Header = MakeHeader(panel, tip), Tag = tag, IsExpanded = !_collapsed.Contains(KeyOf(tag)), AllowDrop = true };
        HookExpansion(item, tag);
        item.DragOver += Tree_DragOver;
        item.Drop += Tree_Drop;
        return item;
    }

    private TreeViewItem MakeGroupItem(StageGroup g)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        var cb = new CheckBox { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0), ToolTip = "Tick or untick every window in this group", Focusable = false };
        cb.Click += (_, _) =>
        {
            bool value = !g.Apps.All(a => a.Enabled);
            foreach (var a in g.Apps) a.Enabled = value;
            UpdateTreeDimming();
        };
        panel.Children.Add(cb);
        panel.Children.Add(new TextBlock { Text = "", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        panel.Children.Add(new TextBlock { Text = GroupLabel(g), FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(new TextBlock { Text = $"  ({g.Apps.Count} windows)", Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center });

        var item = new TreeViewItem
        {
            Header = MakeHeader(panel, () => FolderTip($"{GroupLabel(g)}: every {g.Process} window in stage {g.Stage + 1}. Drag the group to move them all.", g.Apps, true)),
            Tag = g,
            AllowDrop = true,
        };
        item.IsExpanded = _collapsed.Contains("open:" + g.Key); // groups start collapsed; remember the ones you open
        item.Expanded += (_, e) => { if (ReferenceEquals(e.OriginalSource, item)) _collapsed.Add("open:" + g.Key); };
        item.Collapsed += (_, e) => { if (ReferenceEquals(e.OriginalSource, item)) _collapsed.Remove("open:" + g.Key); };
        MakeDraggable(item, () => g);
        item.DragOver += Tree_DragOver;
        item.Drop += Tree_Drop;
        return item;
    }

    private static string GroupLabel(StageGroup g)
    {
        // "Firefox: [Research]" and "Firefox: [Email]" share "Firefox"; fall back to the process name.
        var prefixes = g.Apps.Select(a => a.Name.Split(':')[0].Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return prefixes.Count == 1 && prefixes[0].Length > 0 ? prefixes[0] : g.Process;
    }

    private TreeViewItem MakeAppItem(AppEntry a)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        var cb = new CheckBox { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0), ToolTip = "Include in startup", Focusable = false };
        cb.SetBinding(ToggleButton.IsCheckedProperty, new Binding(nameof(AppEntry.Enabled)) { Source = a, Mode = BindingMode.TwoWay });
        panel.Children.Add(cb);
        var dot = new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, Fill = new SolidColorBrush(ColorFor(a.Id)), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(dot);
        var name = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        name.SetBinding(TextBlock.TextProperty, new Binding(nameof(AppEntry.Name)) { Source = a });
        panel.Children.Add(name);
        var status = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Opacity = 0.55, Margin = new Thickness(8, 0, 0, 0), FontSize = 11 };
        status.SetBinding(TextBlock.TextProperty, new Binding(nameof(AppEntry.LiveStatus)) { Source = a });
        panel.Children.Add(status);

        var item = new TreeViewItem { Header = MakeHeader(panel, () => AppTip(a)), Tag = a, AllowDrop = true };
        MakeDraggable(item, () => a);
        item.DragOver += Tree_DragOver;
        item.Drop += Tree_Drop;
        return item;
    }

    private void HookExpansion(TreeViewItem item, object tag)
    {
        var key = KeyOf(tag);
        item.Expanded += (_, e) => { if (ReferenceEquals(e.OriginalSource, item)) _collapsed.Remove(key); };
        item.Collapsed += (_, e) => { if (ReferenceEquals(e.OriginalSource, item)) _collapsed.Add(key); };
    }

    private static object KeyOf(object tag) => tag is StageGroup g ? g.Key : tag;

    private void MakeDraggable(TreeViewItem item, Func<object> payload)
    {
        item.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (FindAncestor<CheckBox>(e.OriginalSource as DependencyObject) != null) return;
            // Only the innermost item under the mouse starts a drag.
            if (!ReferenceEquals(FindAncestor<TreeViewItem>(e.OriginalSource as DependencyObject), item)) return;
            _dragStart = e.GetPosition(this);
            _dragCandidate = item;
        };
        item.PreviewMouseMove += (_, e) =>
        {
            if (!ReferenceEquals(_dragCandidate, item) || e.LeftButton != MouseButtonState.Pressed) return;
            var p = e.GetPosition(this);
            if (Math.Abs(p.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(p.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            _dragCandidate = null;
            var data = payload();
            DragDrop.DoDragDrop(item, new DataObject(data.GetType(), data), DragDropEffects.Move);
        };
    }

    private static List<AppEntry>? DraggedApps(IDataObject data) =>
        data.GetData(typeof(AppEntry)) is AppEntry a ? new List<AppEntry> { a }
        : data.GetData(typeof(StageGroup)) is StageGroup g ? g.Apps.ToList()
        : null;

    private void Tree_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = DraggedApps(e.Data) != null ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void Tree_Drop(object sender, DragEventArgs e)
    {
        if (e.Handled || sender is not TreeViewItem target || DraggedApps(e.Data) is not { Count: > 0 } apps) return;
        e.Handled = true; // the drop also bubbles to the parent folder; only act once
        bool stageTree = ReferenceEquals(FindAncestor<TreeView>(target), StageTree);
        var label = apps.Count == 1 ? apps[0].Name : $"{apps.Count} windows";

        if (stageTree)
        {
            int stage;
            AppEntry? before = null;
            switch (target.Tag)
            {
                case StageDef s: stage = _cfg.Stages.IndexOf(s); break;
                case StageGroup g: stage = g.Stage; break;
                case AppEntry other when !apps.Contains(other): stage = other.Stage; before = other; break;
                default: return;
            }
            foreach (var a in apps)
            {
                a.Stage = stage;
                if (before != null) MoveBefore(a, before); else MoveToEndOfStage(a);
            }
            AppendLog($"{label} → stage {stage + 1} ({StageHelper.NameOf(_cfg, stage)}).");
        }
        else
        {
            foreach (var a in apps)
            {
                switch (target.Tag)
                {
                    case DesktopDef d: Unpark(a); a.Place.Desktop = d.Name; break;
                    case AppEntry other when !ReferenceEquals(other, a):
                        if (other.NotOpenAtLastScan) Park(a); else { Unpark(a); a.Place.Desktop = other.Place.Desktop; }
                        break;
                    case var t when ReferenceEquals(t, Unassigned): Unpark(a); a.Place.Desktop = null; break;
                    case var t when ReferenceEquals(t, NotOpenFolder): Park(a); break;
                    default: return;
                }
            }
            AppendLog($"{label} → {(target.Tag is DesktopDef dd ? $"desktop {dd.Name}" : ReferenceEquals(target.Tag, NotOpenFolder) ? "'Not open'" : "a new place")}.");
        }
        _selection = apps[0];
        QueueRebuild();
        ShowDetails();
    }

    private static void Park(AppEntry a) { a.NotOpenAtLastScan = true; a.Enabled = false; }
    private static void Unpark(AppEntry a) { if (!a.NotOpenAtLastScan) return; a.NotOpenAtLastScan = false; a.Enabled = true; }

    private void MoveBefore(AppEntry app, AppEntry target)
    {
        int from = _cfg.Apps.IndexOf(app), to = _cfg.Apps.IndexOf(target);
        if (from < 0 || to < 0 || from == to) return;
        _cfg.Apps.Move(from, from < to ? to - 1 : to);
    }

    private void MoveToEndOfStage(AppEntry app)
    {
        int from = _cfg.Apps.IndexOf(app);
        int last = -1;
        for (int i = 0; i < _cfg.Apps.Count; i++)
            if (i != from && _cfg.Apps[i].Stage == app.Stage) last = i;
        if (last < 0 || from < 0) return;
        _cfg.Apps.Move(from, from < last ? last : last + 1);
    }

    private void Tree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_updatingUi || sender is not TreeView tree || !ReferenceEquals(tree, ActiveTree)) return;
        if (tree.SelectedItem is not TreeViewItem item) return;
        CommitEdits();
        _selection = item.Tag;
        switch (item.Tag)
        {
            case AppEntry a when AppSelector.DesktopFor(_cfg, a) is { } d: _canvasDesktop = _cfg.Desktops.IndexOf(d); break;
            case DesktopDef d: _canvasDesktop = _cfg.Desktops.IndexOf(d); break;
        }
        ShowDetails();
        Redraw();
        UpdateTreeHighlight();
    }

    /// <summary>Select the tree item for the current selection. Scrolls only when asked (never after a rebuild).</summary>
    private void RestoreTreeSelection(bool bringIntoView)
    {
        var item = _selection == null ? null : FindItem(ActiveTree.Items, _selection);
        _updatingUi = true;
        try
        {
            if (item == null)
            {
                // Clear a stale highlight, otherwise clicking it again wouldn't raise SelectedItemChanged.
                if (ActiveTree.SelectedItem is TreeViewItem old) old.IsSelected = false;
                return;
            }
            if (bringIntoView)
                for (var p = item.Parent as TreeViewItem; p != null; p = p.Parent as TreeViewItem) p.IsExpanded = true;
            item.IsSelected = true;
            if (bringIntoView) item.BringIntoView();
        }
        finally { _updatingUi = false; }
    }

    private static bool SameTag(object? a, object? b) =>
        ReferenceEquals(a, b) || (a is StageGroup ga && b is StageGroup gb && ga.Key == gb.Key);

    private static TreeViewItem? FindItem(ItemCollection items, object tag)
    {
        foreach (var o in items)
        {
            if (o is not TreeViewItem t) continue;
            if (SameTag(t.Tag, tag)) return t;
            if (FindItem(t.Items, tag) is { } child) return child;
        }
        return null;
    }

    private static IEnumerable<TreeViewItem> AllItems(ItemCollection items)
    {
        foreach (var o in items)
        {
            if (o is not TreeViewItem t) continue;
            yield return t;
            foreach (var c in AllItems(t.Items)) yield return c;
        }
    }

    /// <summary>Highlight the selected item's row in both trees, so it stays visible even when the tree isn't focused.</summary>
    private void UpdateTreeHighlight()
    {
        foreach (var t in AllItems(DesktopTree.Items).Concat(AllItems(StageTree.Items)))
        {
            if (t.Header is not Border b) continue;
            bool sel = _selection != null && SameTag(t.Tag, _selection);
            b.Background = sel ? HighlightFill : Brushes.Transparent;
            b.BorderBrush = sel ? HighlightEdge : Brushes.Transparent;
        }
    }

    /// <summary>Fade unticked programs, switched-off desktops and update group checkboxes, without rebuilding.</summary>
    private void UpdateTreeDimming()
    {
        foreach (var t in AllItems(DesktopTree.Items).Concat(AllItems(StageTree.Items)))
        {
            switch (t.Tag)
            {
                case AppEntry a:
                    t.Opacity = a.Enabled && AppSelector.DesktopEnabled(_cfg, a) ? 1 : 0.5;
                    break;
                case DesktopDef d:
                    // Dim the folder's own header, not its children (they have their own opacity).
                    if (t.Header is Border hb) hb.Opacity = d.Enabled ? 1 : 0.55;
                    break;
                case StageGroup g:
                    if (t.Header is Border gb && gb.Child is StackPanel sp && sp.Children.OfType<CheckBox>().FirstOrDefault() is { } cb)
                        cb.IsChecked = g.Apps.All(a => a.Enabled) ? true : g.Apps.Any(a => a.Enabled) ? null : false;
                    break;
            }
        }
    }

    private static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null)
        {
            if (d is T t) return t;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            if (c is T t) return t;
            if (FindDescendant<T>(c) is { } found) return found;
        }
        return null;
    }

    // ================================================================ details panel

    private void ShowDetails(bool refreshOnly = false)
    {
        _updatingUi = true;
        try
        {
            // The selection may have been deleted.
            if (_selection is AppEntry a0 && !_cfg.Apps.Contains(a0)) _selection = null;
            if (_selection is DesktopDef d0 && !_cfg.Desktops.Contains(d0)) _selection = null;
            if (_selection is StageDef s0 && !_cfg.Stages.Contains(s0)) _selection = null;
            if (_selection is StageGroup g0 && g0.Stage >= _cfg.Stages.Count) _selection = null;

            NoSelectionText.Visibility = Visibility.Collapsed;
            DesktopPanel.Visibility = _selection is DesktopDef ? Visibility.Visible : Visibility.Collapsed;
            StagePanel.Visibility = _selection is StageDef or StageGroup ? Visibility.Visible : Visibility.Collapsed;
            AppPanel.Visibility = _selection is AppEntry ? Visibility.Visible : Visibility.Collapsed;

            switch (_selection)
            {
                case AppEntry a:
                    if (!refreshOnly || !ReferenceEquals(AppPanel.DataContext, a)) AppPanel.DataContext = a;
                    if (!StageCombo.IsDropDownOpen)
                    {
                        StageCombo.ItemsSource = _cfg.Stages.Select((s, i) => $"{i + 1}. {StageHelper.NameOf(_cfg, i)}").ToList();
                        StageCombo.SelectedIndex = a.Stage;
                    }
                    if (!DesktopCombo.IsKeyboardFocusWithin)
                    {
                        DesktopCombo.ItemsSource = _cfg.Desktops.Select(d => d.Name).ToList();
                        DesktopCombo.Text = a.Place.Desktop ?? "";
                    }
                    if (!MonitorCombo.IsKeyboardFocusWithin)
                    {
                        MonitorCombo.ItemsSource = new[] { "primary" }.Concat(MonitorChoices()).ToList();
                        MonitorCombo.Text = a.Place.Monitor;
                    }
                    UpdatePixelPanel();
                    if (!refreshOnly) UpdateLiveText(a);
                    break;

                case DesktopDef d:
                    DesktopPanel.DataContext = d;
                    int idx = _cfg.Desktops.IndexOf(d);
                    var apps = _cfg.Apps.Where(x => ReferenceEquals(AppSelector.DesktopFor(_cfg, x), d)).ToList();
                    var winName = _desktops?.List().ElementAtOrDefault(idx)?.Name;
                    DesktopInfoText.Text = $"Windows desktop {idx + 1}" +
                        (winName == null ? " (doesn't exist yet; 'Create missing desktops' or the next run creates it)" : winName == d.Name ? "" : $" (currently called '{winName}' in Windows)") +
                        $"\n{apps.Count} program(s), {apps.Count(x => x.Enabled)} ticked." +
                        (d.Enabled ? "" : "\nThis desktop is switched off, so none of its programs start.");
                    UpdateMonitorList();
                    break;

                case StageDef s:
                    ShowStage(_cfg.Stages.IndexOf(s), null);
                    break;

                case StageGroup g:
                    ShowStage(g.Stage, g);
                    break;

                default:
                    NoSelectionText.Visibility = Visibility.Visible;
                    break;
            }
        }
        finally { _updatingUi = false; }
    }

    private void ShowStage(int si, StageGroup? g)
    {
        if (si < 0 || si >= _cfg.Stages.Count) return;
        StagePanel.DataContext = _cfg.Stages[si];
        var inStage = _cfg.Apps.Where(x => x.Stage == si).ToList();
        StageInfoText.Text = $"Launches {(si == 0 ? "first" : $"after stage {si}")}." +
            (g != null ? $"\nGroup '{GroupLabel(g)}': {g.Apps.Count} windows of {g.Process}. Drag the group onto another stage to move them all." : "") +
            (inStage.Count == 0 ? "\nNo programs yet: drag some here." :
                "\nIn order: " + string.Join(", ", inStage.Select(x => x.Enabled ? x.Name : x.Name + " (off)")));
    }

    private void UpdateMonitorList()
    {
        MonitorListText.Text = string.Join("\n\n", _monitors.Select(m =>
            $"{m.Index}. {m.Key}{(m.IsPrimary ? "  (primary)" : "")}\n" +
            $"   {m.Bounds.Width}×{m.Bounds.Height} px at ({m.Bounds.Left}, {m.Bounds.Top}), scale {m.ScalePercent}%\n" +
            $"   usable {m.WorkArea.Width}×{m.WorkArea.Height} at ({m.WorkArea.Left}, {m.WorkArea.Top})"));
    }

    private static RECT TargetRect(AppEntry a, MonitorInfo mon) =>
        a.Place.State == TargetState.Maximized ? mon.WorkArea : WindowPlacer.ToPixels(a.Place.Rect, mon);

    /// <summary>Pixel fields and the four corners for the selected program.</summary>
    private void UpdatePixelPanel(bool force = false)
    {
        if (_selection is not AppEntry a || _monitors.Count == 0) return;
        var mon = MonitorFor(a, out bool missing);
        var r = TargetRect(a, mon);

        void SetBox(TextBox tb, int v) { if (force || !tb.IsKeyboardFocusWithin) tb.Text = v.ToString(CultureInfo.InvariantCulture); }
        SetBox(PxLeft, r.Left); SetBox(PxTop, r.Top); SetBox(PxWidth, r.Width); SetBox(PxHeight, r.Height);

        int ml = mon.Bounds.Left, mt = mon.Bounds.Top;
        CornerTL.Text = $"{r.Left}, {r.Top}";
        CornerTR.Text = $"{r.Right}, {r.Top}";
        CornerBL.Text = $"{r.Left}, {r.Bottom}";
        CornerBR.Text = $"{r.Right}, {r.Bottom}";
        CornerTLm.Text = $"{r.Left - ml}, {r.Top - mt}";
        CornerTRm.Text = $"{r.Right - ml}, {r.Top - mt}";
        CornerBLm.Text = $"{r.Left - ml}, {r.Bottom - mt}";
        CornerBRm.Text = $"{r.Right - ml}, {r.Bottom - mt}";

        AppMonitorText.Text =
            $"On {mon.Key}: {mon.Bounds.Width}×{mon.Bounds.Height} px at ({mon.Bounds.Left}, {mon.Bounds.Top}), scale {mon.ScalePercent}%, " +
            $"usable area {mon.WorkArea.Width}×{mon.WorkArea.Height}." +
            (a.Place.State == TargetState.Maximized ? " Maximized, so it fills the usable area." : "") +
            (missing ? $"\nMonitor '{a.Place.Monitor}' isn't connected; showing the primary instead." : "");

        AppDesktopOffText.Visibility = AppSelector.DesktopEnabled(_cfg, a) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateLiveText(AppEntry a)
    {
        try
        {
            var w = WindowEnumerator.GetTopLevelWindows().FirstOrDefault(x => WindowMatcher.IsMatch(a.Match, x));
            if (w == null) { LiveText.Text = "Not open right now."; return; }
            var di = _desktops?.IndexOfWindow(w.Handle);
            var b = w.Bounds;
            LiveText.Text = $"Open now: ({b.Left}, {b.Top}) to ({b.Right}, {b.Bottom}), {b.Width}×{b.Height} px" +
                            (di is int d ? $", desktop {d + 1}" : "") + (w.IsMaximized ? ", maximized" : w.IsMinimized ? ", minimized" : "");
        }
        catch { LiveText.Text = ""; }
    }

    private void StageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi || SelectedApp is not { } a || StageCombo.SelectedIndex < 0 || StageCombo.SelectedIndex == a.Stage) return;
        a.Stage = StageCombo.SelectedIndex;
        MoveToEndOfStage(a);
    }

    private void DesktopCombo_Commit(object sender, EventArgs e) => CommitCombo(DesktopCombo);
    private void MonitorCombo_Commit(object sender, EventArgs e) => CommitCombo(MonitorCombo);

    private void CommitCombo(ComboBox combo)
    {
        if (_updatingUi || SelectedApp is not { } a) return;
        if (ReferenceEquals(combo, DesktopCombo))
        {
            var v = string.IsNullOrWhiteSpace(DesktopCombo.Text) ? null : DesktopCombo.Text.Trim();
            if (!string.Equals(v, a.Place.Desktop, StringComparison.Ordinal)) { Unpark(a); a.Place.Desktop = v; }
        }
        else if (ReferenceEquals(combo, MonitorCombo))
        {
            var v = string.IsNullOrWhiteSpace(MonitorCombo.Text) ? "primary" : MonitorCombo.Text.Trim();
            if (!string.Equals(v, a.Place.Monitor, StringComparison.Ordinal)) a.Place.Monitor = v;
        }
    }

    private void Px_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { CommitPx(); e.Handled = true; }
        else if (e.Key == Key.Escape) { UpdatePixelPanel(force: true); e.Handled = true; }
    }

    private void Px_LostFocus(object sender, RoutedEventArgs e) => CommitPx();

    /// <summary>Typed pixel values back to monitor + percentages (the monitor follows the window's centre).</summary>
    private void CommitPx()
    {
        if (_updatingUi || SelectedApp is not { } a) return;
        static bool P(TextBox t, out int v) => int.TryParse(t.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v);
        if (!P(PxLeft, out var l) || !P(PxTop, out var t) || !P(PxWidth, out var w) || !P(PxHeight, out var h) || w < 40 || h < 40)
        {
            UpdatePixelPanel(force: true);
            return;
        }
        var current = TargetRect(a, MonitorFor(a, out _));
        if (current.Left == l && current.Top == t && current.Width == w && current.Height == h) return;

        var rect = RECT.FromXYWH(l, t, w, h);
        var mon = Monitors.ForRect(rect, a.Place.Monitor, _monitors);
        var pct = WindowPlacer.ToPercent(rect, mon);
        a.Place.Monitor = Monitors.SpecFor(mon, a.Place.Monitor);
        a.Place.Rect.X = pct.X; a.Place.Rect.Y = pct.Y; a.Place.Rect.W = pct.W; a.Place.Rect.H = pct.H;
        a.Place.State = TargetState.Normal;
        MonitorCombo.Text = a.Place.Monitor;
    }

    private void Preset_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedApp is not { } a || sender is not Button { Tag: string tag }) return;
        var v = tag.Split(',').Select(s => double.Parse(s, CultureInfo.InvariantCulture)).ToArray();
        a.Place.Rect.X = v[0]; a.Place.Rect.Y = v[1]; a.Place.Rect.W = v[2]; a.Place.Rect.H = v[3];
        a.Place.State = TargetState.Normal;
    }

    /// <summary>Stretch the selected program over every monitor.</summary>
    private void AllMonitors_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedApp is not { } a) return;
        a.Place.Monitor = Monitors.AllKey;
        a.Place.Rect.X = 0; a.Place.Rect.Y = 0; a.Place.Rect.W = 100; a.Place.Rect.H = 100;
        a.Place.State = TargetState.Normal;
        MonitorCombo.Text = a.Place.Monitor;
    }

    private void BrowseCommand_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedApp is not { } a) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Programs (*.exe;*.cmd;*.bat;*.lnk)|*.exe;*.cmd;*.bat;*.lnk|All files (*.*)|*.*",
            Title = $"Program for {a.Name}",
        };
        if (dlg.ShowDialog(this) != true) return;
        a.Launch.Command = LayoutEngine.Shorten(dlg.FileName);
        if (string.IsNullOrWhiteSpace(a.Match.Process) && dlg.FileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            a.Match.Process = System.IO.Path.GetFileNameWithoutExtension(dlg.FileName);
    }

    private void PickWindow_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedApp is not { } a) return;
        var dlg = new PickWindowDialog(WindowEnumerator.GetTopLevelWindows()) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.Selected is not { } w) return;

        a.Match.Process = w.ProcessName;
        a.Match.Title = string.IsNullOrWhiteSpace(w.Title) ? null : LayoutEngine.TitlePattern(w.Title);
        if (string.IsNullOrWhiteSpace(a.Launch.Command))
        {
            string? file = null;
            try
            {
                using var p = System.Diagnostics.Process.GetProcessById((int)w.ProcessId);
                file = p.MainModule?.FileName;
            }
            catch { /* elevated or protected process */ }
            if (PackagedApp.LaunchFor(w.ProcessId, file) is { } packaged)
            {
                // Store (MSIX) apps such as Claude can't be started from their exe.
                a.Launch.Command = packaged.Command;
                a.Launch.Arguments = packaged.Arguments;
            }
            else if (!string.IsNullOrEmpty(file)) a.Launch.Command = LayoutEngine.Shorten(file);
        }
        if (a.Name is "" or "New program") a.Name = string.IsNullOrWhiteSpace(w.Title) ? w.ProcessName : w.Title;
        AppendLog($"{a.Name}: matching process '{w.ProcessName}', title {a.Match.Title ?? "(any)"}.");
        if (dlg.CapturePosition) CaptureApps(new[] { a }, w.Handle);
    }

    private void TestMatch_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedApp is not { } a) return;
        var hits = WindowEnumerator.GetTopLevelWindows().Where(w => WindowMatcher.IsMatch(a.Match, w)).ToList();
        AppendLog($"{a.Name}: {hits.Count} matching window(s){(hits.Count > 0 ? ":" : ". Check the process name and title pattern.")}");
        foreach (var w in hits) AppendLog($"    {w}");
        SetStatus($"{a.Name}: {hits.Count} match(es)");
        UpdateLiveText(a);
    }

    // ================================================================ programs, desktops, stages

    private DesktopDef? CurrentDesktop =>
        _selection as DesktopDef
        ?? (SelectedApp is { } a ? AppSelector.DesktopFor(_cfg, a) : null)
        ?? _cfg.Desktops.ElementAtOrDefault(_canvasDesktop);

    private int CurrentStage =>
        _selection is StageDef s ? _cfg.Stages.IndexOf(s) : _selection is StageGroup g ? g.Stage : SelectedApp?.Stage ?? 0;

    private void AddApp_Click(object sender, RoutedEventArgs e)
    {
        CommitEdits();
        var app = new AppEntry
        {
            Id = UniqueId("program"),
            Name = "New program",
            Stage = Math.Max(0, CurrentStage),
            Place = { Desktop = CurrentDesktop?.Name, Monitor = "primary", Rect = { X = 25, Y = 25, W = 50, H = 50 } },
        };
        _cfg.Apps.Add(app);
        MoveToEndOfStage(app);
        Select(app);
        AppendLog("Added a program. Fill in its command, or use 'Pick from open windows…' to copy one that's open.");
    }

    private void DuplicateApp_Click(object sender, RoutedEventArgs e)
    {
        CommitEdits();
        if (SelectedApp is not { } src) return;
        var copy = src.Clone();
        copy.Id = UniqueId(src.Id);
        copy.Name = src.Name + " (copy)";
        _cfg.Apps.Insert(_cfg.Apps.IndexOf(src) + 1, copy);
        Select(copy);
    }

    private void RemoveApp_Click(object sender, RoutedEventArgs e)
    {
        CommitEdits();
        if (SelectedApp is not { } a) return;
        if (MessageBox.Show(this, $"Remove '{a.Name}' from the layout? (To just leave it out of startup, untick it instead.)",
                "Remove program", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        var desk = AppSelector.DesktopFor(_cfg, a);
        _cfg.Apps.Remove(a);
        foreach (var list in _cfg.Profiles.Values) list.RemoveAll(id => id.Equals(a.Id, StringComparison.OrdinalIgnoreCase));
        Select((object?)desk ?? _cfg.Desktops.FirstOrDefault());
    }

    private void AddDesktop_Click(object sender, RoutedEventArgs e)
    {
        int n = _cfg.Desktops.Count + 1;
        var name = $"Desktop {n}";
        while (_cfg.Desktops.Any(d => d.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) name = $"Desktop {++n}";
        var desk = new DesktopDef { Name = name };
        _cfg.Desktops.Add(desk);
        Select(desk);
        DesktopNameBox.Focus();
        DesktopNameBox.SelectAll();
    }

    private void RemoveDesktop_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentDesktop is not { } d) return;
        if (_cfg.Desktops.Count <= 1) { MessageBox.Show(this, "Keep at least one desktop.", "Remove desktop"); return; }
        var users = _cfg.Apps.Where(a => ReferenceEquals(AppSelector.DesktopFor(_cfg, a), d)).ToList();
        var msg = $"Remove desktop '{d.Name}' from the layout? (This doesn't close it in Windows.)" +
                  (users.Count == 0 ? "" : $"\n\nIts {users.Count} program(s) will move to 'No desktop set'. To leave them out of startup instead, untick the desktop.");
        if (MessageBox.Show(this, msg, "Remove desktop", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        foreach (var a in users) a.Place.Desktop = null;
        // Programs that refer to later desktops by number would shift; convert those to names first.
        foreach (var a in _cfg.Apps)
            if (int.TryParse(a.Place.Desktop, out var num) && num >= 1 && num <= _cfg.Desktops.Count)
                a.Place.Desktop = _cfg.Desktops[num - 1].Name;
        _cfg.Desktops.Remove(d);
        _desktopNames.Remove(d);
        _canvasDesktop = Math.Min(_canvasDesktop, _cfg.Desktops.Count - 1);
        Select(_cfg.Desktops.FirstOrDefault());
    }

    private void CreateDesktops_Click(object sender, RoutedEventArgs e)
    {
        if (_desktops == null) return;
        int before = _desktops.List().Count;
        _desktops.Ensure(_cfg);
        int after = _desktops.List().Count;
        SetStatus(after > before ? $"Created {after - before} desktop(s); Windows now has {after}." :
                  $"Windows already has {after} desktop(s); the layout needs {_cfg.Desktops.Count}. Names were updated.");
        ShowDetails();
    }

    private void SwitchToDesktop_Click(object sender, RoutedEventArgs e)
    {
        if (_selection is not DesktopDef d || _desktops == null) return;
        int i = _cfg.Desktops.IndexOf(d);
        if (i >= _desktops.List().Count) _desktops.Ensure(_cfg); // create it first if it doesn't exist yet
        if (!_desktops.SwitchTo(i)) AppendLog($"Couldn't switch to desktop {i + 1} (backend: {_desktops.BackendName}).");
    }

    private void AddStage_Click(object sender, RoutedEventArgs e)
    {
        var s = new StageDef { Name = $"Stage {_cfg.Stages.Count + 1}" };
        _cfg.Stages.Add(s);
        SidebarTabs.SelectedIndex = 1;
        Select(s);
        StageNameBox.Focus();
        StageNameBox.SelectAll();
    }

    private void RemoveStage_Click(object sender, RoutedEventArgs e)
    {
        int i = CurrentStage;
        if (i < 0 || i >= _cfg.Stages.Count) return;
        if (_cfg.Stages.Count <= 1) { MessageBox.Show(this, "Keep at least one stage.", "Remove stage"); return; }
        var target = i > 0 ? i - 1 : 0;
        var n = _cfg.Apps.Count(a => a.Stage == i);
        if (MessageBox.Show(this, $"Remove stage '{StageHelper.NameOf(_cfg, i)}'?" +
                (n == 0 ? "" : $" Its {n} program(s) move to '{StageHelper.NameOf(_cfg, i > 0 ? i - 1 : 1)}'."),
                "Remove stage", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        foreach (var a in _cfg.Apps)
            if (a.Stage == i) a.Stage = target;
            else if (a.Stage > i) a.Stage--;
        _cfg.Stages.RemoveAt(i);
        Select(_cfg.Stages[Math.Min(target, _cfg.Stages.Count - 1)]);
    }

    private void StageUp_Click(object sender, RoutedEventArgs e) => MoveStage(-1);
    private void StageDown_Click(object sender, RoutedEventArgs e) => MoveStage(+1);

    private void MoveStage(int delta)
    {
        int i = CurrentStage, j = i + delta;
        if (i < 0 || j < 0 || i >= _cfg.Stages.Count || j >= _cfg.Stages.Count) return;
        foreach (var a in _cfg.Apps)
            if (a.Stage == i) a.Stage = j;
            else if (a.Stage == j) a.Stage = i;
        var keep = _selection is StageGroup ? _cfg.Stages[i] : _selection;
        _cfg.Stages.Move(i, j);
        Select(keep);
    }

    private void AppUp_Click(object sender, RoutedEventArgs e) => MoveAppInStage(-1);
    private void AppDown_Click(object sender, RoutedEventArgs e) => MoveAppInStage(+1);

    /// <summary>Swap a program with its neighbour in the same stage (launch order within the stage).</summary>
    private void MoveAppInStage(int delta)
    {
        CommitEdits();
        if (SelectedApp is not { } a) return;
        int i = _cfg.Apps.IndexOf(a);
        int j = i + delta;
        while (j >= 0 && j < _cfg.Apps.Count && _cfg.Apps[j].Stage != a.Stage) j += delta;
        if (j < 0 || j >= _cfg.Apps.Count) return;
        _cfg.Apps.Move(i, j);
        Select(a);
    }

    /// <summary>Select something programmatically and show it in the tree.</summary>
    private void Select(object? tag)
    {
        _selection = tag;
        if (tag is AppEntry a && AppSelector.DesktopFor(_cfg, a) is { } d) _canvasDesktop = _cfg.Desktops.IndexOf(d);
        else if (tag is DesktopDef dd) _canvasDesktop = _cfg.Desktops.IndexOf(dd);
        if (_rebuildQueued) _revealAfterRebuild = true; // the queued rebuild selects and reveals it
        else RestoreTreeSelection(bringIntoView: true);
        ShowDetails();
        Redraw();
        UpdateTreeHighlight();
    }

    private string UniqueId(string stem)
    {
        stem = Regex.Replace(stem, @"-\d+$", "");
        if (!_cfg.Apps.Any(a => a.Id.Equals(stem, StringComparison.OrdinalIgnoreCase))) return stem;
        for (int n = 2; ; n++)
        {
            var id = $"{stem}-{n}";
            if (!_cfg.Apps.Any(a => a.Id.Equals(id, StringComparison.OrdinalIgnoreCase))) return id;
        }
    }

    // ================================================================ canvas

    private void LayoutCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => Redraw();

    private double CX(double px) => _offX + px * _scale;
    private double CY(double py) => _offY + py * _scale;

    private void UpdateCanvasTitle()
    {
        var d = _cfg.Desktops.ElementAtOrDefault(_canvasDesktop);
        if (d == null) { CanvasTitle.Text = ""; return; }
        int n = _cfg.Apps.Count(a => ReferenceEquals(AppSelector.DesktopFor(_cfg, a), d));
        CanvasTitle.Text = $"Desktop {_canvasDesktop + 1}: {d.Name}  ·  {n} program(s)" + (d.Enabled ? "" : "  ·  left out of startup");
    }

    private void Redraw()
    {
        var c = LayoutCanvas;
        c.Children.Clear();
        _boxes.Clear();
        _handles.Clear();
        _targetFrames.Clear();
        UpdateCanvasTitle();
        if (_monitors.Count == 0 || c.ActualWidth < 50 || c.ActualHeight < 50) return;

        int minX = _monitors.Min(m => m.Bounds.Left), minY = _monitors.Min(m => m.Bounds.Top);
        int maxX = _monitors.Max(m => m.Bounds.Right), maxY = _monitors.Max(m => m.Bounds.Bottom);
        const double pad = 18;
        double availW = c.ActualWidth - 2 * pad, availH = c.ActualHeight - 2 * pad;
        _scale = Math.Min(availW / Math.Max(1, maxX - minX), availH / Math.Max(1, maxY - minY));
        _offX = pad + (availW - (maxX - minX) * _scale) / 2 - minX * _scale;
        _offY = pad + (availH - (maxY - minY) * _scale) / 2 - minY * _scale;

        foreach (var m in _monitors)
        {
            AddRect(m.Bounds, Color.FromRgb(0x24, 0x24, 0x2A), Color.FromRgb(0x70, 0x70, 0x78), 1);
            AddRect(m.WorkArea, Color.FromRgb(0x30, 0x30, 0x38), Colors.Transparent, 0);
            var label = new TextBlock
            {
                Text = $"{m.Index}  {m.Key}  {m.Bounds.Width}×{m.Bounds.Height}  {m.ScalePercent}%{(m.IsPrimary ? "  (primary)" : "")}",
                Foreground = new SolidColorBrush(Color.FromRgb(0xA8, 0xA8, 0xB0)),
                FontSize = 11,
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(label, CX(m.Bounds.Left) + 4);
            Canvas.SetTop(label, CY(m.Bounds.Bottom) - 16);
            c.Children.Add(label);
            AddTargetFrame(m);
        }

        foreach (var app in _cfg.Apps)
            if (IsOnDesktop(app, _canvasDesktop)) DrawApp(app);

        UpdateHighlight();
        UpdateTargetFrame();
    }

    /// <summary>Clicking a monitor's background makes it the one the Arrange buttons use; clicking outside them picks all.</summary>
    private void LayoutCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_scale <= 0) return;
        var p = e.GetPosition(LayoutCanvas);
        int x = (int)Math.Floor((p.X - _offX) / _scale), y = (int)Math.Floor((p.Y - _offY) / _scale);
        SetArrangeTarget(_monitors.FirstOrDefault(m => m.Bounds.Contains(x, y)) ?? Monitors.Combined(_monitors));
    }

    /// <summary>An outline just outside the monitor, above its windows, so a maximized window can't hide it.</summary>
    private void AddTargetFrame(MonitorInfo m)
    {
        const double gap = 3;
        var frame = new Rectangle
        {
            Width = m.Bounds.Width * _scale + 2 * gap,
            Height = m.Bounds.Height * _scale + 2 * gap,
            Stroke = new SolidColorBrush(Color.FromRgb(0xFF, 0x7A, 0x1A)),
            StrokeThickness = gap,
            RadiusX = 9, RadiusY = 9,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };
        Canvas.SetLeft(frame, CX(m.Bounds.Left) - gap);
        Canvas.SetTop(frame, CY(m.Bounds.Top) - gap);
        Panel.SetZIndex(frame, 150);
        LayoutCanvas.Children.Add(frame);
        _targetFrames[m.Key] = frame;
    }

    private void AddRect(RECT r, Color fill, Color stroke, double thickness)
    {
        var rect = new Rectangle
        {
            Width = Math.Max(1, r.Width * _scale),
            Height = Math.Max(1, r.Height * _scale),
            Fill = new SolidColorBrush(fill),
            Stroke = new SolidColorBrush(stroke),
            StrokeThickness = thickness,
            RadiusX = 6, RadiusY = 6,
            IsHitTestVisible = false,
        };
        Canvas.SetLeft(rect, CX(r.Left));
        Canvas.SetTop(rect, CY(r.Top));
        LayoutCanvas.Children.Add(rect);
    }

    private bool IsOnDesktop(AppEntry app, int deskIndex)
    {
        var d = AppSelector.DesktopFor(_cfg, app);
        return d == null || _cfg.Desktops.IndexOf(d) == deskIndex; // no / unknown desktop: show everywhere
    }

    private MonitorInfo MonitorFor(AppEntry app, out bool missing)
    {
        var m = Monitors.Resolve(app.Place.Monitor, _monitors);
        missing = m == null;
        return m ?? Monitors.Primary(_monitors);
    }

    private void DrawApp(AppEntry app)
    {
        var mon = MonitorFor(app, out bool missing);
        var px = TargetRect(app, mon);
        var color = ColorFor(app.Id);
        bool on = app.Enabled && AppSelector.DesktopEnabled(_cfg, app);

        var label = app.Name + (on ? "" : "  (off)") + $"\nstage {app.Stage + 1}: {StageHelper.NameOf(_cfg, app.Stage)}";
        if (app.Place.State != TargetState.Normal) label += $" · {app.Place.State.ToString().ToLowerInvariant()}";
        if (AppSelector.DesktopFor(_cfg, app) == null) label += "\n(no desktop set)";
        if (missing) label += $"\nmonitor '{app.Place.Monitor}' not connected";

        var box = new Thumb
        {
            Template = (ControlTemplate)FindResource("AppBoxTemplate"),
            Width = Math.Max(10, px.Width * _scale),
            Height = Math.Max(10, px.Height * _scale),
            Background = new SolidColorBrush(Color.FromArgb(on ? (byte)215 : (byte)60, color.R, color.G, color.B)),
            BorderBrush = new SolidColorBrush(Lighten(color, 0.35)),
            BorderThickness = new Thickness(1),
            Tag = label,
            Cursor = Cursors.SizeAll,
            ToolTip = $"{app.Name}\n{app.Place.Rect} of {mon.Key}\n({px.Left}, {px.Top}) to ({px.Right}, {px.Bottom}), {px.Width}×{px.Height} px",
        };
        Canvas.SetLeft(box, CX(px.Left));
        Canvas.SetTop(box, CY(px.Top));
        Panel.SetZIndex(box, 10);

        // A Thumb raises DragStarted/DragCompleted on a plain click too, so only commit if it actually moved.
        bool moved = false;
        box.PreviewMouseLeftButtonDown += (_, _) => { SelectFromCanvas(app); SetArrangeTarget(MonitorFor(app, out _)); };
        box.DragStarted += (_, _) => { _dragging = true; moved = false; };
        box.DragDelta += (_, e) =>
        {
            if (e.HorizontalChange == 0 && e.VerticalChange == 0) return;
            moved = true;
            Canvas.SetLeft(box, Canvas.GetLeft(box) + e.HorizontalChange);
            Canvas.SetTop(box, Canvas.GetTop(box) + e.VerticalChange);
            PositionHandles(box);
        };
        box.DragCompleted += (_, e) =>
        {
            if (moved && !e.Canceled) CommitBox(app, box);
            else { _dragging = false; Redraw(); }
            moved = false;
        };

        LayoutCanvas.Children.Add(box);
        _boxes[app] = box;
    }

    // Eight resize handles on the selected box: corners resize two edges, sides resize one.
    private static readonly (string Kind, Cursor Cursor)[] HandleKinds =
    {
        ("tl", Cursors.SizeNWSE), ("t", Cursors.SizeNS), ("tr", Cursors.SizeNESW), ("r", Cursors.SizeWE),
        ("br", Cursors.SizeNWSE), ("b", Cursors.SizeNS), ("bl", Cursors.SizeNESW), ("l", Cursors.SizeWE),
    };

    private void AttachHandles()
    {
        foreach (var h in _handles) LayoutCanvas.Children.Remove(h);
        _handles.Clear();
        if (_selection is not AppEntry app || !_boxes.TryGetValue(app, out var box)) return;

        foreach (var (kind, cursor) in HandleKinds)
        {
            var h = new Thumb
            {
                Template = (ControlTemplate)FindResource("HandleTemplate"),
                Width = 10, Height = 10, Cursor = cursor, Tag = kind,
                ToolTip = kind.Length == 2 ? "Drag to resize this corner" : "Drag to move this edge",
            };
            Panel.SetZIndex(h, 200);
            bool moved = false;
            h.DragStarted += (_, _) => { _dragging = true; moved = false; };
            h.DragDelta += (_, e) =>
            {
                if (e.HorizontalChange == 0 && e.VerticalChange == 0) return;
                moved = true;
                ResizeBox(box, kind, e.HorizontalChange, e.VerticalChange);
                PositionHandles(box);
            };
            h.DragCompleted += (_, e) =>
            {
                if (moved && !e.Canceled) CommitBox(app, box);
                else { _dragging = false; Redraw(); }
                moved = false;
            };
            _handles.Add(h);
            LayoutCanvas.Children.Add(h);
        }
        PositionHandles(box);
    }

    private static void ResizeBox(Thumb box, string kind, double dx, double dy)
    {
        const double min = 14;
        double l = Canvas.GetLeft(box), t = Canvas.GetTop(box), w = box.Width, h = box.Height;
        if (kind is "tl" or "l" or "bl")
        {
            double nw = Math.Max(min, w - dx);
            l += w - nw; w = nw;
        }
        if (kind is "tr" or "r" or "br") w = Math.Max(min, w + dx);
        if (kind is "tl" or "t" or "tr")
        {
            double nh = Math.Max(min, h - dy);
            t += h - nh; h = nh;
        }
        if (kind is "bl" or "b" or "br") h = Math.Max(min, h + dy);
        Canvas.SetLeft(box, l); Canvas.SetTop(box, t);
        box.Width = w; box.Height = h;
    }

    private void PositionHandles(Thumb box)
    {
        if (_handles.Count == 0 || _selection is not AppEntry app || !_boxes.TryGetValue(app, out var selBox) || !ReferenceEquals(selBox, box)) return;
        double l = Canvas.GetLeft(box), t = Canvas.GetTop(box), w = box.Width, h = box.Height;
        foreach (var hd in _handles)
        {
            var kind = (string)hd.Tag;
            double x = kind.Contains('l') ? l : kind.Contains('r') ? l + w : l + w / 2;
            double y = kind.Contains('t') ? t : kind.Contains('b') ? t + h : t + h / 2;
            Canvas.SetLeft(hd, x - hd.Width / 2);
            Canvas.SetTop(hd, y - hd.Height / 2);
        }
    }

    /// <summary>Select a program from its box without redrawing (which would destroy the box being dragged).</summary>
    private void SelectFromCanvas(AppEntry app)
    {
        if (ReferenceEquals(_selection, app)) return;
        // Commit without redrawing: a redraw now would destroy the box that's about to capture the mouse.
        bool was = _dragging;
        _dragging = true;
        try { CommitEdits(); } finally { _dragging = was; }
        // Thumbs don't take focus; clear it so a focused field can't later write the old program's value into this one.
        Keyboard.ClearFocus();
        FocusManager.SetFocusedElement(this, null);
        _selection = app;
        RestoreTreeSelection(bringIntoView: true);
        ShowDetails();
        UpdateHighlight();
        UpdateTreeHighlight();
    }

    /// <summary>Turn the box's canvas position back into monitor + percentages.</summary>
    private void CommitBox(AppEntry app, Thumb box)
    {
        try
        {
            double l = (Canvas.GetLeft(box) - _offX) / _scale, t = (Canvas.GetTop(box) - _offY) / _scale;
            double w = box.Width / _scale, h = box.Height / _scale;
            var rect = RECT.FromXYWH((int)Math.Round(l), (int)Math.Round(t), (int)Math.Round(w), (int)Math.Round(h));
            var mon = Monitors.ForRect(rect, app.Place.Monitor, _monitors);
            var pct = WindowPlacer.ToPercent(rect, mon);

            bool snap = !Keyboard.IsKeyDown(Key.LeftShift) && !Keyboard.IsKeyDown(Key.RightShift);
            static double Snap(double v) => Math.Round(v * 2, MidpointRounding.AwayFromZero) / 2;
            if (snap) { pct.X = Snap(pct.X); pct.Y = Snap(pct.Y); pct.W = Snap(pct.W); pct.H = Snap(pct.H); }

            app.Place.Monitor = Monitors.SpecFor(mon, app.Place.Monitor);
            app.Place.Rect.X = pct.X;
            app.Place.Rect.Y = pct.Y;
            app.Place.Rect.W = Math.Max(1, pct.W);
            app.Place.Rect.H = Math.Max(1, pct.H);
            if (app.Place.State == TargetState.Maximized) app.Place.State = TargetState.Normal; // dragging means you want a size
            SetArrangeTarget(mon); // follow the program to the monitor it was dropped on
        }
        finally
        {
            _dragging = false;
            Redraw();
            ShowDetails(refreshOnly: true);
        }
    }

    private void UpdateHighlight()
    {
        foreach (var (app, box) in _boxes)
        {
            bool sel = ReferenceEquals(app, _selection);
            box.BorderBrush = sel ? Brushes.White : new SolidColorBrush(Lighten(ColorFor(app.Id), 0.35));
            box.BorderThickness = new Thickness(sel ? 3 : 1);
            Panel.SetZIndex(box, sel ? 100 : 10);
        }
        AttachHandles();
    }

    private static Color ColorFor(string id)
    {
        uint hash = 0x811C9DC5; // FNV-1a offset basis
        foreach (var ch in id ?? "") hash = (hash ^ ch) * 0x01000193; // FNV-1a prime
        return Jewels[hash % (uint)Jewels.Length];
    }

    private static Color Lighten(Color c, double amount) => Color.FromRgb(
        (byte)(c.R + (255 - c.R) * amount), (byte)(c.G + (255 - c.G) * amount), (byte)(c.B + (255 - c.B) * amount));

    // ================================================================ actions

    private void Scan_Click(object sender, RoutedEventArgs e)
    {
        CommitEdits();
        // Dry run first, to show what the scan would find.
        var preview = new LayoutEngine(_cfg, new Log(null, false, false), _desktops).ImportOpenWindows(dryRun: true);
        int desktops = _desktops?.List().Count ?? 1;
        int found = preview.Added.Count + (_cfg.Apps.Count - preview.NotOpen.Count);
        var dlg = new ScanOptionsDialog(desktops, found, preview.Added.Count, preview.NotOpen) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        var r = new LayoutEngine(_cfg, _log, _desktops).ImportOpenWindows(dryRun: false, dlg.Policy);
        StageHelper.Normalize(_cfg);
        SetStatus($"Scan: {r.DesktopsAdded} desktop(s) added, {r.Updated.Count} updated, {r.Added.Count} new" +
                  (r.Removed > 0 ? $", {r.Removed} removed" : r.MovedToNotOpen > 0 ? $", {r.MovedToNotOpen} moved to 'Not open'" : ""));
        RebuildTrees();
        RefreshStatus(quiet: true);
        Select(r.Added.Count > 0 ? r.Added[0] : _cfg.Desktops.FirstOrDefault());
    }

    private void CaptureSelected_Click(object sender, RoutedEventArgs e)
    {
        var list = _selection is AppEntry a ? new List<AppEntry> { a } : AppsInSelectedFolder();
        if (list.Count == 0) { SetStatus("Select a program (or a desktop/stage folder) to capture."); return; }
        CaptureApps(list);
    }

    private void CaptureApps(IEnumerable<AppEntry> apps, IntPtr? preferHandle = null)
    {
        CommitEdits();
        var ids = new HashSet<string>(apps.Select(a => a.Id), StringComparer.OrdinalIgnoreCase);
        var engine = new LayoutEngine(_cfg, _log, _desktops);
        var changes = engine.Capture(new RunOptions { Only = ids, PreferHandle = preferHandle });
        SetStatus(changes.Count == 0 ? "Capture: nothing changed" : $"Captured {changes.Count} program(s); click Save to keep it");
        Select(_selection);
        RefreshStatus(quiet: true);
    }

    private void Preview_Click(object sender, RoutedEventArgs e)
    {
        var apps = _cfg.Apps.Where(a => a.Enabled && AppSelector.DesktopEnabled(_cfg, a) && IsOnDesktop(a, _canvasDesktop)).ToList();
        ShowOverlays(apps);
        SetStatus($"Showing {apps.Count} outline(s) for desktop {_canvasDesktop + 1}. Click one to close.");
    }

    private void FlashSelected_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedApp is { } a) ShowOverlays(new[] { a });
    }

    private void ShowOverlays(IEnumerable<AppEntry> apps)
    {
        var items = apps.Select(a => (a.Name, TargetRect(a, MonitorFor(a, out _)), ColorFor(a.Id))).ToList();
        OverlayPreview.Show(items, TimeSpan.FromSeconds(6));
    }

    private async void Apply_Click(object sender, RoutedEventArgs e) => await RunEngine("apply", SelectedProfile, null);

    private async void ApplySelected_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedApp is { } a) await RunEngine("apply", null, a.Id);
    }

    private async void Run_Click(object sender, RoutedEventArgs e)
    {
        var scope = SelectedProfile == null ? "every ticked program" : $"the '{SelectedProfile}' subset";
        if (MessageBox.Show(this, $"Run the full staged startup for {scope} now? Programs that are already open are just moved.",
                "Run all now", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        await RunEngine("run", SelectedProfile, null);
    }

    private async Task RunEngine(string command, string? profile, string? onlyId)
    {
        if (_running) { SetStatus("Already running; wait for it to finish."); return; }
        if (!EnsureSaved()) return;
        var exe = EngineRunner.FindCli();
        if (exe == null)
        {
            MessageBox.Show(this, "Couldn't find recdesk.exe next to the editor. Build with scripts\\build.ps1 and run the editor from the dist folder.",
                "Recursive Desktop", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var args = $"{command} --config \"{_configPath}\"";
        if (profile != null) args += $" --profile \"{profile}\"";
        if (onlyId != null) args += $" --only \"{onlyId}\"";

        _running = true;
        SetStatus($"Running recdesk {command}…");
        AppendLog($"> recdesk {args}");
        try
        {
            int code = await EngineRunner.RunAsync(exe, args, line => Dispatcher.InvokeAsync(() => AppendLog(line)));
            SetStatus($"recdesk {command} finished{(code == 0 ? "" : $" with exit code {code}")}");
        }
        catch (Exception ex) { AppendLog($"Couldn't run recdesk.exe: {ex.Message}"); }
        finally
        {
            _running = false;
            RefreshStatus(quiet: true);
            if (SelectedApp is { } a) UpdateLiveText(a);
        }
    }

    // ================================================================ scheduled start (Windows Task Scheduler)

    private MenuItem? _schedStatus, _schedOff, _schedWeekdays, _schedDaily, _schedCustom, _schedTime;

    private void BuildScheduleMenu()
    {
        _schedStatus = new MenuItem { Header = "Not scheduled", IsEnabled = false };
        _schedOff = new MenuItem { Header = "_Off", IsCheckable = true, ToolTip = "No automatic start (the default)" };
        _schedWeekdays = new MenuItem { Header = "_Weekdays (Mon–Fri)", IsCheckable = true };
        _schedDaily = new MenuItem { Header = "_Every day", IsCheckable = true };
        _schedCustom = new MenuItem { Header = "_Choose days…", IsCheckable = true };
        _schedTime = new MenuItem { Header = "Start _time: 07:30…" };

        _schedOff.Click += (_, _) => ScheduleOff();
        _schedWeekdays.Click += (_, _) => ScheduleSet(StartSchedule.Weekdays, null);
        _schedDaily.Click += (_, _) => ScheduleSet(StartSchedule.EveryDay, null);
        _schedCustom.Click += (_, _) => ScheduleDialogOpen();
        _schedTime.Click += (_, _) => ScheduleDialogOpen();

        ScheduleMenu.Items.Add(_schedStatus);
        ScheduleMenu.Items.Add(new Separator());
        ScheduleMenu.Items.Add(_schedOff);
        ScheduleMenu.Items.Add(_schedWeekdays);
        ScheduleMenu.Items.Add(_schedDaily);
        ScheduleMenu.Items.Add(_schedCustom);
        ScheduleMenu.Items.Add(new Separator());
        ScheduleMenu.Items.Add(_schedTime);
    }

    /// <summary>Show the current schedule each time the menu opens (it lives in Task Scheduler, not the layout).</summary>
    private void ScheduleMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, ScheduleMenu)) return;
        var s = StartSchedule.Get();
        _schedStatus!.Header = s.Describe() + (s.Exists && s.Arguments != null && !s.Arguments.Contains(_configPath, StringComparison.OrdinalIgnoreCase)
            ? "  (for a different layout)" : "");
        _schedOff!.IsChecked = !s.Exists;
        _schedWeekdays!.IsChecked = s.Exists && s.IsWeekdays;
        _schedDaily!.IsChecked = s.Exists && s.IsEveryDay;
        _schedCustom!.IsChecked = s.Exists && !s.IsWeekdays && !s.IsEveryDay;
        _schedTime!.Header = $"Start _time: {s.Time:HH\\:mm}…";
    }

    private void ScheduleOff()
    {
        var (ok, message) = StartSchedule.Remove();
        SetStatus(message);
        if (!ok) MessageBox.Show(this, message, "Schedule", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void ScheduleDialogOpen()
    {
        var s = StartSchedule.Get();
        var days = s.Exists && s.Days.Count > 0 ? s.Days : StartSchedule.Weekdays;
        var dlg = new ScheduleDialog(days, s.Time, System.IO.Path.GetFileName(_configPath)) { Owner = this };
        if (dlg.ShowDialog() == true) ScheduleSet(dlg.Days, dlg.Time);
    }

    /// <summary>Create or replace the scheduled start for this layout. Time null = keep the current one (07:30 if none).</summary>
    private void ScheduleSet(IReadOnlyCollection<DayOfWeek> days, TimeOnly? time)
    {
        if (!EnsureSaved() || _untitled) { SetStatus("Save the layout first; the schedule runs the saved file."); return; }
        var cli = EngineRunner.FindCli();
        var exe = cli == null ? null : System.IO.Path.Combine(System.IO.Path.GetDirectoryName(cli)!, "recdeskw.exe");
        if (exe == null || !System.IO.File.Exists(exe))
        {
            MessageBox.Show(this, "Couldn't find recdeskw.exe. Build with scripts\\build.ps1 and run the editor from the dist folder.",
                "Schedule", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var when = time ?? StartSchedule.Get().Time;
        var (ok, message) = StartSchedule.Set(days, when, exe, _configPath, SelectedProfile);
        SetStatus(message);
        AppendLog(message);
        if (!ok) MessageBox.Show(this, message, "Schedule", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    // ================================================================ arrangement presets

    private List<(AppEntry App, string Monitor, double X, double Y, double W, double H, TargetState State)>? _undoArrange;

    private static readonly (double X, double Y, double W, double H)[] OneScreen = { (0, 0, 100, 100) };
    private static readonly (double X, double Y, double W, double H)[] TwoScreens = { (0, 14, 49, 72), (51, 14, 49, 72) };

    /// <summary>One button per preset, each with a small picture of its layout, and a few that use every monitor.</summary>
    private void BuildPresetButtons()
    {
        ArrangePreset Named(string id) => ArrangePresets.All.First(p => p.Id == id);
        ArrangePreset full = Named("full"), halves = Named("halves"), thirds = Named("thirds");

        AcrossPanel.Children.Add(PresetButton("One per monitor", TwoScreens, OnEach(full),
            "Maximize this desktop's ticked programs, shared out evenly over the monitors from left to right.\nWith more programs than monitors, some share a monitor, one behind the other.",
            () => ArrangeOnEach(full, "One per monitor")));
        AcrossPanel.Children.Add(PresetButton("Halves on each", TwoScreens, OnEach(halves),
            "Two programs side by side on every monitor, filled from left to right.",
            () => ArrangeOnEach(halves, "Halves on each")));
        AcrossPanel.Children.Add(PresetButton("Stretched across all", TwoScreens, Across(full),
            "Every ticked program on this desktop fills all the monitors as if they were one screen, one behind the other.\nTo stretch a single program, select it and click \"All monitors\" under Position.",
            () => ArrangeOn(full, Monitors.Combined(_monitors))));
        AcrossPanel.Children.Add(PresetButton("Thirds across all", TwoScreens, Across(thirds),
            "Three equal columns over all the monitors as if they were one screen.",
            () => ArrangeOn(thirds, Monitors.Combined(_monitors))));

        foreach (var p in ArrangePresets.All)
            PresetPanel.Children.Add(PresetButton(p.Name, OneScreen, p.Slots,
                $"{p.Description}\n" +
                (p.Slots.Count == 1 ? "Every ticked program on the outlined monitor fills it." :
                 $"Fills {p.Slots.Count} windows with the outlined monitor's ticked programs, in their current left-to-right order. Other monitors stay as they are.") +
                "\nWith All monitors picked, it treats them as one screen.",
                () => ArrangeOn(p, ArrangeMonitor())));

        // Pictures for the two-monitor buttons: the preset repeated on each screen, or drawn once over both.
        static IReadOnlyList<(double, double, double, double)> OnEach(ArrangePreset p) =>
            TwoScreens.SelectMany(s => p.Slots.Select(q => (s.X + q.X * s.W / 100, s.Y + q.Y * s.H / 100, q.W * s.W / 100, q.H * s.H / 100))).ToList();
        static IReadOnlyList<(double, double, double, double)> Across(ArrangePreset p) =>
            p.Slots.Select(q => (q.X, 14 + q.Y * 0.72, q.W, q.H * 0.72)).ToList();
    }

    private static Button PresetButton(string name, IEnumerable<(double X, double Y, double W, double H)> screens,
        IEnumerable<(double X, double Y, double W, double H)> slots, string tip, Action click)
    {
        var accent = new SolidColorBrush(Color.FromRgb(0xFF, 0x7A, 0x1A));
        var frame = new SolidColorBrush(Color.FromRgb(0x80, 0x84, 0x90));
        const double iw = 96, ih = 56, pad = 3;
        var icon = new Canvas { Width = iw, Height = ih };
        foreach (var (x, y, w, h) in screens)
        {
            var r = new Rectangle { Width = iw * w / 100, Height = ih * h / 100, Stroke = frame, StrokeThickness = 1, RadiusX = 5, RadiusY = 5 };
            Canvas.SetLeft(r, iw * x / 100);
            Canvas.SetTop(r, ih * y / 100);
            icon.Children.Add(r);
        }
        foreach (var (x, y, w, h) in slots)
        {
            var r = new Rectangle
            {
                Width = Math.Max(2, (iw - 2 * pad) * w / 100 - 2),
                Height = Math.Max(2, (ih - 2 * pad) * h / 100 - 2),
                Fill = accent,
                Opacity = 0.85,
                RadiusX = 2.5, RadiusY = 2.5,
            };
            Canvas.SetLeft(r, pad + (iw - 2 * pad) * x / 100 + 1);
            Canvas.SetTop(r, pad + (ih - 2 * pad) * y / 100 + 1);
            icon.Children.Add(r);
        }
        var content = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        content.Children.Add(icon);
        content.Children.Add(new TextBlock
        {
            Text = name, FontSize = 11, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
            MaxWidth = 116, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0),
        });
        var btn = new Button
        {
            Content = content,
            Padding = new Thickness(8, 10, 8, 8),
            Margin = new Thickness(0, 0, 0, 10),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            ToolTip = tip,
        };
        btn.Click += (_, _) => click();
        return btn;
    }

    /// <summary>What the Arrange buttons work on: one monitor, or all of them as one screen.</summary>
    private MonitorInfo ArrangeMonitor()
    {
        var key = ArrangeMonitorCombo.SelectedItem as string;
        return Monitors.IsAll(key) ? Monitors.Combined(_monitors) : _monitors.FirstOrDefault(m => m.Key == key) ?? Monitors.Primary(_monitors);
    }

    /// <summary>The single monitor a program counts as being on; one stretched over several counts where its middle is.</summary>
    private MonitorInfo HomeMonitor(AppEntry app)
    {
        var mon = MonitorFor(app, out _);
        return Monitors.IsAll(mon.Key) ? Monitors.AtCentre(TargetRect(app, mon), _monitors) : mon;
    }

    private void SetArrangeTarget(MonitorInfo mon) => ArrangeMonitorCombo.SelectedItem = mon.Key;

    private void ArrangeMonitorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateTargetFrame();

    /// <summary>Outline the monitor being arranged. Doesn't redraw, so it's safe while a box is being pressed.</summary>
    private void UpdateTargetFrame()
    {
        var key = ArrangeMonitorCombo.SelectedItem as string;
        foreach (var (k, frame) in _targetFrames)
            frame.Visibility = _targetFrames.Count > 1 && (k == key || Monitors.IsAll(key)) ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Arrange one monitor's programs on it, or (with all monitors as the target) the whole desktop's over all of them.</summary>
    private void ArrangeOn(ArrangePreset preset, MonitorInfo mon)
    {
        bool all = Monitors.IsAll(mon.Key);
        // One monitor at a time: never take programs from another monitor.
        var apps = ProgramsToArrange(all ? null : mon);
        if (apps == null) return;
        ApplyArrangement(preset.Name, all ? "across all monitors" : $"on {mon.Key}", preset.Slots.Count, apps,
            () => ArrangePresets.Apply(preset, apps, mon, _monitors));
    }

    /// <summary>Use the preset on every monitor at once, sharing out the desktop's programs.</summary>
    private void ArrangeOnEach(ArrangePreset preset, string name)
    {
        var apps = ProgramsToArrange(null);
        if (apps == null) return;
        ApplyArrangement(name, $"over {_monitors.Count} monitors", preset.Slots.Count * _monitors.Count, apps,
            () => ArrangePresets.ApplyToEach(preset, apps, _monitors));
    }

    /// <summary>This desktop's ticked programs on one monitor (null = on any), left to right; null, with the reason shown, if there are none.</summary>
    private List<AppEntry>? ProgramsToArrange(MonitorInfo? only)
    {
        CommitEdits();
        var desk = _cfg.Desktops.ElementAtOrDefault(_canvasDesktop);
        if (desk == null) return null;
        var candidates = _cfg.Apps
            .Where(a => a.Enabled && !a.NotOpenAtLastScan && ReferenceEquals(AppSelector.DesktopFor(_cfg, a), desk))
            .ToList();
        if (candidates.Count == 0)
        {
            SetStatus($"No ticked programs on desktop {_canvasDesktop + 1} to arrange.");
            return null;
        }
        var chosen = only == null ? candidates : candidates.Where(a => HomeMonitor(a).DeviceName == only.DeviceName).ToList();
        if (chosen.Count == 0)
        {
            var elsewhere = string.Join(", ", candidates.GroupBy(a => HomeMonitor(a).Key).Select(g => $"{g.Count()} on {g.Key}"));
            SetStatus($"Nothing to arrange on {only!.Key}: this desktop's ticked programs are elsewhere ({elsewhere}). " +
                      "Drag some onto it in the picture, or click the other monitor.");
            return null;
        }
        return chosen
            .Select(a => (App: a, Rect: TargetRect(a, MonitorFor(a, out _))))
            .OrderBy(t => (t.Rect.Left + t.Rect.Right) / 2).ThenBy(t => (t.Rect.Top + t.Rect.Bottom) / 2)
            .Select(t => t.App)
            .ToList();
    }

    private void ApplyArrangement(string name, string where, int slots, List<AppEntry> apps, Func<List<AppEntry>> apply)
    {
        _undoArrange = apps.Select(a => (a, a.Place.Monitor, a.Place.Rect.X, a.Place.Rect.Y, a.Place.Rect.W, a.Place.Rect.H, a.Place.State)).ToList();
        List<AppEntry> moved;
        _dragging = true; // one redraw at the end, not one per property
        try { moved = apply(); }
        finally { _dragging = false; }

        Redraw();
        ShowDetails(refreshOnly: true);
        UndoArrangeButton.IsEnabled = true;
        int notMoved = apps.Count - moved.Count;
        SetStatus($"{name}: arranged {moved.Count} program(s) {where}" +
                  (notMoved > 0 ? $"; {notMoved} more weren't moved (this layout has {slots} slots)" : "") +
                  ". Click Apply now to move the real windows, and Save to keep it.");
    }

    private void UndoArrange_Click(object sender, RoutedEventArgs e)
    {
        if (_undoArrange == null) return;
        _dragging = true;
        try
        {
            foreach (var (a, monitor, x, y, w, h, state) in _undoArrange)
            {
                a.Place.Monitor = monitor;
                a.Place.Rect.X = x; a.Place.Rect.Y = y; a.Place.Rect.W = w; a.Place.Rect.H = h;
                a.Place.State = state;
            }
        }
        finally { _dragging = false; }
        _undoArrange = null;
        UndoArrangeButton.IsEnabled = false;
        Redraw();
        ShowDetails(refreshOnly: true);
        SetStatus("Arrangement undone.");
    }

    /// <summary>Offer to close every window that no ticked startup program accounts for.</summary>
    private void CloseExtras_Click(object sender, RoutedEventArgs e)
    {
        CommitEdits();
        var extras = new LayoutEngine(_cfg, new Log(null, false, false), _desktops)
            .FindExtraWindows(new RunOptions { Profile = SelectedProfile });
        if (extras.Count == 0)
        {
            MessageBox.Show(this, "Every open window is part of startup. Nothing to close.", "Close extra windows",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dlg = new CloseExtrasDialog(extras, SelectedProfile) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        int asked = 0;
        foreach (var x in dlg.Selected)
        {
            if (WindowCloser.RequestClose(x.Window.Handle)) { asked++; AppendLog($"  closing: {x.Window.ProcessName}: {x.Window.Title}"); }
            else AppendLog($"  couldn't ask {x.Window.ProcessName}: {x.Window.Title} to close (it may run as admin)");
        }
        SetStatus($"Asked {asked} window(s) to close. Apps with unsaved work may ask you first.");

        // Give the apps a moment, then refresh what's open.
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) => { timer.Stop(); RefreshStatus(quiet: true); if (SelectedApp is { } a) UpdateLiveText(a); };
        timer.Start();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        RefreshMonitors();
        RefreshStatus(quiet: false);
        ShowDetails();
    }

    /// <summary>The connected monitors, plus "All monitors" when there's more than one.</summary>
    private List<string> MonitorChoices()
    {
        var keys = _monitors.Select(m => m.Key).ToList();
        if (keys.Count > 1) keys.Add(Monitors.AllKey);
        return keys;
    }

    private void RefreshMonitors(bool redraw = true)
    {
        _monitors = Monitors.GetAll();
        var keep = ArrangeMonitorCombo.SelectedItem as string;
        var items = MonitorChoices();
        AcrossPanel.Visibility = _monitors.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        ArrangeMonitorCombo.ItemsSource = items;
        ArrangeMonitorCombo.SelectedItem = keep != null && items.Contains(keep) ? keep : Monitors.Primary(_monitors).Key;
        MonitorSummaryText.Text = string.Join("   ", _monitors.Select(m =>
            $"{m.Index}: {m.Key} {m.Bounds.Width}×{m.Bounds.Height} @{m.ScalePercent}%{(m.IsPrimary ? "*" : "")}"));
        if (_selection is DesktopDef) UpdateMonitorList();
        if (redraw) { Redraw(); UpdatePixelPanel(); }
    }

    private void RefreshStatus(bool quiet)
    {
        try
        {
            var rows = new LayoutEngine(_cfg, new Log(null, false, false), _desktops).Status(new RunOptions());
            foreach (var r in rows) { r.App.LiveStatus = r.Summary; r.App.LiveKind = r.Kind; }
            if (!quiet)
            {
                foreach (var r in rows)
                    AppendLog($"  {r.App.Name,-26} {r.Summary,-26} {r.Desktop ?? "",-12} {r.Monitor ?? "",-18} {r.Rect ?? ""}");
                SetStatus($"{rows.Count(r => r.InPlace == true)} of {rows.Count(r => r.App.Enabled)} ticked programs are in place");
            }
        }
        catch (Exception ex) { AppendLog($"Status failed: {ex.Message}"); }
    }

    private void Validate_Click(object sender, RoutedEventArgs e)
    {
        CommitEdits();
        var problems = ConfigValidator.Validate(_cfg);
        foreach (var p in problems) AppendLog(p.ToString());
        var msg = problems.Count == 0 ? "No problems found."
            : $"{problems.Count(p => p.IsError)} error(s), {problems.Count(p => !p.IsError)} warning(s). Details are in the log.";
        SetStatus(msg);
        MessageBox.Show(this, msg, "Validate", MessageBoxButton.OK,
            problems.Any(p => p.IsError) ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }

    // ================================================================ log / status

    private void AppendLog(string line)
    {
        LogBox.AppendText(line + Environment.NewLine);
        if (LogBox.LineCount > 2000) LogBox.Text = string.Join(Environment.NewLine, LogBox.Text.Split(Environment.NewLine).TakeLast(1500));
        LogBox.ScrollToEnd();
    }

    private void SetStatus(string text) => StatusText.Text = text;
}
