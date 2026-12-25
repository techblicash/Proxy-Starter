using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ProxyStarter.App.Models;

namespace ProxyStarter.App.Services;

/// <summary>
/// Pure, unit-testable helper that translates a <see cref="VpnProfile"/> into
/// split-tunnel rules, Mihomo/sing-box outbounds, DNS policies, Windows System Proxy bypass entries,
/// Windows RAS PowerShell scripts, OpenConnect/OpenVPN arguments, and WireGuard .conf imports.
/// </summary>
public static class VpnRoutingService
{
    public const string MihomoVpnOutboundName = "VPN";
    public const string SingBoxVpnOutboundTag = "vpn";
    public const string SingBoxVpnDirectTag = "vpn-direct";
    public const string SingBoxVpnDnsTag = "dns-vpn";

    public static VpnRoutingPolicy BuildPolicy(
        VpnProfile profile,
        string? detectedAdapterName = null,
        IReadOnlyList<string>? resolvedGatewayIps = null,
        IReadOnlyList<string>? pushedDnsServers = null)
    {
        var gatewayHost = ExtractGatewayHost(profile);
        var isGatewayIp = IPAddress.TryParse(gatewayHost, out _);

        var exactDomains = new List<string>();
        var domainSuffixes = new List<string>();
        var domainKeywords = new List<string>();
        var ipCidrsV4 = new List<string>();
        var ipCidrsV6 = new List<string>();

        var seenExact = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenSuffix = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenKeyword = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenV4 = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenV6 = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var token in SplitTokens(profile.RouteDomains))
        {
            if (token.StartsWith("keyword:", StringComparison.OrdinalIgnoreCase))
            {
                var kw = token["keyword:".Length..].Trim();
                if (!string.IsNullOrWhiteSpace(kw) && seenKeyword.Add(kw))
                {
                    domainKeywords.Add(kw);
                }

                continue;
            }

            if (token.StartsWith("full:", StringComparison.OrdinalIgnoreCase))
            {
                var exact = NormalizeHost(token["full:".Length..]);
                if (!string.IsNullOrWhiteSpace(exact) && seenExact.Add(exact))
                {
                    exactDomains.Add(exact);
                }

                continue;
            }

            if (token.StartsWith("*.", StringComparison.Ordinal) || token.StartsWith(".", StringComparison.Ordinal))
            {
                var suffix = NormalizeHost(token.TrimStart('*', '.'));
                if (!string.IsNullOrWhiteSpace(suffix) && seenSuffix.Add(suffix))
                {
                    domainSuffixes.Add(suffix);
                }

                continue;
            }

            if (TryNormalizeCidr(token, out var cidr, out var isV6))
            {
                if (isV6)
                {
                    if (seenV6.Add(cidr))
                    {
                        ipCidrsV6.Add(cidr);
                    }
                }
                else if (seenV4.Add(cidr))
                {
                    ipCidrsV4.Add(cidr);
                }

                continue;
            }

            var host = NormalizeHost(token);
            if (!string.IsNullOrWhiteSpace(host) && seenSuffix.Add(host))
            {
                domainSuffixes.Add(host);
            }
        }

        foreach (var token in SplitTokens(profile.RouteCidrs))
        {
            if (TryNormalizeCidr(token, out var cidr, out var isV6))
            {
                if (isV6)
                {
                    if (seenV6.Add(cidr))
                    {
                        ipCidrsV6.Add(cidr);
                    }
                }
                else if (seenV4.Add(cidr))
                {
                    ipCidrsV4.Add(cidr);
                }
            }
        }

        var normalizedPushedDns = (pushedDnsServers ?? Array.Empty<string>())
            .Where(server => !string.IsNullOrWhiteSpace(server)
                && IPAddress.TryParse(server.Trim(), out var parsedDns)
                && !IPAddress.Any.Equals(parsedDns)
                && !IPAddress.IPv6Any.Equals(parsedDns))
            .Select(server => IPAddress.Parse(server.Trim()).ToString())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var dnsServers = SplitTokens(profile.DnsServers)
            .Where(server => !string.IsNullOrWhiteSpace(server))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (dnsServers.Count == 0 && normalizedPushedDns.Count > 0)
        {
            dnsServers.AddRange(normalizedPushedDns);
        }

        var effectiveAdapter = !string.IsNullOrWhiteSpace(detectedAdapterName)
            ? detectedAdapterName.Trim()
            : profile.AdapterName.Trim();

        var normalizedGatewayIps = (resolvedGatewayIps ?? Array.Empty<string>())
            .Where(ip => !string.IsNullOrWhiteSpace(ip) && IPAddress.TryParse(ip.Trim(), out _))
            .Select(ip => IPAddress.Parse(ip.Trim()).ToString())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new VpnRoutingPolicy
        {
            Profile = profile.Clone(),
            EffectiveAdapterName = effectiveAdapter,
            GatewayHost = gatewayHost,
            IsGatewayIp = isGatewayIp,
            ExactDomains = exactDomains,
            DomainSuffixes = domainSuffixes,
            DomainKeywords = domainKeywords,
            IpCidrsV4 = ipCidrsV4,
            IpCidrsV6 = ipCidrsV6,
            DnsServers = dnsServers,
            ResolvedGatewayIps = normalizedGatewayIps,
            PushedDnsServers = normalizedPushedDns
        };
    }

    public static List<string> BuildMihomoLeadingRules(VpnRoutingPolicy policy)
    {
        var rules = new List<string>();

        // 1. Always bypass the VPN gateway itself (domain and resolved IPs) so the tunnel never loops through the proxy.
        if (!string.IsNullOrWhiteSpace(policy.GatewayHost))
        {
            if (policy.IsGatewayIp && IPAddress.TryParse(policy.GatewayHost, out var ip))
            {
                var isV6 = ip.AddressFamily == AddressFamily.InterNetworkV6;
                rules.Add(isV6
                    ? $"IP-CIDR6,{ip}/128,DIRECT,no-resolve"
                    : $"IP-CIDR,{ip}/32,DIRECT,no-resolve");
            }
            else
            {
                rules.Add($"DOMAIN,{policy.GatewayHost},DIRECT");
            }
        }

        foreach (var gwIpRaw in policy.ResolvedGatewayIps)
        {
            if (IPAddress.TryParse(gwIpRaw, out var gwIp))
            {
                var rule = gwIp.AddressFamily == AddressFamily.InterNetworkV6
                    ? $"IP-CIDR6,{gwIp}/128,DIRECT,no-resolve"
                    : $"IP-CIDR,{gwIp}/32,DIRECT,no-resolve";
                if (!rules.Contains(rule, StringComparer.OrdinalIgnoreCase))
                {
                    rules.Add(rule);
                }
            }
        }

        // 2. Route configured intranet domains & CIDRs through the VPN outbound (WireGuard or VPN-interface-bound direct),
        //    falling back to DIRECT only before the OS VPN adapter name has been detected.
        var target = policy.HasCoreVpnOutbound ? MihomoVpnOutboundName : "DIRECT";

        foreach (var domain in policy.ExactDomains)
        {
            rules.Add($"DOMAIN,{domain},{target}");
        }

        foreach (var suffix in policy.DomainSuffixes)
        {
            rules.Add($"DOMAIN-SUFFIX,{suffix},{target}");
        }

        foreach (var keyword in policy.DomainKeywords)
        {
            rules.Add($"DOMAIN-KEYWORD,{keyword},{target}");
        }

        foreach (var cidr in policy.IpCidrsV4)
        {
            rules.Add($"IP-CIDR,{cidr},{target},no-resolve");
        }

        foreach (var cidr6 in policy.IpCidrsV6)
        {
            rules.Add($"IP-CIDR6,{cidr6},{target},no-resolve");
        }

        return rules;
    }

    public static bool TryBuildMihomoWireGuardProxy(VpnRoutingPolicy policy, out Dictionary<string, object> proxy)
    {
        proxy = new Dictionary<string, object>();
        if (!policy.UsesCoreWireGuardOutbound)
        {
            return false;
        }

        var profile = policy.Profile;
        var privateKey = profile.GetWireGuardPrivateKey().Trim();
        var peerPublicKey = profile.WireGuardPeerPublicKey.Trim();
        var server = policy.GatewayHost;
        var port = profile.Port > 0 ? profile.Port : VpnProtocols.GetDefaultPort(VpnProtocolType.WireGuard);

        if (string.IsNullOrWhiteSpace(server)
            || string.IsNullOrWhiteSpace(privateKey)
            || string.IsNullOrWhiteSpace(peerPublicKey))
        {
            return false;
        }

        var (ipv4, ipv6) = ParseWireGuardLocalIps(profile.WireGuardLocalAddress);
        if (string.IsNullOrWhiteSpace(ipv4) && string.IsNullOrWhiteSpace(ipv6))
        {
            ipv4 = "10.66.0.2";
        }

        proxy = new Dictionary<string, object>
        {
            ["name"] = MihomoVpnOutboundName,
            ["type"] = "wireguard",
            ["server"] = server,
            ["port"] = port,
            ["private-key"] = privateKey,
            ["public-key"] = peerPublicKey,
            ["udp"] = true
        };

        if (!string.IsNullOrWhiteSpace(ipv4))
        {
            proxy["ip"] = ipv4;
        }

        if (!string.IsNullOrWhiteSpace(ipv6))
        {
            proxy["ipv6"] = ipv6;
        }

        var psk = profile.GetWireGuardPsk().Trim();
        if (!string.IsNullOrWhiteSpace(psk))
        {
            proxy["pre-shared-key"] = psk;
        }

        if (profile.WireGuardMtu is >= 576 and <= 9000)
        {
            proxy["mtu"] = profile.WireGuardMtu;
        }

        var reserved = ParseWireGuardReserved(profile.WireGuardReserved);
        if (reserved is not null)
        {
            proxy["reserved"] = reserved;
        }

        return true;
    }

    public static bool TryBuildMihomoVpnDirectProxy(VpnRoutingPolicy policy, out Dictionary<string, object> proxy)
    {
        proxy = new Dictionary<string, object>();
        if (!policy.UsesOsAdapter || string.IsNullOrWhiteSpace(policy.EffectiveAdapterName))
        {
            return false;
        }

        proxy = new Dictionary<string, object>
        {
            ["name"] = MihomoVpnOutboundName,
            ["type"] = "direct",
            ["udp"] = true,
            ["ip-version"] = "ipv4",
            ["interface-name"] = policy.EffectiveAdapterName
        };
        return true;
    }

    public static Dictionary<string, object> BuildMihomoSnifferConfig(VpnRoutingPolicy policy)
    {
        var skipDomains = new List<string>
        {
            "Mijia Cloud",
            "+.push.apple.com"
        };

        if (!string.IsNullOrWhiteSpace(policy.GatewayHost) && !policy.IsGatewayIp)
        {
            skipDomains.Add(policy.GatewayHost);
        }

        return new Dictionary<string, object>
        {
            ["enable"] = true,
            ["parse-pure-ip"] = true,
            ["override-destination"] = true,
            ["sniff"] = new Dictionary<string, object>
            {
                ["HTTP"] = new Dictionary<string, object>
                {
                    ["ports"] = new[] { "80", "8080-8880" },
                    ["override-destination"] = true
                },
                ["TLS"] = new Dictionary<string, object>
                {
                    ["ports"] = new[] { "443", "8443" }
                },
                ["QUIC"] = new Dictionary<string, object>
                {
                    ["ports"] = new[] { "443", "8443" }
                }
            },
            ["skip-domain"] = skipDomains.Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
        };
    }

    public static void ApplyMihomoDnsAndTunCoexistence(
        Dictionary<string, object> dnsConfig,
        Dictionary<string, object> tunConfig,
        VpnRoutingPolicy policy)
    {
        var fakeIpFilter = new List<string>
        {
            "*.lan",
            "*.local",
            "localhost.ptlogin2.qq.com"
        };

        if (!string.IsNullOrWhiteSpace(policy.GatewayHost) && !policy.IsGatewayIp)
        {
            fakeIpFilter.Add(policy.GatewayHost);
        }

        // Only add configured VPN domains to fake-ip-filter when the proxy core does NOT own a VPN outbound.
        // When HasCoreVpnOutbound is true, keeping them in Fake-IP allows Mihomo TUN to preserve the domain
        // name and match DOMAIN / DOMAIN-SUFFIX -> VPN rules (essential for public-IP domains like *.edu.cn).
        if (!policy.HasCoreVpnOutbound)
        {
            foreach (var exact in policy.ExactDomains)
            {
                fakeIpFilter.Add(exact);
            }

            foreach (var suffix in policy.DomainSuffixes)
            {
                fakeIpFilter.Add($"+.{suffix}");
            }
        }

        dnsConfig["fake-ip-filter"] = fakeIpFilter.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        // Route intranet domain DNS lookups to the VPN's internal DNS servers (detoured through VPN outbound when available).
        if (policy.DnsServers.Count > 0 && (policy.ExactDomains.Count > 0 || policy.DomainSuffixes.Count > 0))
        {
            var nameserverPolicy = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            var formattedServers = policy.HasCoreVpnOutbound
                ? policy.DnsServers.Select(s => FormatMihomoDnsServerForOutbound(s, MihomoVpnOutboundName)).ToList()
                : policy.DnsServers.ToList();

            var dnsValue = formattedServers.Count == 1
                ? (object)formattedServers[0]
                : formattedServers.ToArray();

            foreach (var exact in policy.ExactDomains)
            {
                nameserverPolicy[exact] = dnsValue;
            }

            foreach (var suffix in policy.DomainSuffixes)
            {
                nameserverPolicy[$"+.{suffix}"] = dnsValue;
            }

            // If the VPN gateway hostname itself falls under a configured VPN domain suffix (e.g. vpn.tongji.edu.cn
            // under *.tongji.edu.cn), keep gateway DNS resolution on direct upstream DNS to prevent a tunnel loop.
            if (!policy.IsGatewayIp
                && !string.IsNullOrWhiteSpace(policy.GatewayHost)
                && IsHostMatchedByVpnDomainRules(policy.GatewayHost, policy))
            {
                nameserverPolicy[policy.GatewayHost] = "223.5.5.5";
            }

            dnsConfig["nameserver-policy"] = nameserverPolicy;
        }

        // For OS-adapter VPNs (MotionPro/Array/SSTP/IKEv2/L2TP/PPTP/OpenVPN), exclude VPN subnets & gateway from proxy TUN
        // so Windows routes them straight into the VPN adapter instead of hijacking them into proxy TUN!
        if (policy.UsesOsAdapter)
        {
            var excludes = BuildOsTunnelExcludeCidrs(policy);
            if (excludes.Count > 0)
            {
                tunConfig["route-exclude-address"] = excludes.ToArray();
            }
        }
    }

    private static string FormatMihomoDnsServerForOutbound(string server, string outboundName)
    {
        var trimmed = server.Trim();
        if (string.IsNullOrWhiteSpace(trimmed) || trimmed.Contains('#'))
        {
            return trimmed;
        }

        if (IPAddress.TryParse(trimmed, out var ip))
        {
            return ip.AddressFamily == AddressFamily.InterNetworkV6
                ? $"udp://[{ip}]:53#{outboundName}"
                : $"udp://{ip}:53#{outboundName}";
        }

        return $"{trimmed}#{outboundName}";
    }

    private static bool IsHostMatchedByVpnDomainRules(string host, VpnRoutingPolicy policy)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        if (policy.ExactDomains.Any(d => string.Equals(d, host, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return policy.DomainSuffixes.Any(suffix =>
            string.Equals(host, suffix, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase));
    }

    public static bool TryBuildSingBoxWireGuardOutbound(VpnRoutingPolicy policy, out Dictionary<string, object> outbound)
    {
        outbound = new Dictionary<string, object>();
        if (!policy.UsesCoreWireGuardOutbound)
        {
            return false;
        }

        var profile = policy.Profile;
        var privateKey = profile.GetWireGuardPrivateKey().Trim();
        var peerPublicKey = profile.WireGuardPeerPublicKey.Trim();
        var server = policy.GatewayHost;
        var port = profile.Port > 0 ? profile.Port : VpnProtocols.GetDefaultPort(VpnProtocolType.WireGuard);

        if (string.IsNullOrWhiteSpace(server)
            || string.IsNullOrWhiteSpace(privateKey)
            || string.IsNullOrWhiteSpace(peerPublicKey))
        {
            return false;
        }

        var localAddresses = SplitTokens(profile.WireGuardLocalAddress)
            .Select(EnsureHostCidr)
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (localAddresses.Length == 0)
        {
            localAddresses = new[] { "10.66.0.2/32" };
        }

        outbound = new Dictionary<string, object>
        {
            ["type"] = "wireguard",
            ["tag"] = SingBoxVpnOutboundTag,
            ["server"] = server,
            ["server_port"] = port,
            ["local_address"] = localAddresses,
            ["private_key"] = privateKey,
            ["peer_public_key"] = peerPublicKey
        };

        var psk = profile.GetWireGuardPsk().Trim();
        if (!string.IsNullOrWhiteSpace(psk))
        {
            outbound["pre_shared_key"] = psk;
        }

        if (profile.WireGuardMtu is >= 576 and <= 9000)
        {
            outbound["mtu"] = profile.WireGuardMtu;
        }

        var reserved = ParseWireGuardReserved(profile.WireGuardReserved);
        if (reserved is not null)
        {
            outbound["reserved"] = reserved;
        }

        return true;
    }

    public static Dictionary<string, object> BuildSingBoxVpnDirectOutbound(VpnRoutingPolicy policy)
    {
        var outbound = new Dictionary<string, object>
        {
            ["type"] = "direct",
            ["tag"] = SingBoxVpnDirectTag
        };

        if (!string.IsNullOrWhiteSpace(policy.EffectiveAdapterName))
        {
            outbound["bind_interface"] = policy.EffectiveAdapterName;
        }

        return outbound;
    }

    public static List<Dictionary<string, object>> BuildSingBoxLeadingRouteRules(VpnRoutingPolicy policy, string vpnTargetOutbound)
    {
        var rules = new List<Dictionary<string, object>>();

        // 1. Always bypass VPN gateway itself (domain and resolved IPs) directly.
        if (!string.IsNullOrWhiteSpace(policy.GatewayHost))
        {
            if (policy.IsGatewayIp && IPAddress.TryParse(policy.GatewayHost, out var ip))
            {
                var cidr = ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"{ip}/128" : $"{ip}/32";
                rules.Add(new Dictionary<string, object>
                {
                    ["ip_cidr"] = new[] { cidr },
                    ["outbound"] = "direct"
                });
            }
            else
            {
                rules.Add(new Dictionary<string, object>
                {
                    ["domain"] = new[] { policy.GatewayHost },
                    ["outbound"] = "direct"
                });
            }
        }

        var gatewayIpCidrs = policy.ResolvedGatewayIps
            .Select(ip => IPAddress.TryParse(ip, out var parsed)
                ? (parsed.AddressFamily == AddressFamily.InterNetworkV6 ? $"{parsed}/128" : $"{parsed}/32")
                : null)
            .Where(cidr => !string.IsNullOrWhiteSpace(cidr))
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (gatewayIpCidrs.Length > 0)
        {
            rules.Add(new Dictionary<string, object>
            {
                ["ip_cidr"] = gatewayIpCidrs,
                ["outbound"] = "direct"
            });
        }

        // 2. Domain rules -> VPN outbound.
        if (policy.ExactDomains.Count > 0 || policy.DomainSuffixes.Count > 0 || policy.DomainKeywords.Count > 0)
        {
            var domainRule = new Dictionary<string, object>
            {
                ["outbound"] = vpnTargetOutbound
            };

            if (policy.ExactDomains.Count > 0)
            {
                domainRule["domain"] = policy.ExactDomains.ToArray();
            }

            if (policy.DomainSuffixes.Count > 0)
            {
                domainRule["domain_suffix"] = policy.DomainSuffixes.ToArray();
            }

            if (policy.DomainKeywords.Count > 0)
            {
                domainRule["domain_keyword"] = policy.DomainKeywords.ToArray();
            }

            rules.Add(domainRule);
        }

        // 3. IP/CIDR rules -> VPN outbound.
        var allCidrs = policy.IpCidrsV4.Concat(policy.IpCidrsV6).ToArray();
        if (allCidrs.Length > 0)
        {
            rules.Add(new Dictionary<string, object>
            {
                ["ip_cidr"] = allCidrs,
                ["outbound"] = vpnTargetOutbound
            });
        }

        return rules;
    }

    public static void ApplySingBoxDnsCoexistence(
        Dictionary<string, object> dnsConfig,
        VpnRoutingPolicy policy,
        string vpnTargetOutbound)
    {
        if (policy.DnsServers.Count == 0
            || (policy.ExactDomains.Count == 0 && policy.DomainSuffixes.Count == 0 && policy.DomainKeywords.Count == 0))
        {
            return;
        }

        if (dnsConfig.TryGetValue("servers", out var serversObj) && serversObj is List<Dictionary<string, object>> servers)
        {
            servers.Add(new Dictionary<string, object>
            {
                ["tag"] = SingBoxVpnDnsTag,
                ["address"] = policy.DnsServers[0],
                ["detour"] = vpnTargetOutbound
            });
        }

        if (dnsConfig.TryGetValue("rules", out var rulesObj) && rulesObj is List<Dictionary<string, object>> rules)
        {
            var dnsRule = new Dictionary<string, object>
            {
                ["server"] = SingBoxVpnDnsTag
            };

            if (policy.ExactDomains.Count > 0)
            {
                dnsRule["domain"] = policy.ExactDomains.ToArray();
            }

            if (policy.DomainSuffixes.Count > 0)
            {
                dnsRule["domain_suffix"] = policy.DomainSuffixes.ToArray();
            }

            if (policy.DomainKeywords.Count > 0)
            {
                dnsRule["domain_keyword"] = policy.DomainKeywords.ToArray();
            }

            rules.Insert(0, dnsRule);

            // Ensure the VPN gateway hostname itself stays on local direct DNS even if it falls under a VPN domain suffix.
            if (!policy.IsGatewayIp
                && !string.IsNullOrWhiteSpace(policy.GatewayHost)
                && IsHostMatchedByVpnDomainRules(policy.GatewayHost, policy))
            {
                rules.Insert(0, new Dictionary<string, object>
                {
                    ["domain"] = new[] { policy.GatewayHost },
                    ["server"] = "dns-local"
                });
            }
        }
    }

    public static List<string> BuildOsTunnelExcludeCidrs(VpnRoutingPolicy policy)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (policy.IsGatewayIp && IPAddress.TryParse(policy.GatewayHost, out var ip))
        {
            var hostCidr = ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"{ip}/128" : $"{ip}/32";
            if (seen.Add(hostCidr))
            {
                list.Add(hostCidr);
            }
        }

        foreach (var gwIpRaw in policy.ResolvedGatewayIps)
        {
            if (IPAddress.TryParse(gwIpRaw, out var gwIp))
            {
                var hostCidr = gwIp.AddressFamily == AddressFamily.InterNetworkV6 ? $"{gwIp}/128" : $"{gwIp}/32";
                if (seen.Add(hostCidr))
                {
                    list.Add(hostCidr);
                }
            }
        }

        foreach (var cidr in policy.IpCidrsV4.Concat(policy.IpCidrsV6))
        {
            if (seen.Add(cidr))
            {
                list.Add(cidr);
            }
        }

        return list;
    }

    /// <summary>
    /// Builds Windows WinINet ProxyOverride entries for OS-adapter VPNs so browsers/apps bypass
    /// 127.0.0.1:7890 for the VPN gateway and intranet CIDR subnets.
    /// Configured VPN domains are only bypassed here before the VPN adapter name is detected; once
    /// <see cref="VpnRoutingPolicy.HasCoreVpnOutbound"/> is true, browsers send VPN domains to the
    /// proxy core so DOMAIN / DOMAIN-SUFFIX rules route them into the VPN interface (supporting public-IP domains).
    /// </summary>
    public static List<string> BuildSystemProxyBypassEntries(VpnRoutingPolicy? policy)
    {
        var entries = new List<string>();
        if (policy is null || !policy.UsesOsAdapter)
        {
            return entries;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string value)
        {
            if (!string.IsNullOrWhiteSpace(value) && seen.Add(value))
            {
                entries.Add(value);
            }
        }

        if (!string.IsNullOrWhiteSpace(policy.GatewayHost))
        {
            Add(policy.GatewayHost);
        }

        if (!policy.HasCoreVpnOutbound)
        {
            foreach (var exact in policy.ExactDomains)
            {
                Add(exact);
            }

            foreach (var suffix in policy.DomainSuffixes)
            {
                Add(suffix);
                Add($"*.{suffix}");
            }
        }

        foreach (var cidr in policy.IpCidrsV4)
        {
            var wildcard = ConvertIpv4CidrToWinInetWildcard(cidr);
            if (!string.IsNullOrWhiteSpace(wildcard))
            {
                Add(wildcard);
            }
        }

        return entries;
    }

    public static string BuildWindowsRasConnectionName(VpnProfile profile)
    {
        var safe = new string(profile.Name
            .Where(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' or ' ')
            .ToArray())
            .Trim();

        if (string.IsNullOrWhiteSpace(safe))
        {
            safe = profile.Id.Length > 8 ? profile.Id[..8] : profile.Id;
        }

        return $"ProxyStarter-{safe}";
    }

    /// <summary>
    /// Generates a safe PowerShell script to provision a Windows Native RAS VPN connection
    /// (SSTP / IKEv2 / L2TP/IPsec / PPTP) with -SplitTunneling enabled so it never hijacks the default gateway.
    /// </summary>
    public static string BuildWindowsRasProvisionScript(VpnProfile profile, VpnRoutingPolicy policy)
    {
        var connectionName = BuildWindowsRasConnectionName(profile);
        var tunnelType = VpnProtocols.GetWindowsTunnelType(profile.Protocol);
        var server = policy.GatewayHost;
        var psk = profile.GetPreSharedKey();

        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        sb.AppendLine($"$name = {EscapePowerShellSingleQuoted(connectionName)}");
        sb.AppendLine($"$server = {EscapePowerShellSingleQuoted(server)}");
        sb.AppendLine("$existing = Get-VpnConnection -Name $name -ErrorAction SilentlyContinue");
        sb.AppendLine("if ($existing) { Remove-VpnConnection -Name $name -Force -PassThru | Out-Null }");

        var addCmd = new StringBuilder();
        addCmd.Append($"Add-VpnConnection -Name $name -ServerAddress $server -TunnelType {tunnelType} -EncryptionLevel Optional -RememberCredential -Force");
        if (profile.SplitTunnelOnly)
        {
            addCmd.Append(" -SplitTunneling");
        }

        if (profile.Protocol == VpnProtocolType.L2tpIpsec && !string.IsNullOrWhiteSpace(psk))
        {
            addCmd.Append($" -L2tpPsk {EscapePowerShellSingleQuoted(psk)}");
        }

        if (policy.DnsServers.Count > 0 && policy.DomainSuffixes.Count > 0)
        {
            addCmd.Append($" -DnsSuffix {EscapePowerShellSingleQuoted(policy.DomainSuffixes[0])}");
        }

        sb.AppendLine(addCmd.ToString());

        if (profile.SplitTunnelOnly)
        {
            foreach (var cidr in policy.IpCidrsV4.Concat(policy.IpCidrsV6))
            {
                sb.AppendLine($"Add-VpnConnectionRoute -ConnectionName $name -DestinationPrefix {EscapePowerShellSingleQuoted(cidr)} -PassThru | Out-Null");
            }
        }

        return sb.ToString();
    }

    public static List<string> BuildOpenConnectArguments(
        VpnProfile profile,
        VpnRoutingPolicy policy,
        string? splitScriptPath = null)
    {
        var args = new List<string>();
        var protocolFlag = profile.Protocol == VpnProtocolType.ArraySsl
            ? "array"
            : string.IsNullOrWhiteSpace(profile.OpenConnectProtocol)
                ? "anyconnect"
                : profile.OpenConnectProtocol.Trim().ToLowerInvariant();

        args.Add($"--protocol={protocolFlag}");

        if (protocolFlag == "array")
        {
            // Keep the outer MotionPro tunnel independent of the proxy and let OpenConnect
            // recover the existing session across idle periods and temporary network loss.
            args.Add("--no-proxy");
            args.Add("--force-dpd=30");
            args.Add("--reconnect-timeout=900");
        }

        if (!string.IsNullOrWhiteSpace(profile.Username))
        {
            args.Add($"--user={profile.Username.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(profile.RealmOrGroup))
        {
            args.Add($"--authgroup={profile.RealmOrGroup.Trim()}");
        }

        if (!string.IsNullOrEmpty(profile.GetPassword()))
        {
            args.Add("--passwd-on-stdin");
        }

        if (profile.SkipCertVerify)
        {
            args.Add("--no-cert-check");
        }

        if (!string.IsNullOrWhiteSpace(splitScriptPath))
        {
            args.Add($"--script={splitScriptPath}");
        }

        var endpoint = BuildSslEndpoint(profile, policy);
        args.Add(endpoint);
        return args;
    }

    /// <summary>
    /// Evaluates a non-newline-terminated interactive prompt emitted by OpenConnect (such as
    /// <c>authgroup:</c>, <c>GROUP: [A|B]:</c>, <c>Username:</c>, <c>Password:</c>, <c>OTP:</c>,
    /// or certificate confirmation) and decides the stdin response.
    /// </summary>
    public static OpenConnectPromptDecision EvaluateOpenConnectPrompt(
        string promptText,
        VpnProfile profile,
        OpenConnectPromptState state)
    {
        if (string.IsNullOrWhiteSpace(promptText))
        {
            return new OpenConnectPromptDecision(OpenConnectPromptAction.None);
        }

        var trimmed = promptText.Trim();
        var lower = trimmed.ToLowerInvariant();

        if (lower.Contains("enter 'yes' to accept", StringComparison.Ordinal)
            || lower.Contains("accept this certificate", StringComparison.Ordinal))
        {
            if (state.CertReplies >= 1)
            {
                return new OpenConnectPromptDecision(
                    OpenConnectPromptAction.AbortMissingInput,
                    DiagnosticMessage: "VPN server certificate was not accepted.");
            }

            state.CertReplies++;
            return profile.SkipCertVerify
                ? new OpenConnectPromptDecision(OpenConnectPromptAction.Reply, "yes")
                : new OpenConnectPromptDecision(
                    OpenConnectPromptAction.Reply,
                    "no",
                    "VPN server uses an untrusted TLS certificate. Enable 'Skip TLS cert verification' in the VPN profile if you trust this server.");
        }

        if (!trimmed.EndsWith(':') && !trimmed.EndsWith('?'))
        {
            return new OpenConnectPromptDecision(OpenConnectPromptAction.None);
        }

        if (lower.Contains("authgroup", StringComparison.Ordinal)
            || lower.Contains("virtual site", StringComparison.Ordinal)
            || lower.StartsWith("group", StringComparison.Ordinal)
            || lower.Contains("tunnel group", StringComparison.Ordinal)
            || lower.Contains("login group", StringComparison.Ordinal)
            || lower.StartsWith("realm", StringComparison.Ordinal)
            || lower.StartsWith("domain", StringComparison.Ordinal)
            || lower.StartsWith("method", StringComparison.Ordinal)
            || lower.StartsWith("gateway", StringComparison.Ordinal))
        {
            if (state.AuthGroupReplies >= 2)
            {
                return new OpenConnectPromptDecision(
                    OpenConnectPromptAction.AbortMissingInput,
                    DiagnosticMessage: "VPN server repeatedly requested authgroup / virtual site. Please set 'Realm / Group' in the VPN profile.");
            }

            state.AuthGroupReplies++;
            if (!string.IsNullOrWhiteSpace(profile.RealmOrGroup))
            {
                return new OpenConnectPromptDecision(OpenConnectPromptAction.Reply, profile.RealmOrGroup.Trim());
            }

            var firstChoice = TryExtractFirstPromptChoice(trimmed);
            return new OpenConnectPromptDecision(OpenConnectPromptAction.Reply, firstChoice ?? string.Empty);
        }

        if (lower.Contains("otp", StringComparison.Ordinal)
            || lower.Contains("passcode", StringComparison.Ordinal)
            || lower.Contains("token", StringComparison.Ordinal)
            || lower.Contains("sms", StringComparison.Ordinal)
            || lower.Contains("challenge", StringComparison.Ordinal)
            || lower.Contains("verification", StringComparison.Ordinal)
            || lower.Contains("one-time", StringComparison.Ordinal)
            || lower.Contains("2fa", StringComparison.Ordinal)
            || lower.Contains("mfa", StringComparison.Ordinal)
            || lower.Contains("totp", StringComparison.Ordinal)
            || lower.Contains("second password", StringComparison.Ordinal)
            || lower.Contains("secondary", StringComparison.Ordinal)
            || lower.Contains("dynamic", StringComparison.Ordinal))
        {
            if (state.OtpReplies >= 1)
            {
                return new OpenConnectPromptDecision(
                    OpenConnectPromptAction.AbortMissingInput,
                    DiagnosticMessage: "VPN OTP / 2FA code was rejected by the server.");
            }

            var otp = profile.TransientOtpCode?.Trim();
            if (string.IsNullOrWhiteSpace(otp))
            {
                return new OpenConnectPromptDecision(
                    OpenConnectPromptAction.AbortMissingInput,
                    DiagnosticMessage: "VPN server requires an OTP / 2FA passcode. Please enter the OTP code in the VPN profile before connecting.");
            }

            state.OtpReplies++;
            return new OpenConnectPromptDecision(OpenConnectPromptAction.Reply, otp);
        }

        if (lower.Contains("username", StringComparison.Ordinal)
            || lower.Contains("user name", StringComparison.Ordinal)
            || lower.Contains("user id", StringComparison.Ordinal)
            || lower.Contains("account", StringComparison.Ordinal)
            || lower.StartsWith("user:", StringComparison.Ordinal)
            || lower.StartsWith("login:", StringComparison.Ordinal))
        {
            if (state.UsernameReplies >= 2)
            {
                return new OpenConnectPromptDecision(
                    OpenConnectPromptAction.AbortMissingInput,
                    DiagnosticMessage: "VPN server rejected the username.");
            }

            var username = profile.Username?.Trim();
            if (string.IsNullOrWhiteSpace(username))
            {
                return new OpenConnectPromptDecision(
                    OpenConnectPromptAction.AbortMissingInput,
                    DiagnosticMessage: "VPN server requires a username. Please fill in Username in the VPN profile.");
            }

            state.UsernameReplies++;
            return new OpenConnectPromptDecision(OpenConnectPromptAction.Reply, username);
        }

        if (lower.Contains("password", StringComparison.Ordinal)
            || lower.Contains("passwd", StringComparison.Ordinal)
            || lower.StartsWith("pin:", StringComparison.Ordinal))
        {
            var password = profile.GetPassword();
            var otp = profile.TransientOtpCode?.Trim();

            // If primary password was already consumed via --passwd-on-stdin, a subsequent Password prompt is often 2FA/OTP.
            if (state.PasswordSentOnStdin && state.PasswordReplies == 0 && !string.IsNullOrWhiteSpace(otp) && state.OtpReplies == 0)
            {
                state.OtpReplies++;
                return new OpenConnectPromptDecision(OpenConnectPromptAction.Reply, otp);
            }

            if (state.PasswordReplies == 0 && !string.IsNullOrEmpty(password))
            {
                state.PasswordReplies++;
                return new OpenConnectPromptDecision(OpenConnectPromptAction.Reply, password);
            }

            if (state.PasswordReplies >= 1 && !string.IsNullOrWhiteSpace(otp) && state.OtpReplies == 0)
            {
                state.OtpReplies++;
                return new OpenConnectPromptDecision(OpenConnectPromptAction.Reply, otp);
            }

            return new OpenConnectPromptDecision(
                OpenConnectPromptAction.AbortMissingInput,
                DiagnosticMessage: "VPN server rejected the password or requested an additional credential.");
        }

        return new OpenConnectPromptDecision(OpenConnectPromptAction.None);
    }

    private static string? TryExtractFirstPromptChoice(string promptText)
    {
        var openBracket = promptText.IndexOf('[');
        var closeBracket = openBracket >= 0 ? promptText.IndexOf(']', openBracket + 1) : -1;
        if (openBracket < 0 || closeBracket <= openBracket + 1)
        {
            return null;
        }

        var inside = promptText[(openBracket + 1)..closeBracket];
        var separatorIndex = inside.IndexOfAny(new[] { '|', ',', '/' });
        var first = (separatorIndex >= 0 ? inside[..separatorIndex] : inside).Trim();
        return string.IsNullOrWhiteSpace(first) ? null : first;
    }

    public const string OpenConnectRuntimeMetaPrefix = "PROXYSTARTER_VPN_META:";
    public const string OpenConnectRuntimeReadyMarker = "PROXYSTARTER_VPN_READY";
    public const string OpenConnectRuntimeErrorPrefix = "PROXYSTARTER_VPN_ERROR:";
    public const string WindowsNrptComment = "ProxyStarter-VPN";

    /// <summary>
    /// Parses a structured error line emitted by <see cref="BuildOpenConnectSplitWrapperWsf"/>:
    /// <c>PROXYSTARTER_VPN_ERROR:&lt;message&gt;</c>.
    /// </summary>
    public static bool TryParseOpenConnectRuntimeError(string? line, out string errorMessage)
    {
        errorMessage = string.Empty;
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        var markerIndex = line.IndexOf(OpenConnectRuntimeErrorPrefix, StringComparison.Ordinal);
        if (markerIndex < 0)
        {
            return false;
        }

        errorMessage = line[(markerIndex + OpenConnectRuntimeErrorPrefix.Length)..].Trim();
        if (string.IsNullOrWhiteSpace(errorMessage))
        {
            errorMessage = "OpenConnect split-tunnel script reported an error.";
        }

        return true;
    }

    /// <summary>
    /// Parses the structured runtime metadata line emitted by <see cref="BuildOpenConnectSplitWrapperWsf"/>:
    /// <c>PROXYSTARTER_VPN_META:IFNAME=...|IFIDX=...|IP4=...|DNS4=...|SPLIT_INC=...|BASE=...|DEF_RC=...</c>.
    /// </summary>
    public static bool TryParseOpenConnectRuntimeMeta(
        string? line,
        out string? ifName,
        out int? ifIndex,
        out string? ip4,
        out IReadOnlyList<string> dns4)
    {
        return TryParseOpenConnectRuntimeMeta(
            line,
            out ifName,
            out ifIndex,
            out ip4,
            out dns4,
            out _,
            out _,
            out _);
    }

    public static bool TryParseOpenConnectRuntimeMeta(
        string? line,
        out string? ifName,
        out int? ifIndex,
        out string? ip4,
        out IReadOnlyList<string> dns4,
        out int? defRouteRc,
        out int? splitIncCount,
        out bool? baseScriptFound)
    {
        ifName = null;
        ifIndex = null;
        ip4 = null;
        dns4 = Array.Empty<string>();
        defRouteRc = null;
        splitIncCount = null;
        baseScriptFound = null;

        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        var markerIndex = line.IndexOf(OpenConnectRuntimeMetaPrefix, StringComparison.Ordinal);
        if (markerIndex < 0)
        {
            return false;
        }

        var payload = line[(markerIndex + OpenConnectRuntimeMetaPrefix.Length)..].Trim();
        var parsedDns = new List<string>();

        foreach (var segment in payload.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = segment.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var key = segment[..eq].Trim().ToUpperInvariant();
            var rawVal = segment[(eq + 1)..].Trim();
            if (string.IsNullOrWhiteSpace(rawVal))
            {
                continue;
            }

            switch (key)
            {
                case "IFNAME":
                    try
                    {
                        ifName = Uri.UnescapeDataString(rawVal).Trim();
                    }
                    catch
                    {
                        ifName = rawVal;
                    }
                    break;

                case "IFIDX":
                    if (int.TryParse(rawVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx) && idx > 0)
                    {
                        ifIndex = idx;
                    }
                    break;

                case "IP4":
                    if (IPAddress.TryParse(rawVal, out var parsedIp) && parsedIp.AddressFamily == AddressFamily.InterNetwork)
                    {
                        ip4 = parsedIp.ToString();
                    }
                    break;

                case "DNS4":
                    foreach (var token in rawVal.Split(new[] { ' ', ',', ';', '\t' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (IPAddress.TryParse(token.Trim(), out var dnsIp)
                            && !IPAddress.Any.Equals(dnsIp)
                            && !IPAddress.IPv6Any.Equals(dnsIp))
                        {
                            var normalized = dnsIp.ToString();
                            if (!parsedDns.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                            {
                                parsedDns.Add(normalized);
                            }
                        }
                    }
                    break;

                case "DEF_RC":
                    if (int.TryParse(rawVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rc))
                    {
                        defRouteRc = rc;
                    }
                    break;

                case "SPLIT_INC":
                    if (int.TryParse(rawVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out var splitCount) && splitCount >= 0)
                    {
                        splitIncCount = splitCount;
                    }
                    break;

                case "BASE":
                    baseScriptFound = rawVal == "1" || rawVal.Equals("true", StringComparison.OrdinalIgnoreCase);
                    break;
            }
        }

        dns4 = parsedDns;
        return true;
    }

    /// <summary>
    /// Builds a Windows Script File (.wsf) wrapper executed natively by OpenConnect's <c>cscript.exe</c>
    /// host (immune to broken <c>.js</c> file associations on Windows). Because OpenConnect on Windows
    /// launches <c>cscript.exe</c> with <c>bInheritHandles = FALSE</c> (discarding script stdout/stderr),
    /// the wrapper atomically writes runtime interface/DNS metadata and readiness markers to
    /// <paramref name="runtimeMetaFilePath"/> via <c>Scripting.FileSystemObject</c> in addition to echoing
    /// them to stdout. In split-tunnel mode, it prevents global DNS hijacking, merges server-pushed
    /// split-include routes (stripping 0.0.0.0/0 catch-alls) with configured intranet CIDRs, patches
    /// <c>getDefaultGateway()</c> so the VPN outer route uses the physical LAN gateway, runs
    /// <c>vpnc-script-win.js</c>, adds a high-metric (<c>metric=9000</c>) fallback route and DNS <c>/32</c>
    /// host routes on the VPN adapter so interface-bound domain routing (Mihomo <c>interface-name</c> /
    /// sing-box <c>bind_interface</c>) and Windows NRPT split-DNS work reliably for all configured domains.
    /// </summary>
    public static string BuildOpenConnectSplitWrapperWsf(
        VpnRoutingPolicy policy,
        string? baseVpncScriptPath,
        string? physicalGatewayIpv4 = null,
        string? runtimeMetaFilePath = null)
    {
        var splitOnly = policy.Profile.SplitTunnelOnly;
        var safeBasePath = EscapeJsString(baseVpncScriptPath ?? string.Empty);
        var safeMetaPath = EscapeJsString(runtimeMetaFilePath ?? string.Empty);
        var safePhysicalGw = !string.IsNullOrWhiteSpace(physicalGatewayIpv4)
            && IPAddress.TryParse(physicalGatewayIpv4.Trim(), out var parsedGw)
            && parsedGw.AddressFamily == AddressFamily.InterNetwork
            ? parsedGw.ToString()
            : string.Empty;

        var configuredRoutesJs = new StringBuilder();
        configuredRoutesJs.Append('[');
        var firstRoute = true;
        foreach (var cidr in policy.IpCidrsV4)
        {
            if (!TrySplitIpv4Cidr(cidr, out var network, out var netmask, out var prefixLen))
            {
                continue;
            }

            if (!firstRoute)
            {
                configuredRoutesJs.Append(',');
            }

            firstRoute = false;
            configuredRoutesJs.Append("{addr:\"")
                .Append(network)
                .Append("\",mask:\"")
                .Append(netmask)
                .Append("\",len:\"")
                .Append(prefixLen.ToString(CultureInfo.InvariantCulture))
                .Append("\"}");
        }
        configuredRoutesJs.Append(']');

        var configuredDnsIps = ExtractDnsServerIps(policy.DnsServers)
            .Where(ip => IPAddress.TryParse(ip, out var parsed) && parsed.AddressFamily == AddressFamily.InterNetwork)
            .ToList();
        var configuredDnsJs = "[" + string.Join(",", configuredDnsIps.Select(ip => $"\"{EscapeJsString(ip)}\"")) + "]";

        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine("<job>");
        sb.AppendLine("<script language=\"JScript\"><![CDATA[");
        sb.AppendLine("// Proxy Starter OpenConnect Windows Script Host wrapper (.wsf)");
        sb.AppendLine("var __ps_ws = WScript.CreateObject(\"WScript.Shell\");");
        sb.AppendLine("var __ps_env = __ps_ws.Environment(\"Process\");");
        sb.AppendLine("var __ps_fso = WScript.CreateObject(\"Scripting.FileSystemObject\");");
        sb.AppendLine("var __ps_comspec = __ps_ws.ExpandEnvironmentStrings(\"%comspec%\");");
        sb.AppendLine($"var __ps_splitOnly = {(splitOnly ? "true" : "false")};");
        sb.AppendLine($"var __ps_baseScript = \"{safeBasePath}\";");
        sb.AppendLine($"var __ps_metaFile = \"{safeMetaPath}\";");
        sb.AppendLine($"var __ps_physGw = \"{EscapeJsString(safePhysicalGw)}\";");
        sb.AppendLine($"var __ps_cfgRoutes = {configuredRoutesJs};");
        sb.AppendLine($"var __ps_cfgDns = {configuredDnsJs};");
        sb.AppendLine("var __ps_reason = __ps_env(\"reason\") || \"\";");
        sb.AppendLine("var __ps_tundev = __ps_env(\"TUNDEV\") || \"\";");
        sb.AppendLine("var __ps_tunidx = __ps_env(\"TUNIDX\") || \"\";");
        sb.AppendLine("var __ps_ip4 = __ps_env(\"INTERNAL_IP4_ADDRESS\") || \"\";");
        sb.AppendLine("var __ps_pushedDns4 = __ps_env(\"INTERNAL_IP4_DNS\") || \"\";");
        sb.AppendLine("var __ps_baseFound = false;");
        sb.AppendLine("var __ps_splitCount = 0;");
        sb.AppendLine("var __ps_defRouteRc = -1;");
        sb.AppendLine();
        sb.AppendLine("function __ps_run(cmd) {");
        sb.AppendLine("    return __ps_ws.Run(__ps_comspec + \" /c \" + cmd, 0, true);");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("function __ps_writeMeta(lines) {");
        sb.AppendLine("    if (!__ps_metaFile) { return; }");
        sb.AppendLine("    try {");
        sb.AppendLine("        var tmp = __ps_metaFile + \".tmp\";");
        sb.AppendLine("        var out = __ps_fso.CreateTextFile(tmp, true, true);");
        sb.AppendLine("        for (var i = 0; i < lines.length; i++) {");
        sb.AppendLine("            out.WriteLine(lines[i]);");
        sb.AppendLine("        }");
        sb.AppendLine("        out.Close();");
        sb.AppendLine("        if (__ps_fso.FileExists(__ps_metaFile)) {");
        sb.AppendLine("            __ps_fso.DeleteFile(__ps_metaFile, true);");
        sb.AppendLine("        }");
        sb.AppendLine("        __ps_fso.MoveFile(tmp, __ps_metaFile);");
        sb.AppendLine("    } catch (__ps_werr) {");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("function __ps_deleteMeta() {");
        sb.AppendLine("    if (!__ps_metaFile) { return; }");
        sb.AppendLine("    try {");
        sb.AppendLine("        if (__ps_fso.FileExists(__ps_metaFile)) { __ps_fso.DeleteFile(__ps_metaFile, true); }");
        sb.AppendLine("        if (__ps_fso.FileExists(__ps_metaFile + \".tmp\")) { __ps_fso.DeleteFile(__ps_metaFile + \".tmp\", true); }");
        sb.AppendLine("    } catch (__ps_derr) {");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("function __ps_reportError(msg) {");
        sb.AppendLine($"    var line = \"{OpenConnectRuntimeErrorPrefix}\" + String(msg || \"Unknown script error\").replace(/[\\r\\n]+/g, \" \");");
        sb.AppendLine("    WScript.Echo(line);");
        sb.AppendLine("    __ps_writeMeta([line]);");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("function __ps_buildMetaLine() {");
        sb.AppendLine($"    return \"{OpenConnectRuntimeMetaPrefix}IFNAME=\" + encodeURIComponent(__ps_tundev) + \"|IFIDX=\" + __ps_tunidx + \"|IP4=\" + __ps_ip4 + \"|DNS4=\" + __ps_pushedDns4 + \"|SPLIT_INC=\" + __ps_splitCount + \"|BASE=\" + (__ps_baseFound ? \"1\" : \"0\") + \"|DEF_RC=\" + __ps_defRouteRc;");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("if (__ps_reason === \"connect\" || __ps_reason === \"reconnect\") {");
        sb.AppendLine($"    WScript.Echo(\"{OpenConnectRuntimeMetaPrefix}IFNAME=\" + encodeURIComponent(__ps_tundev) + \"|IFIDX=\" + __ps_tunidx + \"|IP4=\" + __ps_ip4 + \"|DNS4=\" + __ps_pushedDns4);");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("function __ps_isCatchAll(addr, maskLen) {");
        sb.AppendLine("    if (!addr) { return true; }");
        sb.AppendLine("    var len = parseInt(maskLen, 10);");
        sb.AppendLine("    if (addr === \"0.0.0.0\" && (isNaN(len) || len <= 1)) { return true; }");
        sb.AppendLine("    if (addr === \"128.0.0.0\" && len === 1) { return true; }");
        sb.AppendLine("    return false;");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("if (__ps_splitOnly) {");
        sb.AppendLine("    var __ps_merged = [];");
        sb.AppendLine("    var __ps_seen = {};");
        sb.AppendLine("    function __ps_addRoute(addr, mask, len) {");
        sb.AppendLine("        if (!addr || !mask) { return; }");
        sb.AppendLine("        var key = addr + \"/\" + len;");
        sb.AppendLine("        if (__ps_seen[key]) { return; }");
        sb.AppendLine("        __ps_seen[key] = true;");
        sb.AppendLine("        __ps_merged.push({ addr: addr, mask: mask, len: String(len) });");
        sb.AppendLine("    }");
        sb.AppendLine("    var __ps_srvCount = parseInt(__ps_env(\"CISCO_SPLIT_INC\"), 10);");
        sb.AppendLine("    if (!isNaN(__ps_srvCount) && __ps_srvCount > 0) {");
        sb.AppendLine("        for (var __ps_i = 0; __ps_i < __ps_srvCount; __ps_i++) {");
        sb.AppendLine("            var __ps_a = __ps_env(\"CISCO_SPLIT_INC_\" + __ps_i + \"_ADDR\");");
        sb.AppendLine("            var __ps_m = __ps_env(\"CISCO_SPLIT_INC_\" + __ps_i + \"_MASK\");");
        sb.AppendLine("            var __ps_l = __ps_env(\"CISCO_SPLIT_INC_\" + __ps_i + \"_MASKLEN\");");
        sb.AppendLine("            if (!__ps_isCatchAll(__ps_a, __ps_l)) {");
        sb.AppendLine("                __ps_addRoute(__ps_a, __ps_m, __ps_l);");
        sb.AppendLine("            }");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("    for (var __ps_j = 0; __ps_j < __ps_cfgRoutes.length; __ps_j++) {");
        sb.AppendLine("        __ps_addRoute(__ps_cfgRoutes[__ps_j].addr, __ps_cfgRoutes[__ps_j].mask, __ps_cfgRoutes[__ps_j].len);");
        sb.AppendLine("    }");
        sb.AppendLine("    if (__ps_merged.length === 0 && __ps_ip4) {");
        sb.AppendLine("        __ps_addRoute(__ps_ip4, \"255.255.255.255\", \"32\");");
        sb.AppendLine("    }");
        sb.AppendLine("    __ps_splitCount = __ps_merged.length;");
        sb.AppendLine("    if (__ps_merged.length > 0) {");
        sb.AppendLine("        __ps_env(\"CISCO_SPLIT_INC\") = String(__ps_merged.length);");
        sb.AppendLine("        for (var __ps_k = 0; __ps_k < __ps_merged.length; __ps_k++) {");
        sb.AppendLine("            __ps_env(\"CISCO_SPLIT_INC_\" + __ps_k + \"_ADDR\") = __ps_merged[__ps_k].addr;");
        sb.AppendLine("            __ps_env(\"CISCO_SPLIT_INC_\" + __ps_k + \"_MASK\") = __ps_merged[__ps_k].mask;");
        sb.AppendLine("            __ps_env(\"CISCO_SPLIT_INC_\" + __ps_k + \"_MASKLEN\") = __ps_merged[__ps_k].len;");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("    __ps_env(\"INTERNAL_IP4_DNS\") = \"\";");
        sb.AppendLine("    __ps_env(\"INTERNAL_IP6_DNS\") = \"\";");
        sb.AppendLine("    if (__ps_env(\"INTERNAL_IP6_ADDRESS\") && !__ps_env(\"CISCO_IPV6_SPLIT_INC\")) {");
        sb.AppendLine("        __ps_env(\"INTERNAL_IP6_ADDRESS\") = \"\";");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("if (__ps_env(\"INTERNAL_IP4_NBNS\") === \"0.0.0.0\") {");
        sb.AppendLine("    __ps_env(\"INTERNAL_IP4_NBNS\") = \"\";");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("var __ps_quitSentinel = {};");
        sb.AppendLine("function __ps_quit(code) {");
        sb.AppendLine("    if (!code || code === 0) {");
        sb.AppendLine("        throw __ps_quitSentinel;");
        sb.AppendLine("    }");
        sb.AppendLine("    __ps_reportError(\"Base vpnc-script exited with code \" + code);");
        sb.AppendLine("    WScript.Quit(code);");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("if (__ps_baseScript && __ps_fso.FileExists(__ps_baseScript)) {");
        sb.AppendLine("    __ps_baseFound = true;");
        sb.AppendLine("    var __ps_stream = __ps_fso.OpenTextFile(__ps_baseScript, 1, false);");
        sb.AppendLine("    var __ps_code = __ps_stream.ReadAll();");
        sb.AppendLine("    __ps_stream.Close();");
        sb.AppendLine("    if (__ps_physGw) {");
        sb.AppendLine("        __ps_code = __ps_code.replace(/function\\s+getDefaultGateway\\s*\\(\\s*\\)\\s*\\{/, \"function getDefaultGateway() { return \\\"\" + __ps_physGw + \"\\\";\");");
        sb.AppendLine("    }");
        sb.AppendLine("    __ps_code = __ps_code.replace(/WScript\\.Quit\\s*\\(/gi, \"__ps_quit(\");");
        sb.AppendLine("    try {");
        sb.AppendLine("        eval(__ps_code);");
        sb.AppendLine("    } catch (__ps_err) {");
        sb.AppendLine("        if (__ps_err !== __ps_quitSentinel) {");
        sb.AppendLine("            __ps_reportError((__ps_err && __ps_err.message) ? __ps_err.message : String(__ps_err));");
        sb.AppendLine("            WScript.Quit(1);");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("} else {");
        sb.AppendLine("    var __ps_idx = __ps_tunidx || __ps_tundev;");
        sb.AppendLine("    var __ps_ip = __ps_ip4;");
        sb.AppendLine("    var __ps_mask = __ps_env(\"INTERNAL_IP4_NETMASK\") || \"255.255.255.255\";");
        sb.AppendLine("    var __ps_vpngw = __ps_env(\"VPNGATEWAY\");");
        sb.AppendLine("    if ((__ps_reason === \"connect\" || __ps_reason === \"reconnect\") && __ps_idx && __ps_ip) {");
        sb.AppendLine("        if (__ps_vpngw && __ps_physGw) {");
        sb.AppendLine("            __ps_run(\"route add \" + __ps_vpngw + \" mask 255.255.255.255 \" + __ps_physGw);");
        sb.AppendLine("        }");
        sb.AppendLine("        __ps_run(\"netsh interface ipv4 set address name=\\\"\" + __ps_idx + \"\\\" static \" + __ps_ip + \" \" + __ps_mask + \" store=active\");");
        sb.AppendLine("        var __ps_mtu = __ps_env(\"INTERNAL_IP4_MTU\");");
        sb.AppendLine("        if (__ps_mtu) {");
        sb.AppendLine("            __ps_run(\"netsh interface ipv4 set subinterface \\\"\" + __ps_idx + \"\\\" mtu=\" + __ps_mtu + \" store=active\");");
        sb.AppendLine("        }");
        sb.AppendLine("        var __ps_cnt = parseInt(__ps_env(\"CISCO_SPLIT_INC\"), 10);");
        sb.AppendLine("        if (!isNaN(__ps_cnt) && __ps_cnt > 0) {");
        sb.AppendLine("            for (var __ps_r = 0; __ps_r < __ps_cnt; __ps_r++) {");
        sb.AppendLine("                var __ps_ra = __ps_env(\"CISCO_SPLIT_INC_\" + __ps_r + \"_ADDR\");");
        sb.AppendLine("                var __ps_rm = __ps_env(\"CISCO_SPLIT_INC_\" + __ps_r + \"_MASK\");");
        sb.AppendLine("                var __ps_rl = __ps_env(\"CISCO_SPLIT_INC_\" + __ps_r + \"_MASKLEN\");");
        sb.AppendLine("                if (__ps_ra && __ps_rl) {");
        sb.AppendLine("                    var __ps_rrc = __ps_run(\"netsh interface ipv4 add route \" + __ps_ra + \"/\" + __ps_rl + \" interface=\\\"\" + __ps_idx + \"\\\" nexthop=0.0.0.0 store=active\");");
        sb.AppendLine("                    if (__ps_rrc !== 0 && __ps_rm) {");
        sb.AppendLine("                        __ps_run(\"route add \" + __ps_ra + \" mask \" + __ps_rm + \" \" + __ps_ip + \" if \" + __ps_idx);");
        sb.AppendLine("                    }");
        sb.AppendLine("                }");
        sb.AppendLine("            }");
        sb.AppendLine("        }");
        sb.AppendLine("        WScript.Echo(\"Route configuration done.\");");
        sb.AppendLine("    } else if (__ps_reason === \"disconnect\" && __ps_vpngw) {");
        sb.AppendLine("        __ps_run(\"route delete \" + __ps_vpngw + \" mask 255.255.255.255\");");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("var __ps_routeIf = __ps_tunidx || __ps_tundev;");
        sb.AppendLine("var __ps_publicDns = { \"0.0.0.0\": 1, \"8.8.8.8\": 1, \"8.8.4.4\": 1, \"1.1.1.1\": 1, \"1.0.0.1\": 1, \"223.5.5.5\": 1, \"223.6.6.6\": 1, \"119.29.29.29\": 1, \"114.114.114.114\": 1 };");
        sb.AppendLine("function __ps_parsePushedDns() {");
        sb.AppendLine("    var out = [];");
        sb.AppendLine("    var seen = {};");
        sb.AppendLine("    function addIp(ip) {");
        sb.AppendLine("        if (!ip || seen[ip] || __ps_publicDns[ip] || ip.indexOf(\"127.\") === 0) { return; }");
        sb.AppendLine("        if (/^\\d{1,3}\\.\\d{1,3}\\.\\d{1,3}\\.\\d{1,3}$/.test(ip)) { seen[ip] = true; out.push(ip); }");
        sb.AppendLine("    }");
        sb.AppendLine("    if (__ps_pushedDns4) {");
        sb.AppendLine("        var parts = __ps_pushedDns4.split(/[\\s,;]+/);");
        sb.AppendLine("        for (var i = 0; i < parts.length; i++) { addIp(parts[i]); }");
        sb.AppendLine("    }");
        sb.AppendLine("    for (var j = 0; j < __ps_cfgDns.length; j++) { addIp(__ps_cfgDns[j]); }");
        sb.AppendLine("    return out;");
        sb.AppendLine("}");
        sb.AppendLine("if (__ps_splitOnly && (__ps_reason === \"connect\" || __ps_reason === \"reconnect\") && __ps_routeIf) {");
        sb.AppendLine("    __ps_defRouteRc = __ps_run(\"netsh interface ipv4 add route 0.0.0.0/0 interface=\\\"\" + __ps_routeIf + \"\\\" nexthop=0.0.0.0 metric=9000 store=active\");");
        sb.AppendLine("    if (__ps_defRouteRc !== 0 && __ps_ip4) {");
        sb.AppendLine("        __ps_defRouteRc = __ps_run(\"netsh interface ipv4 add route 0.0.0.0/0 interface=\\\"\" + __ps_routeIf + \"\\\" nexthop=\" + __ps_ip4 + \" metric=9000 store=active\");");
        sb.AppendLine("        if (__ps_defRouteRc !== 0) {");
        sb.AppendLine("            __ps_defRouteRc = __ps_run(\"route add 0.0.0.0 mask 0.0.0.0 \" + __ps_ip4 + \" metric 9000 if \" + __ps_routeIf);");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("    var __ps_dnsList = __ps_parsePushedDns();");
        sb.AppendLine("    for (var __ps_d = 0; __ps_d < __ps_dnsList.length; __ps_d++) {");
        sb.AppendLine("        var __ps_dip = __ps_dnsList[__ps_d];");
        sb.AppendLine("        var __ps_drc = __ps_run(\"netsh interface ipv4 add route \" + __ps_dip + \"/32 interface=\\\"\" + __ps_routeIf + \"\\\" nexthop=0.0.0.0 store=active\");");
        sb.AppendLine("        if (__ps_drc !== 0 && __ps_ip4) {");
        sb.AppendLine("            __ps_drc = __ps_run(\"netsh interface ipv4 add route \" + __ps_dip + \"/32 interface=\\\"\" + __ps_routeIf + \"\\\" nexthop=\" + __ps_ip4 + \" store=active\");");
        sb.AppendLine("            if (__ps_drc !== 0) {");
        sb.AppendLine("                __ps_run(\"route add \" + __ps_dip + \" mask 255.255.255.255 \" + __ps_ip4 + \" if \" + __ps_routeIf);");
        sb.AppendLine("            }");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("} else if (__ps_splitOnly && __ps_reason === \"disconnect\" && __ps_routeIf) {");
        sb.AppendLine("    __ps_run(\"netsh interface ipv4 delete route 0.0.0.0/0 interface=\\\"\" + __ps_routeIf + \"\\\" store=active\");");
        sb.AppendLine("    var __ps_dnsDel = __ps_parsePushedDns();");
        sb.AppendLine("    for (var __ps_dd = 0; __ps_dd < __ps_dnsDel.length; __ps_dd++) {");
        sb.AppendLine("        __ps_run(\"netsh interface ipv4 delete route \" + __ps_dnsDel[__ps_dd] + \"/32 interface=\\\"\" + __ps_routeIf + \"\\\" store=active\");");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine("if (__ps_reason === \"connect\" || __ps_reason === \"reconnect\") {");
        sb.AppendLine("    var __ps_finalMeta = __ps_buildMetaLine();");
        sb.AppendLine($"    __ps_writeMeta([__ps_finalMeta, \"{OpenConnectRuntimeReadyMarker}\"]);");
        sb.AppendLine($"    WScript.Echo(\"{OpenConnectRuntimeReadyMarker}\");");
        sb.AppendLine("} else if (__ps_reason === \"disconnect\") {");
        sb.AppendLine("    __ps_deleteMeta();");
        sb.AppendLine("}");
        sb.AppendLine("WScript.Quit(0);");
        sb.AppendLine("]]></script>");
        sb.AppendLine("</job>");
        return sb.ToString();
    }

    /// <summary>
    /// Builds an idempotent PowerShell script that synchronizes Windows NRPT (Name Resolution Policy Table)
    /// split-DNS rules for OS-adapter VPN domains so both browsers and native Windows applications resolve
    /// internal-only VPN domains (e.g. <c>phyvr.tongji.edu.cn</c>) via the VPN DNS without hijacking global DNS.
    /// Passing <c>null</c> removes all Proxy Starter NRPT rules and flushes the Windows DNS cache.
    /// </summary>
    public static string BuildWindowsNrptSyncScript(VpnRoutingPolicy? policy)
    {
        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'SilentlyContinue'");
        sb.AppendLine($"Get-DnsClientNrptRule | Where-Object {{ $_.Comment -eq {EscapePowerShellSingleQuoted(WindowsNrptComment)} }} | Remove-DnsClientNrptRule -Force | Out-Null");

        if (policy is { UsesOsAdapter: true }
            && policy.DnsServers.Count > 0
            && (policy.ExactDomains.Count > 0 || policy.DomainSuffixes.Count > 0))
        {
            var dnsIps = ExtractDnsServerIps(policy.DnsServers);
            if (dnsIps.Count > 0)
            {
                var dnsArrayLiteral = "@(" + string.Join(",", dnsIps.Select(EscapePowerShellSingleQuoted)) + ")";
                var addedNamespaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                void AddNrptRule(string ns, string serversLiteral)
                {
                    if (!string.IsNullOrWhiteSpace(ns) && addedNamespaces.Add(ns))
                    {
                        sb.AppendLine(
                            $"Add-DnsClientNrptRule -Namespace {EscapePowerShellSingleQuoted(ns)} -NameServers {serversLiteral} -Comment {EscapePowerShellSingleQuoted(WindowsNrptComment)} | Out-Null");
                    }
                }

                // Keep VPN gateway hostname itself on direct public DNS if it falls under a configured VPN suffix.
                if (!policy.IsGatewayIp
                    && !string.IsNullOrWhiteSpace(policy.GatewayHost)
                    && IsHostMatchedByVpnDomainRules(policy.GatewayHost, policy))
                {
                    AddNrptRule(policy.GatewayHost, "@('223.5.5.5','119.29.29.29')");
                }

                foreach (var exact in policy.ExactDomains)
                {
                    AddNrptRule(exact, dnsArrayLiteral);
                }

                foreach (var suffix in policy.DomainSuffixes)
                {
                    AddNrptRule($".{suffix}", dnsArrayLiteral);
                    AddNrptRule(suffix, dnsArrayLiteral);
                }
            }
        }

        sb.AppendLine("Clear-DnsClientCache | Out-Null");
        return sb.ToString();
    }

    private static List<string> ExtractDnsServerIps(IReadOnlyList<string> rawServers)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in rawServers)
        {
            var candidate = raw.Trim();
            var hashIndex = candidate.IndexOf('#');
            if (hashIndex >= 0)
            {
                candidate = candidate[..hashIndex].Trim();
            }

            if (IPAddress.TryParse(candidate, out var directIp))
            {
                var text = directIp.ToString();
                if (seen.Add(text))
                {
                    result.Add(text);
                }

                continue;
            }

            if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
                && IPAddress.TryParse(uri.Host.Trim('[', ']'), out var uriIp))
            {
                var text = uriIp.ToString();
                if (seen.Add(text))
                {
                    result.Add(text);
                }
            }
        }

        return result;
    }

    private static string EscapeJsString(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '"':
                    sb.Append("\\\"");
                    break;
                case '\r':
                case '\n':
                    break;
                default:
                    if (ch > 127)
                    {
                        sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(ch);
                    }
                    break;
            }
        }

        return sb.ToString();
    }

    public static List<string> BuildOpenVpnArguments(VpnProfile profile, VpnRoutingPolicy policy, string? authUserPassFile = null)
    {
        var args = new List<string>();

        if (!string.IsNullOrWhiteSpace(profile.ConfigFilePath))
        {
            args.Add("--config");
            args.Add(profile.ConfigFilePath.Trim());
        }

        if (!string.IsNullOrWhiteSpace(authUserPassFile))
        {
            args.Add("--auth-user-pass");
            args.Add(authUserPassFile);
        }

        if (profile.SplitTunnelOnly)
        {
            // Ignore server's push "redirect-gateway def1" so OpenVPN never hijacks proxy traffic.
            args.Add("--route-nopull");

            foreach (var cidr in policy.IpCidrsV4)
            {
                if (TrySplitIpv4Cidr(cidr, out var network, out var netmask, out _))
                {
                    args.Add("--route");
                    args.Add(network);
                    args.Add(netmask);
                }
            }

            // High-metric fallback default route on the OpenVPN adapter so interface-bound domain
            // routing (Mihomo interface-name / sing-box bind_interface) can reach public-IP domains.
            args.Add("--route");
            args.Add("0.0.0.0");
            args.Add("0.0.0.0");
            args.Add("vpn_gateway");
            args.Add("9000");

            foreach (var cidr6 in policy.IpCidrsV6)
            {
                args.Add("--route-ipv6");
                args.Add(cidr6);
            }
        }

        return args;
    }

    /// <summary>
    /// Imports a standard WireGuard .conf file into a split-tunnel <see cref="VpnProfile"/>.
    /// </summary>
    public static VpnProfile ParseWireGuardConfig(string content, string fallbackName = "WireGuard VPN")
    {
        var profile = new VpnProfile
        {
            Name = string.IsNullOrWhiteSpace(fallbackName) ? "WireGuard VPN" : fallbackName.Trim(),
            Protocol = VpnProtocolType.WireGuard,
            Port = 51820,
            SplitTunnelOnly = true,
            RouteCidrs = VpnProfile.DefaultIntranetCidrs
        };

        var section = string.Empty;
        var allowedIps = new List<string>();

        foreach (var rawLine in content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#') || line.StartsWith(';'))
            {
                continue;
            }

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1].Trim().ToLowerInvariant();
                continue;
            }

            var eqIndex = line.IndexOf('=');
            if (eqIndex <= 0)
            {
                continue;
            }

            var key = line[..eqIndex].Trim().ToLowerInvariant();
            var value = line[(eqIndex + 1)..].Trim();

            if (section == "interface")
            {
                switch (key)
                {
                    case "privatekey":
                        profile.SetWireGuardPrivateKey(value);
                        break;
                    case "address":
                        profile.WireGuardLocalAddress = value;
                        break;
                    case "dns":
                        profile.DnsServers = string.Join("\n", SplitTokens(value));
                        break;
                    case "mtu" when int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mtu):
                        profile.WireGuardMtu = mtu;
                        break;
                }
            }
            else if (section == "peer")
            {
                switch (key)
                {
                    case "publickey":
                        profile.WireGuardPeerPublicKey = value;
                        break;
                    case "presharedkey":
                        profile.SetWireGuardPsk(value);
                        break;
                    case "endpoint":
                        ParseHostPort(value, out var host, out var port);
                        profile.Server = host;
                        if (port > 0)
                        {
                            profile.Port = port;
                        }
                        break;
                    case "allowedips":
                        allowedIps.AddRange(SplitTokens(value));
                        break;
                }
            }
        }

        // Filter out catch-all 0.0.0.0/0 and ::/0 when importing so split-tunneling protects the proxy by default!
        var specificSubnets = allowedIps
            .Where(ip => !string.Equals(ip, "0.0.0.0/0", StringComparison.OrdinalIgnoreCase)
                         && !string.Equals(ip, "::/0", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (specificSubnets.Count > 0)
        {
            profile.RouteCidrs = string.Join("\n", specificSubnets);
        }

        return profile;
    }

    public static string ExtractGatewayHost(VpnProfile profile)
    {
        var server = profile.Server?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(server))
        {
            return string.Empty;
        }

        if (Uri.TryCreate(server, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            return uri.Host.Trim('[', ']');
        }

        if (Uri.TryCreate("https://" + server, UriKind.Absolute, out var guessed) && !string.IsNullOrWhiteSpace(guessed.Host))
        {
            return guessed.Host.Trim('[', ']');
        }

        return server.Trim('[', ']');
    }

    private static string BuildSslEndpoint(VpnProfile profile, VpnRoutingPolicy policy)
    {
        var raw = profile.Server.Trim();
        if (raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return raw;
        }

        var host = policy.GatewayHost;
        if (host.Contains(':') && !host.StartsWith('['))
        {
            host = $"[{host}]";
        }

        return profile.Port is > 0 and not 443
            ? $"https://{host}:{profile.Port}"
            : $"https://{host}";
    }

    internal static bool TrySplitIpv4Cidr(string cidr, out string network, out string netmask, out int prefixLength)
    {
        network = string.Empty;
        netmask = string.Empty;
        prefixLength = 0;

        var parts = cidr.Split('/', 2);
        if (parts.Length != 2
            || !IPAddress.TryParse(parts[0], out var ip)
            || ip.AddressFamily != AddressFamily.InterNetwork
            || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var prefix)
            || prefix is < 0 or > 32)
        {
            return false;
        }

        var maskValue = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
        var maskBytes = new[]
        {
            (byte)((maskValue >> 24) & 0xFF),
            (byte)((maskValue >> 16) & 0xFF),
            (byte)((maskValue >> 8) & 0xFF),
            (byte)(maskValue & 0xFF)
        };

        var ipBytes = ip.GetAddressBytes();
        var networkBytes = new byte[4];
        for (var i = 0; i < 4; i++)
        {
            networkBytes[i] = (byte)(ipBytes[i] & maskBytes[i]);
        }

        network = new IPAddress(networkBytes).ToString();
        netmask = new IPAddress(maskBytes).ToString();
        prefixLength = prefix;
        return true;
    }

    internal static string ConvertIpv4CidrToWinInetWildcard(string cidr)
    {
        if (!TrySplitIpv4Cidr(cidr, out var network, out _, out var prefix))
        {
            return string.Empty;
        }

        var octets = network.Split('.');
        if (octets.Length != 4)
        {
            return string.Empty;
        }

        return prefix switch
        {
            32 => network,
            >= 24 => $"{octets[0]}.{octets[1]}.{octets[2]}.*",
            >= 16 => $"{octets[0]}.{octets[1]}.*",
            >= 8 => $"{octets[0]}.*",
            _ => string.Empty
        };
    }

    private static (string? Ipv4, string? Ipv6) ParseWireGuardLocalIps(string? raw)
    {
        string? ipv4 = null;
        string? ipv6 = null;
        foreach (var token in SplitTokens(raw))
        {
            var ipPart = token.Split('/', 2)[0].Trim();
            if (!IPAddress.TryParse(ipPart, out var address))
            {
                continue;
            }

            if (address.AddressFamily == AddressFamily.InterNetwork && ipv4 is null)
            {
                ipv4 = address.ToString();
            }
            else if (address.AddressFamily == AddressFamily.InterNetworkV6 && ipv6 is null)
            {
                ipv6 = address.ToString();
            }
        }

        return (ipv4, ipv6);
    }

    private static int[]? ParseWireGuardReserved(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var parts = SplitTokens(raw);
        if (parts.Count != 3)
        {
            return null;
        }

        var values = new int[3];
        for (var i = 0; i < 3; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var num) || num is < 0 or > 255)
            {
                return null;
            }

            values[i] = num;
        }

        return values;
    }

    private static string EnsureHostCidr(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Contains('/'))
        {
            return TryNormalizeCidr(trimmed, out var normalized, out _) ? normalized : string.Empty;
        }

        if (IPAddress.TryParse(trimmed, out var ip))
        {
            return ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"{ip}/128" : $"{ip}/32";
        }

        return string.Empty;
    }

    private static bool TryNormalizeCidr(string input, out string normalized, out bool isIpv6)
    {
        normalized = string.Empty;
        isIpv6 = false;
        var trimmed = input.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return false;
        }

        if (trimmed.Contains('/'))
        {
            var parts = trimmed.Split('/', 2);
            if (IPAddress.TryParse(parts[0].Trim(), out var addr)
                && int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var prefix))
            {
                isIpv6 = addr.AddressFamily == AddressFamily.InterNetworkV6;
                var max = isIpv6 ? 128 : 32;
                if (prefix >= 0 && prefix <= max)
                {
                    normalized = $"{addr}/{prefix}";
                    return true;
                }
            }

            return false;
        }

        if (IPAddress.TryParse(trimmed, out var single))
        {
            isIpv6 = single.AddressFamily == AddressFamily.InterNetworkV6;
            normalized = isIpv6 ? $"{single}/128" : $"{single}/32";
            return true;
        }

        return false;
    }

    private static string NormalizeHost(string input)
    {
        var trimmed = input.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return string.Empty;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.DnsSafeHost))
        {
            return uri.DnsSafeHost.Trim().Trim('.');
        }

        if (Uri.TryCreate("http://" + trimmed, UriKind.Absolute, out var guessed) && !string.IsNullOrWhiteSpace(guessed.DnsSafeHost))
        {
            return guessed.DnsSafeHost.Trim().Trim('.');
        }

        return trimmed.Trim('*', '.');
    }

    private static void ParseHostPort(string endpoint, out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        var trimmed = endpoint.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return;
        }

        if (trimmed.StartsWith('['))
        {
            var endBracket = trimmed.IndexOf(']');
            if (endBracket > 1)
            {
                host = trimmed[1..endBracket];
                if (endBracket + 2 <= trimmed.Length && trimmed[endBracket + 1] == ':')
                {
                    int.TryParse(trimmed[(endBracket + 2)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out port);
                }

                return;
            }
        }

        var lastColon = trimmed.LastIndexOf(':');
        if (lastColon > 0 && trimmed.IndexOf(':') == lastColon)
        {
            host = trimmed[..lastColon].Trim();
            int.TryParse(trimmed[(lastColon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out port);
            return;
        }

        host = trimmed;
    }

    private static List<string> SplitTokens(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new List<string>();
        }

        return raw.Split(new[] { '\r', '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => !string.IsNullOrWhiteSpace(line) && !line.StartsWith('#'))
            .ToList();
    }

    private static string EscapePowerShellSingleQuoted(string value)
    {
        return "'" + (value ?? string.Empty).Replace("'", "''", StringComparison.Ordinal) + "'";
    }
}

public sealed class OpenConnectPromptState
{
    public bool PasswordSentOnStdin { get; init; }
    public int AuthGroupReplies { get; set; }
    public int UsernameReplies { get; set; }
    public int PasswordReplies { get; set; }
    public int OtpReplies { get; set; }
    public int CertReplies { get; set; }
}

public enum OpenConnectPromptAction
{
    None,
    Reply,
    AbortMissingInput
}

public readonly record struct OpenConnectPromptDecision(
    OpenConnectPromptAction Action,
    string Reply = "",
    string? DiagnosticMessage = null);

