using System.Diagnostics;
using System.IO;
using System.Security;

namespace GameSqueeze;

/// <summary>
/// "Start with Windows" as a Task Scheduler logon task. A Run-key entry can't be used: Windows silently
/// skips Run entries for apps that require elevation, while a task with RunLevel=Highest starts elevated without a prompt.
/// </summary>
public static class AutoStart
{
    private const string TaskName = "GameSqueeze";

    public static bool IsEnabled() => Schtasks($"/Query /TN \"{TaskName}\"", throwOnError: false) == 0;

    public static void Set(bool enabled)
    {
        if (!enabled)
        {
            if (IsEnabled()) Schtasks($"/Delete /TN \"{TaskName}\" /F");
            return;
        }

        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Unknown executable path.");
        var user = SecurityElement.Escape($"{Environment.UserDomainName}\\{Environment.UserName}");
        // 20 s delay keeps it out of the way of the login itself; battery settings off so laptops start it too.
        var xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>Starts GameSqueeze in the notification area at sign-in.</Description></RegistrationInfo>
              <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{user}</UserId><Delay>PT20S</Delay></LogonTrigger></Triggers>
              <Principals><Principal id="Author"><UserId>{user}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author"><Exec><Command>{SecurityElement.Escape(exe)}</Command><Arguments>--tray</Arguments></Exec></Actions>
            </Task>
            """;
        var file = Path.Combine(Path.GetTempPath(), $"gamesqueeze-task-{Environment.ProcessId}.xml");
        File.WriteAllText(file, xml, System.Text.Encoding.Unicode);
        try { Schtasks($"/Create /TN \"{TaskName}\" /XML \"{file}\" /F"); }
        finally { File.Delete(file); }
    }

    private static int Schtasks(string args, bool throwOnError = true)
    {
        var psi = new ProcessStartInfo("schtasks.exe", args)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("schtasks.exe did not start.");
        var err = p.StandardError.ReadToEnd();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0 && throwOnError) throw new InvalidOperationException($"schtasks {args.Split(' ')[0]} failed: {err.Trim()}");
        return p.ExitCode;
    }
}
