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

    public static string ResolveExecutable(string configuredPath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            return string.Empty;
        }

        if (Path.IsPathRooted(configuredPath))
        {
            return configuredPath;
        }

        var userCandidate = Path.Combine(UserRuntimeDirectory, configuredPath);
        if (File.Exists(userCandidate))
        {
            return userCandidate;
        }

        return Path.Combine(AppContext.BaseDirectory, configuredPath);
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
