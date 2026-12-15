using System.Diagnostics;
using System.Globalization;
using System.Security;
using System.Text;
using System.Xml.Linq;

namespace RecursiveDesktop.Core;

/// <summary>What the scheduled start is set to. <see cref="Days"/> empty = not scheduled.</summary>
public sealed record ScheduleInfo(bool Exists, bool Enabled, IReadOnlyList<DayOfWeek> Days, TimeOnly Time,
    string? TaskName, string? Command, string? Arguments)
{
    public static readonly ScheduleInfo None = new(false, false, Array.Empty<DayOfWeek>(), new TimeOnly(7, 30), null, null, null);

    public bool IsEveryDay => Days.Count == 7;
    public bool IsWeekdays => Days.Count == 5 && !Days.Contains(DayOfWeek.Saturday) && !Days.Contains(DayOfWeek.Sunday);

    public string Describe() => !Exists ? "Not scheduled"
        : $"{(Enabled ? "" : "(disabled) ")}{StartSchedule.DescribeDays(Days)} at {Time:HH\\:mm}";
}

/// <summary>
/// An optional daily start at a set time, using Windows Task Scheduler. Off unless you turn it on.
/// It runs "recdeskw.exe run" for one layout, with your normal rights, only while you're logged on.
/// No passwords or tokens are stored: the task runs as the logged-on user ("interactive token").
/// </summary>
public static class StartSchedule
{
    /// <summary>
    /// Preferred name, inside the folder that install-tasks.ps1 creates; the second is used when Windows won't let
    /// a normal user add tasks to that folder (it was created with admin rights).
    /// </summary>
    public static readonly string[] TaskNames = { @"\RecursiveDesktop\Scheduled", @"\RecursiveDesktop Scheduled" };

    public static readonly DayOfWeek[] Weekdays =
        { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday };
    public static readonly DayOfWeek[] EveryDay =
        { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday };

    public static ScheduleInfo Get()
    {
        foreach (var name in TaskNames)
        {
            var (code, output) = Schtasks($"/Query /TN \"{name}\" /XML");
            if (code == 0 && output.Contains("<Task", StringComparison.Ordinal))
                return ParseXml(output, name);
        }
        return ScheduleInfo.None;
    }

    /// <summary>Create or replace the scheduled start. Returns (ok, message for the user).</summary>
    public static (bool Ok, string Message) Set(IReadOnlyCollection<DayOfWeek> days, TimeOnly time, string exePath,
        string layoutPath, string? profile = null)
    {
        if (days.Count == 0) return Remove();
        if (!File.Exists(exePath))
            return (false, $"Can't find {exePath}. Build first with scripts\\build.ps1.");
        if (!File.Exists(layoutPath))
            return (false, $"The layout {layoutPath} doesn't exist yet. Save it first.");

        var args = $"run --config \"{layoutPath}\"" + (string.IsNullOrWhiteSpace(profile) ? "" : $" --profile \"{profile}\"");
        var user = $"{Environment.UserDomainName}\\{Environment.UserName}";
        var xml = BuildXml(days, time, exePath, args, Path.GetDirectoryName(exePath)!, user, DateTime.Today);

        var file = Path.Combine(Path.GetTempPath(), $"recdesk-schedule-{Environment.ProcessId}.xml");
        try
        {
            File.WriteAllText(file, xml, Encoding.Unicode); // Task Scheduler expects UTF-16 for /XML
            var existing = Get();
            string? lastError = null;
            foreach (var name in TaskNames)
            {
                var (code, output) = Schtasks($"/Create /TN \"{name}\" /XML \"{file}\" /F");
                if (code == 0)
                {
                    // Don't leave a second copy under the other name.
                    if (existing.Exists && existing.TaskName != name) Schtasks($"/Delete /TN \"{existing.TaskName}\" /F");
                    return (true, $"Scheduled: {DescribeDays(days)} at {time:HH\\:mm} (task {name}).");
                }
                lastError = output.Trim();
            }
            return (false, $"Windows wouldn't create the scheduled task: {lastError}");
        }
        finally
        {
            try { File.Delete(file); } catch { }
        }
    }

    public static (bool Ok, string Message) Remove()
    {
        var any = false;
        foreach (var name in TaskNames)
        {
            var (code, _) = Schtasks($"/Query /TN \"{name}\"");
            if (code != 0) continue;
            var (del, output) = Schtasks($"/Delete /TN \"{name}\" /F");
            if (del != 0) return (false, $"Couldn't remove {name}: {output.Trim()}");
            any = true;
        }
        return (true, any ? "Scheduled start turned off." : "There was no scheduled start.");
    }

    public static string DescribeDays(IReadOnlyCollection<DayOfWeek> days)
    {
        if (days.Count == 7) return "Every day";
        if (days.Count == 5 && Weekdays.All(days.Contains)) return "Weekdays (Mon–Fri)";
        return string.Join(", ", EveryDay.Where(days.Contains).Select(d => d.ToString()[..3]));
    }

    /// <summary>Parse "07:30" or "7:30". Null if it isn't a valid 24-hour time.</summary>
    public static TimeOnly? ParseTime(string? s) =>
        TimeOnly.TryParseExact((s ?? "").Trim(), new[] { "H:mm", "HH:mm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)
            ? t : null;

    /// <summary>"mon,tue,fri", "weekdays" or "daily". Null if a day name is unknown.</summary>
    public static DayOfWeek[]? ParseDays(string s)
    {
        s = s.Trim().ToLowerInvariant();
        if (s is "weekdays" or "workdays") return Weekdays;
        if (s is "daily" or "everyday" or "every day" or "all") return EveryDay;
        var result = new List<DayOfWeek>();
        foreach (var part in s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // "mo", "tue", "thursday"... must name exactly one day.
            var matches = EveryDay.Where(d => d.ToString().StartsWith(part, StringComparison.OrdinalIgnoreCase)).ToList();
            if (part.Length < 2 || matches.Count != 1) return null;
            if (!result.Contains(matches[0])) result.Add(matches[0]);
        }
        return result.Count == 0 ? null : result.ToArray();
    }

    // ------------------------------------------------------------------ Task Scheduler XML

    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    internal static string BuildXml(IReadOnlyCollection<DayOfWeek> days, TimeOnly time, string command, string arguments,
        string workingDir, string user, DateTime today)
    {
        static string E(string s) => SecurityElement.Escape(s) ?? "";
        var start = today.Date.Add(time.ToTimeSpan()).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        var schedule = days.Count == 7
            ? "<ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay>"
            : "<ScheduleByWeek><DaysOfWeek>" + string.Concat(EveryDay.Where(days.Contains).Select(d => $"<{d} />")) +
              "</DaysOfWeek><WeeksInterval>1</WeeksInterval></ScheduleByWeek>";
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>Recursive Desktop: opens your programs in stages and places their windows ({E(DescribeDays(days))} at {time:HH\:mm}).</Description>
              </RegistrationInfo>
              <Triggers>
                <CalendarTrigger>
                  <StartBoundary>{start}</StartBoundary>
                  <Enabled>true</Enabled>
                  {schedule}
                </CalendarTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{E(user)}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>LeastPrivilege</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <StartWhenAvailable>true</StartWhenAvailable>
                <ExecutionTimeLimit>PT30M</ExecutionTimeLimit>
                <Enabled>true</Enabled>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{E(command)}</Command>
                  <Arguments>{E(arguments)}</Arguments>
                  <WorkingDirectory>{E(workingDir)}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    internal static ScheduleInfo ParseXml(string xml, string taskName)
    {
        try
        {
            var start = xml.IndexOf("<Task", StringComparison.Ordinal);
            var doc = XDocument.Parse(xml[start..]);
            var trigger = doc.Descendants(Ns + "CalendarTrigger").FirstOrDefault();
            var days = new List<DayOfWeek>();
            var time = new TimeOnly(7, 30);
            if (trigger != null)
            {
                if (DateTime.TryParse(trigger.Element(Ns + "StartBoundary")?.Value, CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var sb))
                    time = TimeOnly.FromDateTime(sb);
                if (trigger.Element(Ns + "ScheduleByDay") != null) days.AddRange(EveryDay);
                foreach (var d in trigger.Descendants(Ns + "DaysOfWeek").Elements())
                    if (Enum.TryParse<DayOfWeek>(d.Name.LocalName, out var day)) days.Add(day);
            }
            var enabled = !string.Equals(doc.Root?.Element(Ns + "Settings")?.Element(Ns + "Enabled")?.Value, "false",
                StringComparison.OrdinalIgnoreCase);
            var exec = doc.Descendants(Ns + "Exec").FirstOrDefault();
            return new ScheduleInfo(true, enabled, days, time, taskName,
                exec?.Element(Ns + "Command")?.Value, exec?.Element(Ns + "Arguments")?.Value);
        }
        catch
        {
            return new ScheduleInfo(true, true, Array.Empty<DayOfWeek>(), new TimeOnly(7, 30), taskName, null, null);
        }
    }

    private static (int Code, string Output) Schtasks(string args)
    {
        try
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEnd();
            var stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(15_000);
            return (p.HasExited ? p.ExitCode : -1, stdout + stderr);
        }
        catch (Exception ex) { return (-1, ex.Message); }
    }
}
