using System;
using System.Threading;
using System.Threading.Tasks;

namespace ProxyStarter.App.Services;

/// <summary>
/// Monitors the local API and proxy listeners while the proxy core is running and restarts
/// the core only when the core itself becomes unresponsive (avoiding false restarts
/// when the machine is offline or an individual upstream node is unreachable).
/// </summary>
public sealed class CoreHealthMonitorService : IDisposable
{
    private static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan StartupGracePeriod = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RestartCooldown = TimeSpan.FromMinutes(2);
    private const int FailureThreshold = 4;

    private readonly CoreController _coreController;
    private readonly MihomoApiClient _apiClient;
    private readonly System.Threading.Timer _timer;
    private readonly object _sync = new();
    private CancellationTokenSource? _cts;
    private volatile bool _isRunning;
    private volatile bool _disposed;
    private int _tickInProgress;
    private int _consecutiveFailures;
    private long _probedVersion;
    private DateTimeOffset _lastCoreRunningChangeAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastRestartAt = DateTimeOffset.MinValue;

    public CoreHealthMonitorService(CoreController coreController, MihomoApiClient apiClient)
    {
        _coreController = coreController;
        _apiClient = apiClient;
        _timer = new System.Threading.Timer(OnTick);
        _coreController.RunningChanged += OnCoreRunningChanged;
    }

    public void Start()
    {
        lock (_sync)
        {
            if (_isRunning || _disposed)
            {
                return;
            }

            _isRunning = true;
            _cts = new CancellationTokenSource();
            _timer.Change(TimeSpan.FromSeconds(20), ProbeInterval);
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            _isRunning = false;
            _cts?.Cancel();
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    public void Dispose()
    {
        _coreController.RunningChanged -= OnCoreRunningChanged;

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _isRunning = false;
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
        }

        _timer.Dispose();
    }

    private void OnCoreRunningChanged(object? sender, bool isRunning)
    {
        Interlocked.Exchange(ref _consecutiveFailures, 0);
        lock (_sync)
        {
            _lastCoreRunningChangeAt = DateTimeOffset.UtcNow;
        }
    }

    private void OnTick(object? state)
    {
        _ = OnTickAsync();
    }

    internal async Task OnTickAsync()
    {
        if (!_isRunning || _disposed || Interlocked.Exchange(ref _tickInProgress, 1) == 1)
        {
            return;
        }

        CancellationToken token;
        DateTimeOffset lastChangeAt;
        lock (_sync)
        {
            if (!_isRunning || _disposed || _cts is null)
            {
                Interlocked.Exchange(ref _tickInProgress, 0);
                return;
            }

            token = _cts.Token;
            lastChangeAt = _lastCoreRunningChangeAt;
        }

        try
        {
            var version = _coreController.ConfigurationVersion;
            if (_probedVersion != version)
            {
                _probedVersion = version;
                Interlocked.Exchange(ref _consecutiveFailures, 0);
            }

            if (!_coreController.IsRunning || _coreController.IsTransitioning
                || DateTimeOffset.UtcNow - lastChangeAt < StartupGracePeriod)
            {
                Interlocked.Exchange(ref _consecutiveFailures, 0);
                return;
            }

            if (await _apiClient.IsAliveAsync(token).ConfigureAwait(false)
                || _coreController.IsTransitioning || !_coreController.IsRunning
                || version != _coreController.ConfigurationVersion)
            {
                Interlocked.Exchange(ref _consecutiveFailures, 0);
                return;
            }

            var failures = Interlocked.Increment(ref _consecutiveFailures);
            if (failures < FailureThreshold)
            {
                return;
            }

            if (DateTimeOffset.UtcNow - _lastRestartAt < RestartCooldown)
            {
                return;
            }

            _lastRestartAt = DateTimeOffset.UtcNow;
            await _coreController.RestartIfUnresponsiveAsync(version, token).ConfigureAwait(false);
            Interlocked.Exchange(ref _consecutiveFailures, 0);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (_disposed)
        {
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _consecutiveFailures, 0);
            CrashLogger.Log(ex, "CoreHealthMonitorService: Tick");
        }
        finally
        {
            Interlocked.Exchange(ref _tickInProgress, 0);
        }
    }
}
