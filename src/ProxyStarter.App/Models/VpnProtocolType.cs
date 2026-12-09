using System;
using System.Collections.Generic;

namespace ProxyStarter.App.Models;

public enum VpnProtocolType
{
    /// <summary>Array Networks SSL VPN (MotionPro AG Series L3VPN, via OpenConnect --protocol=array or MotionPro CLI).</summary>
    ArraySsl = 0,

    /// <summary>OpenConnect SSL VPN (Cisco AnyConnect, Palo Alto GlobalProtect, Fortinet, Pulse/Ivanti, Juniper, F5).</summary>
    OpenConnect = 1,

    /// <summary>Windows Native SSTP (Secure Socket Tunneling Protocol, HTTPS/443) with Split Tunneling.</summary>
    Sstp = 2,

    /// <summary>Windows Native IKEv2/IPsec with Split Tunneling.</summary>
    Ikev2 = 3,

    /// <summary>Windows Native L2TP/IPsec (Pre-Shared Key) with Split Tunneling.</summary>
    L2tpIpsec = 4,

    /// <summary>Windows Native PPTP with Split Tunneling.</summary>
    Pptp = 5,

    /// <summary>WireGuard running natively inside Mihomo / sing-box as a dedicated split-tunnel VPN outbound.</summary>
    WireGuard = 6,

    /// <summary>OpenVPN client launched with --route-nopull and explicit split-tunnel routes.</summary>
    OpenVpn = 7
}

public sealed record VpnProtocolOption(VpnProtocolType Protocol, string Label, string Description);

public static class VpnProtocols
{
    public static readonly IReadOnlyList<string> OpenConnectSubProtocols = new[]
    {
        "anyconnect",
        "gp",
        "fortinet",
        "pulse",
        "nc",
        "f5",
        "array"
    };

    public static bool IsWindowsNative(VpnProtocolType protocol) =>
        protocol is VpnProtocolType.Sstp
            or VpnProtocolType.Ikev2
            or VpnProtocolType.L2tpIpsec
            or VpnProtocolType.Pptp;

    public static bool UsesCoreTunnel(VpnProtocolType protocol) =>
        protocol == VpnProtocolType.WireGuard;

    public static bool UsesOpenConnect(VpnProtocolType protocol) =>
        protocol is VpnProtocolType.ArraySsl or VpnProtocolType.OpenConnect;

    public static int GetDefaultPort(VpnProtocolType protocol) => protocol switch
    {
        VpnProtocolType.ArraySsl => 443,
        VpnProtocolType.OpenConnect => 443,
        VpnProtocolType.Sstp => 443,
        VpnProtocolType.Ikev2 => 500,
        VpnProtocolType.L2tpIpsec => 1701,
        VpnProtocolType.Pptp => 1723,
        VpnProtocolType.WireGuard => 51820,
        VpnProtocolType.OpenVpn => 1194,
        _ => 443
    };

    public static string GetDisplayName(VpnProtocolType protocol) => protocol switch
    {
        VpnProtocolType.ArraySsl => "Array SSL VPN (MotionPro)",
        VpnProtocolType.OpenConnect => "SSL VPN (OpenConnect)",
        VpnProtocolType.Sstp => "SSTP (Windows)",
        VpnProtocolType.Ikev2 => "IKEv2 (Windows)",
        VpnProtocolType.L2tpIpsec => "L2TP/IPsec (Windows)",
        VpnProtocolType.Pptp => "PPTP (Windows)",
        VpnProtocolType.WireGuard => "WireGuard (Core Built-in)",
        VpnProtocolType.OpenVpn => "OpenVPN",
        _ => protocol.ToString()
    };

    public static string GetWindowsTunnelType(VpnProtocolType protocol) => protocol switch
    {
        VpnProtocolType.Sstp => "Sstp",
        VpnProtocolType.Ikev2 => "Ikev2",
        VpnProtocolType.L2tpIpsec => "L2tp",
        VpnProtocolType.Pptp => "Pptp",
        _ => throw new ArgumentOutOfRangeException(nameof(protocol), protocol, "Protocol is not a Windows native RAS VPN type.")
    };
}
