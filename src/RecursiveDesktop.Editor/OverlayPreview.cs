using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using RecursiveDesktop.Core;
using RecursiveDesktop.Core.Interop;

namespace RecursiveDesktop.Editor;

/// <summary>Translucent outlines drawn on the real screen where windows will be placed.</summary>
internal static class OverlayPreview
{
    private static readonly List<Window> Open = new();
    private static DispatcherTimer? _timer;

    public static void Show(IEnumerable<(string Label, RECT Rect, Color Color)> items, TimeSpan duration)
    {
        CloseAll();
        foreach (var (label, rect, color) in items)
        {
            var w = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                ShowActivated = false,
                Topmost = true,
                Left = -32000, Top = -32000, Width = 200, Height = 200, // moved in physical pixels below
                Background = new SolidColorBrush(Color.FromArgb(95, color.R, color.G, color.B)),
                BorderBrush = new SolidColorBrush(color),
                BorderThickness = new Thickness(4),
                Content = new TextBlock
                {
                    Text = label,
                    FontSize = 30,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Brushes.White,
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = TextAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 6, ShadowDepth = 1, Opacity = 0.8 },
                },
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = "Click to close",
            };
            w.MouseLeftButtonDown += (_, _) => CloseAll();
            w.SourceInitialized += (_, _) => WindowPlacer.MoveRaw(new WindowInteropHelper(w).Handle, rect);
            w.Show();
            // Again after showing: moving onto a monitor with another DPI makes WPF rescale once.
            WindowPlacer.MoveRaw(new WindowInteropHelper(w).Handle, rect);
            // And once more after layout, in case WPF repositioned it while handling a DPI change.
            w.Dispatcher.BeginInvoke(DispatcherPriority.Loaded,
                new Action(() => WindowPlacer.MoveRaw(new WindowInteropHelper(w).Handle, rect)));
            Open.Add(w);
        }

        _timer = new DispatcherTimer { Interval = duration };
        _timer.Tick += (_, _) => CloseAll();
        _timer.Start();
    }

    public static void CloseAll()
    {
        _timer?.Stop();
        _timer = null;
        foreach (var w in Open.ToList())
        {
            try { w.Close(); } catch { }
        }
        Open.Clear();
    }
}
