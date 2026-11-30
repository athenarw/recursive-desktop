using System.Windows;
using System.Windows.Controls;
using RecursiveDesktop.Core;

namespace RecursiveDesktop.Editor;

/// <summary>Asks what a scan should do with programs in the layout that aren't open right now.</summary>
internal sealed class ScanOptionsDialog : Window
{
    private readonly RadioButton _keep, _park, _remove;

    public NotOpenPolicy Policy { get; private set; } = NotOpenPolicy.MoveToNotOpen;

    public ScanOptionsDialog(int desktops, int windowsFound, int newCount, IReadOnlyList<AppEntry> notOpen)
    {
        Title = "Scan open windows";
        Width = 560;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SourceInitialized += (_, _) => EditorTheme.ApplyTitleBar(this);

        var root = new StackPanel { Margin = new Thickness(18) };
        root.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10),
            Text = $"Found {windowsFound} open window(s) on {desktops} desktop(s): {newCount} new, " +
                   $"{windowsFound - newCount} already in the layout. Desktops that exist in Windows are added to the layout. " +
                   "Nothing is saved until you click Save.",
        });

        if (notOpen.Count > 0)
        {
            var names = string.Join(", ", notOpen.Take(12).Select(a => a.Name)) + (notOpen.Count > 12 ? $", and {notOpen.Count - 12} more" : "");
            root.Children.Add(new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 4),
                Text = $"{notOpen.Count} program(s) in the layout aren't open right now:",
            });
            root.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.75, Margin = new Thickness(0, 0, 0, 10), Text = names });

            _park = new RadioButton
            {
                IsChecked = true, Margin = new Thickness(0, 3, 0, 3),
                Content = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "Move them to a 'Not open' folder and untick them (you can drag them back)" },
            };
            _keep = new RadioButton
            {
                Margin = new Thickness(0, 3, 0, 3),
                Content = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "Leave them where they are" },
            };
            _remove = new RadioButton
            {
                Margin = new Thickness(0, 3, 0, 3),
                Content = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "Remove them from the layout" },
            };
            root.Children.Add(_park);
            root.Children.Add(_keep);
            root.Children.Add(_remove);
        }
        else
        {
            _park = new RadioButton { IsChecked = true };
            _keep = new RadioButton();
            _remove = new RadioButton();
            root.Children.Add(new TextBlock { Text = "Every program in the layout is open.", Opacity = 0.75 });
        }

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var ok = new Button { Content = "Scan", IsDefault = true, MinWidth = 90, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 90 };
        ok.Click += (_, _) =>
        {
            Policy = _remove.IsChecked == true ? NotOpenPolicy.Remove : _keep.IsChecked == true ? NotOpenPolicy.Keep : NotOpenPolicy.MoveToNotOpen;
            DialogResult = true;
        };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);
        Content = root;
    }
}
