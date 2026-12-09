using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace ProxyStarter.App.Services;

internal static class MihomoDnsConfig
{
    private static readonly string[] DomesticNameservers =
    {
        "223.5.5.5",
        "119.29.29.29"
    };

    private static readonly string[] EncryptedFallbackNameservers =
    {
        "https://1.1.1.1/dns-query",
        "https://8.8.8.8/dns-query",
        "tls://1.1.1.1:853",
        "tls://8.8.8.8:853"
    };

    private static readonly string[] VirtualAdapterKeywords =
    {
        "wintun",
        "mihomo",
        "sing-box",
        "tailscale",
        "wireguard",
        "zerotier",
        "vethernet",
        "hyper-v",
        "wsl",
        "docker",
        "vmware",
        "virtualbox",
        "loopback",
        "tap-windows",
        "openvpn"
    };

    public static Dictionary<string, object> Build(
        int listenPort = 1053, string listenHost = "127.0.0.1", bool? geoIpFiltering = null)
    {
        var defaultNameservers = GetBootstrapNameservers();
        return new Dictionary<string, object>
        {
            ["enable"] = true,
            ["listen"] = $"{listenHost}:{listenPort}",
            ["enhanced-mode"] = "fake-ip",
            ["fake-ip-range"] = "198.18.0.1/16",
            ["default-nameserver"] = defaultNameservers,
            ["nameserver"] = defaultNameservers,
            ["proxy-server-nameserver"] = defaultNameservers,
            ["fallback"] = EncryptedFallbackNameservers,
            ["fallback-filter"] = new Dictionary<string, object>
            {
                ["geoip"] = geoIpFiltering ?? GeoIpDatabaseHelper.HasDatabase(),
                ["geoip-code"] = "CN",
                ["ipcidr"] = new[] { "240.0.0.0/4", "0.0.0.0/32" }
            }
        };
    }

    private static string[] GetBootstrapNameservers()
    {
        var servers = new List<string>();
        try
        {
            foreach (var networkInterface in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!IsPhysicalActiveInterface(networkInterface))
                {
                    continue;
                }

                foreach (var address in networkInterface.GetIPProperties().DnsAddresses)
                {
                    if (!IsSafeUpstreamIpv4(address))
                    {
                        continue;
                    }

                    servers.Add(address.ToString());
                }
            }
        }
        catch
        {
        }

        servers.AddRange(DomesticNameservers);
        return servers
            .Where(server => !string.IsNullOrWhiteSpace(server))
            .Distinct()
            .ToArray();
    }

    internal static bool IsPhysicalActiveInterface(NetworkInterface networkInterface)
    {
        if (networkInterface.OperationalStatus != OperationalStatus.Up)
        {
            return false;
        }

        if (networkInterface.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
        {
            return false;
        }

        var descriptor = $"{networkInterface.Name} {networkInterface.Description}";
        foreach (var keyword in VirtualAdapterKeywords)
        {
            if (descriptor.Contains(keyword, System.StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool IsSafeUpstreamIpv4(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(address))
        {
            return false;
        }

        var bytes = address.GetAddressBytes();
        if (bytes.Length != 4)
        {
            return false;
        }

        // Exclude 0.0.0.0/8, 127.0.0.0/8, 169.254.0.0/16 (APIPA), and 198.18.0.0/15 (Fake-IP / benchmark).
        if (bytes[0] is 0 or 127)
        {
            return false;
        }

        if (bytes[0] == 169 && bytes[1] == 254)
        {
            return false;
        }

        if (bytes[0] == 198 && (bytes[1] == 18 || bytes[1] == 19))
        {
            return false;
        }

        return true;
    }
}
