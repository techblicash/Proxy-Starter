using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Sockets;
using System.IO;
using System.Linq;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Http;
using ProxyStarter.App.Models;

namespace ProxyStarter.App.Services;

public sealed class MihomoApiClient
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly AppSettingsStore _settingsStore;
    public MihomoApiClient(IHttpClientFactory httpClientFactory, AppSettingsStore settingsStore)
    {
        _httpClientFactory = httpClientFactory;
        _settingsStore = settingsStore;
    }

    public Task<int> TestDelayAsync(string proxyName, int timeoutMs = 5000, CancellationToken cancellationToken = default)
    {
        return TestDelayAsync(
            new Uri($"http://127.0.0.1:{_settingsStore.Settings.ApiPort}/"),
            _settingsStore.Settings.ApiSecret,
            proxyName,
            timeoutMs,
            cancellationToken);
    }

    internal async Task<int> TestDelayAsync(
        Uri baseAddress,
        string? secret,
        string proxyName,
        int timeoutMs = 5000,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var client = CreateClient(baseAddress, secret);
            client.Timeout = TimeSpan.FromMilliseconds(Math.Max(2000, timeoutMs + 2500));
            var url = $"proxies/{Uri.EscapeDataString(proxyName)}/delay?timeout={timeoutMs}&url=https://www.gstatic.com/generate_204";
            using var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return -1;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (document.RootElement.TryGetProperty("delay", out var delayElement) && delayElement.TryGetInt32(out var delay))
            {
                return delay;
            }

            return -1;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsApiFailure(ex))
        {
            return -1;
        }
    }

    internal async Task<bool> SelectProxyAsync(string groupName, string proxyName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(groupName) || string.IsNullOrWhiteSpace(proxyName))
        {
            return false;
        }

        try
        {
            using var client = CreateClient();
            client.Timeout = TimeSpan.FromSeconds(5);
            var payload = JsonSerializer.Serialize(new { name = proxyName });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await client.PutAsync(
                $"proxies/{Uri.EscapeDataString(groupName)}",
                content,
                cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsApiFailure(ex))
        {
            return false;
        }
    }

    internal async Task<bool> PatchModeAsync(string mode, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(mode))
        {
            return false;
        }

        try
        {
            using var client = CreateClient();
            client.Timeout = TimeSpan.FromSeconds(5);
            var payload = JsonSerializer.Serialize(new { mode });
            using var request = new HttpRequestMessage(HttpMethod.Patch, "configs")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsApiFailure(ex))
        {
            return false;
        }
    }

    internal async Task<bool> IsAliveAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var client = CreateClient();
            client.Timeout = TimeSpan.FromSeconds(5);
            // A response (including an authentication error) proves the API is alive.
            // Startup readiness still requires a successful, authenticated request.
            using var response = await client.GetAsync(
                "version", HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsApiFailure(ex))
        {
            return await ProbeLocalProxyAsync(_settingsStore.Settings, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<bool> ProbeLocalProxyAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        var socksPort = settings.MixedPort > 0 ? settings.MixedPort : settings.SocksPort;
        var port = socksPort > 0 ? socksPort : settings.HttpPort;
        if (port <= 0)
        {
            return false;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(System.Net.IPAddress.Loopback, port, timeout.Token).ConfigureAwait(false);
            var stream = client.GetStream();
            // Negotiate locally without requesting a destination or relying on external DNS.
            if (socksPort > 0)
            {
                await stream.WriteAsync(new byte[] { 5, 1, 0 }, timeout.Token).ConfigureAwait(false);
                var reply = new byte[2];
                await stream.ReadExactlyAsync(reply, timeout.Token).ConfigureAwait(false);
                return reply[0] == 5;
            }

            await stream.WriteAsync("OPTIONS * HTTP/1.0\r\n\r\n"u8.ToArray(), timeout.Token).ConfigureAwait(false);
            var prefix = new byte[5];
            await stream.ReadExactlyAsync(prefix, timeout.Token).ConfigureAwait(false);
            return prefix.AsSpan().SequenceEqual("HTTP/"u8);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        // Local resource exhaustion or a blocked loopback socket cannot tell us whether
        // the core is down. Let the monitor log those errors and discard the failure streak.
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionRefused
            or SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.TimedOut)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }

    internal async Task ReloadConfigAsync(string configPath, CancellationToken cancellationToken)
    {
        using var client = CreateClient();
        client.Timeout = TimeSpan.FromSeconds(25);
        var payload = JsonSerializer.Serialize(new { path = Path.GetFullPath(configPath) });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await client.PutAsync("configs?force=true", content, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var details = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new HttpRequestException($"Core configuration update failed (HTTP {(int)response.StatusCode}). {details}");
        }
    }

    internal Task WaitUntilReadyAsync(
        CancellationToken cancellationToken,
        Func<bool>? isProcessRunning = null,
        Func<string>? getRecentOutput = null)
    {
        return WaitUntilReadyAsync(
            new Uri($"http://127.0.0.1:{_settingsStore.Settings.ApiPort}/"),
            _settingsStore.Settings.ApiSecret,
            TimeSpan.FromSeconds(30),
            cancellationToken,
            isProcessRunning,
            getRecentOutput);
    }

    internal async Task WaitUntilReadyAsync(
        Uri baseAddress,
        string? secret,
        TimeSpan readyTimeout,
        CancellationToken cancellationToken,
        Func<bool>? isProcessRunning = null,
        Func<string>? getRecentOutput = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(readyTimeout);
        using var client = CreateClient(baseAddress, secret);
        client.Timeout = Timeout.InfiniteTimeSpan;
        var attempt = 0;

        try
        {
            while (true)
            {
                if (isProcessRunning is not null && !isProcessRunning())
                {
                    var recent = getRecentOutput?.Invoke();
                    var details = string.IsNullOrWhiteSpace(recent)
                        ? "The proxy core exited unexpectedly before becoming ready."
                        : $"The proxy core exited unexpectedly before becoming ready.\n\n{recent}";
                    throw new InvalidOperationException(details);
                }

                try
                {
                    using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                    requestCts.CancelAfter(TimeSpan.FromSeconds(2));
                    using var response = await client.GetAsync("version", requestCts.Token).ConfigureAwait(false);
                    if (response.IsSuccessStatusCode)
                    {
                        return;
                    }

                    if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                    {
                        throw new InvalidOperationException(
                            $"Core API authentication failed (HTTP {(int)response.StatusCode}). Please verify API Secret.");
                    }
                }
                catch (HttpRequestException)
                {
                }
                catch (OperationCanceledException) when (!timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                }

                attempt++;
                await Task.Delay(attempt <= 10 ? 50 : 150, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            var recent = getRecentOutput?.Invoke();
            var seconds = Math.Max(1, (int)Math.Round(readyTimeout.TotalSeconds));
            var message = $"The proxy core API ({baseAddress}version) did not respond within {seconds}s.";
            if (!string.IsNullOrWhiteSpace(recent))
            {
                message += $"\n\n{recent}";
            }

            throw new TimeoutException(message);
        }
    }

    public async Task<MihomoConnectionSnapshot?> GetConnectionsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var client = CreateClient();
            using var response = await client.GetAsync("connections", cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            var root = document.RootElement;

            var uploadTotal = root.TryGetProperty("uploadTotal", out var uploadElement) ? uploadElement.GetInt64() : 0L;
            var downloadTotal = root.TryGetProperty("downloadTotal", out var downloadElement) ? downloadElement.GetInt64() : 0L;

            string? address = null;
            var connections = new List<MihomoConnection>();
            if (root.TryGetProperty("connections", out var connectionsElement) && connectionsElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var connection in connectionsElement.EnumerateArray())
                {
                    if (!connection.TryGetProperty("metadata", out var metadata))
                    {
                        continue;
                    }

                    address = ExtractAddress(metadata);
                    if (!string.IsNullOrWhiteSpace(address))
                    {
                        break;
                    }
                }

                foreach (var connection in connectionsElement.EnumerateArray())
                {
                    var parsed = ParseConnection(connection);
                    if (parsed is not null)
                    {
                        connections.Add(parsed);
                    }
                }
            }

            return new MihomoConnectionSnapshot(uploadTotal, downloadTotal, address, connections);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsApiFailure(ex))
        {
            return null;
        }
    }

    public async Task<bool> CloseAllConnectionsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var client = CreateClient();
            using var response = await client.DeleteAsync("connections", cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsApiFailure(ex))
        {
            return false;
        }
    }

    public async Task<bool> CloseConnectionAsync(string id, CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return false;
            }

            using var client = CreateClient();
            using var response = await client.DeleteAsync($"connections/{Uri.EscapeDataString(id)}", cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsApiFailure(ex))
        {
            return false;
        }
    }

    private HttpClient CreateClient()
    {
        return CreateClient(
            new Uri($"http://127.0.0.1:{_settingsStore.Settings.ApiPort}/"),
            _settingsStore.Settings.ApiSecret);
    }

    private HttpClient CreateClient(Uri baseAddress, string? secret)
    {
        var client = _httpClientFactory.CreateClient("MihomoApi");
        client.BaseAddress = baseAddress;
        var trimmedSecret = secret?.Trim();
        if (!string.IsNullOrWhiteSpace(trimmedSecret))
        {
            if (AuthenticationHeaderValue.TryParse($"Bearer {trimmedSecret}", out var header))
            {
                client.DefaultRequestHeaders.Authorization = header;
            }
            else
            {
                client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", $"Bearer {trimmedSecret}");
            }
        }
        return client;
    }

    private static string? ExtractAddress(JsonElement metadata)
    {
        if (metadata.TryGetProperty("host", out var hostElement))
        {
            var host = hostElement.GetString();
            if (!string.IsNullOrWhiteSpace(host))
            {
                return host;
            }
        }

        if (metadata.TryGetProperty("destinationIP", out var ipElement))
        {
            var ip = ipElement.GetString();
            if (!string.IsNullOrWhiteSpace(ip))
            {
                return ip;
            }
        }

        return null;
    }

    private static MihomoConnection? ParseConnection(JsonElement connection)
    {
        if (!connection.TryGetProperty("id", out var idElement))
        {
            return null;
        }

        var id = idElement.GetString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var upload = connection.TryGetProperty("upload", out var uploadElement) ? uploadElement.GetInt64() : 0L;
        var download = connection.TryGetProperty("download", out var downloadElement) ? downloadElement.GetInt64() : 0L;
        var rule = connection.TryGetProperty("rule", out var ruleElement) ? ruleElement.GetString() ?? string.Empty : string.Empty;
        var proxy = connection.TryGetProperty("proxy", out var proxyElement) ? proxyElement.GetString() ?? string.Empty : string.Empty;

        var start = DateTimeOffset.Now;
        if (connection.TryGetProperty("start", out var startElement))
        {
            var startText = startElement.GetString();
            if (!string.IsNullOrWhiteSpace(startText) && DateTimeOffset.TryParse(startText, out var parsed))
            {
                start = parsed;
            }
        }

        var chains = new List<string>();
        if (connection.TryGetProperty("chains", out var chainsElement) && chainsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in chainsElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var chain = item.GetString();
                    if (!string.IsNullOrWhiteSpace(chain))
                    {
                        chains.Add(chain);
                    }
                }
            }
        }

        if (!connection.TryGetProperty("metadata", out var metadata))
        {
            return new MihomoConnection(id, string.Empty, string.Empty, string.Empty, rule, proxy, string.Empty, upload, download, start, chains);
        }

        var network = metadata.TryGetProperty("network", out var networkElement) ? networkElement.GetString() ?? string.Empty : string.Empty;
        var type = metadata.TryGetProperty("type", out var typeElement) ? typeElement.GetString() ?? string.Empty : string.Empty;

        var host = metadata.TryGetProperty("host", out var hostElement) ? hostElement.GetString() : null;
        var destinationIp = metadata.TryGetProperty("destinationIP", out var destinationElement) ? destinationElement.GetString() : null;
        var destinationPort = TryGetInt(metadata, "destinationPort");
        var targetHost = !string.IsNullOrWhiteSpace(host) ? host : destinationIp ?? string.Empty;
        var target = targetHost;
        if (!string.IsNullOrWhiteSpace(targetHost) && destinationPort > 0 && !targetHost.Contains(":", StringComparison.Ordinal))
        {
            target = $"{targetHost}:{destinationPort}";
        }

        var processPath = metadata.TryGetProperty("processPath", out var processElement) ? processElement.GetString() : null;
        var processName = string.IsNullOrWhiteSpace(processPath) ? string.Empty : Path.GetFileName(processPath);

        return new MihomoConnection(id, target, network, type, rule, proxy, processName, upload, download, start, chains);
    }

    private static int TryGetInt(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value))
        {
            return 0;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out var textNumber))
        {
            return textNumber;
        }

        return 0;
    }

    private static bool IsApiFailure(Exception exception)
    {
        return exception is HttpRequestException
            or TaskCanceledException
            or IOException
            or JsonException
            or InvalidOperationException;
    }
}
