using System;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using ProxyStarter.App.Helpers;

namespace ProxyStarter.App.Models;

public partial class VpnProfile : ObservableObject
{
    public const string DefaultIntranetCidrs = "10.0.0.0/8\n172.16.0.0/12\n192.168.0.0/16";

    [ObservableProperty]
    private string _id = Guid.NewGuid().ToString("N");

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private VpnProtocolType _protocol = VpnProtocolType.ArraySsl;

    /// <summary>Sub-protocol used when Protocol is OpenConnect (e.g. anyconnect, gp, fortinet, pulse, array).</summary>
    [ObservableProperty]
    private string _openConnectProtocol = "anyconnect";

    [ObservableProperty]
    private string _server = string.Empty;

    [ObservableProperty]
    private int _port = 443;

    [ObservableProperty]
    private string _username = string.Empty;

    /// <summary>DPAPI-protected VPN password.</summary>
    public string ProtectedPassword { get; set; } = string.Empty;

    /// <summary>Array Networks Virtual Site / OpenConnect authgroup / Windows domain realm.</summary>
    [ObservableProperty]
    private string _realmOrGroup = string.Empty;

    /// <summary>DPAPI-protected L2TP/IPsec pre-shared key.</summary>
    public string ProtectedPreSharedKey { get; set; } = string.Empty;

    [ObservableProperty]
    private bool _skipCertVerify;

    /// <summary>Optional custom client executable path (e.g. openconnect.exe, openvpn.exe, MotionPro CLI).</summary>
    [ObservableProperty]
    private string _clientExecutablePath = string.Empty;

    /// <summary>Optional config file path (e.g. .ovpn profile for OpenVPN).</summary>
    [ObservableProperty]
    private string _configFilePath = string.Empty;

    /// <summary>DPAPI-protected WireGuard client private key.</summary>
    public string ProtectedWireGuardPrivateKey { get; set; } = string.Empty;

    [ObservableProperty]
    private string _wireGuardPeerPublicKey = string.Empty;

    /// <summary>DPAPI-protected optional WireGuard preshared key.</summary>
    public string ProtectedWireGuardPsk { get; set; } = string.Empty;

    /// <summary>Comma-separated WireGuard local interface IP/CIDR addresses (e.g. 10.66.0.2/32).</summary>
    [ObservableProperty]
    private string _wireGuardLocalAddress = "10.66.0.2/32";

    [ObservableProperty]
    private int _wireGuardMtu = 1280;

    /// <summary>Optional comma-separated 3-byte reserved header for WireGuard (e.g. 0,0,0).</summary>
    [ObservableProperty]
    private string _wireGuardReserved = string.Empty;

    /// <summary>
    /// When true (default), enforces split-tunneling so ONLY configured intranet domains/CIDRs
    /// traverse the VPN while all other traffic continues using the proxy core.
    /// </summary>
    [ObservableProperty]
    private bool _splitTunnelOnly = true;

    /// <summary>Newline- or comma-separated intranet domains/suffixes (e.g. *.corp.local, oa.company.com).</summary>
    [ObservableProperty]
    private string _routeDomains = string.Empty;

    /// <summary>Newline- or comma-separated intranet IP/CIDR subnets routed through the VPN.</summary>
    [ObservableProperty]
    private string _routeCidrs = DefaultIntranetCidrs;

    /// <summary>Optional newline- or comma-separated intranet DNS servers used for RouteDomains.</summary>
    [ObservableProperty]
    private string _dnsServers = string.Empty;

    /// <summary>Optional Windows network adapter name to bind direct intranet traffic in sing-box/routing.</summary>
    [ObservableProperty]
    private string _adapterName = string.Empty;

    [JsonIgnore]
    [ObservableProperty]
    private bool _isConnected;

    [JsonIgnore]
    [ObservableProperty]
    private bool _isConnecting;

    [JsonIgnore]
    [ObservableProperty]
    private string _statusText = string.Empty;

    /// <summary>Transient one-time 2FA/OTP token entered at connect time (never persisted).</summary>
    [JsonIgnore]
    public string TransientOtpCode { get; set; } = string.Empty;

    [JsonIgnore]
    public string ProtocolDisplayName => VpnProtocols.GetDisplayName(Protocol);

    [JsonIgnore]
    public string EndpointDisplay => string.IsNullOrWhiteSpace(Server)
        ? ConfigFilePath
        : Port > 0 ? $"{Server}:{Port}" : Server;

    [JsonIgnore]
    public string SplitModeSummary => SplitTunnelOnly ? "Split Tunnel + Proxy" : "Full Tunnel";

    partial void OnProtocolChanged(VpnProtocolType value)
    {
        OnPropertyChanged(nameof(ProtocolDisplayName));
    }

    partial void OnServerChanged(string value)
    {
        OnPropertyChanged(nameof(EndpointDisplay));
    }

    partial void OnPortChanged(int value)
    {
        OnPropertyChanged(nameof(EndpointDisplay));
    }

    partial void OnConfigFilePathChanged(string value)
    {
        OnPropertyChanged(nameof(EndpointDisplay));
    }

    partial void OnSplitTunnelOnlyChanged(bool value)
    {
        OnPropertyChanged(nameof(SplitModeSummary));
    }

    public string GetPassword() => SecretProtector.Unprotect(ProtectedPassword);
    public void SetPassword(string? plain) => ProtectedPassword = SecretProtector.Protect(plain);

    public string GetPreSharedKey() => SecretProtector.Unprotect(ProtectedPreSharedKey);
    public void SetPreSharedKey(string? plain) => ProtectedPreSharedKey = SecretProtector.Protect(plain);

    public string GetWireGuardPrivateKey() => SecretProtector.Unprotect(ProtectedWireGuardPrivateKey);
    public void SetWireGuardPrivateKey(string? plain) => ProtectedWireGuardPrivateKey = SecretProtector.Protect(plain);

    public string GetWireGuardPsk() => SecretProtector.Unprotect(ProtectedWireGuardPsk);
    public void SetWireGuardPsk(string? plain) => ProtectedWireGuardPsk = SecretProtector.Protect(plain);

    public VpnProfile Clone()
    {
        return new VpnProfile
        {
            Id = Id,
            Name = Name,
            Protocol = Protocol,
            OpenConnectProtocol = OpenConnectProtocol,
            Server = Server,
            Port = Port,
            Username = Username,
            ProtectedPassword = ProtectedPassword,
            RealmOrGroup = RealmOrGroup,
            ProtectedPreSharedKey = ProtectedPreSharedKey,
            SkipCertVerify = SkipCertVerify,
            ClientExecutablePath = ClientExecutablePath,
            ConfigFilePath = ConfigFilePath,
            ProtectedWireGuardPrivateKey = ProtectedWireGuardPrivateKey,
            WireGuardPeerPublicKey = WireGuardPeerPublicKey,
            ProtectedWireGuardPsk = ProtectedWireGuardPsk,
            WireGuardLocalAddress = WireGuardLocalAddress,
            WireGuardMtu = WireGuardMtu,
            WireGuardReserved = WireGuardReserved,
            SplitTunnelOnly = SplitTunnelOnly,
            RouteDomains = RouteDomains,
            RouteCidrs = RouteCidrs,
            DnsServers = DnsServers,
            AdapterName = AdapterName,
            IsConnected = IsConnected,
            IsConnecting = IsConnecting,
            StatusText = StatusText
        };
    }
}
