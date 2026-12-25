using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ProxyStarter.App.Helpers;
using ProxyStarter.App.Models;

namespace ProxyStarter.App.Services;

public sealed class VpnController : IDisposable
{
    private const int MaxVpnLogEntries = 200;

    private readonly VpnRoutingState _routingState;
    private readonly CoreController _coreController;
    private readonly SystemProxyService _systemProxyService;
    private readonly AppSettingsStore _settingsStore;
    private readonly MihomoLogService _logService;
    private readonly VpnClientDownloadService? _clientDownloadService;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _logSync = new();
    private readonly Queue<string> _recentLogs = new();
    private readonly WindowsJobObject _jobObject = new();

    private Process? _vpnProcess;
    private EventHandler? _vpnProcessExitedHandler;
    private string? _activeRasConnectionName;
    private string? _tempAuthFile;
    private string? _tempSplitScriptFile;
    private string? _tempMetaFile;
    private CancellationTokenSource? _metaPollCts;
    private Task? _metaPollTask;
    private VpnProfile? _activeProfile;
    private bool _hasAppliedNrpt;
    private bool _disposed;

    public VpnController(
        VpnRoutingState routingState,
        CoreController coreController,
        SystemProxyService systemProxyService,
        AppSettingsStore settingsStore,
        MihomoLogService logService,
        VpnClientDownloadService? clientDownloadService = null)
    {
        _routingState = routingState;
        _coreController = coreController;
        _systemProxyService = systemProxyService;
        _settingsStore = settingsStore;
        _logService = logService;
        _clientDownloadService = clientDownloadService;
    }

    public bool IsConnected => _activeProfile is not null;
    public VpnProfile? ActiveProfile => _activeProfile?.Clone();
    public VpnRoutingPolicy? ActivePolicy => _routingState.ActivePolicy;

    public event EventHandler<VpnProfile?>? ConnectionChanged;
    public event EventHandler<string>? VpnLogReceived;
    public event EventHandler<(string ProfileId, string ExecutablePath)>? ClientExecutableConfigured;

    public async Task<VpnClientEnsureResult> EnsureClientCoreAsync(
        VpnProfile profile,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (_clientDownloadService is null)
        {
            throw new InvalidOperationException("VPN client download service is not available.");
        }

        var result = await _clientDownloadService.EnsureClientAvailableAsync(
            profile.Protocol,
            profile.ClientExecutablePath,
            msg => EmitLog("INFO", msg),
            cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(result.ExecutablePath)
            && !string.Equals(profile.ClientExecutablePath?.Trim(), result.ExecutablePath, StringComparison.OrdinalIgnoreCase))
        {
            ClientExecutableConfigured?.Invoke(this, (profile.Id, result.ExecutablePath));
        }

        return result;
    }

    public IReadOnlyList<string> GetRecentLogs()
    {
        lock (_logSync)
        {
            return _recentLogs.ToArray();
        }
    }

    public void ClearLogs()
    {
        lock (_logSync)
        {
            _recentLogs.Clear();
        }
    }

    public async Task ConnectAsync(VpnProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await DisconnectCoreInternalAsync(syncProxyCore: false, cancellationToken).ConfigureAwait(false);

            var snapshot = profile.Clone();
            snapshot.TransientOtpCode = profile.TransientOtpCode;

            ValidateProfile(snapshot);
            var resolvedGatewayIps = await ResolveGatewayIpsAsync(snapshot, cancellationToken).ConfigureAwait(false);
            var policy = VpnRoutingService.BuildPolicy(snapshot, resolvedGatewayIps: resolvedGatewayIps);

            EmitLog("INFO", $"Connecting VPN '{snapshot.Name}' ({VpnProtocols.GetDisplayName(snapshot.Protocol)}, SplitTunnel={snapshot.SplitTunnelOnly})...");

            switch (snapshot.Protocol)
            {
                case VpnProtocolType.WireGuard:
                    await ConnectWireGuardAsync(snapshot, policy, cancellationToken).ConfigureAwait(false);
                    break;

                case VpnProtocolType.Sstp:
                case VpnProtocolType.Ikev2:
                case VpnProtocolType.L2tpIpsec:
                case VpnProtocolType.Pptp:
                    await ConnectWindowsNativeAsync(snapshot, policy, cancellationToken).ConfigureAwait(false);
                    break;

                case VpnProtocolType.ArraySsl:
                case VpnProtocolType.OpenConnect:
                    await ConnectOpenConnectAsync(snapshot, policy, cancellationToken).ConfigureAwait(false);
                    break;

                case VpnProtocolType.OpenVpn:
                    await ConnectOpenVpnAsync(snapshot, policy, cancellationToken).ConfigureAwait(false);
                    break;

                default:
                    throw new NotSupportedException($"Unsupported VPN protocol: {snapshot.Protocol}");
            }

            _activeProfile = snapshot;
            ConnectionChanged?.Invoke(this, ActiveProfile);
            EmitLog("INFO", $"VPN '{snapshot.Name}' is connected. Proxy coexistence active (SplitTunnel={snapshot.SplitTunnelOnly}).");
        }
        catch (Exception ex)
        {
            EmitLog("ERROR", $"Failed to connect VPN '{profile.Name}': {ex.Message}");
            CrashLogger.Log(ex, $"VpnController: ConnectAsync ({profile.Protocol})");
            await DisconnectCoreInternalAsync(syncProxyCore: true, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await DisconnectCoreInternalAsync(syncProxyCore: true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Rebuilds the active split-tunnel routing policy when the user edits an already-connected VPN profile.
    /// </summary>
    public async Task RefreshActivePolicyAsync(VpnProfile updatedProfile, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_activeProfile is null || !string.Equals(_activeProfile.Id, updatedProfile.Id, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var snapshot = updatedProfile.Clone();
            var existingAdapter = _routingState.ActivePolicy?.EffectiveAdapterName;
            var existingGatewayIps = _routingState.ActivePolicy?.ResolvedGatewayIps;
            var existingPushedDns = _routingState.ActivePolicy?.PushedDnsServers;
            var newPolicy = VpnRoutingService.BuildPolicy(snapshot, existingAdapter, existingGatewayIps, existingPushedDns);
            _activeProfile = snapshot;
            _routingState.SetActivePolicy(newPolicy);

            await Task.WhenAll(
                SyncProxyCoexistenceAsync(cancellationToken),
                SyncWindowsNrptAsync(newPolicy, cancellationToken)).ConfigureAwait(false);
            ConnectionChanged?.Invoke(this, ActiveProfile);
            EmitLog("INFO", $"Updated split-tunnel routing rules for active VPN '{snapshot.Name}'.");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ConnectWireGuardAsync(VpnProfile profile, VpnRoutingPolicy policy, CancellationToken cancellationToken)
    {
        if (!VpnRoutingService.TryBuildMihomoWireGuardProxy(policy, out _))
        {
            throw new InvalidOperationException("WireGuard requires server endpoint, private key, and peer public key.");
        }

        _routingState.SetActivePolicy(policy);

        if (_coreController.IsRunning)
        {
            EmitLog("INFO", "Reloading running proxy core with built-in WireGuard VPN split-tunnel outbound...");
            await _coreController.ReloadIfRunningAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            EmitLog("INFO", "Starting proxy core to host built-in WireGuard VPN split-tunnel outbound...");
            await _coreController.StartAsync(cancellationToken).ConfigureAwait(false);
        }

        if (_coreController.IsRunning)
        {
            _systemProxyService.Apply(_settingsStore.Settings);
        }
    }

    private async Task ConnectWindowsNativeAsync(VpnProfile profile, VpnRoutingPolicy policy, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows Native RAS VPN protocols require Windows.");
        }

        var connectionName = VpnRoutingService.BuildWindowsRasConnectionName(profile);
        var provisionScript = VpnRoutingService.BuildWindowsRasProvisionScript(profile, policy);
        EmitLog("INFO", $"Provisioning Windows RAS VPN '{connectionName}' ({VpnProtocols.GetWindowsTunnelType(profile.Protocol)}, SplitTunneling={profile.SplitTunnelOnly})...");

        await RunPowerShellScriptAsync(provisionScript, cancellationToken).ConfigureAwait(false);

        EmitLog("INFO", $"Dialing Windows RAS VPN '{connectionName}'...");
        var dialArgs = new List<string> { connectionName };
        if (!string.IsNullOrWhiteSpace(profile.Username))
        {
            dialArgs.Add(profile.Username.Trim());
            dialArgs.Add(profile.GetPassword());
        }

        var dialResult = await RunCommandAsync("rasdial.exe", dialArgs, cancellationToken).ConfigureAwait(false);
        if (dialResult.ExitCode != 0)
        {
            var err = string.IsNullOrWhiteSpace(dialResult.StdErr) ? dialResult.StdOut : dialResult.StdErr;
            throw new InvalidOperationException($"rasdial failed (exit {dialResult.ExitCode}): {err.Trim()}");
        }

        _activeRasConnectionName = connectionName;
        var adapterName = DetectAdapterName(connectionName, profile.AdapterName);
        var updatedPolicy = VpnRoutingService.BuildPolicy(profile, adapterName, policy.ResolvedGatewayIps);
        _routingState.SetActivePolicy(updatedPolicy);

        await Task.WhenAll(
            SyncProxyCoexistenceAsync(cancellationToken),
            SyncWindowsNrptAsync(updatedPolicy, cancellationToken)).ConfigureAwait(false);
    }

    private async Task ConnectOpenConnectAsync(VpnProfile profile, VpnRoutingPolicy policy, CancellationToken cancellationToken)
    {
        var executable = await ResolveOrAutoInstallClientAsync(
            profile,
            "openconnect.exe",
            new[]
            {
                Path.Combine(VpnClientDownloadService.ManagedOpenConnectDirectory, "openconnect.exe"),
                Path.Combine(AppPaths.RuntimeDirectory, "vpn", "openconnect", "openconnect.exe"),
                Path.Combine(AppPaths.RuntimeDirectory, "vpn", "openconnect.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OpenConnect", "openconnect.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "OpenConnect", "openconnect.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OpenConnect-GUI", "openconnect.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "OpenConnect-GUI", "openconnect.exe")
            },
            cancellationToken).ConfigureAwait(false);

        var baseVpncScript = LocateVpncScript(Path.GetDirectoryName(executable));
        var physicalGateway = DetectPhysicalDefaultGatewayIpv4();
        var vpnDir = Path.Combine(AppPaths.DataDirectory, "vpn");
        Directory.CreateDirectory(vpnDir);
        var splitScriptPath = Path.Combine(vpnDir, $"vpnc-split-{profile.Id}.wsf");
        var metaFilePath = Path.Combine(vpnDir, $"vpnc-meta-{profile.Id}.txt");
        TryDeleteFile(metaFilePath);
        TryDeleteFile(metaFilePath + ".tmp");
        _tempMetaFile = metaFilePath;

        var scriptContent = VpnRoutingService.BuildOpenConnectSplitWrapperWsf(
            policy,
            baseVpncScript,
            physicalGateway,
            metaFilePath);
        AtomicFile.WriteAllText(splitScriptPath, scriptContent, new UTF8Encoding(false));
        _tempSplitScriptFile = splitScriptPath;

        if (!string.IsNullOrWhiteSpace(physicalGateway))
        {
            EmitLog("INFO", $"Detected physical LAN gateway {physicalGateway} for OpenConnect outer tunnel route.");
        }

        var args = VpnRoutingService.BuildOpenConnectArguments(profile, policy, splitScriptPath);
        var stdinLines = new List<string>();
        var password = profile.GetPassword();
        if (!string.IsNullOrEmpty(password))
        {
            stdinLines.Add(password);
        }

        var promptState = new OpenConnectPromptState
        {
            PasswordSentOnStdin = !string.IsNullOrEmpty(password)
        };

        // Only reload the proxy core BEFORE launching openconnect.exe when TUN mode is enabled,
        // so the TUN adapter excludes the VPN gateway IP before openconnect.exe dials out.
        // In System Proxy mode, openconnect.exe connects directly without WinINet proxy, so we
        // avoid a redundant reload and perform a single fast reload once the VPN adapter & DNS arrive.
        _routingState.SetActivePolicy(policy);
        var preSyncedProxy = false;
        if (_coreController.IsRunning && _settingsStore.Settings.TunEnabled)
        {
            await SyncProxyCoexistenceAsync(cancellationToken).ConfigureAwait(false);
            preSyncedProxy = true;
        }

        var runtimeMeta = await StartManagedVpnProcessAsync(
            executable,
            args,
            stdinLines,
            promptText => VpnRoutingService.EvaluateOpenConnectPrompt(promptText, profile, promptState),
            waitForSplitScriptReady: true,
            runtimeMetaFilePath: metaFilePath,
            onLateRuntimeReady: (process, meta) => _ = Task.Run(() => ApplyLateOpenConnectRuntimeMetaAsync(process, policy.ResolvedGatewayIps, meta)),
            cancellationToken).ConfigureAwait(false);

        var finalPolicy = BuildOpenConnectRuntimePolicy(profile, policy, runtimeMeta);
        var policyChanged = !string.Equals(finalPolicy.EffectiveAdapterName, policy.EffectiveAdapterName, StringComparison.OrdinalIgnoreCase)
            || finalPolicy.PushedDnsServers.Count > 0;

        _routingState.SetActivePolicy(finalPolicy);

        if (!string.IsNullOrWhiteSpace(finalPolicy.EffectiveAdapterName))
        {
            var dnsDesc = finalPolicy.DnsServers.Count > 0
                ? string.Join(", ", finalPolicy.DnsServers)
                : "system";
            EmitLog("INFO", $"Bound VPN interface '{finalPolicy.EffectiveAdapterName}' for split-tunnel domain routing (DNS: {dnsDesc}).");
        }
        else
        {
            EmitLog("WARNING", "Could not detect the VPN virtual network adapter name; domain-based split-tunnel routing may fall back to DIRECT.");
        }

        if (finalPolicy.DnsServers.Count == 0
            && (finalPolicy.ExactDomains.Count > 0 || finalPolicy.DomainSuffixes.Count > 0))
        {
            EmitLog("WARNING", "VPN server did not push any internal DNS server and no custom VPN DNS is configured. Internal-only domains may require specifying a VPN DNS server in the profile.");
        }

        var postSyncTasks = new List<Task>(2);
        if (!preSyncedProxy || policyChanged)
        {
            postSyncTasks.Add(SyncProxyCoexistenceAsync(cancellationToken));
        }

        postSyncTasks.Add(SyncWindowsNrptAsync(finalPolicy, cancellationToken));
        await Task.WhenAll(postSyncTasks).ConfigureAwait(false);
    }

    private VpnRoutingPolicy BuildOpenConnectRuntimePolicy(
        VpnProfile profile,
        VpnRoutingPolicy baselinePolicy,
        VpnRuntimeMetadata runtimeMeta)
    {
        var detectedAdapter = !string.IsNullOrWhiteSpace(profile.AdapterName)
            ? profile.AdapterName.Trim()
            : ResolveAdapterNameFromMetadata(runtimeMeta);
        if (string.IsNullOrWhiteSpace(detectedAdapter))
        {
            detectedAdapter = DetectAdapterName("OpenConnect", profile.AdapterName, "Wintun", "TAP-Windows");
        }

        return VpnRoutingService.BuildPolicy(
            profile,
            detectedAdapter,
            baselinePolicy.ResolvedGatewayIps,
            runtimeMeta.Dns4);
    }

    private async Task ApplyLateOpenConnectRuntimeMetaAsync(
        Process process,
        IReadOnlyList<string> resolvedGatewayIps,
        VpnRuntimeMetadata runtimeMeta)
    {
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_activeProfile is null || !ReferenceEquals(_vpnProcess, process))
            {
                return;
            }

            var current = _routingState.ActivePolicy;
            var baseline = current ?? VpnRoutingService.BuildPolicy(_activeProfile, resolvedGatewayIps: resolvedGatewayIps);
            var updated = BuildOpenConnectRuntimePolicy(_activeProfile, baseline, runtimeMeta);

            var adapterChanged = !string.Equals(
                updated.EffectiveAdapterName,
                current?.EffectiveAdapterName ?? string.Empty,
                StringComparison.OrdinalIgnoreCase);
            var dnsChanged = !updated.DnsServers.SequenceEqual(
                current?.DnsServers ?? Array.Empty<string>(),
                StringComparer.OrdinalIgnoreCase);

            if (!adapterChanged && !dnsChanged)
            {
                return;
            }

            _routingState.SetActivePolicy(updated);
            var dnsDesc = updated.DnsServers.Count > 0
                ? string.Join(", ", updated.DnsServers)
                : "system";
            EmitLog("INFO", $"Updated VPN interface '{updated.EffectiveAdapterName}' for split-tunnel domain routing (DNS: {dnsDesc}).");
            await Task.WhenAll(
                SyncProxyCoexistenceAsync(CancellationToken.None),
                SyncWindowsNrptAsync(updated, CancellationToken.None)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            EmitLog("WARNING", $"Could not apply updated VPN runtime metadata: {ex.Message}");
            CrashLogger.Log(ex, "VpnController: ApplyLateOpenConnectRuntimeMetaAsync");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ConnectOpenVpnAsync(VpnProfile profile, VpnRoutingPolicy policy, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(profile.ConfigFilePath) || !File.Exists(profile.ConfigFilePath))
        {
            throw new FileNotFoundException("OpenVPN requires a valid .ovpn configuration file.", profile.ConfigFilePath);
        }

        var executable = await ResolveOrAutoInstallClientAsync(
            profile,
            "openvpn.exe",
            new[]
            {
                Path.Combine(VpnClientDownloadService.ManagedOpenVpnDirectory, "openvpn.exe"),
                Path.Combine(AppPaths.RuntimeDirectory, "vpn", "openvpn", "openvpn.exe"),
                Path.Combine(AppPaths.RuntimeDirectory, "vpn", "openvpn.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OpenVPN", "bin", "openvpn.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "OpenVPN", "bin", "openvpn.exe")
            },
            cancellationToken).ConfigureAwait(false);

        string? authFile = null;
        if (!string.IsNullOrWhiteSpace(profile.Username))
        {
            var vpnDir = Path.Combine(AppPaths.DataDirectory, "vpn");
            Directory.CreateDirectory(vpnDir);
            authFile = Path.Combine(vpnDir, $"ovpn-auth-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(authFile, $"{profile.Username.Trim()}\n{profile.GetPassword()}\n", new UTF8Encoding(false));
            _tempAuthFile = authFile;
        }

        var args = VpnRoutingService.BuildOpenVpnArguments(profile, policy, authFile);

        _routingState.SetActivePolicy(policy);
        var preSyncedProxy = false;
        if (_coreController.IsRunning && _settingsStore.Settings.TunEnabled)
        {
            await SyncProxyCoexistenceAsync(cancellationToken).ConfigureAwait(false);
            preSyncedProxy = true;
        }

        await StartManagedVpnProcessAsync(
            executable,
            args,
            Array.Empty<string>(),
            promptResponder: null,
            waitForSplitScriptReady: false,
            runtimeMetaFilePath: null,
            onLateRuntimeReady: null,
            cancellationToken).ConfigureAwait(false);

        var activePolicy = policy;
        var detectedAdapter = DetectAdapterName("OpenVPN", profile.AdapterName, "Wintun", "TAP-Windows");
        var adapterChanged = !string.IsNullOrWhiteSpace(detectedAdapter)
            && !string.Equals(detectedAdapter, policy.EffectiveAdapterName, StringComparison.OrdinalIgnoreCase);
        if (adapterChanged)
        {
            activePolicy = VpnRoutingService.BuildPolicy(profile, detectedAdapter, policy.ResolvedGatewayIps);
            _routingState.SetActivePolicy(activePolicy);
            EmitLog("INFO", $"Bound OpenVPN interface '{activePolicy.EffectiveAdapterName}' for split-tunnel domain routing.");
        }

        var postSyncTasks = new List<Task>(2);
        if (!preSyncedProxy || adapterChanged)
        {
            postSyncTasks.Add(SyncProxyCoexistenceAsync(cancellationToken));
        }

        postSyncTasks.Add(SyncWindowsNrptAsync(activePolicy, cancellationToken));
        await Task.WhenAll(postSyncTasks).ConfigureAwait(false);
    }

    private sealed class VpnRuntimeMetadata
    {
        public string? IfName { get; set; }
        public int? IfIndex { get; set; }
        public string? Ip4 { get; set; }
        public IReadOnlyList<string> Dns4 { get; set; } = Array.Empty<string>();
        public int? DefRouteRc { get; set; }
        public int? SplitIncCount { get; set; }
        public bool? BaseScriptFound { get; set; }
    }

    internal async Task<Process> StartManagedVpnProcessForTestAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string? runtimeMetaFilePath,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _tempMetaFile = runtimeMetaFilePath;
            await StartManagedVpnProcessAsync(
                executablePath,
                arguments,
                Array.Empty<string>(),
                promptResponder: null,
                waitForSplitScriptReady: !string.IsNullOrWhiteSpace(runtimeMetaFilePath),
                runtimeMetaFilePath: runtimeMetaFilePath,
                onLateRuntimeReady: null,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return _vpnProcess!;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void SafeCancel(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        catch
        {
        }
    }

    private async Task<VpnRuntimeMetadata> StartManagedVpnProcessAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        IReadOnlyList<string> stdinLines,
        Func<string, OpenConnectPromptDecision>? promptResponder,
        bool waitForSplitScriptReady,
        string? runtimeMetaFilePath,
        Action<Process, VpnRuntimeMetadata>? onLateRuntimeReady,
        CancellationToken cancellationToken)
    {
        var keepStdinOpen = promptResponder is not null;
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = Path.GetDirectoryName(executablePath) ?? AppPaths.DataDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdinLines.Count > 0 || keepStdinOpen,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        var process = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        };

        var startupOutput = new StringBuilder();
        var outputLock = new object();
        var stdinLock = new SemaphoreSlim(1, 1);
        var connectedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var exitedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scriptErrorTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtimeMeta = new VpnRuntimeMetadata();
        var initialStartupDone = false;
        var configuredFallbackArmed = false;
        string? lastLoggedMetaSummary = null;
        string? diagnosticHint = null;
        string? scriptErrorLine = null;

        VpnRuntimeMetadata SnapshotRuntimeMetaLocked() => new()
        {
            IfName = runtimeMeta.IfName,
            IfIndex = runtimeMeta.IfIndex,
            Ip4 = runtimeMeta.Ip4,
            Dns4 = runtimeMeta.Dns4.ToArray(),
            DefRouteRc = runtimeMeta.DefRouteRc,
            SplitIncCount = runtimeMeta.SplitIncCount,
            BaseScriptFound = runtimeMeta.BaseScriptFound
        };

        bool TryHandleRuntimeMarkerLine(string line)
        {
            if (VpnRoutingService.TryParseOpenConnectRuntimeMeta(
                    line,
                    out var metaIfName,
                    out var metaIfIndex,
                    out var metaIp4,
                    out var metaDns4,
                    out var metaDefRc,
                    out var metaSplitInc,
                    out var metaBaseFound))
            {
                string? summaryToLog = null;
                lock (outputLock)
                {
                    if (!string.IsNullOrWhiteSpace(metaIfName))
                    {
                        runtimeMeta.IfName = metaIfName;
                    }

                    if (metaIfIndex.HasValue)
                    {
                        runtimeMeta.IfIndex = metaIfIndex;
                    }

                    if (!string.IsNullOrWhiteSpace(metaIp4))
                    {
                        runtimeMeta.Ip4 = metaIp4;
                    }

                    if (metaDns4.Count > 0)
                    {
                        runtimeMeta.Dns4 = metaDns4;
                    }

                    if (metaDefRc.HasValue)
                    {
                        runtimeMeta.DefRouteRc = metaDefRc;
                    }

                    if (metaSplitInc.HasValue)
                    {
                        runtimeMeta.SplitIncCount = metaSplitInc;
                    }

                    if (metaBaseFound.HasValue)
                    {
                        runtimeMeta.BaseScriptFound = metaBaseFound;
                    }

                    var candidateSummary =
                        $"adapter='{runtimeMeta.IfName ?? "?"}', ifIndex={runtimeMeta.IfIndex?.ToString() ?? "?"}, ip={runtimeMeta.Ip4 ?? "?"}, dns=[{string.Join(", ", runtimeMeta.Dns4)}], splitRoutes={runtimeMeta.SplitIncCount?.ToString() ?? "?"}, defRouteRc={runtimeMeta.DefRouteRc?.ToString() ?? "?"}";
                    if (!string.Equals(candidateSummary, lastLoggedMetaSummary, StringComparison.Ordinal))
                    {
                        lastLoggedMetaSummary = candidateSummary;
                        summaryToLog = candidateSummary;
                    }
                }

                if (!string.IsNullOrWhiteSpace(summaryToLog))
                {
                    EmitLog("INFO", $"VPN tunnel interface detected: {summaryToLog}");
                }

                return true;
            }

            if (VpnRoutingService.TryParseOpenConnectRuntimeError(line, out var runtimeError))
            {
                lock (outputLock)
                {
                    if (startupOutput.Length < 4096)
                    {
                        startupOutput.AppendLine(runtimeError);
                    }

                    scriptErrorLine ??= runtimeError;
                }

                EmitLog("ERROR", $"VPN split-tunnel script error: {runtimeError}");
                scriptErrorTcs.TrySetResult(true);
                return true;
            }

            if (line.Contains(VpnRoutingService.OpenConnectRuntimeReadyMarker, StringComparison.Ordinal))
            {
                VpnRuntimeMetadata? lateSnapshot = null;
                lock (outputLock)
                {
                    if (initialStartupDone)
                    {
                        lateSnapshot = SnapshotRuntimeMetaLocked();
                    }
                }

                connectedTcs.TrySetResult(true);
                if (lateSnapshot is not null)
                {
                    onLateRuntimeReady?.Invoke(process, lateSnapshot);
                }

                return true;
            }

            return false;
        }

        void RecordOutputLine(string level, string line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return;
            }

            if (TryHandleRuntimeMarkerLine(line))
            {
                return;
            }

            lock (outputLock)
            {
                if (startupOutput.Length < 4096)
                {
                    startupOutput.AppendLine(line);
                }

                if (scriptErrorLine is null && IsScriptFailureLine(line))
                {
                    scriptErrorLine = line.Trim();
                    scriptErrorTcs.TrySetResult(true);
                }
            }

            EmitLog(level, line);
            if (waitForSplitScriptReady)
            {
                // OpenConnect on Windows executes --script with bInheritHandles=FALSE, so the primary
                // completion signal arrives via runtimeMetaFilePath (written atomically by vpnc-split.wsf).
                // Keep short fallbacks on stdout milestones so startup never stalls if a custom script omits them.
                if (line.Contains("Route configuration done", StringComparison.OrdinalIgnoreCase))
                {
                    _ = Task.Delay(1500, CancellationToken.None).ContinueWith(
                        _ => connectedTcs.TrySetResult(true),
                        TaskScheduler.Default);
                }
                else if (line.Contains("Configured as ", StringComparison.OrdinalIgnoreCase))
                {
                    var shouldArm = false;
                    lock (outputLock)
                    {
                        if (!configuredFallbackArmed)
                        {
                            configuredFallbackArmed = true;
                            shouldArm = true;
                        }
                    }

                    if (shouldArm)
                    {
                        _ = Task.Delay(4000, CancellationToken.None).ContinueWith(
                            _ => connectedTcs.TrySetResult(true),
                            TaskScheduler.Default);
                    }
                }
            }
            else if (IsTunnelConnectedLine(line))
            {
                connectedTcs.TrySetResult(true);
            }
        }

        var previousPollCts = _metaPollCts;
        var previousPollTask = _metaPollTask;
        _metaPollCts = null;
        _metaPollTask = null;
        if (previousPollCts is not null)
        {
            SafeCancel(previousPollCts);
            if (previousPollTask is not null)
            {
                _ = previousPollTask.ContinueWith(
                    _ =>
                    {
                        try
                        {
                            previousPollCts.Dispose();
                        }
                        catch
                        {
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            else
            {
                try
                {
                    previousPollCts.Dispose();
                }
                catch
                {
                }
            }
        }

        var metaPollCts = new CancellationTokenSource();
        var metaPollToken = metaPollCts.Token;
        _metaPollCts = metaPollCts;
        _metaPollTask = null;

        EventHandler onExited = (_, _) =>
        {
            try
            {
                SafeCancel(metaPollCts);
                exitedTcs.TrySetResult(true);
                _ = Task.Run(() => HandleVpnProcessExitAsync(process));
            }
            catch (Exception ex)
            {
                CrashLogger.Log(ex, "VpnController: process.Exited");
            }
        };

        process.Exited += onExited;

        if (!process.Start())
        {
            try
            {
                process.Exited -= onExited;
            }
            catch
            {
            }

            SafeCancel(metaPollCts);
            try
            {
                metaPollCts.Dispose();
            }
            catch
            {
            }

            if (ReferenceEquals(_metaPollCts, metaPollCts))
            {
                _metaPollCts = null;
            }

            process.Dispose();
            stdinLock.Dispose();
            throw new InvalidOperationException($"Failed to start VPN client: {executablePath}");
        }

        // Make the process available to cleanup before any cancellable startup work.
        _vpnProcess = process;
        _vpnProcessExitedHandler = onExited;
        _jobObject.TryAssignProcess(process);

        if (waitForSplitScriptReady && !string.IsNullOrWhiteSpace(runtimeMetaFilePath))
        {
            _metaPollTask = Task.Run(() => PollRuntimeMetaFileAsync(
                runtimeMetaFilePath,
                process,
                TryHandleRuntimeMarkerLine,
                metaPollToken));
        }

        Task? stdoutDrainTask = null;
        Task? stderrDrainTask = null;

        if (promptResponder is not null)
        {
            async Task<bool> HandlePromptIfNeededAsync(string partialText)
            {
                OpenConnectPromptDecision decision;
                lock (outputLock)
                {
                    decision = promptResponder(partialText);
                }

                if (decision.Action == OpenConnectPromptAction.None)
                {
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(decision.DiagnosticMessage))
                {
                    lock (outputLock)
                    {
                        diagnosticHint ??= decision.DiagnosticMessage;
                    }
                }

                if (decision.Action == OpenConnectPromptAction.Reply)
                {
                    EmitLog("INFO", $"Answering VPN prompt '{partialText.Trim()}'...");
                    await stdinLock.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        if (!process.HasExited)
                        {
                            await process.StandardInput.WriteLineAsync(decision.Reply).ConfigureAwait(false);
                            await process.StandardInput.FlushAsync().ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex)
                    {
                        EmitLog("WARNING", $"Could not answer VPN prompt '{partialText.Trim()}': {ex.Message}");
                    }
                    finally
                    {
                        stdinLock.Release();
                    }

                    return true;
                }

                if (decision.Action == OpenConnectPromptAction.AbortMissingInput)
                {
                    EmitLog("WARNING", decision.DiagnosticMessage ?? $"VPN prompt '{partialText.Trim()}' requires missing input.");
                    await stdinLock.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        process.StandardInput.Close();
                    }
                    catch
                    {
                    }
                    finally
                    {
                        stdinLock.Release();
                    }

                    return true;
                }

                return false;
            }

            stdoutDrainTask = Task.Run(() => DrainStreamWithPromptDetectionAsync(
                process.StandardOutput,
                "INFO",
                RecordOutputLine,
                HandlePromptIfNeededAsync));

            stderrDrainTask = Task.Run(() => DrainStreamWithPromptDetectionAsync(
                process.StandardError,
                "WARNING",
                RecordOutputLine,
                HandlePromptIfNeededAsync));
        }
        else
        {
            process.OutputDataReceived += (_, e) =>
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(e.Data))
                    {
                        RecordOutputLine("INFO", e.Data);
                    }
                }
                catch (Exception ex)
                {
                    CrashLogger.Log(ex, "VpnController: process output");
                }
            };

            process.ErrorDataReceived += (_, e) =>
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(e.Data))
                    {
                        RecordOutputLine("WARNING", e.Data);
                    }
                }
                catch (Exception ex)
                {
                    CrashLogger.Log(ex, "VpnController: process output");
                }
            };

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }

        if (stdinLines.Count > 0)
        {
            await stdinLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                foreach (var line in stdinLines)
                {
                    await process.StandardInput.WriteLineAsync(line).ConfigureAwait(false);
                }

                await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
                if (!keepStdinOpen)
                {
                    process.StandardInput.Close();
                }
            }
            catch (Exception ex)
            {
                EmitLog("WARNING", $"Could not feed credentials to VPN stdin: {ex.Message}");
            }
            finally
            {
                stdinLock.Release();
            }
        }

        // Wait until tunnel script writes runtime metadata/ready marker, exits early, script fails, or grace period completes.
        var graceDelayTask = Task.Delay(TimeSpan.FromSeconds(15), cancellationToken);
        await Task.WhenAny(connectedTcs.Task, exitedTcs.Task, scriptErrorTcs.Task, graceDelayTask).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        string? capturedScriptError;
        lock (outputLock)
        {
            capturedScriptError = scriptErrorLine;
        }

        if (!string.IsNullOrWhiteSpace(capturedScriptError) && !process.HasExited)
        {
            // Give stderr/stdout a tiny moment to flush the remaining diagnostic lines.
            await Task.Delay(250, CancellationToken.None).ConfigureAwait(false);
            string details;
            lock (outputLock)
            {
                details = startupOutput.ToString().Trim();
            }

            var hint = !ElevationHelper.IsRunningAsAdministrator()
                ? "VPN network route script failed (likely missing Administrator privileges). Please run Proxy Starter as Administrator."
                : "VPN connected to the gateway, but Windows route configuration script failed so intranet traffic cannot reach the VPN tunnel.";

            throw new InvalidOperationException($"{hint}\n\n{details}");
        }

        if (process.HasExited)
        {
            if (stdoutDrainTask is not null && stderrDrainTask is not null)
            {
                await Task.WhenAny(
                    Task.WhenAll(stdoutDrainTask, stderrDrainTask),
                    Task.Delay(250, CancellationToken.None)).ConfigureAwait(false);
            }

            string details;
            string? hint;
            lock (outputLock)
            {
                details = startupOutput.ToString().Trim();
                hint = diagnosticHint;
            }

            if (string.IsNullOrWhiteSpace(hint)
                && !ElevationHelper.IsRunningAsAdministrator()
                && IsLikelyPrivilegeFailure(details))
            {
                hint = "Creating the VPN virtual network adapter (Wintun / TAP) requires Administrator privileges. Please run Proxy Starter as Administrator.";
            }

            var code = SafeGetExitCode(process);
            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(hint))
            {
                sb.AppendLine(hint);
                sb.AppendLine();
            }

            if (string.IsNullOrWhiteSpace(details))
            {
                sb.Append($"VPN client exited immediately with code {code}.");
            }
            else
            {
                sb.AppendLine($"VPN client exited with code {code}:");
                sb.Append(details);
            }

            throw new InvalidOperationException(sb.ToString().Trim());
        }

        lock (outputLock)
        {
            initialStartupDone = true;
            return SnapshotRuntimeMetaLocked();
        }
    }

    internal async Task HandleVpnProcessExitAsync(Process process)
    {
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                // A manual reconnect can replace this process while the exit callback is queued,
                // even when the new tunnel uses the very same profile.
                if (_disposed || !ReferenceEquals(_vpnProcess, process))
                {
                    return;
                }

                EmitLog("WARNING", $"VPN client process exited unexpectedly (code {SafeGetExitCode(process)}).");
                await DisconnectCoreInternalAsync(syncProxyCore: true, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (ObjectDisposedException) when (_disposed)
        {
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "VpnController: HandleVpnProcessExitAsync");
        }
    }

    private static async Task PollRuntimeMetaFileAsync(
        string metaFilePath,
        Process process,
        Func<string, bool> handleMarkerLine,
        CancellationToken cancellationToken)
    {
        DateTime lastWriteUtc = DateTime.MinValue;
        long lastLength = -1;

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (process.HasExited)
                {
                    break;
                }
            }
            catch
            {
                break;
            }

            try
            {
                var info = new FileInfo(metaFilePath);
                if (info.Exists && (info.LastWriteTimeUtc != lastWriteUtc || info.Length != lastLength))
                {
                    var lines = File.ReadAllLines(metaFilePath);
                    lastWriteUtc = info.LastWriteTimeUtc;
                    lastLength = info.Length;

                    foreach (var line in lines)
                    {
                        if (!string.IsNullOrWhiteSpace(line))
                        {
                            handleMarkerLine(line);
                        }
                    }
                }
            }
            catch (IOException)
            {
                // File is mid-replace; retry on the next tick.
            }
            catch
            {
            }

            try
            {
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static async Task DrainStreamWithPromptDetectionAsync(
        StreamReader reader,
        string logLevel,
        Action<string, string> recordLine,
        Func<string, Task<bool>> handlePromptAsync)
    {
        var buffer = new char[1024];
        var pending = new StringBuilder();
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                for (var i = 0; i < read; i++)
                {
                    var ch = buffer[i];
                    if (ch == '\r')
                    {
                        continue;
                    }

                    if (ch == '\n')
                    {
                        var line = pending.ToString();
                        pending.Clear();
                        recordLine(logLevel, line);
                        if (line.Contains("accept", StringComparison.OrdinalIgnoreCase))
                        {
                            await handlePromptAsync(line).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        pending.Append(ch);
                    }
                }

                if (pending.Length > 0)
                {
                    var trimmed = pending.ToString().Trim();
                    if (trimmed.EndsWith(':') || trimmed.EndsWith('?'))
                    {
                        if (await handlePromptAsync(trimmed).ConfigureAwait(false))
                        {
                            recordLine(logLevel, trimmed);
                            pending.Clear();
                        }
                    }
                }
            }

            if (pending.Length > 0)
            {
                recordLine(logLevel, pending.ToString());
                pending.Clear();
            }
        }
        catch
        {
        }
    }

    private static bool IsTunnelConnectedLine(string line)
    {
        // Note: intentionally do NOT match "Connected as " because OpenConnect prints it
        // BEFORE running the Windows Wintun IP/route configuration script.
        return line.Contains("Configured as ", StringComparison.OrdinalIgnoreCase)
            || line.Contains("CSTP connected", StringComparison.OrdinalIgnoreCase)
            || line.Contains("Established DTLS", StringComparison.OrdinalIgnoreCase)
            || line.Contains("ESP session established", StringComparison.OrdinalIgnoreCase)
            || line.Contains("Route configuration done", StringComparison.OrdinalIgnoreCase)
            || line.Contains("Initialization Sequence Completed", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsScriptFailureLine(string line)
    {
        return line.Contains("Failed to spawn script", StringComparison.OrdinalIgnoreCase)
            || line.Contains("There is no script engine for file extension", StringComparison.OrdinalIgnoreCase)
            || (line.Contains("Script ", StringComparison.OrdinalIgnoreCase)
                && line.Contains("returned error", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsLikelyPrivilegeFailure(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return false;
        }

        return output.Contains("Access is denied", StringComparison.OrdinalIgnoreCase)
            || output.Contains("Wintun", StringComparison.OrdinalIgnoreCase)
            || output.Contains("TAP-Windows", StringComparison.OrdinalIgnoreCase)
            || output.Contains("OpenSCManager", StringComparison.OrdinalIgnoreCase)
            || output.Contains("elevation", StringComparison.OrdinalIgnoreCase);
    }

    private async Task DisconnectCoreInternalAsync(bool syncProxyCore, CancellationToken cancellationToken)
    {
        var previousName = _activeProfile?.Name;
        var hadConnection = _activeProfile is not null || _vpnProcess is not null || !string.IsNullOrWhiteSpace(_activeRasConnectionName);

        var pollCts = _metaPollCts;
        _metaPollCts = null;
        var pollTask = _metaPollTask;
        _metaPollTask = null;
        SafeCancel(pollCts);

        var process = _vpnProcess;
        _vpnProcess = null;
        var exitedHandler = _vpnProcessExitedHandler;
        _vpnProcessExitedHandler = null;

        if (process is not null)
        {
            if (exitedHandler is not null)
            {
                try
                {
                    process.Exited -= exitedHandler;
                }
                catch
                {
                }
            }

            try
            {
                process.EnableRaisingEvents = false;
            }
            catch
            {
            }

            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    waitCts.CancelAfter(TimeSpan.FromSeconds(5));
                    await process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
            }
            finally
            {
                process.Dispose();
            }
        }

        if (pollTask is not null)
        {
            try
            {
                await Task.WhenAny(pollTask, Task.Delay(500, CancellationToken.None)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        if (pollCts is not null)
        {
            try
            {
                pollCts.Dispose();
            }
            catch
            {
            }
        }

        if (!string.IsNullOrWhiteSpace(_activeRasConnectionName))
        {
            var rasName = _activeRasConnectionName;
            _activeRasConnectionName = null;
            try
            {
                await RunCommandAsync("rasdial.exe", new[] { rasName, "/DISCONNECT" }, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                CrashLogger.Log(ex, "VpnController: Disconnect RAS");
            }
        }

        CleanupTempFiles();

        _activeProfile = null;
        _routingState.SetActivePolicy(null);

        var cleanupTasks = new List<Task>(2);
        if (_hasAppliedNrpt)
        {
            cleanupTasks.Add(SyncWindowsNrptAsync(null, CancellationToken.None));
        }

        if (syncProxyCore && hadConnection)
        {
            cleanupTasks.Add(SyncProxyCoexistenceAsync(cancellationToken));
        }

        if (cleanupTasks.Count > 0)
        {
            await Task.WhenAll(cleanupTasks).ConfigureAwait(false);
        }

        if (hadConnection)
        {
            ConnectionChanged?.Invoke(this, null);
            if (!string.IsNullOrWhiteSpace(previousName))
            {
                EmitLog("INFO", $"VPN '{previousName}' disconnected. Proxy routing restored.");
            }
        }
    }

    private async Task SyncProxyCoexistenceAsync(CancellationToken cancellationToken)
    {
        if (!_coreController.IsRunning)
        {
            return;
        }

        try
        {
            await _coreController.ReloadIfRunningAsync(cancellationToken).ConfigureAwait(false);
            _systemProxyService.Apply(_settingsStore.Settings);
        }
        catch (Exception ex)
        {
            EmitLog("WARNING", $"Could not reload proxy core after VPN routing change: {ex.Message}");
            CrashLogger.Log(ex, "VpnController: SyncProxyCoexistenceAsync");
        }
    }

    private async Task SyncWindowsNrptAsync(VpnRoutingPolicy? policy, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var wantsRules = policy is { UsesOsAdapter: true }
            && policy.DnsServers.Count > 0
            && (policy.ExactDomains.Count > 0 || policy.DomainSuffixes.Count > 0);

        if (!wantsRules && !_hasAppliedNrpt)
        {
            return;
        }

        try
        {
            var script = VpnRoutingService.BuildWindowsNrptSyncScript(wantsRules ? policy : null);
            await RunPowerShellScriptAsync(script, cancellationToken).ConfigureAwait(false);
            _hasAppliedNrpt = wantsRules;

            if (wantsRules && policy is not null)
            {
                var domains = policy.ExactDomains.Concat(policy.DomainSuffixes.Select(s => $"*.{s}")).ToList();
                EmitLog("INFO", $"Configured Windows split-DNS (NRPT) for [{string.Join(", ", domains)}] -> [{string.Join(", ", policy.DnsServers)}].");
            }
            else
            {
                EmitLog("INFO", "Cleared Windows split-DNS (NRPT) rules and flushed DNS cache.");
            }
        }
        catch (Exception ex)
        {
            EmitLog("WARNING", $"Could not update Windows split-DNS (NRPT) rules: {ex.Message}");
            CrashLogger.Log(ex, "VpnController: SyncWindowsNrptAsync");
        }
    }

    private static void ValidateProfile(VpnProfile profile)
    {
        if (profile.Protocol == VpnProtocolType.OpenVpn)
        {
            if (string.IsNullOrWhiteSpace(profile.ConfigFilePath))
            {
                throw new InvalidOperationException("OpenVPN profile requires a .ovpn configuration file path.");
            }

            return;
        }

        if (string.IsNullOrWhiteSpace(profile.Server))
        {
            throw new InvalidOperationException("VPN server address is required.");
        }

        if (profile.Protocol == VpnProtocolType.WireGuard)
        {
            if (string.IsNullOrWhiteSpace(profile.GetWireGuardPrivateKey())
                || string.IsNullOrWhiteSpace(profile.WireGuardPeerPublicKey))
            {
                throw new InvalidOperationException("WireGuard profile requires both Private Key and Peer Public Key.");
            }
        }
    }

    private static async Task RunPowerShellScriptAsync(string script, CancellationToken cancellationToken)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var args = new[]
        {
            "-NoProfile",
            "-NonInteractive",
            "-ExecutionPolicy",
            "Bypass",
            "-EncodedCommand",
            encoded
        };

        var result = await RunCommandAsync("powershell.exe", args, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            var err = string.IsNullOrWhiteSpace(result.StdErr) ? result.StdOut : result.StdErr;
            throw new InvalidOperationException($"PowerShell VPN setup failed (exit {result.ExitCode}): {err.Trim()}");
        }
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunCommandAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = startInfo };
        process.Start();
        var stdOutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stdErrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return (process.ExitCode, await stdOutTask.ConfigureAwait(false), await stdErrTask.ConfigureAwait(false));
    }

    private async Task<string> ResolveOrAutoInstallClientAsync(
        VpnProfile profile,
        string binaryName,
        IReadOnlyList<string> defaultCandidates,
        CancellationToken cancellationToken)
    {
        if (_clientDownloadService is not null)
        {
            var ensured = await _clientDownloadService.EnsureClientAvailableAsync(
                profile.Protocol,
                profile.ClientExecutablePath,
                message => EmitLog("INFO", message),
                cancellationToken).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(ensured.ExecutablePath)
                && !string.Equals(profile.ClientExecutablePath?.Trim(), ensured.ExecutablePath, StringComparison.OrdinalIgnoreCase))
            {
                profile.ClientExecutablePath = ensured.ExecutablePath;
                ClientExecutableConfigured?.Invoke(this, (profile.Id, ensured.ExecutablePath));
            }

            return ensured.ExecutablePath;
        }

        var executable = ResolveClientExecutable(profile.ClientExecutablePath, binaryName, defaultCandidates);
        if (string.IsNullOrWhiteSpace(executable))
        {
            throw new FileNotFoundException(
                $"Could not find {binaryName}. Install it or specify the client executable path in the VPN profile.");
        }

        return executable;
    }

    private static string? ResolveClientExecutable(string? configuredPath, string binaryName, IReadOnlyList<string> defaultCandidates)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath.Trim()))
        {
            return configuredPath.Trim();
        }

        foreach (var candidate in defaultCandidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var candidate = Path.Combine(dir, binaryName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static string? LocateVpncScript(string? openConnectDirectory)
    {
        if (string.IsNullOrWhiteSpace(openConnectDirectory))
        {
            return null;
        }

        var candidates = new[]
        {
            Path.Combine(openConnectDirectory, "vpnc-script-win.js"),
            Path.Combine(openConnectDirectory, "vpnc-script.js")
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    private static string ResolveAdapterNameFromMetadata(VpnRuntimeMetadata meta)
    {
        try
        {
            var interfaces = NetworkInterface.GetAllNetworkInterfaces()
                .Where(nic => !IsProxyCoreAdapter(nic))
                .ToList();

            if (meta.IfIndex.HasValue)
            {
                foreach (var nic in interfaces)
                {
                    try
                    {
                        if (nic.GetIPProperties().GetIPv4Properties()?.Index == meta.IfIndex.Value)
                        {
                            return nic.Name;
                        }
                    }
                    catch
                    {
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(meta.Ip4) && IPAddress.TryParse(meta.Ip4, out var targetIp))
            {
                foreach (var nic in interfaces)
                {
                    try
                    {
                        if (nic.GetIPProperties().UnicastAddresses.Any(u => targetIp.Equals(u.Address)))
                        {
                            return nic.Name;
                        }
                    }
                    catch
                    {
                    }
                }
            }
        }
        catch
        {
        }

        return meta.IfName?.Trim() ?? string.Empty;
    }

    private static async Task<IReadOnlyList<string>> ResolveGatewayIpsAsync(VpnProfile profile, CancellationToken cancellationToken)
    {
        var policy = VpnRoutingService.BuildPolicy(profile);
        if (string.IsNullOrWhiteSpace(policy.GatewayHost) || policy.IsGatewayIp)
        {
            return Array.Empty<string>();
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            var addresses = await Dns.GetHostAddressesAsync(policy.GatewayHost, cts.Token).ConfigureAwait(false);
            return addresses
                .Where(addr => addr.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                .Select(addr => addr.ToString())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static string? DetectPhysicalDefaultGatewayIpv4()
    {
        try
        {
            var interfaces = NetworkInterface.GetAllNetworkInterfaces()
                .Where(nic => nic.OperationalStatus == OperationalStatus.Up
                    && nic.NetworkInterfaceType is not NetworkInterfaceType.Loopback
                    && nic.NetworkInterfaceType is not NetworkInterfaceType.Tunnel
                    && !IsVirtualOrTunnelAdapter(nic))
                .ToList();

            foreach (var nic in interfaces)
            {
                var props = nic.GetIPProperties();
                var gw = props.GatewayAddresses
                    .Select(g => g.Address)
                    .FirstOrDefault(addr => addr.AddressFamily == AddressFamily.InterNetwork
                        && !IPAddress.Any.Equals(addr)
                        && !IPAddress.Loopback.Equals(addr));
                if (gw is not null)
                {
                    return gw.ToString();
                }
            }
        }
        catch
        {
        }

        return null;
    }

    private static bool IsProxyCoreAdapter(NetworkInterface nic)
    {
        var text = $"{nic.Name} {nic.Description}";
        return text.Contains("Mihomo", StringComparison.OrdinalIgnoreCase)
            || text.Contains("sing-box", StringComparison.OrdinalIgnoreCase)
            || text.Contains("singbox", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Clash", StringComparison.OrdinalIgnoreCase)
            || nic.Name.Equals("Meta", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsVirtualOrTunnelAdapter(NetworkInterface nic)
    {
        if (IsProxyCoreAdapter(nic))
        {
            return true;
        }

        var text = $"{nic.Name} {nic.Description}";
        return text.Contains("Wintun", StringComparison.OrdinalIgnoreCase)
            || text.Contains("TAP-Windows", StringComparison.OrdinalIgnoreCase)
            || text.Contains("OpenConnect", StringComparison.OrdinalIgnoreCase)
            || text.Contains("OpenVPN", StringComparison.OrdinalIgnoreCase)
            || text.Contains("WireGuard", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Tailscale", StringComparison.OrdinalIgnoreCase)
            || text.Contains("ZeroTier", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Virtual", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase)
            || text.Contains("vEthernet", StringComparison.OrdinalIgnoreCase)
            || text.Contains("VMware", StringComparison.OrdinalIgnoreCase);
    }

    private static string DetectAdapterName(string primaryKeyword, string? configuredName, params string[] fallbackKeywords)
    {
        if (!string.IsNullOrWhiteSpace(configuredName))
        {
            return configuredName.Trim();
        }

        try
        {
            var interfaces = NetworkInterface.GetAllNetworkInterfaces()
                .Where(nic => nic.OperationalStatus == OperationalStatus.Up && !IsProxyCoreAdapter(nic))
                .ToList();

            var exact = interfaces.FirstOrDefault(nic =>
                nic.Name.Equals(primaryKeyword, StringComparison.OrdinalIgnoreCase)
                || nic.Description.Contains(primaryKeyword, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact.Name;
            }

            foreach (var keyword in fallbackKeywords)
            {
                var match = interfaces.FirstOrDefault(nic =>
                    nic.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                    || nic.Description.Contains(keyword, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    return match.Name;
                }
            }
        }
        catch
        {
        }

        return string.Empty;
    }

    private void CleanupTempFiles()
    {
        TryDeleteFile(_tempAuthFile);
        _tempAuthFile = null;
        TryDeleteFile(_tempSplitScriptFile);
        _tempSplitScriptFile = null;
        if (!string.IsNullOrWhiteSpace(_tempMetaFile))
        {
            TryDeleteFile(_tempMetaFile);
            TryDeleteFile(_tempMetaFile + ".tmp");
            _tempMetaFile = null;
        }
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static int SafeGetExitCode(Process process)
    {
        try
        {
            return process.ExitCode;
        }
        catch
        {
            return -1;
        }
    }

    private void EmitLog(string level, string message)
    {
        var formatted = $"[{DateTime.Now:HH:mm:ss}] [{level}] {message}";
        lock (_logSync)
        {
            _recentLogs.Enqueue(formatted);
            while (_recentLogs.Count > MaxVpnLogEntries)
            {
                _recentLogs.Dequeue();
            }
        }

        _logService.AppendLog(level, $"[VPN] {message}");
        VpnLogReceived?.Invoke(this, formatted);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            Task.Run(() => DisconnectAsync(cts.Token)).GetAwaiter().GetResult();
        }
        catch
        {
        }

        _jobObject.Dispose();
        _gate.Dispose();
    }
}
