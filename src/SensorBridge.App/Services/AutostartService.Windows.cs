using System.Diagnostics;
using System.IO;
using System.Security;
using System.Text;
using System.Xml.Linq;
using SensorBridge.Core.Platform;

namespace SensorBridge.App.Services;

/// <summary>
/// "Start with Windows" via a Task Scheduler logon task that runs with highest privileges, so the
/// app starts elevated without a UAC prompt. The task is also used to elevate manual launches.
/// </summary>
public sealed class AutostartService
{
    public const string TaskName = "SensorBridge";

    public const string Label = "Start with Windows";
    public const string Explanation = "Creates a Task Scheduler task that starts SensorBridge when you sign in, as administrator without a UAC prompt.";
    public const string ElsewhereText = "The startup task starts a different copy of SensorBridge. Turn on 'Start with Windows' to replace it.";

    /// <summary>This copy of SensorBridge.</summary>
    public static string Executable => Environment.ProcessPath!;

    public bool IsEnabled => TaskTargetsThisApp();

    /// <summary>A task named SensorBridge exists but runs something else (e.g. the old Python version).</summary>
    public bool TaskPointsElsewhere => TaskCommand() is { } cmd && !SamePath(cmd, Environment.ProcessPath);

    public static string? TaskCommand()
    {
        var (code, output) = Schtasks("/query", "/tn", TaskName, "/xml");
        if (code != 0) return null;
        try
        {
            var doc = XDocument.Parse(output);
            XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
            return doc.Descendants(ns + "Command").FirstOrDefault()?.Value.Trim().Trim('"');
        }
        catch
        {
            return null;
        }
    }

    public static bool TaskTargetsThisApp() => TaskCommand() is { } cmd && SamePath(cmd, Environment.ProcessPath);

    public static bool RunTask() => Schtasks("/run", "/tn", TaskName).Code == 0;

    /// <summary>Creates or replaces the logon task. Shows a UAC prompt if not already elevated. Always for this copy.</summary>
    public bool Enable(string? exe = null)
    {
        var file = Path.Combine(Path.GetTempPath(), $"SensorBridge-task-{Guid.NewGuid():N}.xml");
        File.WriteAllText(file, TaskXml(), Encoding.Unicode);
        try
        {
            return RunSchtasks(["/create", "/tn", TaskName, "/xml", file, "/f"]);
        }
        finally
        {
            try { File.Delete(file); } catch { /* best effort */ }
        }
    }

    public bool Disable() => RunSchtasks(["/delete", "/tn", TaskName, "/f"]);

    private static bool RunSchtasks(string[] args)
    {
        if (Native.IsElevated) return Schtasks(args).Code == 0;

        // Creating a highest-privilege task needs admin rights.
        var psi = new ProcessStartInfo("schtasks.exe", string.Join(' ', args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a)))
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        try
        {
            using var p = Process.Start(psi);
            p?.WaitForExit(15000);
            return p?.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false; // UAC declined
        }
    }

    private static (int Code, string Output) Schtasks(params string[] args)
    {
        var psi = new ProcessStartInfo("schtasks.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit(10000);
        return (p.ExitCode, output);
    }

    private static bool SamePath(string a, string? b) =>
        b is not null && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    private static string TaskXml()
    {
        var user = SecurityElement.Escape($"{Environment.UserDomainName}\\{Environment.UserName}");
        var exe = SecurityElement.Escape(Environment.ProcessPath!);
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>Starts SensorBridge when you sign in.</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{user}</UserId>
                  <Delay>PT5S</Delay>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{user}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>false</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>4</Priority>
                <RestartOnFailure>
                  <Interval>PT1M</Interval>
                  <Count>3</Count>
                </RestartOnFailure>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>"{exe}"</Command>
                  <Arguments>{StartupOptions.FromAutostartFlag}</Arguments>
                </Exec>
              </Actions>
            </Task>
            """;
    }
}
