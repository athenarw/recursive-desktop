using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RecursiveDesktop.Core;

public static class ConfigStore
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static LayoutConfig Load(string path)
    {
        var json = File.ReadAllText(path);
        var cfg = JsonSerializer.Deserialize<LayoutConfig>(json, Options)
                  ?? throw new InvalidDataException($"{path} is empty.");
        cfg.Settings ??= new LayoutSettings();
        cfg.Desktops ??= new();
        cfg.Stages ??= new();
        cfg.Profiles ??= new();
        cfg.Apps ??= new();
        foreach (var a in cfg.Apps)
        {
            a.Launch ??= new LaunchSpec();
            a.Match ??= new MatchSpec();
            a.Place ??= new PlaceSpec();
            a.Place.Rect ??= new PercentRect();
        }
        StageHelper.Normalize(cfg);
        return cfg;
    }

    /// <summary>Saves atomically and keeps the previous file as layout.json.bak.</summary>
    public static void Save(LayoutConfig cfg, string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(cfg, Options);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, json + Environment.NewLine);
        if (File.Exists(path))
            File.Copy(path, path + ".bak", overwrite: true);
        File.Move(tmp, path, overwrite: true);
    }
}

public static class ConfigLocator
{
    public const string EnvVar = "RECURSIVE_DESKTOP_CONFIG";

    /// <summary>Folder for your own layouts. Git ignores it, so personal window titles and paths never get pushed.</summary>
    public const string PrivateFolder = "layouts-private";
    public const string DefaultFile = "default.json";

    /// <summary>
    /// --config, then %RECURSIVE_DESKTOP_CONFIG%, then layouts-private\default.json in the exe folder or any of its
    /// parents (so both dist\ and bin\Debug\... find it), then the old config\layout.json location.
    /// If none exists, returns where layouts-private\default.json should be created.
    /// </summary>
    public static string Find(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return Path.GetFullPath(Environment.ExpandEnvironmentVariables(explicitPath));

        var env = Environment.GetEnvironmentVariable(EnvVar);
        if (!string.IsNullOrWhiteSpace(env))
            return Path.GetFullPath(Environment.ExpandEnvironmentVariables(env));

        foreach (var dir in Parents())
        {
            var candidate = Path.Combine(dir, PrivateFolder, DefaultFile);
            if (File.Exists(candidate)) return candidate;
        }
        foreach (var dir in Parents())
        {
            var legacy = Path.Combine(dir, "config", "layout.json");
            if (File.Exists(legacy)) return legacy;
        }
        return Path.Combine(PrivateDirectory(), DefaultFile);
    }

    /// <summary>The layouts-private folder: next to the repo root if we're inside one, else %APPDATA%\RecursiveDesktop.</summary>
    public static string PrivateDirectory()
    {
        foreach (var dir in Parents())
            if (File.Exists(Path.Combine(dir, "RecursiveDesktop.sln")) || Directory.Exists(Path.Combine(dir, PrivateFolder)))
                return Path.Combine(dir, PrivateFolder);
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RecursiveDesktop", PrivateFolder);
    }

    private static IEnumerable<string> Parents()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 7 && dir != null; i++, dir = dir.Parent) yield return dir.FullName;
    }
}

public sealed record ConfigProblem(bool IsError, string Message)
{
    public override string ToString() => (IsError ? "error: " : "warning: ") + Message;
}

public static class ConfigValidator
{
    public static List<ConfigProblem> Validate(LayoutConfig cfg)
    {
        var problems = new List<ConfigProblem>();
        void Err(string m) => problems.Add(new(true, m));
        void Warn(string m) => problems.Add(new(false, m));

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in cfg.Apps)
        {
            var label = string.IsNullOrWhiteSpace(a.Id) ? $"'{a.Name}'" : a.Id;
            // Problems in a disabled app shouldn't block anything, so report them as warnings.
            Action<string> bad = a.Enabled ? Err : Warn;

            if (string.IsNullOrWhiteSpace(a.Id)) bad($"An app ({a.Name}) has no id.");
            else if (!ids.Add(a.Id)) Err($"Duplicate app id '{a.Id}'.");

            if (string.IsNullOrWhiteSpace(a.Match.Process) && string.IsNullOrWhiteSpace(a.Match.Title))
                bad($"{label}: match needs a process name or a title pattern.");

            if (!string.IsNullOrWhiteSpace(a.Match.Title))
            {
                try { _ = new System.Text.RegularExpressions.Regex(a.Match.Title); }
                catch (ArgumentException ex) { bad($"{label}: title pattern is not a valid regex ({ex.Message})."); }
            }

            var r = a.Place.Rect;
            if (r.W <= 0 || r.H <= 0) bad($"{label}: width and height must be above 0%.");
            if (r.X < -50 || r.Y < -50 || r.X + r.W > 150 || r.Y + r.H > 150)
                Warn($"{label}: rect {r} is far outside its monitor.");

            if (a.Stage < 0) bad($"{label}: stage must be 0 or more.");

            if (a.Enabled && string.IsNullOrWhiteSpace(a.Launch.Command))
                Warn($"{label}: no launch command, so it will only be placed if it's already open.");

            var d = a.Place.Desktop;
            if (!string.IsNullOrWhiteSpace(d) && !int.TryParse(d, out _) &&
                !cfg.Desktops.Any(x => x.Name.Equals(d, StringComparison.OrdinalIgnoreCase)))
                Warn($"{label}: desktop '{d}' isn't in the desktops list; it will be looked up by its Windows name.");
        }

        // (Two entries with the same rule are fine: each claims a different open window.)
        var on = cfg.Apps.Where(a => a.Enabled && AppSelector.DesktopEnabled(cfg, a)).ToList();
        foreach (var g in on.Where(LayoutEngine.IsSessionApp).Where(a => !a.Launch.WaitOnly)
                     .GroupBy(a => WindowMatcher.StripExe(a.Match.Process), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            Warn($"{g.Count()} {g.Key} entries each start {g.Key}; only the first will, and the rest wait for its session restore. " +
                 "Tick 'Opened by another program' on all but one to make that explicit.");

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in cfg.Desktops)
        {
            if (string.IsNullOrWhiteSpace(d.Name)) Err("A desktop has no name.");
            else if (!names.Add(d.Name)) Err($"Duplicate desktop name '{d.Name}'.");
        }

        foreach (var (profile, list) in cfg.Profiles)
            foreach (var id in list ?? new())
                if (!ids.Contains(id)) Warn($"Profile '{profile}' lists unknown app '{id}'.");

        return problems;
    }
}
