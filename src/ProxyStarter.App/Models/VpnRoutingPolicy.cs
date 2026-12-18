using System.Collections.Generic;

namespace ProxyStarter.App.Models;

/// <summary>
/// Normalized active VPN routing policy consumed by Mihomo ConfigWriter,
/// SingBoxConfigWriter, and SystemProxyService to guarantee seamless VPN + Proxy coexistence.
/// </summary>
public sealed class VpnRoutingPolicy
{
    public required VpnProfile Profile { get; init; }
    public required string EffectiveAdapterName { get; init; }
    public required string GatewayHost { get; init; }
    public required bool IsGatewayIp { get; init; }
    public required IReadOnlyList<string> ExactDomains { get; init; }
    public required IReadOnlyList<string> DomainSuffixes { get; init; }
    public required IReadOnlyList<string> DomainKeywords { get; init; }
    public required IReadOnlyList<string> IpCidrsV4 { get; init; }
    public required IReadOnlyList<string> IpCidrsV6 { get; init; }
    public required IReadOnlyList<string> DnsServers { get; init; }
    public IReadOnlyList<string> ResolvedGatewayIps { get; init; } = System.Array.Empty<string>();
    public IReadOnlyList<string> PushedDnsServers { get; init; } = System.Array.Empty<string>();

    public bool UsesCoreWireGuardOutbound => VpnProtocols.UsesCoreTunnel(Profile.Protocol);
    public bool UsesOsAdapter => !UsesCoreWireGuardOutbound;
    public bool HasCoreVpnOutbound => UsesCoreWireGuardOutbound
        || (UsesOsAdapter && !string.IsNullOrWhiteSpace(EffectiveAdapterName));
}
