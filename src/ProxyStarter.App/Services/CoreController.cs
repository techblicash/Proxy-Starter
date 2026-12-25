using System;
using System.Threading;
using System.Threading.Tasks;
using ProxyStarter.App.Helpers;
using ProxyStarter.App.Models;

namespace ProxyStarter.App.Services;

public sealed class CoreController : IDisposable
{
    private readonly IMihomoProcessService _processService;
    private readonly AppSettingsStore _settingsStore;
    private readonly ProxyCoreAdapterFactory _coreAdapterFactory;
    private readonly SystemProxyService _systemProxyService;
    private readonly MihomoApiClient _apiClient;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private long _configurationVersion;

    public CoreController(
        IMihomoProcessService processService,
        AppSettingsStore settingsStore,
        ProxyCoreAdapterFactory coreAdapterFactory,
        SystemProxyService systemProxyService,
        MihomoApiClient apiClient)
    {
        _processService = processService;
        _settingsStore = settingsStore;
        _coreAdapterFactory = coreAdapterFactory;
        _systemProxyService = systemProxyService;
        _apiClient = apiClient;

        _processService.RunningChanged += OnProcessRunningChanged;
    }

    public bool IsRunning => _processService.IsRunning;
    internal long ConfigurationVersion => Interlocked.Read(ref _configurationVersion);
    public bool IsTransitioning => _gate.CurrentCount == 0;
    public string? ActiveNodeName { get; private set; }

    public event EventHandler<bool>? RunningChanged;

    public Task StartAsync(CancellationToken cancellationToken = default) =>
        StartOrRestartAsync(null, cancellationToken);

    internal Task RestartIfUnresponsiveAsync(long probedVersion, CancellationToken cancellationToken) =>
        StartOrRestartAsync(probedVersion, cancellationToken);

    private async Task StartOrRestartAsync(long? probedVersion, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Check the probed configuration under the same gate that protects stop/start.
            // Never restart a new session or undo a user stop based on an old health check.
            if (probedVersion.HasValue
                ? !IsRunning || probedVersion.Value != ConfigurationVersion
                : IsRunning)
            {
                return;
            }

            var settings = _settingsStore.Settings;
            var adapter = _coreAdapterFactory.Create(settings);

            if (settings.TunEnabled && !ElevationHelper.IsRunningAsAdministrator())
            {
                var ex = new InvalidOperationException("TUN mode requires administrator privileges.");
                CrashLogger.Log(ex, "CoreController: StartAsync");
                throw ex;
            }

            var config = await Task.Run(() => adapter.EnsureConfig(settings), cancellationToken).ConfigureAwait(false);
            if (probedVersion.HasValue)
            {
                if (!IsRunning || probedVersion.Value != ConfigurationVersion
                    || !System.IO.File.Exists(ProxyCorePath.ResolveExecutable(settings.CorePath)))
                {
                    return;
                }

                cancellationToken.ThrowIfCancellationRequested();
                CrashLogger.Log(new InvalidOperationException("Core API and local proxy failed repeated health checks."),
                    "CoreHealthMonitorService: Restart core");
                // Once committed, finish the restart even if monitoring is stopped in the meantime.
                cancellationToken = CancellationToken.None;
                await _processService.StopAsync(cancellationToken).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }

            await StartPreparedAsync(adapter, settings, config, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _processService.StopAsync(cancellationToken).ConfigureAwait(false);
            _systemProxyService.Restore();
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task ToggleAsync(CancellationToken cancellationToken = default)
    {
        return IsRunning ? StopAsync(cancellationToken) : StartAsync(cancellationToken);
    }

    public async Task SelectNodeAsync(ProxyNode node, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var settings = _settingsStore.Settings;
            if (IsRunning && !string.IsNullOrWhiteSpace(node.Name))
            {
                var adapter = _coreAdapterFactory.Create(settings);
                if (await TrySelectLiveNodeAsync(adapter, node.Name, cancellationToken).ConfigureAwait(false))
                {
                    settings.SelectedNodeSourceId = node.SourceId;
                    settings.SelectedNodeName = RoutingDefaults.OriginalName(node);
                    ActiveNodeName = node.Name;
                    _settingsStore.Save();
                    return;
                }
            }
        }
        finally
        {
            _gate.Release();
        }

        await UpdateRoutingAsync(settings =>
        {
            settings.SelectedNodeSourceId = node.SourceId;
            settings.SelectedNodeName = RoutingDefaults.OriginalName(node);
        }, requireSelectedNode: true, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task SetRoutingModeAsync(string mode, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var settings = _settingsStore.Settings;
            var adapter = _coreAdapterFactory.Create(settings);
            if (IsRunning && adapter.SupportsConfigReload)
            {
                if (await _apiClient.PatchModeAsync(mode, cancellationToken).ConfigureAwait(false))
                {
                    if (string.Equals(mode, "global", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(ActiveNodeName))
                    {
                        await _apiClient.SelectProxyAsync("GLOBAL", ActiveNodeName, cancellationToken).ConfigureAwait(false);
                    }

                    settings.Mode = mode;
                    _settingsStore.Save();
                    return;
                }
            }
        }
        finally
        {
            _gate.Release();
        }

        await UpdateRoutingAsync(settings => settings.Mode = mode, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    public Task SetSubscriptionRulesAsync(string profileId) =>
        UpdateRoutingAsync(settings => settings.SubscriptionRulesProfileId = profileId);

    public async Task ReloadIfRunningAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsRunning)
            {
                return;
            }

            var settings = _settingsStore.Settings;
            var adapter = _coreAdapterFactory.Create(settings);
            var config = await Task.Run(() => adapter.EnsureConfig(settings), cancellationToken).ConfigureAwait(false);
            await ApplyPreparedAsync(adapter, settings, config, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task UpdateRoutingAsync(
        Action<AppSettings> update, bool requireSelectedNode = false, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var settings = _settingsStore.Settings;
            var previous = (settings.SelectedNodeName, settings.SelectedNodeSourceId, settings.Mode, settings.SubscriptionRulesProfileId);
            var adapter = _coreAdapterFactory.Create(settings);
            var wasRunning = IsRunning;
            var wroteConfig = false;
            var attemptedReload = false;
            try
            {
                update(settings);
                if (!wasRunning && !requireSelectedNode)
                {
                    _settingsStore.Save();
                    return;
                }

                var config = await Task.Run(() => adapter.EnsureConfig(settings, requireSelectedNode), cancellationToken)
                    .ConfigureAwait(false);
                wroteConfig = true;
                _settingsStore.Save();
                if (wasRunning)
                {
                    attemptedReload = true;
                    await ApplyPreparedAsync(adapter, settings, config, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    ActiveNodeName = config.NodeName;
                }
            }
            catch
            {
                (settings.SelectedNodeName, settings.SelectedNodeSourceId, settings.Mode, settings.SubscriptionRulesProfileId) = previous;
                try
                {
                    _settingsStore.Save();
                    if (wroteConfig)
                    {
                        var config = await Task.Run(() => adapter.EnsureConfig(settings)).ConfigureAwait(false);
                        if (attemptedReload)
                        {
                            await ApplyPreparedAsync(adapter, settings, config, CancellationToken.None).ConfigureAwait(false);
                        }
                    }
                }
                catch (Exception ex)
                {
                    CrashLogger.Log(ex, "CoreController: Restore routing configuration");
                }

                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ApplyPreparedAsync(
        IProxyCoreAdapter adapter, AppSettings settings, (string Path, string? NodeName) config, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _configurationVersion);
        if (IsRunning && adapter.SupportsConfigReload)
        {
            await _apiClient.ReloadConfigAsync(config.Path, cancellationToken).ConfigureAwait(false);
            ActiveNodeName = config.NodeName;
            await SyncSelectedNodeAsync(adapter, config.NodeName, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (IsRunning)
        {
            await _processService.StopAsync(cancellationToken).ConfigureAwait(false);
        }

        await StartPreparedAsync(adapter, settings, config, cancellationToken).ConfigureAwait(false);
    }

    private async Task StartPreparedAsync(
        IProxyCoreAdapter adapter, AppSettings settings, (string Path, string? NodeName) config, CancellationToken cancellationToken)
    {
        var options = adapter.CreateLaunchOptions(settings, config.Path);
        await _processService.StartAsync(options, cancellationToken).ConfigureAwait(false);
        if (!IsRunning)
        {
            var recent = _processService.GetRecentOutput();
            var details = string.IsNullOrWhiteSpace(recent)
                ? "The proxy core did not start."
                : $"The proxy core did not start.\n\n{recent}";
            throw new InvalidOperationException(details);
        }

        try
        {
            await _apiClient.WaitUntilReadyAsync(
                cancellationToken,
                () => _processService.IsRunning,
                _processService.GetRecentOutput).ConfigureAwait(false);
            ActiveNodeName = config.NodeName;
            await SyncSelectedNodeAsync(adapter, config.NodeName, cancellationToken).ConfigureAwait(false);
            _systemProxyService.Apply(settings);
        }
        catch
        {
            await _processService.StopAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<bool> TrySelectLiveNodeAsync(IProxyCoreAdapter adapter, string nodeName, CancellationToken cancellationToken)
    {
        var selected = await _apiClient.SelectProxyAsync(ConfigWriter.ProxyGroupName, nodeName, cancellationToken).ConfigureAwait(false);
        if (selected && adapter.SupportsConfigReload)
        {
            await _apiClient.SelectProxyAsync("GLOBAL", nodeName, cancellationToken).ConfigureAwait(false);
        }

        return selected;
    }

    private async Task SyncSelectedNodeAsync(IProxyCoreAdapter adapter, string? nodeName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(nodeName))
        {
            return;
        }

        await TrySelectLiveNodeAsync(adapter, nodeName, cancellationToken).ConfigureAwait(false);
    }

    private void OnProcessRunningChanged(object? sender, bool isRunning)
    {
        Interlocked.Increment(ref _configurationVersion);
        if (!isRunning)
        {
            _systemProxyService.Restore();
        }

        RunningChanged?.Invoke(this, isRunning);
    }

    public void Dispose()
    {
        _processService.RunningChanged -= OnProcessRunningChanged;
        _gate.Dispose();
    }
}
