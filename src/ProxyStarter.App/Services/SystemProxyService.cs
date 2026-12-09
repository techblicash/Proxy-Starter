using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;
using ProxyStarter.App.Models;

namespace ProxyStarter.App.Services;

public sealed class SystemProxyService
{
    private const string InternetSettingsPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const string BackupFileName = "system-proxy-backup.json";
    private const int InternetOptionSettingsChanged = 39;
    private const int InternetOptionRefresh = 37;

    private readonly string _backupPath;
    private readonly VpnRoutingState? _vpnRoutingState;
    private readonly object _sync = new();

    public SystemProxyService(VpnRoutingState? vpnRoutingState = null)
    {
        _backupPath = Path.Combine(AppPaths.DataDirectory, BackupFileName);
        _vpnRoutingState = vpnRoutingState;
    }

    private const string DefaultBypassList =
        "localhost;127.*;10.*;172.16.*;172.17.*;172.18.*;172.19.*;172.20.*;172.21.*;172.22.*;172.23.*;172.24.*;172.25.*;172.26.*;172.27.*;172.28.*;172.29.*;172.30.*;172.31.*;192.168.*;<local>";

    public void Apply(AppSettings settings)
    {
        if (!settings.SystemProxyEnabled)
        {
            Restore();
            return;
        }

        try
        {
            var proxyServer = BuildProxyServer(settings);
            if (string.IsNullOrWhiteSpace(proxyServer))
            {
                return;
            }

            lock (_sync)
            {
                using var key = Registry.CurrentUser.CreateSubKey(InternetSettingsPath, writable: true);
                if (key is null)
                {
                    return;
                }

                SaveBackupIfNeeded(key);

                key.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
                key.SetValue("ProxyServer", proxyServer, RegistryValueKind.String);

                var baseOverride = TryLoadBackup(out var backup)
                    ? backup.ProxyOverride
                    : key.GetValue("ProxyOverride") as string;
                var vpnBypass = VpnRoutingService.BuildSystemProxyBypassEntries(_vpnRoutingState?.ActivePolicy);
                key.SetValue("ProxyOverride", BuildProxyOverride(baseOverride, vpnBypass), RegistryValueKind.String);

                NotifySystemProxyChanged();
            }
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "SystemProxyService: Apply");
        }
    }

    public void Restore()
    {
        try
        {
            lock (_sync)
            {
                if (!File.Exists(_backupPath))
                {
                    return;
                }

                using var key = Registry.CurrentUser.CreateSubKey(InternetSettingsPath, writable: true);
                if (key is null)
                {
                    return;
                }

                if (TryLoadBackup(out var backup))
                {
                    WriteState(key, backup);
                }

                TryDeleteBackup();
                NotifySystemProxyChanged();
            }
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "SystemProxyService: Restore");
        }
    }

    private void SaveBackupIfNeeded(RegistryKey key)
    {
        if (File.Exists(_backupPath))
        {
            return;
        }

        var backup = ReadState(key);
        var json = JsonSerializer.Serialize(backup, new JsonSerializerOptions { WriteIndented = true });
        AtomicFile.WriteAllText(_backupPath, json);
    }

    private bool TryLoadBackup(out ProxyState state)
    {
        state = new ProxyState();

        try
        {
            if (!File.Exists(_backupPath))
            {
                return false;
            }

            foreach (var json in AtomicFile.ReadTextCandidates(_backupPath))
            {
                var parsed = JsonSerializer.Deserialize<ProxyState>(json);
                if (parsed is null)
                {
                    continue;
                }

                state = parsed;
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "SystemProxyService: TryLoadBackup");
            return false;
        }
    }

    private static ProxyState ReadState(RegistryKey key)
    {
        var proxyEnableValue = key.GetValue("ProxyEnable");
        var proxyEnable = proxyEnableValue switch
        {
            int intValue => intValue != 0,
            _ => Convert.ToInt32(proxyEnableValue ?? 0) != 0
        };

        return new ProxyState
        {
            ProxyEnable = proxyEnable,
            ProxyServer = key.GetValue("ProxyServer") as string ?? string.Empty,
            ProxyOverride = key.GetValue("ProxyOverride") as string ?? string.Empty
        };
    }

    private static void WriteState(RegistryKey key, ProxyState state)
    {
        key.SetValue("ProxyEnable", state.ProxyEnable ? 1 : 0, RegistryValueKind.DWord);

        if (string.IsNullOrWhiteSpace(state.ProxyServer))
        {
            key.DeleteValue("ProxyServer", throwOnMissingValue: false);
        }
        else
        {
            key.SetValue("ProxyServer", state.ProxyServer, RegistryValueKind.String);
        }

        if (string.IsNullOrWhiteSpace(state.ProxyOverride))
        {
            key.DeleteValue("ProxyOverride", throwOnMissingValue: false);
        }
        else
        {
            key.SetValue("ProxyOverride", state.ProxyOverride, RegistryValueKind.String);
        }
    }

    private void TryDeleteBackup()
    {
        try
        {
            if (File.Exists(_backupPath))
            {
                File.Delete(_backupPath);
            }
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "SystemProxyService: TryDeleteBackup");
        }
    }

    internal static string BuildProxyServer(AppSettings settings)
    {
        if (settings.MixedPort > 0)
        {
            return $"127.0.0.1:{settings.MixedPort}";
        }

        if (settings.HttpPort > 0)
        {
            return $"127.0.0.1:{settings.HttpPort}";
        }

        if (settings.SocksPort > 0)
        {
            return $"socks=127.0.0.1:{settings.SocksPort}";
        }

        return string.Empty;
    }

    internal static string BuildProxyOverride(
        string? existingOverride,
        System.Collections.Generic.IReadOnlyList<string>? extraBypassEntries = null)
    {
        var entries = new System.Collections.Generic.List<string>();
        var seen = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(existingOverride))
        {
            foreach (var raw in existingOverride.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (seen.Add(raw))
                {
                    entries.Add(raw);
                }
            }
        }

        foreach (var entry in DefaultBypassList.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (seen.Add(entry))
            {
                entries.Add(entry);
            }
        }

        if (extraBypassEntries is not null)
        {
            foreach (var entry in extraBypassEntries)
            {
                var trimmed = entry?.Trim();
                if (!string.IsNullOrWhiteSpace(trimmed) && seen.Add(trimmed))
                {
                    entries.Add(trimmed);
                }
            }
        }

        return string.Join(";", entries);
    }

    private static void NotifySystemProxyChanged()
    {
        InternetSetOption(IntPtr.Zero, InternetOptionSettingsChanged, IntPtr.Zero, 0);
        InternetSetOption(IntPtr.Zero, InternetOptionRefresh, IntPtr.Zero, 0);
    }

    [DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

    private sealed class ProxyState
    {
        public bool ProxyEnable { get; set; }
        public string ProxyServer { get; set; } = string.Empty;
        public string ProxyOverride { get; set; } = string.Empty;
    }
}
