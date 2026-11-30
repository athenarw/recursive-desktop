using System.Diagnostics;
using System.IO;

namespace RecursiveDesktop.Editor;

/// <summary>Runs recdesk.exe and streams its output, so Apply/Run behave exactly as they do at logon.</summary>
internal static class EngineRunner
{
    public static string? FindCli()
    {
        var here = Path.Combine(AppContext.BaseDirectory, "recdesk.exe");
        if (File.Exists(here)) return here;

        // Running from bin\Debug\...: look for the repo's dist\ folder.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 7 && dir != null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "dist", "recdesk.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    public static async Task<int> RunAsync(string exe, string args, Action<string> onLine)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        using var p = new Process { StartInfo = psi };
        p.OutputDataReceived += (_, e) => { if (e.Data != null) onLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) onLine(e.Data); };
        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        await p.WaitForExitAsync(); // also waits for the redirected output to drain
        return p.ExitCode;
    }
}
