using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Http;
using ProxyStarter.App.Models;
using YamlDotNet.RepresentationModel;

namespace ProxyStarter.App.Services;

public sealed class SubscriptionService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly SubscriptionStore _subscriptionStore;
    private readonly SubscriptionParser _subscriptionParser;
    private readonly ProxyCatalogStore _proxyCatalogStore;
    private readonly SubscriptionCacheStore _cacheStore;
    private static readonly MediaTypeWithQualityHeaderValue AnyMediaType = new("*/*");

    public SubscriptionService(
        IHttpClientFactory httpClientFactory,
        SubscriptionStore subscriptionStore,
        SubscriptionParser subscriptionParser,
        ProxyCatalogStore proxyCatalogStore,
        SubscriptionCacheStore cacheStore)
    {
        _httpClientFactory = httpClientFactory;
        _subscriptionStore = subscriptionStore;
        _subscriptionParser = subscriptionParser;
        _proxyCatalogStore = proxyCatalogStore;
        _cacheStore = cacheStore;
    }

    private const long MaxDownloadBytes = 20 * 1024 * 1024;
    private const long MaxDecompressedBytes = 32 * 1024 * 1024;

    public async Task<IReadOnlyList<SubscriptionProfile>> RefreshAllAsync(CancellationToken cancellationToken = default)
    {
        var profiles = _subscriptionStore.Load().ToList();
        foreach (var profile in profiles.Where(profile => profile.IsEnabled))
        {
            try
            {
                await RefreshProfileAsync(profile, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                CrashLogger.Log(ex, $"SubscriptionService: RefreshAll {profile.Name}");
            }
        }

        RebuildCatalogFromCache(profiles);
        _subscriptionStore.Save(profiles);
        return profiles;
    }

    public SubscriptionParseResult ParsePreview(string content, string sourceName, string sourceId)
    {
        var normalized = (content ?? string.Empty).TrimStart('\uFEFF');
        return _subscriptionParser.Parse(normalized, sourceName, sourceId);
    }

    public async Task<SubscriptionParseResult> RefreshProfileAsync(SubscriptionProfile profile, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(profile.Id))
        {
            profile.Id = Guid.NewGuid().ToString("N");
        }

        var url = ResolveSubscriptionUrl(profile.Url);
        var (client, content) = await DownloadSubscriptionAsync(url, cancellationToken);
        var result = _subscriptionParser.Parse(content, profile.Name, profile.Id);
        if (TryGetProxyProviderUrls(content, out var providers))
        {
            var downloaded = await DownloadFromProvidersAsync(client, providers, profile.Name, profile.Id, cancellationToken);
            result = MergeProviders(result, downloaded);
        }

        _cacheStore.SaveRaw(profile.Id, content.TrimStart('\uFEFF'));
        profile.NodeCount = result.Nodes.Count;
        profile.LastUpdated = DateTimeOffset.Now;
        _cacheStore.Save(profile.Id, result);

        return result;
    }

    public async Task<SubscriptionParseResult> ApplyProfileContentAsync(
        SubscriptionProfile profile,
        string content,
        CancellationToken cancellationToken = default)
    {
        if (profile is null)
        {
            throw new ArgumentNullException(nameof(profile));
        }

        if (string.IsNullOrWhiteSpace(profile.Id))
        {
            profile.Id = Guid.NewGuid().ToString("N");
        }

        var normalized = (content ?? string.Empty).TrimStart('\uFEFF');
        var result = _subscriptionParser.Parse(normalized, profile.Name, profile.Id);

        if (TryGetProxyProviderUrls(normalized, out var providers))
        {
            var downloaded = await DownloadFromProvidersWithFallbackAsync(providers, profile.Name, profile.Id, cancellationToken);
            result = MergeProviders(result, downloaded);
        }

        profile.NodeCount = result.Nodes.Count;
        profile.LastUpdated = DateTimeOffset.Now;
        _cacheStore.Save(profile.Id, result);
        _cacheStore.SaveRaw(profile.Id, normalized);

        return result;
    }

    private async Task<(HttpClient Client, string Content)> DownloadSubscriptionAsync(string url, CancellationToken cancellationToken)
    {
        var directClient = _httpClientFactory.CreateClient("SubscriptionDirect");
        ConfigureSubscriptionClient(directClient);

        try
        {
            var content = await DownloadTextAsync(directClient, url, cancellationToken);
            return (directClient, content);
        }
        catch (Exception directException) when (!cancellationToken.IsCancellationRequested)
        {
            var proxyClient = _httpClientFactory.CreateClient("SubscriptionSystemProxy");
            ConfigureSubscriptionClient(proxyClient);

            try
            {
                var content = await DownloadTextAsync(proxyClient, url, cancellationToken);
                return (proxyClient, content);
            }
            catch (Exception proxyException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new InvalidOperationException(
                    "Subscription download failed.\n\n" +
                    "Direct:\n" + FormatException(directException) + "\n\n" +
                    "System Proxy:\n" + FormatException(proxyException),
                    proxyException);
            }
        }
    }

    public bool RebuildCatalogFromCacheIfNeeded(IEnumerable<SubscriptionProfile> profiles)
    {
        var profileList = profiles.ToList();
        if (_proxyCatalogStore.TryGetLastWriteTimeUtc(out var catalogWriteUtc))
        {
            var subscriptionsFile = Path.Combine(AppPaths.DataDirectory, "subscriptions.json");
            var subscriptionsNewer = File.Exists(subscriptionsFile)
                && File.GetLastWriteTimeUtc(subscriptionsFile) > catalogWriteUtc;

            if (!subscriptionsNewer)
            {
                var enabledProfiles = profileList
                    .Where(profile => profile.IsEnabled && !string.IsNullOrWhiteSpace(profile.Id))
                    .ToList();
                var anyCacheNewer = enabledProfiles.Any(profile =>
                {
                    var cacheWriteUtc = _cacheStore.GetLatestWriteTimeUtc(profile.Id);
                    return cacheWriteUtc.HasValue && cacheWriteUtc.Value > catalogWriteUtc;
                });

                if (!anyCacheNewer)
                {
                    var existingNodes = _proxyCatalogStore.LoadNodes();
                    if (enabledProfiles.Count == 0 ? existingNodes.Count == 0 : existingNodes.Count > 0)
                    {
                        return false;
                    }
                }
            }
        }

        RebuildCatalogFromCache(profileList);
        return true;
    }

    public void RebuildCatalogFromCache(IEnumerable<SubscriptionProfile> profiles)
    {
        var proxies = new List<Dictionary<string, object>>();
        var nodes = new List<ProxyNode>();
        var outboundNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "DIRECT", "REJECT", "REJECT-DROP", "PASS", "COMPATIBLE", "GLOBAL", "DNS", "RE-MATCH", "block", ConfigWriter.ProxyGroupName
        };

        foreach (var profile in profiles.Where(profile => profile.IsEnabled && !string.IsNullOrWhiteSpace(profile.Id)))
        {
            var (profileNodes, profileProxies) = LoadProfileOutbounds(profile);
            var namedProxies = profileProxies.Where(proxy => !string.IsNullOrWhiteSpace(RoutingDefaults.OutboundName(proxy)))
                .DistinctBy(RoutingDefaults.OutboundName, StringComparer.OrdinalIgnoreCase).ToList();
            var names = namedProxies.ToDictionary(RoutingDefaults.OutboundName,
                proxy => UniqueName(outboundNames, RoutingDefaults.OutboundName(proxy), profile.Name),
                StringComparer.OrdinalIgnoreCase);

            foreach (var proxy in namedProxies)
            {
                proxy["name"] = names[RoutingDefaults.OutboundName(proxy)];
                if (proxy.TryGetValue("dialer-proxy", out var dialer) && dialer is string reference)
                {
                    if (names.TryGetValue(reference, out var nodeName))
                    {
                        proxy["dialer-proxy"] = nodeName;
                    }
                    else if (!reference.Equals("DIRECT", StringComparison.OrdinalIgnoreCase))
                    {
                        proxy.Remove("dialer-proxy");
                    }
                }
                proxies.Add(proxy);
            }

            foreach (var node in profileNodes.DistinctBy(node => node.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (!names.TryGetValue(node.Name, out var name))
                {
                    continue;
                }

                node.OriginalName = node.Name;
                node.Name = name;
                node.SourceId = profile.Id;
                nodes.Add(node);
            }
        }

        _proxyCatalogStore.Save(nodes, proxies);
    }

    public IReadOnlyList<SubscriptionProfile> GetRuleSources()
    {
        return _subscriptionStore.Load().Where(profile => profile.IsEnabled && ReadRoutingRules(profile).Rules.Count > 0).ToList();
    }

    internal (IReadOnlyList<string> Rules, IReadOnlyDictionary<string, object> Providers) LoadRoutingRules(string profileId)
    {
        var profile = string.IsNullOrWhiteSpace(profileId) ? null : _subscriptionStore.Load()
            .FirstOrDefault(profile => profile.IsEnabled && profile.Id.Equals(profileId, StringComparison.OrdinalIgnoreCase));
        return profile is null ? (Array.Empty<string>(), new Dictionary<string, object>()) : ReadRoutingRules(profile);
    }

    private (IReadOnlyList<string> Rules, IReadOnlyDictionary<string, object> Providers) ReadRoutingRules(SubscriptionProfile profile)
    {
        var rules = _cacheStore.LoadRules(profile.Id);
        var providers = _cacheStore.LoadRuleProviders(profile.Id);
        if (rules.Count > 0 && providers.Count > 0)
        {
            return (rules, providers);
        }

        // Older caches for provider subscriptions omitted the top-level routing configuration.
        var parsed = _subscriptionParser.Parse(_cacheStore.LoadRaw(profile.Id), profile.Name, profile.Id);
        return (rules.Count > 0 ? rules : parsed.Rules, providers.Count > 0 ? providers : parsed.RuleProviders);
    }

    private (IReadOnlyList<ProxyNode> Nodes, IReadOnlyList<Dictionary<string, object>> Proxies)
        LoadProfileOutbounds(SubscriptionProfile profile)
    {
        var cachedNodes = _cacheStore.LoadNodes(profile.Id);
        var cachedProxies = _cacheStore.LoadProxies(profile.Id);
        if (cachedNodes.Count > 0 && cachedProxies.Count > 0)
        {
            return (cachedNodes, cachedProxies);
        }

        var raw = _cacheStore.LoadRaw(profile.Id);
        if (!string.IsNullOrWhiteSpace(raw) && !TryGetProxyProviderUrls(raw, out _))
        {
            var parsed = _subscriptionParser.Parse(raw, profile.Name, profile.Id);
            if (parsed.Nodes.Count > 0)
            {
                _cacheStore.Save(profile.Id, parsed);
                return (parsed.Nodes, parsed.Proxies);
            }
        }

        return (cachedNodes, cachedProxies);
    }

    private static string UniqueName(HashSet<string> used, string name, string profileName)
    {
        name = name.Replace(',', '，').Replace('\r', ' ').Replace('\n', ' ').Trim();
        profileName = profileName.Replace(',', '，').Replace('\r', ' ').Replace('\n', ' ');
        if (used.Add(name))
        {
            return name;
        }

        var prefix = $"{name} [{profileName}]";
        var candidate = prefix;
        for (var index = 2; !used.Add(candidate); index++)
        {
            candidate = $"{prefix} {index}";
        }

        return candidate;
    }

    private static void ConfigureSubscriptionClient(HttpClient client)
    {
        try
        {
            client.DefaultRequestVersion = System.Net.HttpVersion.Version11;
            client.DefaultVersionPolicy = System.Net.Http.HttpVersionPolicy.RequestVersionOrLower;
        }
        catch
        {
        }

        try
        {
            client.DefaultRequestHeaders.UserAgent.Clear();
            client.DefaultRequestHeaders.UserAgent.ParseAdd("clash.meta/1.19");
            client.DefaultRequestHeaders.UserAgent.ParseAdd("mihomo/1.19");
            client.DefaultRequestHeaders.UserAgent.ParseAdd("ProxyStarter/1.1");
        }
        catch
        {
        }

        try
        {
            client.DefaultRequestHeaders.Accept.Clear();
            client.DefaultRequestHeaders.Accept.Add(AnyMediaType);
        }
        catch
        {
        }
    }

    private static string FormatException(Exception exception)
    {
        if (exception is HttpRequestException httpRequestException)
        {
            var statusCode = httpRequestException.StatusCode is null
                ? string.Empty
                : $" (HTTP {(int)httpRequestException.StatusCode.Value} {httpRequestException.StatusCode.Value})";

            var details = httpRequestException.Message + statusCode;
            if (httpRequestException.InnerException is not null)
            {
                details += $"\nInner: {httpRequestException.InnerException.GetType().Name}: {httpRequestException.InnerException.Message}";
            }

            return details;
        }

        var message = $"{exception.GetType().Name}: {exception.Message}";
        if (exception.InnerException is not null)
        {
            message += $"\nInner: {exception.InnerException.GetType().Name}: {exception.InnerException.Message}";
        }

        return message;
    }

    private static string ResolveSubscriptionUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return url;
        }

        var trimmed = url.Trim();
        if (!trimmed.StartsWith("clash://", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return trimmed;
        }

        if (!string.Equals(uri.Host, "install-config", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        var query = uri.Query.TrimStart('?');
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            if (parts.Length != 2)
            {
                continue;
            }

            var key = Uri.UnescapeDataString(parts[0]);
            if (!string.Equals(key, "url", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = Uri.UnescapeDataString(parts[1]);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return trimmed;
    }

    private static async Task<string> DownloadTextAsync(HttpClient client, string url, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

        if (response.Content.Headers.ContentLength is long contentLength && contentLength > MaxDownloadBytes)
        {
            throw new InvalidOperationException($"Subscription response exceeds the {MaxDownloadBytes / (1024 * 1024)} MB size limit.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var bytes = await ReadStreamBoundedAsync(stream, MaxDownloadBytes, cancellationToken);
        bytes = DecompressIfNeeded(bytes, response.Content.Headers.ContentEncoding);

        var encoding = GetEncodingOrUtf8(response.Content.Headers.ContentType?.CharSet);
        return encoding.GetString(bytes);
    }

    private static async Task<byte[]> ReadStreamBoundedAsync(Stream stream, long maxBytes, CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        long total = 0;

        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                throw new InvalidOperationException($"Subscription content exceeds the {maxBytes / (1024 * 1024)} MB size limit.");
            }

            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }

    private static byte[] CopyBounded(Stream stream, long maxBytes)
    {
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        long total = 0;

        while (true)
        {
            var read = stream.Read(buffer, 0, buffer.Length);
            if (read <= 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                throw new InvalidOperationException($"Decompressed subscription exceeds the {maxBytes / (1024 * 1024)} MB size limit.");
            }

            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }

    private static byte[] DecompressIfNeeded(byte[] bytes, ICollection<string> encodings)
    {
        if (bytes.Length < 2)
        {
            return bytes;
        }

        var encoding = encodings.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(encoding))
        {
            if (bytes[0] == 0x1F && bytes[1] == 0x8B)
            {
                return TryDecompressGzip(bytes) ?? bytes;
            }

            return bytes;
        }

        if (encoding.Contains("gzip", StringComparison.OrdinalIgnoreCase))
        {
            return TryDecompressGzip(bytes) ?? bytes;
        }

        if (encoding.Contains("deflate", StringComparison.OrdinalIgnoreCase))
        {
            return TryDecompressDeflate(bytes) ?? bytes;
        }

        if (encoding.Contains("br", StringComparison.OrdinalIgnoreCase))
        {
            return TryDecompressBrotli(bytes) ?? bytes;
        }

        return bytes;
    }

    private static byte[]? TryDecompressGzip(byte[] bytes)
    {
        try
        {
            using var input = new MemoryStream(bytes);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            return CopyBounded(gzip, MaxDecompressedBytes);
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static byte[]? TryDecompressDeflate(byte[] bytes)
    {
        try
        {
            using var input = new MemoryStream(bytes);
            using var deflate = new DeflateStream(input, CompressionMode.Decompress);
            return CopyBounded(deflate, MaxDecompressedBytes);
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static byte[]? TryDecompressBrotli(byte[] bytes)
    {
        try
        {
            using var input = new MemoryStream(bytes);
            using var brotli = new BrotliStream(input, CompressionMode.Decompress);
            return CopyBounded(brotli, MaxDecompressedBytes);
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static Encoding GetEncodingOrUtf8(string? charset)
    {
        if (string.IsNullOrWhiteSpace(charset))
        {
            return Encoding.UTF8;
        }

        try
        {
            return Encoding.GetEncoding(charset);
        }
        catch
        {
            return Encoding.UTF8;
        }
    }

    private static bool TryGetProxyProviderUrls(string content, out List<(string Name, string Url)> providers)
    {
        providers = new List<(string Name, string Url)>();

        if (!content.Contains("proxy-providers", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var stream = new YamlStream();
            using var reader = new StringReader(content);
            stream.Load(reader);

            if (stream.Documents.Count == 0)
            {
                return false;
            }

            if (stream.Documents[0].RootNode is not YamlMappingNode root)
            {
                return false;
            }

            if (!TryGetChild(root, "proxy-providers", out var providerNode) || providerNode is not YamlMappingNode providerMapping)
            {
                return false;
            }

            foreach (var entry in providerMapping.Children)
            {
                var providerName = (entry.Key as YamlScalarNode)?.Value ?? "provider";
                if (entry.Value is not YamlMappingNode providerSettings)
                {
                    continue;
                }

                if (!TryGetChild(providerSettings, "url", out var urlNode) || urlNode is not YamlScalarNode urlScalar)
                {
                    continue;
                }

                var url = urlScalar.Value ?? string.Empty;
                if (string.IsNullOrWhiteSpace(url))
                {
                    continue;
                }

                providers.Add((providerName, url));
            }
        }
        catch
        {
            providers.Clear();
            return false;
        }

        return providers.Count > 0;
    }

    private static bool TryGetChild(YamlMappingNode mapping, string key, out YamlNode node)
    {
        foreach (var pair in mapping.Children)
        {
            if (pair.Key is YamlScalarNode scalar &&
                scalar.Value is not null &&
                scalar.Value.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                node = pair.Value;
                return true;
            }
        }

        node = new YamlScalarNode();
        return false;
    }

    private static SubscriptionParseResult MergeProviders(
        SubscriptionParseResult subscription, IReadOnlyDictionary<string, SubscriptionParseResult> providers)
    {
        var providerProxies = providers.Values.SelectMany(result => result.Proxies).ToList();
        var proxies = subscription.Proxies.Concat(providerProxies).DistinctBy(RoutingDefaults.OutboundName).ToList();
        var nodes = subscription.Nodes.Concat(providers.Values.SelectMany(result => result.Nodes))
            .DistinctBy(node => node.Name).ToList();
        return new SubscriptionParseResult
        {
            Proxies = proxies,
            Nodes = nodes,
            RuleProviders = subscription.RuleProviders,
            Rules = subscription.Rules
        };
    }

    private async Task<Dictionary<string, SubscriptionParseResult>> DownloadFromProvidersAsync(
        HttpClient client,
        IReadOnlyList<(string Name, string Url)> providers,
        string profileName,
        string profileId,
        CancellationToken cancellationToken)
    {
        var results = new Dictionary<string, SubscriptionParseResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in providers)
        {
            try
            {
                var providerUrl = ResolveSubscriptionUrl(provider.Url);
                var providerContent = await DownloadTextAsync(client, providerUrl, cancellationToken);
                results[provider.Name] = _subscriptionParser.Parse(providerContent, $"{profileName}-{provider.Name}", profileId);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                CrashLogger.Log(ex, "SubscriptionService: Download proxy provider");
            }
        }

        return results;
    }

    private async Task<Dictionary<string, SubscriptionParseResult>> DownloadFromProvidersWithFallbackAsync(
        IReadOnlyList<(string Name, string Url)> providers,
        string profileName,
        string profileId,
        CancellationToken cancellationToken)
    {
        var directClient = _httpClientFactory.CreateClient("SubscriptionDirect");
        ConfigureSubscriptionClient(directClient);

        var results = await DownloadFromProvidersAsync(directClient, providers, profileName, profileId, cancellationToken);
        var missing = providers.Where(provider => !results.TryGetValue(provider.Name, out var result)
            || result.Nodes.Count == 0).ToList();
        if (missing.Count > 0)
        {
            var proxyClient = _httpClientFactory.CreateClient("SubscriptionSystemProxy");
            ConfigureSubscriptionClient(proxyClient);

            var fallback = await DownloadFromProvidersAsync(proxyClient, missing, profileName, profileId, cancellationToken);
            foreach (var provider in fallback)
            {
                results[provider.Key] = provider.Value;
            }
        }

        return results;
    }
}
