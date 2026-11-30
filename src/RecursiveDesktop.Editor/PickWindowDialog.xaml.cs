using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RecursiveDesktop.Core;

namespace RecursiveDesktop.Editor;

public partial class PickWindowDialog : Window
{
    private readonly List<WindowInfo> _all;

    public WindowInfo? Selected { get; private set; }
    public bool CapturePosition => CapturePositionBox.IsChecked == true;

    public PickWindowDialog(IEnumerable<WindowInfo> windows)
    {
        InitializeComponent();
        _all = windows.OrderBy(w => w.ProcessName, StringComparer.OrdinalIgnoreCase).ThenBy(w => w.Title).ToList();
        WindowList.ItemsSource = _all;
        Loaded += (_, _) => FilterBox.Focus();
        SourceInitialized += (_, _) => EditorTheme.ApplyTitleBar(this);
    }

    private void FilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var f = FilterBox.Text.Trim();
        WindowList.ItemsSource = f.Length == 0
            ? _all
            : _all.Where(w => w.ProcessName.Contains(f, StringComparison.OrdinalIgnoreCase)
                           || w.Title.Contains(f, StringComparison.OrdinalIgnoreCase)
                           || w.ClassName.Contains(f, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => Accept();

    private void WindowList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => Accept();

    private void Accept()
    {
        if (WindowList.SelectedItem is not WindowInfo w) return;
        Selected = w;
        DialogResult = true;
    }
}
