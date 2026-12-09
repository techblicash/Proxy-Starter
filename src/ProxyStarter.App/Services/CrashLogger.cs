using System;
using System.IO;
using System.Text;

namespace ProxyStarter.App.Services;

public static class CrashLogger
{
    private const long MaxLogSizeBytes = 5 * 1024 * 1024;
    private const int MaxArchivedLogs = 3;
    private static readonly object Gate = new();

    public static string LogPath => Path.Combine(AppPaths.LogsDirectory, "crash.log");

    public static void Log(Exception exception, string context)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogsDirectory);

            var builder = new StringBuilder();
            builder.AppendLine("============================================================");
            builder.AppendLine(DateTimeOffset.Now.ToString("O"));
            builder.AppendLine(context);
            builder.AppendLine(exception.ToString());
            builder.AppendLine();

            lock (Gate)
            {
                RotateIfNeeded();
                File.AppendAllText(LogPath, builder.ToString(), new UTF8Encoding(false));
            }
        }
        catch
        {
        }
    }

    private static void RotateIfNeeded()
    {
        try
        {
            if (!File.Exists(LogPath))
            {
                return;
            }

            var info = new FileInfo(LogPath);
            if (info.Length < MaxLogSizeBytes)
            {
                return;
            }

            for (var i = MaxArchivedLogs; i >= 1; i--)
            {
                var source = i == 1 ? LogPath : $"{LogPath}.{i - 1}";
                var target = $"{LogPath}.{i}";
                if (File.Exists(source))
                {
                    File.Move(source, target, overwrite: true);
                }
            }
        }
        catch
        {
        }
    }
}

