using System;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;

namespace TaskbarMonitor;

/// <summary>
/// --install / --uninstall. Not a Windows service: services live in session 0 and cannot draw on the taskbar.
/// Instead the app is copied to Program Files (only administrators can write there) and a scheduled task
/// starts it elevated at logon, without a UAC prompt.
/// </summary>
internal static class Installer
{
    const string Name = "TaskbarMonitor";
    const string Exe = Name + ".exe";
    static readonly string[] Files = [Exe, "MonoPosixHelper.dll", "libMonoPosixHelper.dll"];
    static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Name);

    public static bool IsInstalled => File.Exists(Path.Combine(Dir, Exe));

    /// <param name="forUser">SID of the user who asked, passed on to the elevated copy; null on the first call.</param>
    public static int Run(bool install, string? forUser)
    {
        using var id = WindowsIdentity.GetCurrent();
        string sid = id.User!.Value;
        if (!Admin.IsElevated) return Admin.StartElevated($"{(install ? "--install" : "--uninstall")} {sid}") ? 0 : 1;
        try
        {
            // Entering another account's password at the UAC prompt would install for that account instead.
            if (forUser != null && forUser != sid) throw new InvalidOperationException("Sign in with an administrator account to do this.");
            if (install) Install(sid); else Uninstall();
            Show(install ? $"Installed to {Dir}.\nIt now starts with administrator rights when you sign in." : "Uninstalled. Your settings were kept.");
            return 0;
        }
        catch (Exception e)
        {
            Show($"{(install ? "Install" : "Uninstall")} failed:\n{e.Message}");
            return 1;
        }
    }

    static void Install(string sid)
    {
        string from = AppContext.BaseDirectory, exe = Path.Combine(Dir, Exe);
        // a plain build output is not self-contained in these files; refuse before anything is stopped or overwritten
        if (File.Exists(Path.Combine(from, Name + ".dll"))) throw new InvalidOperationException("Run --install from the published folder (dotnet publish).");
        StopRunning();
        if (!string.Equals(Path.TrimEndingDirectorySeparator(from), Dir, StringComparison.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(Dir);
            foreach (var f in Files) File.Copy(Path.Combine(from, f), Path.Combine(Dir, f), overwrite: true);
        }

        var xml = Path.Combine(Dir, "task.xml");   // in Program Files, so nothing unelevated can swap it before it is read
        File.WriteAllText(xml, TaskXml(sid, exe), Encoding.Unicode);
        try { SchTasks($"/Create /TN {Name} /XML \"{xml}\" /F"); }
        finally { File.Delete(xml); }

        var cfg = Config.Load();
        cfg.AdminSensors = true;
        cfg.Save();
        Autostart.Set(false);      // the old per-user entry would start a second, non-admin copy
        SchTasks($"/Run /TN {Name}");
    }

    static void Uninstall()
    {
        if (TaskExists()) SchTasks($"/Delete /TN {Name} /F");
        StopRunning();
        Autostart.Set(false);
        if (!Directory.Exists(Dir)) return;
        if (!string.Equals(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), Dir, StringComparison.OrdinalIgnoreCase))
            Directory.Delete(Dir, recursive: true);
        else   // a running exe cannot delete itself: a hidden cmd does it a few seconds after we exit
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                $"/d /c ping -n 6 127.0.0.1 >nul & rmdir /s /q \"{Dir}\"") { CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory });
    }

    // Defaults that would hurt are overridden: no 72 h time limit, and it also runs on battery.
    internal static string TaskXml(string sid, string exe) => $"""
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <Triggers><LogonTrigger><UserId>{sid}</UserId></LogonTrigger></Triggers>
          <Principals><Principal id="Author"><UserId>{sid}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
          <Settings>
            <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
            <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
            <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
            <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
            <RestartOnFailure><Interval>PT1M</Interval><Count>3</Count></RestartOnFailure>
          </Settings>
          <Actions Context="Author"><Exec><Command>{System.Security.SecurityElement.Escape(exe)}</Command></Exec></Actions>
        </Task>
        """;

    static void StopRunning()
    {
        using var me = Process.GetCurrentProcess();
        foreach (var p in Process.GetProcessesByName(Name))
            using (p)
            {
                if (p.Id == me.Id || p.SessionId != me.SessionId) continue;
                try { p.Kill(); p.WaitForExit(5000); }
                catch (InvalidOperationException) { /* already gone */ }
                catch (System.ComponentModel.Win32Exception) { /* exiting right now */ }
            }
    }

    static bool TaskExists() => Start($"/Query /TN {Name}").Code == 0;

    static void SchTasks(string args)
    {
        var (code, error) = Start(args);
        if (code != 0) throw new InvalidOperationException($"schtasks {args}\n{error}");
    }

    static (int Code, string Error) Start(string args)
    {
        // full path: an elevated process must not search PATH
        using var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), args)
            { CreateNoWindow = true, RedirectStandardError = true })!;
        string error = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, error);
    }

    static void Show(string text) => System.Windows.Forms.MessageBox.Show(text, "Taskbar Monitor");
}
