using System.Windows;
using System.Windows.Controls;
using RecursiveDesktop.Core;

namespace RecursiveDesktop.Editor;

/// <summary>Pick the days and time for the scheduled start.</summary>
internal sealed class ScheduleDialog : Window
{
    private readonly Dictionary<DayOfWeek, CheckBox> _boxes = new();
    private readonly TextBox _time;
    private readonly TextBlock _error;

    public DayOfWeek[] Days { get; private set; } = Array.Empty<DayOfWeek>();
    public TimeOnly Time { get; private set; }

    public ScheduleDialog(IReadOnlyCollection<DayOfWeek> days, TimeOnly time, string layoutName)
    {
        Title = "Scheduled start";
        Width = 420;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SourceInitialized += (_, _) => EditorTheme.ApplyTitleBar(this);

        var root = new StackPanel { Margin = new Thickness(18) };
        root.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12),
            Text = $"Run the full startup for {layoutName} on these days, at this time. Windows Task Scheduler starts it " +
                   "while you're logged on, with your normal rights; if the computer was off or asleep, it runs when you're back.",
        });

        var dayRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        foreach (var d in StartSchedule.EveryDay)
        {
            var cb = new CheckBox { Content = d.ToString()[..3], IsChecked = days.Contains(d), Margin = new Thickness(0, 0, 12, 6) };
            _boxes[d] = cb;
            dayRow.Children.Add(cb);
        }
        root.Children.Add(dayRow);

        var quick = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        var weekdays = new Button { Content = "Weekdays", Margin = new Thickness(0, 0, 6, 0) };
        var every = new Button { Content = "Every day" };
        weekdays.Click += (_, _) => { foreach (var (d, cb) in _boxes) cb.IsChecked = StartSchedule.Weekdays.Contains(d); };
        every.Click += (_, _) => { foreach (var cb in _boxes.Values) cb.IsChecked = true; };
        quick.Children.Add(weekdays);
        quick.Children.Add(every);
        root.Children.Add(quick);

        var timeRow = new StackPanel { Orientation = Orientation.Horizontal };
        timeRow.Children.Add(new TextBlock { Text = "Start time (24-hour):", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        _time = new TextBox { Text = time.ToString("HH:mm"), Width = 70 };
        timeRow.Children.Add(_time);
        root.Children.Add(timeRow);

        _error = new TextBlock { Foreground = System.Windows.Media.Brushes.OrangeRed, Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
        root.Children.Add(_error);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var ok = new Button { Content = "Schedule", IsDefault = true, MinWidth = 90, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 90 };
        ok.Click += (_, _) =>
        {
            var t = StartSchedule.ParseTime(_time.Text);
            var picked = _boxes.Where(kv => kv.Value.IsChecked == true).Select(kv => kv.Key).ToArray();
            if (t == null) { _error.Text = "Type a 24-hour time such as 07:30."; return; }
            if (picked.Length == 0) { _error.Text = "Pick at least one day (or use Schedule > Off to turn it off)."; return; }
            Days = picked;
            Time = t.Value;
            DialogResult = true;
        };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);
        Content = root;
    }
}
