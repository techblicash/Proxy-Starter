using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using ProxyStarter.App.Models;

namespace ProxyStarter.App.Services;

public sealed class SingBoxConfigWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private static readonly string[] DefaultBlockDomainSuffixes =
    {
        "doubleclick.net",
        "googlesyndication.com"
    };

    private readonly ProxyCatalogStore _proxyCatalogStore;
    private readonly RulesStore _rulesStore;
    private readonly DefaultRulesService _defaultRulesService;
    private readonly SubscriptionService _subscriptionService;
    private readonly VpnRoutingState? _vpnRoutingState;

    public SingBoxConfigWriter(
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
    }

    public (string Path, string? NodeName) EnsureConfig(AppSettings settings, bool requireSelectedNode = false)
    {
        var configPath = ProxyCorePath.ResolveDataPath(settings.ConfigPath);
        var config = BuildConfig(settings, requireSelectedNode, out var activeNode);
        var json = JsonSerializer.Serialize(config, JsonOptions);
        AtomicFile.WriteAllText(configPath, json, new UTF8Encoding(false));
        return (configPath, activeNode);
    }

    internal Dictionary<string, object> BuildConfig(
        AppSettings settings, bool requireSelectedNode, out string? activeNode)
    {
        var usedTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "direct",
            "block",
            ConfigWriter.ProxyGroupName,
            VpnRoutingService.SingBoxVpnOutboundTag,
            VpnRoutingService.SingBoxVpnDirectTag
        };
        var outbounds = new List<Dictionary<string, object>>();
        var proxyTags = new HashSet<string>(StringComparer.Ordinal);
        var orderedProxyTags = new List<string>();
        var (nodes, proxies) = _proxyCatalogStore.LoadOutbounds();

        foreach (var proxy in proxies)
        {
            if (TryBuildOutbound(proxy, usedTags, out var outbound))
            {
                outbounds.Add(outbound);
                var tag = GetString(outbound, "tag");
                if (proxyTags.Add(tag))
                {
                    orderedProxyTags.Add(tag);
                }
            }
        }

        activeNode = RoutingDefaults.ResolveSelectedNode(settings, nodes, proxyTags, requireSelectedNode);

        var selectorMembers = new List<string>();
        if (!string.IsNullOrWhiteSpace(activeNode) && proxyTags.Contains(activeNode))
        {
            selectorMembers.Add(activeNode);
        }

        foreach (var tag in orderedProxyTags)
        {
            if (!string.Equals(tag, activeNode, StringComparison.Ordinal))
            {
                selectorMembers.Add(tag);
            }
        }

        if (selectorMembers.Count == 0)
        {
            selectorMembers.Add("direct");
        }

        var selectorOutbound = new Dictionary<string, object>
        {
            ["type"] = "selector",
            ["tag"] = ConfigWriter.ProxyGroupName,
            ["outbounds"] = selectorMembers,
            ["default"] = selectorMembers[0]
        };

        outbounds.Insert(0, selectorOutbound);
        outbounds.Add(new Dictionary<string, object>
        {
            ["type"] = "direct",
            ["tag"] = "direct"
        });

        var vpnPolicy = _vpnRoutingState?.ActivePolicy;
        string? vpnTargetOutbound = null;
        if (vpnPolicy is not null)
        {
            if (VpnRoutingService.TryBuildSingBoxWireGuardOutbound(vpnPolicy, out var wgOutbound))
            {
                outbounds.Add(wgOutbound);
                vpnTargetOutbound = VpnRoutingService.SingBoxVpnOutboundTag;
            }
            else
            {
                outbounds.Add(VpnRoutingService.BuildSingBoxVpnDirectOutbound(vpnPolicy));
                vpnTargetOutbound = VpnRoutingService.SingBoxVpnDirectTag;
            }
        }

        var proxyTarget = orderedProxyTags.Count > 0 ? ConfigWriter.ProxyGroupName : "direct";
        var config = new Dictionary<string, object>
        {
            ["log"] = new Dictionary<string, object>
            {
                ["level"] = NormalizeSingBoxLogLevel(settings.LogLevel),
                ["timestamp"] = true
            },
            ["dns"] = BuildDns(settings, proxyTarget, vpnPolicy, vpnTargetOutbound),
            ["inbounds"] = BuildInbounds(settings, vpnPolicy),
            ["outbounds"] = outbounds,
            ["route"] = BuildRoute(settings, proxyTarget, vpnPolicy, vpnTargetOutbound),
            ["experimental"] = new Dictionary<string, object>
            {
                ["clash_api"] = new Dictionary<string, object>
                {
                    ["external_controller"] = $"127.0.0.1:{settings.ApiPort}",
                    ["secret"] = settings.ApiSecret,
                    ["default_mode"] = settings.Mode
                }
            }
        };

        return config;
    }

    private static Dictionary<string, object> BuildDns(
        AppSettings settings,
        string proxyTarget,
        VpnRoutingPolicy? vpnPolicy = null,
        string? vpnTargetOutbound = null)
    {
        var remoteDetour = settings.Mode == "direct" ? "direct" : proxyTarget;
        var dns = new Dictionary<string, object>
        {
            ["servers"] = new List<Dictionary<string, object>>
            {
                new()
                {
                    ["tag"] = "dns-remote",
                    ["address"] = "https://1.1.1.1/dns-query",
                    ["address_resolver"] = "dns-local",
                    ["detour"] = remoteDetour
                },
                new()
                {
                    ["tag"] = "dns-local",
                    ["address"] = "223.5.5.5",
                    ["detour"] = "direct"
                }
            },
            ["rules"] = new List<Dictionary<string, object>>
            {
                new()
                {
                    ["outbound"] = new[] { "any" },
                    ["server"] = "dns-local"
                }
            },
            ["final"] = settings.Mode == "direct" ? "dns-local" : "dns-remote",
            ["strategy"] = "ipv4_only"
        };

        if (vpnPolicy is not null && !string.IsNullOrWhiteSpace(vpnTargetOutbound))
        {
            VpnRoutingService.ApplySingBoxDnsCoexistence(dns, vpnPolicy, vpnTargetOutbound);
        }

        return dns;
    }

    internal static List<Dictionary<string, object>> BuildInbounds(AppSettings settings, VpnRoutingPolicy? vpnPolicy = null)
    {
        var listen = settings.AllowLan ? "0.0.0.0" : "127.0.0.1";
        var inbounds = new List<Dictionary<string, object>>();

        AddInbound(inbounds, "mixed", "mixed-in", listen, settings.MixedPort);
        AddInbound(inbounds, "http", "http-in", listen, settings.HttpPort);
        AddInbound(inbounds, "socks", "socks-in", listen, settings.SocksPort);

        if (settings.TunEnabled)
        {
            var tun = new Dictionary<string, object>
            {
                ["type"] = "tun",
                ["tag"] = "tun-in",
                ["address"] = new[] { "172.19.0.1/30" },
                ["auto_route"] = true,
                ["strict_route"] = true,
                ["stack"] = "system"
            };

            if (vpnPolicy is { UsesOsAdapter: true })
            {
                var excludes = VpnRoutingService.BuildOsTunnelExcludeCidrs(vpnPolicy);
                if (excludes.Count > 0)
                {
                    tun["route_exclude_address"] = excludes.ToArray();
                }
            }

            inbounds.Add(tun);
        }

        if (inbounds.Count == 0)
        {
            AddInbound(inbounds, "mixed", "mixed-in", listen, 7890);
        }

        return inbounds;
    }

    private Dictionary<string, object> BuildRoute(
        AppSettings settings,
        string proxyTarget,
        VpnRoutingPolicy? vpnPolicy = null,
        string? vpnTargetOutbound = null)
    {
        var baseRules = new List<Dictionary<string, object>>
        {
            new() { ["action"] = "sniff" }
        };

        if (settings.TunEnabled)
        {
            baseRules.Add(new Dictionary<string, object>
            {
                ["protocol"] = "dns",
                ["action"] = "hijack-dns"
            });
        }

        if (vpnPolicy is not null && !string.IsNullOrWhiteSpace(vpnTargetOutbound))
        {
            baseRules.AddRange(VpnRoutingService.BuildSingBoxLeadingRouteRules(vpnPolicy, vpnTargetOutbound));
        }

        if (settings.Mode is "global" or "direct")
        {
            return new Dictionary<string, object>
            {
                ["auto_detect_interface"] = true,
                ["rules"] = baseRules,
                ["final"] = settings.Mode == "global" ? proxyTarget : "direct"
            };
        }

        var rules = new List<Dictionary<string, object>>(baseRules);
        AddBlockedSiteRules(rules, settings.BlockedSites);
        var defaultRules = _defaultRulesService.Rules;
        var customRules = _rulesStore.LoadRules();
        var (subscriptionRules, _) = _subscriptionService.LoadRoutingRules(settings.SubscriptionRulesProfileId);
        var finalOutbound = proxyTarget;
        var mainlandDomains = new Dictionary<string, object>();
        foreach (var group in defaultRules.Where(rule => rule.StartsWith("DOMAIN", StringComparison.Ordinal))
                     .Select(rule => rule.Split(','))
                     .Where(parts => parts.Length >= 2)
                     .GroupBy(parts => parts[0].ToLowerInvariant().Replace('-', '_')))
        {
            mainlandDomains[group.Key] = group.Select(parts => parts[1]).ToArray();
        }

        var mainlandIps = defaultRules.Where(rule => rule.StartsWith("IP-CIDR", StringComparison.Ordinal))
            .Select(rule => rule.Split(','))
            .Where(parts => parts.Length >= 2)
            .Select(parts => parts[1])
            .ToArray();

        void AddRules(IEnumerable<string> source)
        {
            foreach (var rule in source)
            {
                var parts = RoutingDefaults.SplitRule(rule);
                if (parts.Count >= 2 && RoutingDefaults.IsMatch(rule))
                {
                    var mapped = MapPolicy(parts[1].Trim(), proxyTarget);
                    finalOutbound = mapped == "block" ? "direct" : mapped;
                    continue;
                }

                if (parts.Count >= 3 && parts[1].Trim().Equals("CN", StringComparison.OrdinalIgnoreCase))
                {
                    var outbound = MapPolicy(parts[2].Trim(), proxyTarget);
                    switch (parts[0].Trim().ToUpperInvariant())
                    {
                        case "GEOIP":
                            AddIpCidrRule(rules, mainlandIps, outbound);
                            continue;
                        case "GEOSITE":
                            AddDomainMapRule(rules, mainlandDomains, outbound);
                            continue;
                    }
                }

                if (TryConvertClashRule(rule, proxyTarget, out var converted))
                {
                    rules.Add(converted);
                }
            }
        }

        var orderedRules = RoutingDefaults.ComposeRules(customRules, Array.Empty<string>(), subscriptionRules, proxyTarget).ToList();
        AddRules(orderedRules.Take(orderedRules.Count - 1));
        AddDomainSuffixRule(rules, DefaultBlockDomainSuffixes, "block");
        AddDomainMapRule(rules, mainlandDomains, "direct");
        AddIpCidrRule(rules, mainlandIps, "direct");
        AddRules(orderedRules.TakeLast(1));

        return new Dictionary<string, object>
        {
            ["auto_detect_interface"] = true,
            ["rules"] = rules,
            ["final"] = finalOutbound
        };
    }

    internal static bool TryBuildOutbound(
        Dictionary<string, object> proxy,
        HashSet<string> usedTags,
        out Dictionary<string, object> outbound)
    {
        outbound = new Dictionary<string, object>();
        var nodeType = NormalizeProxyType(GetString(proxy, "type"));
        if (nodeType is not "vmess"
            and not "vless"
            and not "trojan"
            and not "shadowsocks"
            and not "hysteria"
            and not "hysteria2"
            and not "tuic"
            and not "anytls"
            and not "http"
            and not "socks")
        {
            return false;
        }

        var server = GetString(proxy, "server");
        var port = GetInt(proxy, "port");
        if (string.IsNullOrWhiteSpace(server) || !IsValidPort(port))
        {
            return false;
        }

        var tag = UniqueTag(DefaultIfBlank(GetString(proxy, "name"), server), usedTags);
        outbound = new Dictionary<string, object>
        {
            ["type"] = nodeType,
            ["tag"] = tag,
            ["server"] = server,
            ["server_port"] = port
        };

        switch (nodeType)
        {
            case "vmess":
                var vmessUuid = GetString(proxy, "uuid", "id");
                if (string.IsNullOrWhiteSpace(vmessUuid))
                {
                    return false;
                }

                outbound["uuid"] = vmessUuid;
                outbound["security"] = DefaultIfBlank(GetString(proxy, "cipher", "security"), "auto");
                outbound["alter_id"] = GetInt(proxy, "alterId", "alter-id", "alter_id");
                break;

            case "vless":
                var vlessUuid = GetString(proxy, "uuid", "id");
                if (string.IsNullOrWhiteSpace(vlessUuid))
                {
                    return false;
                }

                outbound["uuid"] = vlessUuid;
                AddIfNotBlank(outbound, "flow", GetString(proxy, "flow"));
                break;

            case "trojan":
                var trojanPassword = GetString(proxy, "password");
                if (string.IsNullOrWhiteSpace(trojanPassword))
                {
                    return false;
                }

                outbound["password"] = trojanPassword;
                break;

            case "shadowsocks":
                var method = GetString(proxy, "method", "cipher");
                var password = GetString(proxy, "password");
                if (string.IsNullOrWhiteSpace(method) || string.IsNullOrWhiteSpace(password))
                {
                    return false;
                }

                outbound["method"] = method;
                outbound["password"] = password;
                ApplyShadowsocksPlugin(outbound, proxy);
                break;

            case "hysteria":
                var hysteriaAuth = GetString(proxy, "auth-str", "auth_str", "auth");
                if (string.IsNullOrWhiteSpace(hysteriaAuth))
                {
                    return false;
                }

                outbound["auth_str"] = hysteriaAuth;
                AddPositiveInt(outbound, "up_mbps", proxy, "up", "upmbps", "up_mbps");
                AddPositiveInt(outbound, "down_mbps", proxy, "down", "downmbps", "down_mbps");
                AddIfNotBlank(outbound, "obfs", GetString(proxy, "obfs"));
                break;

            case "hysteria2":
                var hysteria2Password = GetString(proxy, "password");
                if (string.IsNullOrWhiteSpace(hysteria2Password))
                {
                    return false;
                }

                outbound["password"] = hysteria2Password;
                AddPositiveInt(outbound, "up_mbps", proxy, "up", "upmbps", "up_mbps");
                AddPositiveInt(outbound, "down_mbps", proxy, "down", "downmbps", "down_mbps");

                var obfsPassword = GetString(proxy, "obfs-password", "obfs_password");
                if (!string.IsNullOrWhiteSpace(obfsPassword))
                {
                    outbound["obfs"] = new Dictionary<string, object>
                    {
                        ["type"] = DefaultIfBlank(GetString(proxy, "obfs"), "salamander"),
                        ["password"] = obfsPassword
                    };
                }
                break;

            case "tuic":
                var tuicUuid = GetString(proxy, "uuid", "username");
                var tuicPassword = GetString(proxy, "password");
                if (string.IsNullOrWhiteSpace(tuicUuid) || string.IsNullOrWhiteSpace(tuicPassword))
                {
                    return false;
                }

                outbound["uuid"] = tuicUuid;
                outbound["password"] = tuicPassword;
                AddIfNotBlank(outbound, "congestion_control", GetString(proxy, "congestion-controller", "congestion_control"));
                AddIfNotBlank(outbound, "udp_relay_mode", GetString(proxy, "udp-relay-mode", "udp_relay_mode"));
                if (GetBool(proxy, "reduce-rtt", "reduce_rtt", "zero_rtt_handshake"))
                {
                    outbound["zero_rtt_handshake"] = true;
                }
                break;

            case "anytls":
                var anyTlsPassword = GetString(proxy, "password");
                if (string.IsNullOrWhiteSpace(anyTlsPassword))
                {
                    return false;
                }

                outbound["password"] = anyTlsPassword;
                break;

            case "http":
            case "socks":
                AddIfNotBlank(outbound, "username", GetString(proxy, "username", "user"));
                AddIfNotBlank(outbound, "password", GetString(proxy, "password", "pass"));
                break;
        }

        var tls = BuildTls(proxy, nodeType);
        if (tls is not null)
        {
            outbound["tls"] = tls;
        }

        var transport = BuildTransport(proxy);
        if (transport is not null)
        {
            outbound["transport"] = transport;
        }

        return true;
    }

    private static void ApplyShadowsocksPlugin(Dictionary<string, object> outbound, Dictionary<string, object> proxy)
    {
        var plugin = GetString(proxy, "plugin").Trim();
        if (string.IsNullOrWhiteSpace(plugin))
        {
            return;
        }

        var normalized = plugin.Equals("obfs", StringComparison.OrdinalIgnoreCase) ? "obfs-local" : plugin;
        outbound["plugin"] = normalized;

        var pluginOpts = GetMap(proxy, "plugin-opts", "plugin_opts");
        if (pluginOpts.Count > 0)
        {
            var pairs = new List<string>();
            foreach (var entry in pluginOpts)
            {
                var key = entry.Key.Equals("mode", StringComparison.OrdinalIgnoreCase) && normalized == "obfs-local"
                    ? "obfs"
                    : entry.Key.Equals("host", StringComparison.OrdinalIgnoreCase) && normalized == "obfs-local"
                        ? "obfs-host"
                        : entry.Key;
                var value = entry.Value?.ToString() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(value))
                {
                    pairs.Add($"{key}={value}");
                }
            }

            if (pairs.Count > 0)
            {
                outbound["plugin_opts"] = string.Join(";", pairs);
            }
        }
        else
        {
            AddIfNotBlank(outbound, "plugin_opts", GetString(proxy, "plugin_opts", "plugin-opts"));
        }
    }

    private static Dictionary<string, object>? BuildTls(Dictionary<string, object> proxy, string nodeType)
    {
        var security = GetString(proxy, "security").Trim().ToLowerInvariant();
        var sni = GetString(proxy, "sni", "servername", "server_name", "peer");
        var realityOptions = GetMap(proxy, "reality-opts", "reality_opts", "reality");
        var realityPublicKey = DefaultIfBlank(
            GetString(realityOptions, "public-key", "public_key", "pbk"),
            GetString(proxy, "public-key", "public_key", "pbk"));
        var realityShortId = DefaultIfBlank(
            GetString(realityOptions, "short-id", "short_id", "sid"),
            GetString(proxy, "short-id", "short_id", "sid"));
        var isReality = security == "reality" || !string.IsNullOrWhiteSpace(realityPublicKey);

        var tlsEnabled = GetBool(proxy, "tls")
                         || nodeType == "trojan"
                         || nodeType is "hysteria" or "hysteria2" or "tuic" or "anytls"
                         || security is "tls" or "reality"
                         || isReality
                         || !string.IsNullOrWhiteSpace(sni)
                         || GetBool(proxy, "skip-cert-verify", "allowInsecure");

        if (!tlsEnabled)
        {
            return null;
        }

        var tls = new Dictionary<string, object>
        {
            ["enabled"] = true
        };
        AddIfNotBlank(tls, "server_name", sni);

        if (GetBool(proxy, "skip-cert-verify", "allowInsecure"))
        {
            tls["insecure"] = true;
        }

        var alpn = GetStringList(proxy, "alpn");
        if (alpn.Count > 0)
        {
            tls["alpn"] = alpn;
        }

        var fingerprint = GetString(proxy, "client-fingerprint", "client_fingerprint", "fp");
        if (!string.IsNullOrWhiteSpace(fingerprint))
        {
            tls["utls"] = new Dictionary<string, object>
            {
                ["enabled"] = true,
                ["fingerprint"] = fingerprint
            };
        }
        else if (isReality)
        {
            tls["utls"] = new Dictionary<string, object>
            {
                ["enabled"] = true,
                ["fingerprint"] = "chrome"
            };
        }

        if (isReality)
        {
            var reality = new Dictionary<string, object>
            {
                ["enabled"] = true
            };

            AddIfNotBlank(reality, "public_key", realityPublicKey);
            AddIfNotBlank(reality, "short_id", realityShortId);

            tls["reality"] = reality;
        }

        return tls;
    }

    private static Dictionary<string, object>? BuildTransport(Dictionary<string, object> proxy)
    {
        var network = DefaultIfBlank(GetString(proxy, "network", "net"), "tcp").Trim().ToLowerInvariant();
        if (network is "" or "tcp")
        {
            return null;
        }

        if (network == "ws")
        {
            var wsOptions = GetMap(proxy, "ws-opts", "ws_opts");
            var headers = GetMap(wsOptions, "headers");
            var transport = new Dictionary<string, object>
            {
                ["type"] = "ws"
            };

            var path = DefaultIfBlank(GetString(wsOptions, "path"), GetString(proxy, "path"));
            AddIfNotBlank(transport, "path", path);

            var host = DefaultIfBlank(GetString(headers, "Host", "host"), GetString(proxy, "host"));
            if (!string.IsNullOrWhiteSpace(host))
            {
                transport["headers"] = new Dictionary<string, object>
                {
                    ["Host"] = host
                };
            }

            return transport;
        }

        if (network == "grpc")
        {
            var grpcOptions = GetMap(proxy, "grpc-opts", "grpc_opts");
            var transport = new Dictionary<string, object>
            {
                ["type"] = "grpc"
            };
            var serviceName = DefaultIfBlank(
                GetString(grpcOptions, "grpc-service-name", "serviceName", "service_name"),
                GetString(proxy, "grpc-service-name", "serviceName", "service_name"));
            AddIfNotBlank(transport, "service_name", serviceName);
            return transport;
        }

        if (network is "h2" or "http")
        {
            var h2Options = GetMap(proxy, "h2-opts", "h2_opts", "http-opts", "http_opts");
            var transport = new Dictionary<string, object>
            {
                ["type"] = "http"
            };

            var path = DefaultIfBlank(GetString(h2Options, "path"), GetString(proxy, "path"));
            AddIfNotBlank(transport, "path", path);

            var hosts = GetStringList(h2Options, "host");
            if (hosts.Count == 0)
            {
                hosts = GetStringList(proxy, "host");
            }

            if (hosts.Count > 0)
            {
                transport["host"] = hosts;
            }

            return transport;
        }

        if (network == "httpupgrade")
        {
            var upgradeOptions = GetMap(proxy, "ws-opts", "ws_opts", "httpupgrade-opts", "httpupgrade_opts");
            var transport = new Dictionary<string, object>
            {
                ["type"] = "httpupgrade"
            };

            var path = DefaultIfBlank(GetString(upgradeOptions, "path"), GetString(proxy, "path"));
            AddIfNotBlank(transport, "path", path);

            var host = DefaultIfBlank(GetString(upgradeOptions, "host"), GetString(proxy, "host"));
            AddIfNotBlank(transport, "host", host);
            return transport;
        }

        return new Dictionary<string, object>
        {
            ["type"] = network
        };
    }

    private static bool TryConvertClashRule(string rule, string finalOutbound, out Dictionary<string, object> converted)
    {
        converted = new Dictionary<string, object>();
        if (string.IsNullOrWhiteSpace(rule))
        {
            return false;
        }

        var parts = rule.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
        {
            return false;
        }

        var kind = parts[0].Trim().ToUpperInvariant();
        if (kind == "MATCH")
        {
            return false;
        }

        const int policyIndex = 2;
        if (policyIndex >= parts.Length)
        {
            return false;
        }

        var value = parts[1].Trim();
        var outbound = MapPolicy(parts[policyIndex].Trim(), finalOutbound);
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        ApplyRuleTarget(converted, outbound);
        switch (kind)
        {
            case "DOMAIN":
                converted["domain"] = new[] { value };
                return true;
            case "DOMAIN-SUFFIX":
                converted["domain_suffix"] = new[] { value };
                return true;
            case "DOMAIN-KEYWORD":
                converted["domain_keyword"] = new[] { value };
                return true;
            case "DOMAIN-REGEX":
                converted["domain_regex"] = new[] { value };
                return true;
            case "IP-CIDR":
            case "IP-CIDR6":
                converted["ip_cidr"] = new[] { value };
                return true;
            default:
                return false;
        }
    }

    private static void AddBlockedSiteRules(List<Dictionary<string, object>> rules, string? blockedSites)
    {
        if (string.IsNullOrWhiteSpace(blockedSites))
        {
            return;
        }

        foreach (var rawLine in blockedSites.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
            {
                continue;
            }

            if (line.Contains(',') && TryConvertClashRule(line, "block", out var converted))
            {
                ApplyRuleTarget(converted, "block");
                rules.Add(converted);
                continue;
            }

            var host = ExtractHost(line);
            if (string.IsNullOrWhiteSpace(host))
            {
                continue;
            }

            if (TryFormatIpCidr(host, out var cidr))
            {
                rules.Add(new Dictionary<string, object>
                {
                    ["ip_cidr"] = new[] { cidr },
                    ["action"] = "reject"
                });
            }
            else
            {
                rules.Add(new Dictionary<string, object>
                {
                    ["domain_suffix"] = new[] { host },
                    ["action"] = "reject"
                });
            }
        }
    }

    private static void AddDomainMapRule(
        List<Dictionary<string, object>> rules,
        Dictionary<string, object> domainMap,
        string outbound)
    {
        if (domainMap.Count == 0)
        {
            return;
        }

        var rule = new Dictionary<string, object>(domainMap);
        ApplyRuleTarget(rule, outbound);
        rules.Add(rule);
    }

    private static void AddDomainSuffixRule(List<Dictionary<string, object>> rules, IReadOnlyCollection<string> domains, string outbound)
    {
        if (domains.Count == 0)
        {
            return;
        }

        var rule = new Dictionary<string, object>
        {
            ["domain_suffix"] = domains
        };
        ApplyRuleTarget(rule, outbound);
        rules.Add(rule);
    }

    private static void AddIpCidrRule(List<Dictionary<string, object>> rules, IReadOnlyCollection<string> cidrs, string outbound)
    {
        if (cidrs.Count == 0)
        {
            return;
        }

        var rule = new Dictionary<string, object>
        {
            ["ip_cidr"] = cidrs
        };
        ApplyRuleTarget(rule, outbound);
        rules.Add(rule);
    }

    private static void ApplyRuleTarget(Dictionary<string, object> rule, string target)
    {
        if (string.Equals(target, "block", StringComparison.OrdinalIgnoreCase))
        {
            rule.Remove("outbound");
            rule["action"] = "reject";
        }
        else
        {
            rule.Remove("action");
            rule["outbound"] = target;
        }
    }

    private static void AddInbound(List<Dictionary<string, object>> inbounds, string type, string tag, string listen, int port)
    {
        if (!IsValidPort(port))
        {
            return;
        }

        inbounds.Add(new Dictionary<string, object>
        {
            ["type"] = type,
            ["tag"] = tag,
            ["listen"] = listen,
            ["listen_port"] = port
        });
    }

    private static string NormalizeProxyType(string value)
    {
        return value.Trim().ToLowerInvariant() switch
        {
            "ss" => "shadowsocks",
            "shadowsocks" => "shadowsocks",
            "vmess" => "vmess",
            "vless" => "vless",
            "trojan" => "trojan",
            "hysteria" => "hysteria",
            "hysteria2" => "hysteria2",
            "tuic" => "tuic",
            "anytls" => "anytls",
            "http" => "http",
            "https" => "http",
            "socks" => "socks",
            "socks5" => "socks",
            _ => string.Empty
        };
    }

    private static string NormalizeSingBoxLogLevel(string value)
    {
        return string.IsNullOrWhiteSpace(value)
            ? "info"
            : value.Trim().ToLowerInvariant() switch
            {
                "warning" => "warn",
                "silent" => "panic",
                "debug" => "debug",
                "error" => "error",
                _ => "info"
            };
    }

    private static string MapPolicy(string policy, string finalOutbound)
    {
        if (policy.Equals("DIRECT", StringComparison.OrdinalIgnoreCase))
        {
            return "direct";
        }

        if (policy.Equals("REJECT", StringComparison.OrdinalIgnoreCase)
            || policy.Equals("REJECT-DROP", StringComparison.OrdinalIgnoreCase))
        {
            return "block";
        }

        return finalOutbound;
    }

    private static string UniqueTag(string name, HashSet<string> usedTags)
    {
        var baseName = DefaultIfBlank(name, "proxy");
        if (usedTags.Add(baseName))
        {
            return baseName;
        }

        var suffix = 2;
        while (true)
        {
            var candidate = $"{baseName} ({suffix})";
            if (usedTags.Add(candidate))
            {
                return candidate;
            }

            suffix++;
        }
    }

    private static IReadOnlyDictionary<string, object> GetMap(Dictionary<string, object> map, params string[] keys)
    {
        return GetMap((IReadOnlyDictionary<string, object>)map, keys);
    }

    private static IReadOnlyDictionary<string, object> GetMap(IReadOnlyDictionary<string, object> map, params string[] keys)
    {
        var value = GetValue(map, keys);
        return value switch
        {
            IReadOnlyDictionary<string, object> stringMap => stringMap,
            IDictionary<string, object> stringMap => new Dictionary<string, object>(stringMap, StringComparer.OrdinalIgnoreCase),
            IDictionary<object, object> objectMap => objectMap
                .Where(pair => pair.Key is not null)
                .ToDictionary(pair => pair.Key.ToString() ?? string.Empty, pair => pair.Value ?? string.Empty, StringComparer.OrdinalIgnoreCase),
            _ => new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
        };
    }

    private static string GetString(IReadOnlyDictionary<string, object> map, params string[] keys)
    {
        var value = GetValue(map, keys);
        return value?.ToString() ?? string.Empty;
    }

    private static int GetInt(IReadOnlyDictionary<string, object> map, params string[] keys)
    {
        var value = GetValue(map, keys);
        return value switch
        {
            int intValue => intValue,
            long longValue => longValue is >= int.MinValue and <= int.MaxValue ? (int)longValue : 0,
            double doubleValue => (int)doubleValue,
            _ => int.TryParse(value?.ToString(), out var parsed) ? parsed : 0
        };
    }

    private static IReadOnlyList<string> GetStringList(IReadOnlyDictionary<string, object> map, params string[] keys)
    {
        var value = GetValue(map, keys);
        switch (value)
        {
            case IEnumerable<string> strings:
                return strings
                    .Where(item => !string.IsNullOrWhiteSpace(item))
                    .Select(item => item.Trim())
                    .ToList();
            case IEnumerable<object> objects:
                return objects
                    .Select(item => item?.ToString() ?? string.Empty)
                    .Where(item => !string.IsNullOrWhiteSpace(item))
                    .Select(item => item.Trim())
                    .ToList();
            default:
                var text = value?.ToString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(text))
                {
                    return Array.Empty<string>();
                }

                return text
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(item => !string.IsNullOrWhiteSpace(item))
                    .ToList();
        }
    }

    private static bool GetBool(IReadOnlyDictionary<string, object> map, params string[] keys)
    {
        var value = GetValue(map, keys);
        return value switch
        {
            bool boolValue => boolValue,
            int intValue => intValue != 0,
            long longValue => longValue != 0,
            _ => IsTrue(value?.ToString())
        };
    }

    private static object? GetValue(IReadOnlyDictionary<string, object> map, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (map.TryGetValue(key, out var value))
            {
                return value;
            }

            foreach (var pair in map)
            {
                if (pair.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
                {
                    return pair.Value;
                }
            }
        }

        return null;
    }

    private static void AddIfNotBlank(Dictionary<string, object> target, string key, string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            target[key] = value;
        }
    }

    private static void AddPositiveInt(
        Dictionary<string, object> target,
        string key,
        IReadOnlyDictionary<string, object> source,
        params string[] sourceKeys)
    {
        var value = GetInt(source, sourceKeys);
        if (value > 0)
        {
            target[key] = value;
        }
    }

    private static string DefaultIfBlank(string value, string fallback)
    {
        return string.IsNullOrWhiteSpace(value) ? fallback : value;
    }

    private static bool IsValidPort(int port)
    {
        return port is >= 1 and <= 65535;
    }

    private static bool IsTrue(string? value)
    {
        return value is not null
               && (value.Equals("1", StringComparison.OrdinalIgnoreCase)
                   || value.Equals("true", StringComparison.OrdinalIgnoreCase)
                   || value.Equals("yes", StringComparison.OrdinalIgnoreCase));
    }

    private static string ExtractHost(string input)
    {
        var trimmed = input.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            return uri.Host;
        }

        if (Uri.TryCreate("http://" + trimmed, UriKind.Absolute, out var guess) && !string.IsNullOrWhiteSpace(guess.Host))
        {
            return guess.Host;
        }

        return trimmed.TrimStart('*', '.');
    }

    private static bool TryFormatIpCidr(string value, out string cidr)
    {
        cidr = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (trimmed.Contains('/'))
        {
            var parts = trimmed.Split('/', 2);
            if (IPAddress.TryParse(parts[0], out _) && int.TryParse(parts[1], out var prefix))
            {
                cidr = $"{parts[0]}/{prefix}";
                return true;
            }
        }

        if (IPAddress.TryParse(trimmed, out var address))
        {
            cidr = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                ? $"{trimmed}/32"
                : $"{trimmed}/128";
            return true;
        }

        return false;
    }
}
