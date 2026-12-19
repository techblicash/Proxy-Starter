using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Velopack;
using Velopack.Sources;

namespace ProxyStarter.App.Services;

public sealed class SoftwareUpdateService
{
    private static readonly IFileDownloader Downloader = new FallbackFileDownloader();

    private readonly SemaphoreSlim _gate = new(1, 1);
    private UpdateManager? _preparedManager;
    private VelopackAsset? _preparedAsset;

    public SoftwareUpdateCheckResult? LastResult { get; private set; }
    public string? LastStatusMessage { get; private set; }
    public bool IsBusy => _gate.CurrentCount == 0;

    public event EventHandler<string>? StatusChanged;

    public string CurrentVersion
    {
        get
        {
            var version = Assembly.GetEntryAssembly()?.GetName().Version
                          ?? Assembly.GetExecutingAssembly().GetName().Version;
            return version is null ? "unknown" : version.ToString(3);
        }
    }

    /// <summary>
    /// Checks whether a newer release or pending-restart update is available without downloading packages.
    /// Used by background automatic update checks to avoid unsolicited bandwidth usage.
    /// </summary>
    public async Task<SoftwareUpdateCheckResult> CheckForUpdateOnlyAsync(
        string updateFeedUrl,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (string.IsNullOrWhiteSpace(updateFeedUrl))
            {
                return RecordResult(new SoftwareUpdateCheckResult(
                    SoftwareUpdateStatus.FeedNotConfigured,
                    CurrentVersion,
                    null,
                    "Update feed URL is not configured."));
            }

            var manager = CreateUpdateManager(updateFeedUrl.Trim());
            var currentVersion = manager.CurrentVersion?.ToString() ?? CurrentVersion;

            if (!manager.IsInstalled)
            {
                return RecordResult(new SoftwareUpdateCheckResult(
                    SoftwareUpdateStatus.NotInstalled,
                    currentVersion,
                    null,
                    "The app is not running from a Velopack installation. Update checks are available after packaging/installing the app."));
            }

            if (manager.UpdatePendingRestart is not null)
            {
                _preparedManager = manager;
                _preparedAsset = manager.UpdatePendingRestart;
                return RecordResult(new SoftwareUpdateCheckResult(
                    SoftwareUpdateStatus.PendingRestart,
                    currentVersion,
                    manager.UpdatePendingRestart.Version?.ToString(),
                    "An update is already downloaded and ready to apply."));
            }

            var update = await manager.CheckForUpdatesAsync().ConfigureAwait(false);
            if (update is null)
            {
                return RecordResult(new SoftwareUpdateCheckResult(
                    SoftwareUpdateStatus.NoUpdate,
                    currentVersion,
                    null,
                    "You are already on the latest version."));
            }

            return RecordResult(new SoftwareUpdateCheckResult(
                SoftwareUpdateStatus.UpdateAvailable,
                currentVersion,
                update.TargetFullRelease.Version?.ToString(),
                "A new update is available."));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SoftwareUpdateCheckResult> CheckAndPrepareUpdateAsync(
        string updateFeedUrl,
        Action<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ClearPreparedUpdate();

            if (string.IsNullOrWhiteSpace(updateFeedUrl))
            {
                return RecordResult(new SoftwareUpdateCheckResult(
                    SoftwareUpdateStatus.FeedNotConfigured,
                    CurrentVersion,
                    null,
                    "Update feed URL is not configured."));
            }

            PublishStatus("Checking for updates...");
            var manager = CreateUpdateManager(updateFeedUrl.Trim());
            var currentVersion = manager.CurrentVersion?.ToString() ?? CurrentVersion;

            if (!manager.IsInstalled)
            {
                return RecordResult(new SoftwareUpdateCheckResult(
                    SoftwareUpdateStatus.NotInstalled,
                    currentVersion,
                    null,
                    "The app is not running from a Velopack installation. Update checks are available after packaging/installing the app."));
            }

            if (manager.UpdatePendingRestart is not null)
            {
                _preparedManager = manager;
                _preparedAsset = manager.UpdatePendingRestart;
                return RecordResult(new SoftwareUpdateCheckResult(
                    SoftwareUpdateStatus.PendingRestart,
                    currentVersion,
                    manager.UpdatePendingRestart.Version?.ToString(),
                    "An update is already downloaded and ready to apply."));
            }

            var update = await manager.CheckForUpdatesAsync().ConfigureAwait(false);
            if (update is null)
            {
                return RecordResult(new SoftwareUpdateCheckResult(
                    SoftwareUpdateStatus.NoUpdate,
                    currentVersion,
                    null,
                    "You are already on the latest version."));
            }

            await manager.DownloadUpdatesAsync(
                update,
                percent =>
                {
                    PublishStatus($"Downloading update... {percent}%");
                    progress?.Invoke(percent);
                },
                cancellationToken).ConfigureAwait(false);

            _preparedManager = manager;
            _preparedAsset = update.TargetFullRelease;

            return RecordResult(new SoftwareUpdateCheckResult(
                SoftwareUpdateStatus.UpdateReady,
                currentVersion,
                update.TargetFullRelease.Version?.ToString(),
                "Update downloaded and ready to apply."));
        }
        finally
        {
            _gate.Release();
        }
    }

    public void ApplyPreparedUpdateAndRestart()
    {
        if (_preparedManager is null)
        {
            throw new InvalidOperationException("No prepared update is available.");
        }

        _preparedManager.ApplyUpdatesAndRestart(_preparedAsset);
    }

    private SoftwareUpdateCheckResult RecordResult(SoftwareUpdateCheckResult result)
    {
        LastResult = result;
        var summary = result.AvailableVersion is null
            ? result.Message
            : $"{result.Message} Latest: {result.AvailableVersion}";
        PublishStatus(summary);
        return result;
    }

    private void PublishStatus(string message)
    {
        LastStatusMessage = message;
        StatusChanged?.Invoke(this, message);
    }

    private void ClearPreparedUpdate()
    {
        _preparedManager = null;
        _preparedAsset = null;
    }

    private static UpdateManager CreateUpdateManager(string updateFeedUrl)
    {
        if (Uri.TryCreate(updateFeedUrl, UriKind.Absolute, out var uri)
            && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            return new UpdateManager(new GithubSource(updateFeedUrl, string.Empty, prerelease: false, Downloader));
        }

        if (Uri.TryCreate(updateFeedUrl, UriKind.Absolute, out _))
        {
            return new UpdateManager(new SimpleWebSource(updateFeedUrl, Downloader));
        }

        return new UpdateManager(updateFeedUrl);
    }
}
