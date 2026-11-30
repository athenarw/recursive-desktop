using System.Windows;
using System.Windows.Controls;
using RecursiveDesktop.Core;

namespace RecursiveDesktop.Editor;

/// <summary>Lists open windows that aren't part of startup, so you can choose which to close.</summary>
internal sealed class CloseExtrasDialog : Window
{
    private readonly List<(CheckBox Box, ExtraWindow Window)> _rows = new();
    private readonly Button _ok;

    public List<ExtraWindow> Selected { get; } = new();

    public CloseExtrasDialog(IReadOnlyList<ExtraWindow> extras, string? subset)
    {
        Title = "Close extra windows";
        Width = 760;
        Height = 560;
        MinWidth = 480;
        MinHeight = 300;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SourceInitialized += (_, _) => EditorTheme.ApplyTitleBar(this);

        var root = new DockPanel { Margin = new Thickness(16) };

        var intro = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10),
            Text = $"These {extras.Count} window(s) aren't part of startup{(subset == null ? "" : $" (subset '{subset}')")}. " +
                   "Closing works like clicking each window's X: apps with unsaved work can still ask you to save, " +
                   "and nothing is force-quit. Untick anything you want to keep.",
        };
        DockPanel.SetDock(intro, Dock.Top);
        root.Children.Add(intro);

        var buttons = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        var all = new Button { Content = "Tick all", Margin = new Thickness(0, 0, 6, 0), MinWidth = 80 };
        var none = new Button { Content = "Untick all", MinWidth = 80 };
        all.Click += (_, _) => { foreach (var r in _rows) r.Box.IsChecked = true; };
        none.Click += (_, _) => { foreach (var r in _rows) r.Box.IsChecked = false; };
        var left = new StackPanel { Orientation = Orientation.Horizontal };
        left.Children.Add(all);
        left.Children.Add(none);
        DockPanel.SetDock(left, Dock.Left);
        buttons.Children.Add(left);

        var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        _ok = new Button { IsDefault = true, MinWidth = 140, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 90 };
        _ok.Click += (_, _) =>
        {
            Selected.AddRange(_rows.Where(r => r.Box.IsChecked == true).Select(r => r.Window));
            DialogResult = Selected.Count > 0;
        };
        right.Children.Add(_ok);
        right.Children.Add(cancel);
        buttons.Children.Add(right);
        root.Children.Add(buttons);

        var list = new StackPanel();
        string? lastDesktop = null;
        foreach (var x in extras)
        {
            if (x.Desktop != lastDesktop)
            {
                list.Children.Add(new TextBlock
                {
                    Text = x.Desktop == "?" ? "Desktop unknown" : $"Desktop {x.Desktop}",
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, lastDesktop == null ? 0 : 10, 0, 4),
                });
                lastDesktop = x.Desktop;
            }
            var label = new TextBlock { TextWrapping = TextWrapping.Wrap };
            label.Inlines.Add(new System.Windows.Documents.Run(x.Window.ProcessName + "  ") { FontWeight = FontWeights.SemiBold });
            label.Inlines.Add(new System.Windows.Documents.Run(x.Window.Title));
            if (x.Window.IsMinimized) label.Inlines.Add(new System.Windows.Documents.Run("  (minimized)") { Foreground = System.Windows.Media.Brushes.Gray });
            var box = new CheckBox { Content = label, IsChecked = true, Margin = new Thickness(8, 2, 0, 2), ToolTip = x.Window.ToString() };
            box.Checked += (_, _) => UpdateOk();
            box.Unchecked += (_, _) => UpdateOk();
            _rows.Add((box, x));
            list.Children.Add(box);
        }
        root.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

        Content = root;
        UpdateOk();
    }

    private void UpdateOk()
    {
        int n = _rows.Count(r => r.Box.IsChecked == true);
        _ok.Content = n == 0 ? "Close" : $"Close {n} window(s)";
        _ok.IsEnabled = n > 0;
    }
}
