using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ProxyStarter.App.Helpers;
using YamlDotNet.Serialization;

namespace ProxyStarter.App.Services;

public sealed class LatencyTestService
{
    private static readonly string[] SpeedTestCandidates =
    {
        "https://speed.cloudflare.com/__down?bytes=5000000",
        "https://cachefly.cachefly.net/5mb.test",
        "https://ash-speed.hetzner.com/10MB.bin"
    };

    private readonly MihomoApiClient _apiClient;
    private readonly AppSettingsStore _settingsStore;
    private readonly ProxyCatalogStore _proxyCatalogStore;
    private readonly IMihomoProcessService _processService;
    private readonly ISerializer _serializer;

    public LatencyTestService(
        MihomoApiClient apiClient,
        AppSettingsStore settingsStore,
        ProxyCatalogStore proxyCatalogStore,
        IMihomoProcessService processService)
    {
        _apiClient = apiClient;
        _settingsStore = settingsStore;
        _proxyCatalogStore = proxyCatalogStore;
        _processService = processService;
        _serializer = new SerializerBuilder().Build();
    }

    public async Task<int> TestTcpAsync(string host, int port, int timeoutMs = 3000, CancellationToken cancellationToken = default)
    {
        try
        {
            using var client = new TcpClient();
            var watch = Stopwatch.StartNew();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeoutMs);
            await client.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
            watch.Stop();
            return (int)watch.ElapsedMilliseconds;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return -1;
        }
    }

    public async Task<int> TestProxyDelayAsync(string proxyName, int timeoutMs = 5000, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(proxyName))
        {
            return -1;
        }

        if (_processService.IsRunning)
        {
            var runningLatency = await _apiClient.TestDelayAsync(proxyName, timeoutMs, cancellationToken).ConfigureAwait(false);
            if (runningLatency >= 0)
            {
                return runningLatency;
            }
        }

        var result = -1;
        await TestProxyDelaysBatchAsync(
            new[] { proxyName },
            (_, latency) => result = latency,
            maxConcurrency: 1,
            timeoutMs: timeoutMs,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return result;
    }

    public async Task TestProxyDelaysBatchAsync(
        IReadOnlyList<string> proxyNames,
        Action<string, int> onResult,
        int maxConcurrency = 8,
        int timeoutMs = 5000,
        CancellationToken cancellationToken = default)
    {
        var distinctNames = proxyNames
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (distinctNames.Count == 0)
        {
            return;
        }

        var concurrency = Math.Clamp(maxConcurrency, 1, 16);

        // Fast path: when the core is already running, query its Clash API directly with zero extra processes.
        if (_processService.IsRunning)
        {
            using var semaphore = new SemaphoreSlim(concurrency);
            var tasks = distinctNames.Select(async name =>
            {
                await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var delay = await _apiClient.TestDelayAsync(name, timeoutMs, cancellationToken).ConfigureAwait(false);
                    onResult(name, delay);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    onResult(name, -1);
                }
                finally
                {
                    semaphore.Release();
                }
            });

            await Task.WhenAll(tasks).ConfigureAwait(false);
            return;
        }

        // Offline path: launch ONE shared temporary Mihomo instance with an isolated working directory.
        var allProxies = _proxyCatalogStore.LoadProxyDefinitions();
        var selectedProxies = CollectProxiesWithDialerDependencies(allProxies, distinctNames);
        if (selectedProxies.Count == 0)
        {
            foreach (var name in distinctNames)
            {
                onResult(name, -1);
            }

            return;
        }

        var loadedNames = selectedProxies
            .Select(RoutingDefaults.OutboundName)
            .ToHashSet(StringComparer.Ordinal);

        await using var session = await TemporaryMihomoSession.StartAsync(
            ResolveMihomoExecutable(_settingsStore.Settings),
            _serializer,
            selectedProxies,
            defaultTarget: selectedProxies.Select(RoutingDefaults.OutboundName).First(),
            cancellationToken).ConfigureAwait(false);

        if (session is null)
        {
            foreach (var name in distinctNames)
            {
                onResult(name, -1);
            }

            return;
        }

        using var offlineSemaphore = new SemaphoreSlim(concurrency);
        var offlineTasks = distinctNames.Select(async name =>
        {
            if (!loadedNames.Contains(name))
            {
                onResult(name, -1);
                return;
            }

            await offlineSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var delay = await _apiClient.TestDelayAsync(
                    session.ApiBaseUri,
                    session.ApiSecret,
                    name,
                    timeoutMs,
                    cancellationToken).ConfigureAwait(false);
                onResult(name, delay);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                onResult(name, -1);
            }
            finally
            {
                offlineSemaphore.Release();
            }
        });

        await Task.WhenAll(offlineTasks).ConfigureAwait(false);
    }

    public async Task<double> TestProxyDownloadSpeedMegabytesPerSecondAsync(
        string proxyName,
        int timeoutMs = 12000,
        long maxBytes = 5_000_000,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(proxyName))
        {
            return -1;
        }

        var allProxies = _proxyCatalogStore.LoadProxyDefinitions();
        var proxies = CollectProxiesWithDialerDependencies(allProxies, new[] { proxyName });
        if (proxies.Count == 0)
        {
            return -1;
        }

        await using var session = await TemporaryMihomoSession.StartAsync(
            ResolveMihomoExecutable(_settingsStore.Settings),
            _serializer,
            proxies,
            defaultTarget: proxyName,
            cancellationToken).ConfigureAwait(false);

        if (session is null)
        {
            return -1;
        }

        return await TestDownloadSpeedThroughProxyAsync(session.MixedPort, timeoutMs, maxBytes, cancellationToken)
            .ConfigureAwait(false);
    }

    private static List<Dictionary<string, object>> CollectProxiesWithDialerDependencies(
        IReadOnlyList<Dictionary<string, object>> allProxies,
        IEnumerable<string> requestedNames)
    {
        var byName = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        foreach (var proxy in allProxies)
        {
            var name = RoutingDefaults.OutboundName(proxy);
            if (!string.IsNullOrWhiteSpace(name) && !byName.ContainsKey(name))
            {
                byName[name] = proxy;
            }
        }

        var result = new List<Dictionary<string, object>>();
        var added = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(requestedNames);

        while (queue.Count > 0)
        {
            var name = queue.Dequeue();
            if (!added.Add(name) || !byName.TryGetValue(name, out var proxy))
            {
                continue;
            }

            result.Add(new Dictionary<string, object>(proxy, StringComparer.OrdinalIgnoreCase));

            if (proxy.TryGetValue("dialer-proxy", out var dialerObj) && dialerObj is string dialerName
                && !string.IsNullOrWhiteSpace(dialerName)
                && !dialerName.Equals("DIRECT", StringComparison.OrdinalIgnoreCase))
            {
                queue.Enqueue(dialerName);
            }
        }

        return result;
    }

    private static string ResolveMihomoExecutable(ProxyStarter.App.Models.AppSettings settings)
    {
        if (ProxyCoreAdapterFactory.NormalizeCoreType(settings.CoreType) == "mihomo")
        {
            var configured = ProxyCorePath.ResolveExecutable(settings.CorePath);
            if (File.Exists(configured))
            {
                return configured;
            }
        }

        return ProxyCorePath.ResolveExecutable(CoreCatalog.Get("mihomo").RelativeExecutablePath);
    }

    private static async Task<double> TestDownloadSpeedThroughProxyAsync(
        int mixedPort,
        int timeoutMs,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        using var handler = new SocketsHttpHandler
        {
            UseProxy = true,
            Proxy = new WebProxy($"http://127.0.0.1:{mixedPort}"),
            PooledConnectionLifetime = TimeSpan.FromSeconds(15)
        };
        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMilliseconds(Math.Max(3000, timeoutMs))
        };

        foreach (var url in SpeedTestCandidates)
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(timeoutMs);
                using var response = await client.GetAsync(
                    url,
                    HttpCompletionOption.ResponseHeadersRead,
                    timeoutCts.Token).ConfigureAwait(false);

                if ((int)response.StatusCode >= 400)
                {
                    continue;
                }

                await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token)
                    .ConfigureAwait(false);
                var buffer = new byte[64 * 1024];
                long totalBytes = 0;
                var watch = Stopwatch.StartNew();

                while (totalBytes < maxBytes)
                {
                    var bytesRead = await stream.ReadAsync(
                        buffer.AsMemory(0, (int)Math.Min(buffer.Length, maxBytes - totalBytes)),
                        timeoutCts.Token).ConfigureAwait(false);
                    if (bytesRead <= 0)
                    {
                        break;
                    }

                    totalBytes += bytesRead;
                }

                watch.Stop();
                if (totalBytes < 128 * 1024 || watch.Elapsed.TotalSeconds <= 0)
                {
                    continue;
                }

                return totalBytes / watch.Elapsed.TotalSeconds / 1_000_000d;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
            }
        }

        return -1;
    }

    private sealed class TemporaryMihomoSession : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly WindowsJobObject _jobObject;
        private readonly string _workDirectory;

        private TemporaryMihomoSession(
            Process process,
            WindowsJobObject jobObject,
            string workDirectory,
            int mixedPort,
            Uri apiBaseUri,
            string apiSecret)
        {
            _process = process;
            _jobObject = jobObject;
            _workDirectory = workDirectory;
            MixedPort = mixedPort;
            ApiBaseUri = apiBaseUri;
            ApiSecret = apiSecret;
        }

        public int MixedPort { get; }
        public Uri ApiBaseUri { get; }
        public string ApiSecret { get; }

        public static async Task<TemporaryMihomoSession?> StartAsync(
            string corePath,
            ISerializer serializer,
            IReadOnlyList<Dictionary<string, object>> proxies,
            string defaultTarget,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(corePath) || !File.Exists(corePath))
            {
                return null;
            }

            var workDirectory = Path.Combine(AppPaths.DataDirectory, "tmp", $"probe-{Guid.NewGuid():N}");
            var configPath = Path.Combine(workDirectory, "config.yaml");
            var (mixedPort, apiPort, dnsPort) = AllocateDistinctPorts();
            var apiSecret = AppSettingsStore.GenerateApiSecret();
            var jobObject = new WindowsJobObject();
            Process? process = null;

            try
            {
                Directory.CreateDirectory(workDirectory);
                var config = new Dictionary<string, object>
                {
                    ["mixed-port"] = mixedPort,
                    ["allow-lan"] = false,
                    ["mode"] = "rule",
                    ["log-level"] = "warning",
                    ["ipv6"] = false,
                    ["external-controller"] = $"127.0.0.1:{apiPort}",
                    ["secret"] = apiSecret,
                    ["unified-delay"] = true,
                    ["tcp-concurrent"] = true,
                    ["dns"] = MihomoDnsConfig.Build(dnsPort, "127.0.0.1", geoIpFiltering: false),
                    ["proxies"] = proxies,
                    ["rules"] = new[] { $"MATCH,{defaultTarget}" }
                };

                AtomicFile.WriteAllText(configPath, serializer.Serialize(config), new UTF8Encoding(false));

                process = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = corePath,
                        Arguments = $"-f \"{configPath}\" -d \"{workDirectory}\"",
                        WorkingDirectory = workDirectory,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8,
                        CreateNoWindow = true
                    },
                    EnableRaisingEvents = true
                };

                // Drain streams so the temporary process can never block on full stdout/stderr pipes.
                process.OutputDataReceived += (_, _) => { };
                process.ErrorDataReceived += (_, _) => { };

                if (!process.Start())
                {
                    process.Dispose();
                    jobObject.Dispose();
                    TryDeleteDirectory(workDirectory);
                    return null;
                }

                jobObject.TryAssignProcess(process);
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                var ready = await WaitForPortsAsync(process, mixedPort, apiPort, TimeSpan.FromSeconds(6), cancellationToken)
                    .ConfigureAwait(false);
                if (!ready)
                {
                    await StopProcessAsync(process).ConfigureAwait(false);
                    jobObject.Dispose();
                    TryDeleteDirectory(workDirectory);
                    return null;
                }

                return new TemporaryMihomoSession(
                    process,
                    jobObject,
                    workDirectory,
                    mixedPort,
                    new Uri($"http://127.0.0.1:{apiPort}/"),
                    apiSecret);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await StopProcessAsync(process).ConfigureAwait(false);
                jobObject.Dispose();
                TryDeleteDirectory(workDirectory);
                throw;
            }
            catch (Exception ex)
            {
                CrashLogger.Log(ex, "LatencyTestService: Temporary Mihomo start failed");
                await StopProcessAsync(process).ConfigureAwait(false);
                jobObject.Dispose();
                TryDeleteDirectory(workDirectory);
                return null;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await StopProcessAsync(_process).ConfigureAwait(false);
            _jobObject.Dispose();
            TryDeleteDirectory(_workDirectory);
        }

        private static (int MixedPort, int ApiPort, int DnsPort) AllocateDistinctPorts()
        {
            using var l1 = new TcpListener(IPAddress.Loopback, 0);
            using var l2 = new TcpListener(IPAddress.Loopback, 0);
            using var l3 = new TcpListener(IPAddress.Loopback, 0);
            l1.Start();
            l2.Start();
            l3.Start();
            return (
                ((IPEndPoint)l1.LocalEndpoint).Port,
                ((IPEndPoint)l2.LocalEndpoint).Port,
                ((IPEndPoint)l3.LocalEndpoint).Port);
        }

        private static async Task<bool> WaitForPortsAsync(
            Process process,
            int mixedPort,
            int apiPort,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            var deadline = DateTimeOffset.UtcNow + timeout;
            while (DateTimeOffset.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (process.HasExited)
                {
                    return false;
                }

                if (await TryConnectAsync(apiPort, cancellationToken).ConfigureAwait(false)
                    && await TryConnectAsync(mixedPort, cancellationToken).ConfigureAwait(false))
                {
                    return true;
                }

                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }

            return false;
        }

        private static async Task<bool> TryConnectAsync(int port, CancellationToken cancellationToken)
        {
            try
            {
                using var client = new TcpClient();
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(250);
                await client.ConnectAsync(IPAddress.Loopback, port, timeoutCts.Token).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return false;
            }
        }

        private static async Task StopProcessAsync(Process? process)
        {
            if (process is null)
            {
                return;
            }

            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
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

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
