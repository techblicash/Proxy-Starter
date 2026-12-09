using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;

namespace ProxyStarter.App.Helpers;

public static class ElevationHelper
{
    public static bool IsRunningAsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static bool TryRestartAsAdministrator()
    {
        try
        {
            var executablePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(executablePath))
            {
                executablePath = Process.GetCurrentProcess().MainModule?.FileName;
            }

            if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
            {
                return false;
            }

            var filteredArgs = new System.Collections.Generic.List<string>();
            var rawArgs = Environment.GetCommandLineArgs().Skip(1).ToArray();
            for (var i = 0; i < rawArgs.Length; i++)
            {
                if (string.Equals(rawArgs[i], Services.SingleInstanceService.WaitForPidArgument, StringComparison.OrdinalIgnoreCase))
                {
                    i++;
                    continue;
                }

                filteredArgs.Add(QuoteArgument(rawArgs[i]));
            }

            filteredArgs.Add(Services.SingleInstanceService.WaitForPidArgument);
            filteredArgs.Add(Environment.ProcessId.ToString());

            var startInfo = new ProcessStartInfo
            {
                FileName = executablePath,
                Arguments = string.Join(" ", filteredArgs),
                WorkingDirectory = Path.GetDirectoryName(executablePath) ?? AppContext.BaseDirectory,
                UseShellExecute = true,
                Verb = "runas"
            };

            Process.Start(startInfo);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string QuoteArgument(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "\"\"";
        }

        if (!value.Contains(' ') && !value.Contains('"'))
        {
            return value;
        }

        return "\"" + value.Replace("\"", "\\\"") + "\"";
    }
}
