using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using ProxyStarter.App.Models;
using YamlDotNet.Serialization;

namespace ProxyStarter.App.Services;

public sealed class ConfigWriter
{
    internal const string ProxyGroupName = "PROXY";

    private readonly ProxyCatalogStore _proxyCatalogStore;
    private readonly RulesStore _rulesStore;
    private readonly DefaultRulesService _defaultRulesService;
    private readonly ISerializer _serializer;
    private readonly SubscriptionService _subscriptionService;
    private readonly VpnRoutingState? _vpnRoutingState;

    public ConfigWriter(
        ProxyCatalogStore proxyCatalogStore,
        RulesStore rulesStore,
        DefaultRulesService defaultRulesService,
        SubscriptionService subscriptionService,
        VpnRoutingState? vpnRoutingState = null)
    {
        _proxyCatalogStore = proxyCatalogStore;
        _rulesStore = rulesStore;
        _defaultRulesService = defaultRulesService;
        _subscriptionService = subscriptionService;
        _vpnRoutingState = vpnRoutingState;
        _serializer = new SerializerBuilder().Build();
    }

    public (string Path, string? NodeName) EnsureConfig(AppSettings settings, bool requireSelectedNode = false)
    {
        var configPath = ResolvePath(settings.ConfigPath, AppPaths.DataDirectory);
        GeoIpDatabaseHelper.EnsureDatabase(configPath);
        var (nodes, proxies) = _proxyCatalogStore.LoadOutbounds();
        var names = proxies.Select(RoutingDefaults.OutboundName).ToHashSet(StringComparer.Ordinal);
        var activeNode = RoutingDefaults.ResolveSelectedNode(settings, nodes, names, requireSelectedNode);
        var content = BuildConfig(settings, configPath, proxies, activeNode ?? "DIRECT");

        AtomicFile.WriteAllText(configPath, content, new UTF8Encoding(false));
        return (configPath, activeNode);
    }

    internal string BuildConfig(
        AppSettings settings, string configPath, IReadOnlyList<Dictionary<string, object>> proxies, string selectedNode)
    {
        var (subscriptionRules, ruleProviders) = _subscriptionService.LoadRoutingRules(settings.SubscriptionRulesProfileId);
        var groupProxies = BuildProxyGroupMembers(proxies, selectedNode);
        var proxyTarget = groupProxies.Count > 0 ? ProxyGroupName : "DIRECT";
        var vpnPolicy = _vpnRoutingState?.ActivePolicy;

        var effectiveProxies = proxies.ToList();
        if (vpnPolicy is not null && VpnRoutingService.TryBuildMihomoWireGuardProxy(vpnPolicy, out var wgProxy))
        {
            effectiveProxies.RemoveAll(item =>
                string.Equals(RoutingDefaults.OutboundName(item), VpnRoutingService.MihomoVpnOutboundName, StringComparison.OrdinalIgnoreCase));
            effectiveProxies.Add(wgProxy);
        }
        else if (vpnPolicy is not null && VpnRoutingService.TryBuildMihomoVpnDirectProxy(vpnPolicy, out var vpnDirectProxy))
        {
            effectiveProxies.RemoveAll(item =>
                string.Equals(RoutingDefaults.OutboundName(item), VpnRoutingService.MihomoVpnOutboundName, StringComparison.OrdinalIgnoreCase));
            effectiveProxies.Add(vpnDirectProxy);
        }

        var tunConfig = new Dictionary<string, object>
        {
            ["enable"] = settings.TunEnabled,
            ["stack"] = "system",
            ["auto-route"] = true,
            ["auto-detect-interface"] = true,
            ["strict-route"] = true,
            ["dns-hijack"] = new[] { "any:53" }
        };

        var dnsConfig = MihomoDnsConfig.Build(
            listenHost: settings.AllowLan ? "0.0.0.0" : "127.0.0.1",
            geoIpFiltering: GeoIpDatabaseHelper.HasDatabase(configPath));

        if (vpnPolicy is not null)
        {
            VpnRoutingService.ApplyMihomoDnsAndTunCoexistence(dnsConfig, tunConfig, vpnPolicy);
        }

        var config = new Dictionary<string, object>
        {
            ["mixed-port"] = settings.MixedPort,
            ["port"] = settings.HttpPort,
            ["socks-port"] = settings.SocksPort,
            ["allow-lan"] = settings.AllowLan,
            ["mode"] = settings.Mode,
            ["log-level"] = settings.LogLevel,
            ["ipv6"] = false,
            ["external-controller"] = $"127.0.0.1:{settings.ApiPort}",
            ["unified-delay"] = true,
            ["tcp-concurrent"] = true,
            ["profile"] = new Dictionary<string, object>
            {
                ["store-selected"] = false,
                ["store-fake-ip"] = true
            },
            ["tun"] = tunConfig,
            ["dns"] = dnsConfig,
            ["proxies"] = effectiveProxies,
            ["proxy-groups"] = new List<Dictionary<string, object>>
            {
                new()
                {
                    ["name"] = ProxyGroupName,
                    ["type"] = "select",
                    ["proxies"] = groupProxies
                }
            },
            ["rules"] = BuildRules(settings, proxyTarget, subscriptionRules, ruleProviders, vpnPolicy)
        };

        if (vpnPolicy is { HasCoreVpnOutbound: true }
            && (vpnPolicy.ExactDomains.Count > 0 || vpnPolicy.DomainSuffixes.Count > 0 || vpnPolicy.DomainKeywords.Count > 0))
        {
            config["sniffer"] = VpnRoutingService.BuildMihomoSnifferConfig(vpnPolicy);
        }

        if (ruleProviders.Count > 0)
        {
            var clonedProviders = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in ruleProviders)
            {
                if (entry.Value is IDictionary<string, object> providerMap)
                {
                    var provider = new Dictionary<string, object>(providerMap, StringComparer.OrdinalIgnoreCase);
                    if (provider.TryGetValue("proxy", out var policy) && policy is string target)
                    {
                        provider["proxy"] = RoutingDefaults.MapMihomoTarget(target, proxyTarget);
                    }

                    if (string.Equals(provider.GetValueOrDefault("type")?.ToString(), "http", StringComparison.OrdinalIgnoreCase))
                    {
                        // Let the core cache HTTP providers by URL when switching between subscriptions.
                        provider.Remove("path");
                    }

                    clonedProviders[entry.Key] = provider;
                }
                else
                {
                    clonedProviders[entry.Key] = entry.Value;
                }
            }

            config["rule-providers"] = clonedProviders;
        }

        if (!string.IsNullOrWhiteSpace(settings.ApiSecret))
        {
            config["secret"] = settings.ApiSecret;
        }

        return _serializer.Serialize(config);
    }

    private static List<string> BuildProxyGroupMembers(IReadOnlyList<Dictionary<string, object>> proxies, string selectedNode)
    {
        var members = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var availableNames = proxies
            .Select(RoutingDefaults.OutboundName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToList();

        if (!string.IsNullOrWhiteSpace(selectedNode)
            && !selectedNode.Equals("DIRECT", StringComparison.OrdinalIgnoreCase)
            && availableNames.Contains(selectedNode, StringComparer.Ordinal)
            && seen.Add(selectedNode))
        {
            members.Add(selectedNode);
        }

        foreach (var name in availableNames)
        {
            if (seen.Add(name))
            {
                members.Add(name);
            }
        }

        if (members.Count == 0)
        {
            members.Add("DIRECT");
        }

        return members;
    }

    private IReadOnlyList<string> BuildRules(
        AppSettings settings, string proxyTarget, IReadOnlyList<string> subscriptionRules,
        IReadOnlyDictionary<string, object> ruleProviders, VpnRoutingPolicy? vpnPolicy = null)
    {
        var vpnRules = vpnPolicy is not null
            ? VpnRoutingService.BuildMihomoLeadingRules(vpnPolicy)
            : new List<string>();

        var standardRules = BuildBlockedRules(settings.BlockedSites)
            .Concat(RoutingDefaults.ComposeRules(_rulesStore.LoadRules(), _defaultRulesService.Rules, subscriptionRules, proxyTarget))
            .Where(rule => HasRuleProvider(rule, ruleProviders))
            .Select(rule => RoutingDefaults.RewriteRule(rule, target => RoutingDefaults.MapMihomoTarget(target, proxyTarget)));

        return vpnRules.Concat(standardRules).ToList();
    }

    private static bool HasRuleProvider(string rule, IReadOnlyDictionary<string, object> ruleProviders)
    {
        var fields = rule.Split(',', 3);
        return !fields[0].Trim().Equals("RULE-SET", StringComparison.OrdinalIgnoreCase)
            || (fields.Length == 3 && ruleProviders.ContainsKey(fields[1].Trim()));
    }

    private static List<string> BuildBlockedRules(string? blockedSites)
    {
        if (string.IsNullOrWhiteSpace(blockedSites))
        {
            return new List<string>();
        }

        var rules = new List<string>();
        var lines = blockedSites
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => !string.IsNullOrWhiteSpace(line) && !line.StartsWith('#'));

        foreach (var line in lines)
        {
            if (line.Contains(','))
            {
                rules.Add(line);
                continue;
            }

            var host = ExtractHost(line);
            if (TryFormatIpRule(host, out var ipRule))
            {
                rules.Add(ipRule);
                continue;
            }

            if (!string.IsNullOrWhiteSpace(host))
            {
                rules.Add($"DOMAIN-SUFFIX,{host},REJECT");
            }
        }

        return rules;
    }

    private static string ExtractHost(string input)
    {
        var trimmed = input.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.DnsSafeHost))
        {
            return uri.DnsSafeHost;
        }

        if (Uri.TryCreate("http://" + trimmed, UriKind.Absolute, out var guess) && !string.IsNullOrWhiteSpace(guess.DnsSafeHost))
        {
            return guess.DnsSafeHost;
        }

        return trimmed.TrimStart('*', '.');
    }

    internal static bool TryFormatIpRule(string value, out string rule)
    {
        rule = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (trimmed.Contains('/'))
        {
            var parts = trimmed.Split('/', 2);
            if (IPAddress.TryParse(parts[0], out var cidrAddress) && int.TryParse(parts[1], out var prefix))
            {
                var isIpv6 = cidrAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
                var maxPrefix = isIpv6 ? 128 : 32;
                if (prefix >= 0 && prefix <= maxPrefix)
                {
                    var ruleType = isIpv6 ? "IP-CIDR6" : "IP-CIDR";
                    rule = $"{ruleType},{cidrAddress}/{prefix},REJECT";
                    return true;
                }
            }

            return false;
        }

        if (IPAddress.TryParse(trimmed, out var address))
        {
            var isIpv6 = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
            rule = isIpv6 ? $"IP-CIDR6,{address}/128,REJECT" : $"IP-CIDR,{address}/32,REJECT";
            return true;
        }

        return false;
    }

    private static string ResolvePath(string path, string fallbackDirectory)
    {
        if (Path.IsPathRooted(path))
        {
            return path;
        }

        return Path.Combine(fallbackDirectory, path);
    }

}
