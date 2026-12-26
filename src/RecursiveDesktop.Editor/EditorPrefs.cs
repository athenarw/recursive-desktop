using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Microsoft.Win32;
using RecursiveDesktop.Core.Interop;

namespace RecursiveDesktop.Editor;

/// <summary>Per-user editor preferences (not part of layout.json): %APPDATA%\RecursiveDesktop\editor.json.</summary>
internal sealed class EditorPrefs
{
    public string Theme { get; set; } = "dark";
    /// <summary>The layout file that was open last time.</summary>
    public string? LastLayout { get; set; }
    /// <summary>Recently opened layout files, newest first.</summary>
    public List<string> Recent { get; set; } = new();

    public void Remember(string path)
    {
        LastLayout = path;
        Recent.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        Recent.Insert(0, path);
        if (Recent.Count > 8) Recent.RemoveRange(8, Recent.Count - 8);
        Save();
    }

    private static string PathFor() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RecursiveDesktop", "editor.json");

    public static EditorPrefs Load()
    {
        try
        {
            var p = PathFor();
            if (File.Exists(p)) return JsonSerializer.Deserialize<EditorPrefs>(File.ReadAllText(p)) ?? new();
        }
        catch { }
        return new EditorPrefs();
    }

    public void Save()
    {
        try
        {
            var p = PathFor();
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}

/// <summary>Switches WPF's built-in Fluent theme (Dark/Light/System) and the window title bars.</summary>
internal static class EditorTheme
{
    public static string Current { get; private set; } = "dark";

    public static bool IsDark => Current == "dark" || (Current == "system" && SystemUsesDark());

    public static void Apply(string theme)
    {
        Current = theme is "light" or "system" ? theme : "dark";
#pragma warning disable WPF0001 // ThemeMode is marked experimental
        Application.Current.ThemeMode = Current switch
        {
            "light" => ThemeMode.Light,
            "system" => ThemeMode.System,
            _ => ThemeMode.Dark,
        };
#pragma warning restore WPF0001
        KeepTickBoxesSquare();
        foreach (Window w in Application.Current.Windows) ApplyTitleBar(w);
    }

    /// <summary>App.xaml rounds every control; at that radius a small tick box would look like a radio button.</summary>
    private static void KeepTickBoxesSquare()
    {
        var res = Application.Current.Resources;
        res.Remove(typeof(CheckBox)); // ours from last time, so the lookup below finds the theme's
        if (res[typeof(CheckBox)] is not Style fluent) return;
        var style = new Style(typeof(CheckBox), fluent);
        style.Setters.Add(new Setter(Border.CornerRadiusProperty, new CornerRadius(5)));
        res[typeof(CheckBox)] = style;
    }

    /// <summary>Call from a window's SourceInitialized so its title bar matches.</summary>
    public static void ApplyTitleBar(Window w)
    {
        var h = new WindowInteropHelper(w).Handle;
        if (h != IntPtr.Zero) WindowTheme.SetDarkTitleBar(h, IsDark);
    }

    private static bool SystemUsesDark()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch { return false; }
    }
}
