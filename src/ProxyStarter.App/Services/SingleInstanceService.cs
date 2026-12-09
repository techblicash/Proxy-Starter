using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ProxyStarter.App.Services;

/// <summary>
/// Ensures only one Proxy Starter instance runs per user session and forwards
/// activation requests from secondary launches to the running instance.
/// </summary>
public sealed class SingleInstanceService : IDisposable
{
    internal const string WaitForPidArgument = "--wait-for-pid";
    private const string ActivateCommand = "ACTIVATE";

    private readonly string _pipeName;
    private readonly Mutex _mutex;
    private readonly bool _ownsMutex;
    private CancellationTokenSource? _listenerCts;
    private bool _disposed;

    private SingleInstanceService(Mutex mutex, bool ownsMutex, string pipeName)
    {
        _mutex = mutex;
        _ownsMutex = ownsMutex;
        _pipeName = pipeName;
    }

    public bool IsPrimaryInstance => _ownsMutex;

    public static SingleInstanceService Acquire(string[] args)
    {
        WaitForPreviousProcessIfRequested(args);

        var scopeSuffix = BuildUserScopeSuffix();
        var mutexName = $@"Local\ProxyStarter.SingleInstance.{scopeSuffix}";
        var pipeName = $"ProxyStarter.Activate.{scopeSuffix}";

        var mutex = new Mutex(initiallyOwned: true, name: mutexName, out var createdNew);
        if (!createdNew)
        {
            // Give an exiting instance (e.g. during restart) a brief window to release the mutex.
            try
            {
                if (mutex.WaitOne(TimeSpan.FromMilliseconds(250)))
                {
                    createdNew = true;
                }
            }
            catch (AbandonedMutexException)
            {
                createdNew = true;
            }
        }

        return new SingleInstanceService(mutex, createdNew, pipeName);
    }

    public void NotifyExistingInstance()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out);
            client.Connect(1500);
            using var writer = new StreamWriter(client, Encoding.UTF8, leaveOpen: false)
            {
                AutoFlush = true
            };
            writer.WriteLine(ActivateCommand);
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "SingleInstanceService: NotifyExistingInstance");
        }
    }

    public void StartListening(Action onActivate)
    {
        if (!_ownsMutex || _disposed || _listenerCts is not null)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _listenerCts = cts;
        _ = Task.Run(() => ListenLoopAsync(onActivate, cts.Token), cts.Token);
    }

    private async Task ListenLoopAsync(Action onActivate, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.In,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                using var reader = new StreamReader(server, Encoding.UTF8);
                var message = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (string.Equals(message?.Trim(), ActivateCommand, StringComparison.Ordinal))
                {
                    onActivate();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                CrashLogger.Log(ex, "SingleInstanceService: ListenLoop");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private static void WaitForPreviousProcessIfRequested(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (!string.Equals(args[i], WaitForPidArgument, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!int.TryParse(args[i + 1], out var pid) || pid <= 0 || pid == Environment.ProcessId)
            {
                return;
            }

            try
            {
                using var process = Process.GetProcessById(pid);
                if (!process.HasExited)
                {
                    process.WaitForExit(10_000);
                }
            }
            catch
            {
            }

            return;
        }
    }

    private static string BuildUserScopeSuffix()
    {
        var identity = $"{Environment.UserDomainName}\\{Environment.UserName}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(identity.ToUpperInvariant()));
        return Convert.ToHexString(hash.AsSpan(0, 8));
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
            _listenerCts?.Cancel();
            _listenerCts?.Dispose();
        }
        catch
        {
        }

        if (_ownsMutex)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch
            {
            }
        }

        _mutex.Dispose();
    }
}
