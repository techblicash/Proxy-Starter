using System;
using System.Threading;
using System.Threading.Tasks;

namespace ProxyStarter.App.Services;

/// <summary>
/// Periodically checks for Proxy Starter application updates in the background when enabled in settings.
/// Runs silently (never pops up error dialogs on offline/non-installed environments) and raises
/// <see cref="UpdateDetected"/> at most once per version per session unless dismissed state changes.
/// </summary>
public sealed class SoftwareAutoUpdateService : IDisposable
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan TickInterval = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan StartupCooldown = TimeSpan.FromMinutes(10);

    private readonly AppSettingsStore _settingsStore;
    private readonly SoftwareUpdateService _softwareUpdateService;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();

    private CancellationTokenSource? _cts;
    private Task? _runTask;
    private bool _hasCheckedThisSession;
    private string? _lastNotifiedVersion;
    private string? _dismissedVersion;

    public SoftwareAutoUpdateService(
        AppSettingsStore settingsStore,
        SoftwareUpdateService softwareUpdateService)
    {
        _settingsStore = settingsStore;
        _softwareUpdateService = softwareUpdateService;
    }

    public SoftwareUpdateCheckResult? LatestDetectedUpdate { get; private set; }

    public event EventHandler<SoftwareUpdateCheckResult>? UpdateDetected;

    public void Start()
    {
        lock (_sync)
        {
            if (_cts is not null)
            {
                return;
            }

            var cts = new CancellationTokenSource();
            _cts = cts;
            _runTask = RunAsync(cts.Token).ContinueWith(
                _ => cts.Dispose(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            _cts?.Cancel();
            _cts = null;
        }
    }

    public void MarkVersionDismissed(string? version)
    {
        lock (_sync)
        {
            _dismissedVersion = NormalizeVersionKey(version);
        }
    }

    public bool IsVersionDismissed(string? version)
    {
        var key = NormalizeVersionKey(version);
        lock (_sync)
        {
            return key is not null && string.Equals(_dismissedVersion, key, StringComparison.OrdinalIgnoreCase);
        }
    }

    public static bool IsCheckDue(
        bool enabled,
        int intervalHours,
        DateTimeOffset? lastCheckedUtc,
        DateTimeOffset nowUtc,
        bool hasCheckedThisSession)
    {
        if (!enabled)
        {
            return false;
        }

        var safeHours = intervalHours <= 0 ? 24 : Math.Clamp(intervalHours, 1, 168);

        if (!lastCheckedUtc.HasValue)
        {
            return true;
        }

        var elapsed = nowUtc - lastCheckedUtc.Value;
        if (elapsed < TimeSpan.Zero)
        {
            // Clock moved backward; allow check.
            return true;
        }

        if (!hasCheckedThisSession)
        {
            return elapsed >= StartupCooldown;
        }

        return elapsed >= TimeSpan.FromHours(safeHours);
    }

    public void Dispose()
    {
        Stop();
        _gate.Dispose();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(InitialDelay, cancellationToken).ConfigureAwait(false);
            while (!cancellationToken.IsCancellationRequested)
            {
                await OnTickAsync(cancellationToken).ConfigureAwait(false);
                await Task.Delay(TickInterval, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "SoftwareAutoUpdateService: Run");
        }
    }

    private async Task OnTickAsync(CancellationToken cancellationToken)
    {
        if (!await _gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            var settings = _settingsStore.Settings;
            var nowUtc = DateTimeOffset.UtcNow;

            if (!IsCheckDue(
                    settings.AutoCheckUpdates,
                    settings.AutoCheckUpdateIntervalHours,
                    settings.LastUpdateCheckUtc,
                    nowUtc,
                    _hasCheckedThisSession))
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(settings.UpdateFeedUrl) || _softwareUpdateService.IsBusy)
            {
                return;
            }

            SoftwareUpdateCheckResult result;
            try
            {
                result = await _softwareUpdateService
                    .CheckForUpdateOnlyAsync(settings.UpdateFeedUrl, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                CrashLogger.Log(ex, "SoftwareAutoUpdateService: Background update check");
                return;
            }

            _hasCheckedThisSession = true;
            _settingsStore.RecordLastUpdateCheckUtc(nowUtc);

            if (result.Status is not (SoftwareUpdateStatus.UpdateAvailable or SoftwareUpdateStatus.PendingRestart))
            {
                return;
            }

            LatestDetectedUpdate = result;
            var versionKey = NormalizeVersionKey(result.AvailableVersion) ?? "pending";

            bool shouldNotify;
            lock (_sync)
            {
                if (string.Equals(_dismissedVersion, versionKey, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(_lastNotifiedVersion, versionKey, StringComparison.OrdinalIgnoreCase))
                {
                    shouldNotify = false;
                }
                else
                {
                    _lastNotifiedVersion = versionKey;
                    shouldNotify = true;
                }
            }

            if (shouldNotify)
            {
                UpdateDetected?.Invoke(this, result);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string? NormalizeVersionKey(string? version)
    {
        return string.IsNullOrWhiteSpace(version) ? null : version.Trim();
    }
}
