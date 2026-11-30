using System.Windows;
using RecursiveDesktop.Core;

namespace RecursiveDesktop.Editor;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        EditorTheme.Apply(EditorPrefs.Load().Theme);

        DispatcherUnhandledException += (_, ex) =>
        {
            MessageBox.Show(ex.Exception.ToString(), "Recursive Desktop: unexpected error",
                MessageBoxButton.OK, MessageBoxImage.Error);
            ex.Handled = true;
        };

        string? configArg = null;
        for (int i = 0; i < e.Args.Length; i++)
        {
            if ((e.Args[i] == "--config" || e.Args[i] == "-c") && i + 1 < e.Args.Length) configArg = e.Args[++i];
            else if (!e.Args[i].StartsWith('-')) configArg = e.Args[i];
        }

        // An explicit path wins; otherwise reopen the layout you had open last time.
        var last = EditorPrefs.Load().LastLayout;
        var path = configArg != null || string.IsNullOrWhiteSpace(last) || !System.IO.File.Exists(last)
            ? ConfigLocator.Find(configArg)
            : last;
        var window = new MainWindow(path);
        MainWindow = window;
        window.Show();
    }
}
