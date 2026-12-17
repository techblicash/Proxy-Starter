using System;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using ProxyStarter.App.Helpers;
using ProxyStarter.App.Models;

namespace ProxyStarter.App.Services;

public sealed class AutoStartService
{
    internal const string StartupArgument = "--windows-startup";
    internal const string ScheduledTaskName = "ProxyStarterAutoStart";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppValueName = "ProxyStarter";

    public bool IsEnabled()
    {
        return IsRegistryRunEnabled() || IsScheduledTaskEnabled();
    }

    public void Apply(bool enable, bool runElevated = false)
    {
        if (!enable)
        {
            Disable();
            return;
        }

        var exePath = ResolveExecutablePath();
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return;
        }

        if (runElevated && OperatingSystem.IsWindows())
        {
            if (TryInstallScheduledTask(exePath, runElevated: true, allowUacPrompt: true))
            {
                DisableRegistryRun();
                return;
            }
        }

        // Non-elevated auto-start (or user cancelled UAC for elevated task): use HKCU Run key.
        if (OperatingSystem.IsWindows() && IsScheduledTaskEnabled())
        {
            TryDeleteScheduledTask(allowUacPrompt: false);
        }

        EnableRegistryRun(exePath);
    }

    /// <summary>
    /// Called in the background during app startup to seamlessly upgrade an existing HKCU Run
    /// auto-start entry to an elevated Task Scheduler logon task (no repeated UAC prompts on boot)
    /// and keep the executable path up-to-date across Velopack updates.
    /// </summary>
    public void SyncOnStartup(AppSettings settings)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var registryEnabled = IsRegistryRunEnabled();
            var taskEnabled = IsScheduledTaskEnabled();
            var shouldAutoStart = settings.AutoStart || registryEnabled || taskEnabled;
            if (!shouldAutoStart)
            {
                return;
            }

            var exePath = ResolveExecutablePath();
            if (string.IsNullOrWhiteSpace(exePath))
            {
                return;
            }

            // Whenever the app is already running elevated (e.g. TUN mode or after one-time elevation),
            // silently create/refresh the HighestAvailable logon task so future boots never prompt UAC again.
            if (ElevationHelper.IsRunningAsAdministrator())
            {
                if (TryInstallScheduledTask(exePath, runElevated: true, allowUacPrompt: false))
                {
                    if (registryEnabled)
                    {
                        DisableRegistryRun();
                    }

                    return;
                }
            }

            if (registryEnabled)
            {
                EnableRegistryRun(exePath);
            }
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "AutoStartService: SyncOnStartup");
        }
    }

    internal static string BuildTaskXml(
        string executablePath,
        string arguments,
        bool runElevated,
        string? userId = null)
    {
        var workingDir = Path.GetDirectoryName(executablePath) ?? AppContext.BaseDirectory;
        var runLevel = runElevated ? "HighestAvailable" : "LeastPrivilege";
        var escapedExe = SecurityElement.Escape(executablePath) ?? executablePath;
        var escapedArgs = SecurityElement.Escape(arguments) ?? arguments;
        var escapedWorkDir = SecurityElement.Escape(workingDir) ?? workingDir;
        var escapedUser = string.IsNullOrWhiteSpace(userId) ? string.Empty : SecurityElement.Escape(userId) ?? string.Empty;

        var userElement = string.IsNullOrWhiteSpace(escapedUser)
            ? string.Empty
            : $"      <UserId>{escapedUser}</UserId>\r\n";

        var triggerUserElement = string.IsNullOrWhiteSpace(escapedUser)
            ? string.Empty
            : $"      <UserId>{escapedUser}</UserId>\r\n";

        return
            "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
            "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
            "  <RegistrationInfo>\r\n" +
            "    <Description>Start Proxy Starter automatically at user logon without repeated UAC prompts.</Description>\r\n" +
            "  </RegistrationInfo>\r\n" +
            "  <Triggers>\r\n" +
            "    <LogonTrigger>\r\n" +
            "      <Enabled>true</Enabled>\r\n" +
            triggerUserElement +
            "    </LogonTrigger>\r\n" +
            "  </Triggers>\r\n" +
            "  <Principals>\r\n" +
            "    <Principal id=\"Author\">\r\n" +
            userElement +
            "      <LogonType>InteractiveToken</LogonType>\r\n" +
            $"      <RunLevel>{runLevel}</RunLevel>\r\n" +
            "    </Principal>\r\n" +
            "  </Principals>\r\n" +
            "  <Settings>\r\n" +
            "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
            "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
            "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
            "    <AllowHardTerminate>false</AllowHardTerminate>\r\n" +
            "    <StartWhenAvailable>true</StartWhenAvailable>\r\n" +
            "    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\r\n" +
            "    <IdleSettings>\r\n" +
            "      <StopOnIdleEnd>false</StopOnIdleEnd>\r\n" +
            "      <RestartOnIdle>false</RestartOnIdle>\r\n" +
            "    </IdleSettings>\r\n" +
            "    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n" +
            "    <Enabled>true</Enabled>\r\n" +
            "    <Hidden>false</Hidden>\r\n" +
            "    <RunOnlyIfIdle>false</RunOnlyIfIdle>\r\n" +
            "    <WakeToRun>false</WakeToRun>\r\n" +
            "    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n" +
            "    <Priority>4</Priority>\r\n" +
            "  </Settings>\r\n" +
            "  <Actions Context=\"Author\">\r\n" +
            "    <Exec>\r\n" +
            $"      <Command>{escapedExe}</Command>\r\n" +
            $"      <Arguments>{escapedArgs}</Arguments>\r\n" +
            $"      <WorkingDirectory>{escapedWorkDir}</WorkingDirectory>\r\n" +
            "    </Exec>\r\n" +
            "  </Actions>\r\n" +
            "</Task>\r\n";
    }

    private static bool IsRegistryRunEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var value = key?.GetValue(AppValueName) as string;
            return !string.IsNullOrWhiteSpace(value);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsScheduledTaskEnabled()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Query /TN \"{ScheduledTaskName}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return false;
            }

            if (!process.WaitForExit(3000))
            {
                try { process.Kill(); } catch { }
                return false;
            }

            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryInstallScheduledTask(string executablePath, bool runElevated, bool allowUacPrompt)
    {
        var tempXmlPath = Path.Combine(Path.GetTempPath(), $"proxystarter-task-{Guid.NewGuid():N}.xml");
        try
        {
            var userId = GetCurrentWindowsUserId();
            var xml = BuildTaskXml(executablePath, StartupArgument, runElevated, userId);
            File.WriteAllText(tempXmlPath, xml, Encoding.Unicode);

            var args = $"/Create /TN \"{ScheduledTaskName}\" /XML \"{tempXmlPath}\" /F";
            return RunSchtasks(args, needsElevation: runElevated, allowUacPrompt: allowUacPrompt);
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "AutoStartService: TryInstallScheduledTask");
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(tempXmlPath))
                {
                    File.Delete(tempXmlPath);
                }
            }
            catch
            {
            }
        }
    }

    private static void TryDeleteScheduledTask(bool allowUacPrompt)
    {
        try
        {
            if (!IsScheduledTaskEnabled())
            {
                return;
            }

            RunSchtasks($"/Delete /TN \"{ScheduledTaskName}\" /F", needsElevation: true, allowUacPrompt: allowUacPrompt);
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "AutoStartService: TryDeleteScheduledTask");
        }
    }

    private static bool RunSchtasks(string arguments, bool needsElevation, bool allowUacPrompt)
    {
        var isAdmin = ElevationHelper.IsRunningAsAdministrator();
        if (needsElevation && !isAdmin && !allowUacPrompt)
        {
            return false;
        }

        var useShellExecute = needsElevation && !isAdmin;
        var startInfo = new ProcessStartInfo
        {
            FileName = "schtasks.exe",
            Arguments = arguments,
            UseShellExecute = useShellExecute,
            CreateNoWindow = !useShellExecute,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = !useShellExecute,
            RedirectStandardError = !useShellExecute
        };

        if (useShellExecute)
        {
            startInfo.Verb = "runas";
        }

        using var process = Process.Start(startInfo);
        if (process is null)
        {
            return false;
        }

        if (!process.WaitForExit(15_000))
        {
            try { process.Kill(); } catch { }
            return false;
        }

        return process.ExitCode == 0;
    }

    private static void EnableRegistryRun(string exePath)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                           ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            key?.SetValue(AppValueName, $"\"{exePath}\" {StartupArgument}");
        }
        catch
        {
        }
    }

    private static void Disable()
    {
        DisableRegistryRun();
        if (OperatingSystem.IsWindows())
        {
            TryDeleteScheduledTask(allowUacPrompt: true);
        }
    }

    private static void DisableRegistryRun()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            key?.DeleteValue(AppValueName, throwOnMissingValue: false);
        }
        catch
        {
        }
    }

    private static string? ResolveExecutablePath()
    {
        var exePath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            return exePath;
        }

        try
        {
            return Process.GetCurrentProcess().MainModule?.FileName;
        }
        catch
        {
            return null;
        }
    }

    private static string? GetCurrentWindowsUserId()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var identity = WindowsIdentity.GetCurrent();
                return identity.Name;
            }
        }
        catch
        {
        }

        return null;
    }
}
