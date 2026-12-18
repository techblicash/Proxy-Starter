using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using ProxyStarter.App.Helpers;
using ProxyStarter.App.Models;
using Wpf.Ui.Controls;

namespace ProxyStarter.App.Views;

public partial class VpnProfileDialog : FluentWindow
{
    private string _profileId = Guid.NewGuid().ToString("N");
    private bool _isEditMode;

    public VpnProfile? ResultProfile { get; private set; }

    public VpnProfileDialog()
    {
        InitializeComponent();
        PopulateProtocols();
        RouteCidrsBox.Text = VpnProfile.DefaultIntranetCidrs;
        UpdateMaxHeightForWorkArea();
        Loaded += (_, _) => UpdateMaxHeightForWorkArea();
    }

    private void OnDialogContentPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is DependencyObject scope)
        {
            MouseWheelScrollHelper.HandlePreviewMouseWheel(scope, e, DialogScrollViewer);
        }
    }

    public void LoadProfile(VpnProfile existing)
    {
        _isEditMode = true;
        _profileId = string.IsNullOrWhiteSpace(existing.Id) ? Guid.NewGuid().ToString("N") : existing.Id;

        var editTitle = GetString("Text_EditVpnProfile", "Edit VPN Profile");
        Title = editTitle;
        HeaderText.Text = editTitle;
        ConfirmButton.Content = GetString("Text_Save", "Save");

        NameBox.Text = existing.Name;
        ProtocolCombo.SelectedValue = existing.Protocol;
        ServerBox.Text = existing.Server;
        PortBox.Text = existing.Port > 0
            ? existing.Port.ToString(CultureInfo.InvariantCulture)
            : VpnProtocols.GetDefaultPort(existing.Protocol).ToString(CultureInfo.InvariantCulture);

        OpenConnectSubProtocolCombo.SelectedItem = string.IsNullOrWhiteSpace(existing.OpenConnectProtocol)
            ? "anyconnect"
            : existing.OpenConnectProtocol;

        RealmBox.Text = existing.RealmOrGroup;
        UsernameBox.Text = existing.Username;
        PasswordBox.Password = existing.GetPassword();
        PskBox.Password = existing.GetPreSharedKey();
        SkipCertVerifyBox.IsChecked = existing.SkipCertVerify;
        ClientExeBox.Text = existing.ClientExecutablePath;
        ConfigFileBox.Text = existing.ConfigFilePath;

        WgPrivateKeyBox.Password = existing.GetWireGuardPrivateKey();
        WgPeerPublicKeyBox.Text = existing.WireGuardPeerPublicKey;
        WgPskBox.Password = existing.GetWireGuardPsk();
        WgLocalAddressBox.Text = existing.WireGuardLocalAddress;
        WgMtuBox.Text = existing.WireGuardMtu.ToString(CultureInfo.InvariantCulture);
        WgReservedBox.Text = existing.WireGuardReserved;

        SplitTunnelBox.IsChecked = existing.SplitTunnelOnly;
        RouteDomainsBox.Text = existing.RouteDomains;
        RouteCidrsBox.Text = existing.RouteCidrs;
        DnsServersBox.Text = existing.DnsServers;
        AdapterNameBox.Text = existing.AdapterName;

        ApplyProtocolVisibility(existing.Protocol, resetPort: false);
    }

    private void PopulateProtocols()
    {
        var options = new List<VpnProtocolOption>
        {
            new(VpnProtocolType.ArraySsl, VpnProtocols.GetDisplayName(VpnProtocolType.ArraySsl),
                GetString("Text_VpnHint_ArraySsl", "Array Networks AG SSL VPN (MotionPro compatible via OpenConnect --protocol=array).")),
            new(VpnProtocolType.OpenConnect, VpnProtocols.GetDisplayName(VpnProtocolType.OpenConnect),
                GetString("Text_VpnHint_OpenConnect", "Enterprise SSL VPN (AnyConnect / GlobalProtect / Fortinet / Pulse) via OpenConnect.")),
            new(VpnProtocolType.Sstp, VpnProtocols.GetDisplayName(VpnProtocolType.Sstp),
                GetString("Text_VpnHint_Sstp", "Windows built-in SSTP over HTTPS/443 with Split Tunneling enabled.")),
            new(VpnProtocolType.Ikev2, VpnProtocols.GetDisplayName(VpnProtocolType.Ikev2),
                GetString("Text_VpnHint_Ikev2", "Windows built-in IKEv2/IPsec with Split Tunneling enabled.")),
            new(VpnProtocolType.L2tpIpsec, VpnProtocols.GetDisplayName(VpnProtocolType.L2tpIpsec),
                GetString("Text_VpnHint_L2tp", "Windows built-in L2TP/IPsec with Pre-Shared Key and Split Tunneling.")),
            new(VpnProtocolType.Pptp, VpnProtocols.GetDisplayName(VpnProtocolType.Pptp),
                GetString("Text_VpnHint_Pptp", "Windows built-in PPTP with Split Tunneling.")),
            new(VpnProtocolType.WireGuard, VpnProtocols.GetDisplayName(VpnProtocolType.WireGuard),
                GetString("Text_VpnHint_WireGuard", "Runs natively inside Mihomo / sing-box as a dedicated VPN outbound — zero route conflicts.")),
            new(VpnProtocolType.OpenVpn, VpnProtocols.GetDisplayName(VpnProtocolType.OpenVpn),
                GetString("Text_VpnHint_OpenVpn", "OpenVPN client launched with --route-nopull and explicit intranet split routes."))
        };

        ProtocolCombo.ItemsSource = options;
        ProtocolCombo.SelectedIndex = 0;

        OpenConnectSubProtocolCombo.ItemsSource = VpnProtocols.OpenConnectSubProtocols;
        OpenConnectSubProtocolCombo.SelectedIndex = 0;

        ApplyProtocolVisibility(VpnProtocolType.ArraySsl, resetPort: true);
    }

    private void OnProtocolSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProtocolCombo.SelectedItem is VpnProtocolOption option)
        {
            ProtocolHintText.Text = option.Description;
            ApplyProtocolVisibility(option.Protocol, resetPort: !_isEditMode);
        }
    }

    private void ApplyProtocolVisibility(VpnProtocolType protocol, bool resetPort)
    {
        if (resetPort)
        {
            PortBox.Text = VpnProtocols.GetDefaultPort(protocol).ToString(CultureInfo.InvariantCulture);
        }

        var isWireGuard = protocol == VpnProtocolType.WireGuard;
        var isOpenVpn = protocol == VpnProtocolType.OpenVpn;
        var isOpenConnectFamily = VpnProtocols.UsesOpenConnect(protocol);
        var isL2tp = protocol == VpnProtocolType.L2tpIpsec;

        ServerPanel.Visibility = isOpenVpn ? Visibility.Collapsed : Visibility.Visible;
        OpenConnectSubProtocolPanel.Visibility = protocol == VpnProtocolType.OpenConnect ? Visibility.Visible : Visibility.Collapsed;
        RealmPanel.Visibility = isOpenConnectFamily ? Visibility.Visible : Visibility.Collapsed;
        CredentialsPanel.Visibility = isWireGuard ? Visibility.Collapsed : Visibility.Visible;
        PskPanel.Visibility = isL2tp ? Visibility.Visible : Visibility.Collapsed;
        WireGuardPanel.Visibility = isWireGuard ? Visibility.Visible : Visibility.Collapsed;
        ConfigFilePanel.Visibility = isOpenVpn ? Visibility.Visible : Visibility.Collapsed;
        ClientExecutablePanel.Visibility = (isOpenConnectFamily || isOpenVpn) ? Visibility.Visible : Visibility.Collapsed;
        SkipCertVerifyBox.Visibility = isOpenConnectFamily ? Visibility.Visible : Visibility.Collapsed;
        AdapterNamePanel.Visibility = isWireGuard ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnBrowseConfigClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "OpenVPN Config (*.ovpn;*.conf)|*.ovpn;*.conf|All Files (*.*)|*.*"
        };

        if (dialog.ShowDialog(this) == true)
        {
            ConfigFileBox.Text = dialog.FileName;
        }
    }

    private void OnBrowseClientExeClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Executable (*.exe)|*.exe|All Files (*.*)|*.*"
        };

        if (dialog.ShowDialog(this) == true)
        {
            ClientExeBox.Text = dialog.FileName;
        }
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        var protocol = ProtocolCombo.SelectedValue is VpnProtocolType selected
            ? selected
            : VpnProtocolType.ArraySsl;

        var server = ServerBox.Text.Trim();
        var configFile = ConfigFileBox.Text.Trim();

        if (protocol == VpnProtocolType.OpenVpn)
        {
            if (string.IsNullOrWhiteSpace(configFile))
            {
                return;
            }
        }
        else if (string.IsNullOrWhiteSpace(server))
        {
            return;
        }

        if (protocol == VpnProtocolType.WireGuard
            && (string.IsNullOrWhiteSpace(WgPrivateKeyBox.Password) || string.IsNullOrWhiteSpace(WgPeerPublicKeyBox.Text)))
        {
            return;
        }

        var name = NameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            name = !string.IsNullOrWhiteSpace(server)
                ? server
                : System.IO.Path.GetFileNameWithoutExtension(configFile);
        }

        var port = int.TryParse(PortBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPort)
                   && parsedPort is >= 1 and <= 65535
            ? parsedPort
            : VpnProtocols.GetDefaultPort(protocol);

        var mtu = int.TryParse(WgMtuBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedMtu)
                  && parsedMtu is >= 576 and <= 9000
            ? parsedMtu
            : 1280;

        var profile = new VpnProfile
        {
            Id = _profileId,
            Name = name,
            Protocol = protocol,
            OpenConnectProtocol = OpenConnectSubProtocolCombo.SelectedItem as string ?? "anyconnect",
            Server = server,
            Port = port,
            Username = UsernameBox.Text.Trim(),
            RealmOrGroup = RealmBox.Text.Trim(),
            SkipCertVerify = SkipCertVerifyBox.IsChecked == true,
            ClientExecutablePath = ClientExeBox.Text.Trim(),
            ConfigFilePath = configFile,
            WireGuardPeerPublicKey = WgPeerPublicKeyBox.Text.Trim(),
            WireGuardLocalAddress = string.IsNullOrWhiteSpace(WgLocalAddressBox.Text) ? "10.66.0.2/32" : WgLocalAddressBox.Text.Trim(),
            WireGuardMtu = mtu,
            WireGuardReserved = WgReservedBox.Text.Trim(),
            SplitTunnelOnly = SplitTunnelBox.IsChecked != false,
            RouteDomains = RouteDomainsBox.Text.Trim(),
            RouteCidrs = RouteCidrsBox.Text.Trim(),
            DnsServers = DnsServersBox.Text.Trim(),
            AdapterName = AdapterNameBox.Text.Trim()
        };

        profile.SetPassword(PasswordBox.Password);
        profile.SetPreSharedKey(PskBox.Password);
        profile.SetWireGuardPrivateKey(WgPrivateKeyBox.Password.Trim());
        profile.SetWireGuardPsk(WgPskBox.Password.Trim());

        ResultProfile = profile;
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private static string GetString(string key, string fallback)
    {
        return Application.Current?.TryFindResource(key) as string ?? fallback;
    }

    private void UpdateMaxHeightForWorkArea()
    {
        try
        {
            var max = SystemParameters.WorkArea.Height - 80;
            if (double.IsFinite(max) && max > 0)
            {
                MaxHeight = Math.Max(MinHeight, max);
            }
        }
        catch
        {
        }
    }
}
