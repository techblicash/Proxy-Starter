using System;
using System.Threading;
using System.Threading.Tasks;

namespace ProxyStarter.App.Services;

/// <summary>
/// Monitors local core API liveness while the proxy core is running and restarts
/// the core only when the core itself becomes unresponsive (avoiding false restarts
/// when the machine is offline or an individual upstream node is unreachable).
/// </summary>
public sealed class CoreHealthMonitorService : IDisposable
{
    private static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RestartCooldown = TimeSpan.FromMinutes(2);
    private const int FailureThreshold = 3;

    private readonly CoreController _coreController;
    private readonly MihomoApiClient _apiClient;
    private readonly System.Threading.Timer _timer;
    private readonly SemaphoreSlim _restartGate = new(1, 1);
    private readonly object _sync = new();
    private CancellationTokenSource? _cts;
    private volatile bool _isRunning;
    private volatile bool _disposed;
    private int _tickInProgress;
    private int _consecutiveFailures;
    private DateTimeOffset _lastRestartAt = DateTimeOffset.MinValue;

    public CoreHealthMonitorService(CoreController coreController, MihomoApiClient apiClient)
    {
        _coreController = coreController;
        _apiClient = apiClient;
        _timer = new System.Threading.Timer(OnTick);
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
            _timer.Change(TimeSpan.FromSeconds(15), ProbeInterval);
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
        _restartGate.Dispose();
    }

    private void OnTick(object? state)
    {
        _ = OnTickAsync();
    }

    private async Task OnTickAsync()
    {
        if (!_isRunning || _disposed || Interlocked.Exchange(ref _tickInProgress, 1) == 1)
        {
            return;
        }

        CancellationToken token;
        lock (_sync)
        {
            if (!_isRunning || _disposed || _cts is null)
            {
                Interlocked.Exchange(ref _tickInProgress, 0);
                return;
            }

            token = _cts.Token;
        }

        try
        {
            if (!_coreController.IsRunning)
            {
                _consecutiveFailures = 0;
                return;
            }

            if (await _apiClient.IsAliveAsync(token).ConfigureAwait(false))
            {
                _consecutiveFailures = 0;
                return;
            }

            _consecutiveFailures++;
            if (_consecutiveFailures < FailureThreshold)
            {
                return;
            }

            if (DateTimeOffset.UtcNow - _lastRestartAt < RestartCooldown)
            {
                return;
            }

            await RestartCoreAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (_disposed)
        {
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "CoreHealthMonitorService: Tick");
        }
        finally
        {
            Interlocked.Exchange(ref _tickInProgress, 0);
        }
    }

    private async Task RestartCoreAsync(CancellationToken cancellationToken)
    {
        await _restartGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_coreController.IsRunning)
            {
                _consecutiveFailures = 0;
                return;
            }

            _lastRestartAt = DateTimeOffset.UtcNow;
            CrashLogger.Log(
                new InvalidOperationException($"Core API health check failed {_consecutiveFailures} consecutive times; restarting core."),
                "CoreHealthMonitorService: Restart core");

            await _coreController.StopAsync(cancellationToken).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            await _coreController.StartAsync(cancellationToken).ConfigureAwait(false);
            _consecutiveFailures = 0;
        }
        finally
        {
            _restartGate.Release();
        }
    }
}
