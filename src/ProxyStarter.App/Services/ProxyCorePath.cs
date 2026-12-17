using System;
using System.IO;

namespace ProxyStarter.App.Services;

internal static class ProxyCorePath
{
    public static string UserRuntimeDirectory
    {
        get
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
            {
                return AppPaths.RuntimeDirectory;
            }

            return Path.Combine(localAppData, "ProxyStarter");
        }
    }

    public static string GetDefaultCorePath(string coreType)
    {
        var definition = CoreCatalog.Get(coreType);
        return ResolveDownloadTarget(definition.RelativeExecutablePath);
    }

    public static string ResolveExecutable(string configuredPath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            return string.Empty;
        }

        var trimmed = configuredPath.Trim();
        if (Path.IsPathRooted(trimmed))
        {
            if (File.Exists(trimmed))
            {
                return trimmed;
            }

            // If a canonical default path does not exist yet, allow a bundled/portable copy under AppContext.BaseDirectory.
            foreach (var def in CoreCatalog.All)
            {
                var canonical = ResolveDownloadTarget(def.RelativeExecutablePath);
                if (canonical.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    var portableCandidate = Path.Combine(AppContext.BaseDirectory, def.RelativeExecutablePath);
                    if (File.Exists(portableCandidate))
                    {
                        return portableCandidate;
                    }

                    break;
                }
            }

            return trimmed;
        }

        var userCandidate = Path.Combine(UserRuntimeDirectory, trimmed);
        if (File.Exists(userCandidate))
        {
            return userCandidate;
        }

        var baseCandidate = Path.Combine(AppContext.BaseDirectory, trimmed);
        if (File.Exists(baseCandidate))
        {
            return baseCandidate;
        }

        return userCandidate;
    }

    public static string ResolveDownloadTarget(string relativeExecutablePath)
    {
        if (Path.IsPathRooted(relativeExecutablePath))
        {
            return relativeExecutablePath;
        }

        return Path.Combine(UserRuntimeDirectory, relativeExecutablePath);
    }

    public static string ResolveDataPath(string path)
    {
        if (Path.IsPathRooted(path))
        {
            return path;
        }

        return Path.Combine(AppPaths.DataDirectory, path);
    }
}
