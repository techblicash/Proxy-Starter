using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using ProxyStarter.App.Models;
using ProxyStarter.App.Services;

namespace ProxyStarter.App.ViewModels;

public partial class VpnViewModel : ObservableObject, IDisposable
{
    private readonly VpnStore _vpnStore;
    private readonly VpnController _vpnController;
    private readonly CoreController _coreController;
    private readonly IDialogService _dialogService;
    private readonly LocalizationService _localizationService;
    private bool _disposed;

    public ObservableCollection<VpnProfile> Profiles { get; } = new();
    public ObservableCollection<string> RecentLogs { get; } = new();

    [ObservableProperty]
    private VpnProfile? _selectedProfile;

    [ObservableProperty]
    private bool _isConnected;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _activeVpnTitle = "Disconnected";

    [ObservableProperty]
    private string _activeVpnSubtitle = string.Empty;

    [ObservableProperty]
    private string _coexistenceStatusText = string.Empty;

    [ObservableProperty]
    private string _connectButtonLabel = "Connect";

    [ObservableProperty]
    private string _otpCode = string.Empty;

    [ObservableProperty]
    private bool _selectedSplitTunnelOnly = true;

    [ObservableProperty]
    private string _selectedRouteDomains = string.Empty;

    [ObservableProperty]
    private string _selectedRouteCidrs = string.Empty;

    [ObservableProperty]
    private string _selectedDnsServers = string.Empty;

    [ObservableProperty]
    private string _splitPreviewText = string.Empty;

    public bool HasSelectedProfile => SelectedProfile is not null;

    public bool CanPrepareSelectedClient =>
        SelectedProfile is not null
        && (VpnProtocols.UsesOpenConnect(SelectedProfile.Protocol) || SelectedProfile.Protocol == VpnProtocolType.OpenVpn);

    public VpnViewModel(
        VpnStore vpnStore,
        VpnController vpnController,
        CoreController coreController,
        IDialogService dialogService,
        LocalizationService localizationService)
    {
        _vpnStore = vpnStore;
        _vpnController = vpnController;
        _coreController = coreController;
        _dialogService = dialogService;
        _localizationService = localizationService;

        LoadProfiles();
        LoadLogs();
        RefreshStatusSummary();

        _vpnController.ConnectionChanged += OnVpnConnectionChanged;
        _vpnController.VpnLogReceived += OnVpnLogReceived;
        _vpnController.ClientExecutableConfigured += OnClientExecutableConfigured;
        _coreController.RunningChanged += OnCoreRunningChanged;
        _localizationService.LanguageChanged += OnLanguageChanged;
    }

    partial void OnSelectedProfileChanged(VpnProfile? value)
    {
        OnPropertyChanged(nameof(HasSelectedProfile));
        OnPropertyChanged(nameof(CanPrepareSelectedClient));
        if (value is null)
        {
            SelectedSplitTunnelOnly = true;
            SelectedRouteDomains = string.Empty;
            SelectedRouteCidrs = string.Empty;
            SelectedDnsServers = string.Empty;
            SplitPreviewText = string.Empty;
            return;
        }

        SelectedSplitTunnelOnly = value.SplitTunnelOnly;
        SelectedRouteDomains = value.RouteDomains;
        SelectedRouteCidrs = value.RouteCidrs;
        SelectedDnsServers = value.DnsServers;
        UpdateSplitPreview(value);
        RefreshConnectButtonLabel();
    }

    [RelayCommand]
    private void AddProfile()
    {
        var created = _dialogService.ShowAddVpnProfileDialog();
        if (created is null)
        {
            return;
        }

        Profiles.Add(created);
        PersistProfiles();
        SelectedProfile = created;
        SyncProfileStates();
    }

    [RelayCommand]
    private async Task EditSelectedAsync()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        var edited = _dialogService.ShowEditVpnProfileDialog(SelectedProfile);
        if (edited is null)
        {
            return;
        }

        var index = Profiles.IndexOf(SelectedProfile);
        if (index < 0)
        {
            return;
        }

        Profiles[index] = edited;
        SelectedProfile = edited;
        PersistProfiles();
        SyncProfileStates();

        if (_vpnController.ActiveProfile is { } active
            && string.Equals(active.Id, edited.Id, StringComparison.OrdinalIgnoreCase))
        {
            await _vpnController.RefreshActivePolicyAsync(edited);
        }
    }

    [RelayCommand]
    private async Task RemoveSelectedAsync()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        var target = SelectedProfile;
        var confirmed = await _dialogService.ShowConfirmAsync(
            _localizationService.GetString("Text_VpnDeleteTitle", "Delete VPN Profile"),
            string.Format(
                _localizationService.GetString("Text_VpnDeleteConfirm", "Delete VPN profile \"{0}\"?"),
                target.Name));

        if (!confirmed)
        {
            return;
        }

        if (_vpnController.ActiveProfile is { } active
            && string.Equals(active.Id, target.Id, StringComparison.OrdinalIgnoreCase))
        {
            await _vpnController.DisconnectAsync();
        }

        Profiles.Remove(target);
        SelectedProfile = Profiles.FirstOrDefault();
        PersistProfiles();
        RefreshStatusSummary();
    }

    [RelayCommand]
    private async Task ImportWireGuardAsync()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "WireGuard Config (*.conf)|*.conf|All Files (*.*)|*.*"
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            var content = await File.ReadAllTextAsync(dialog.FileName, Encoding.UTF8);
            var fallbackName = Path.GetFileNameWithoutExtension(dialog.FileName);
            var imported = VpnRoutingService.ParseWireGuardConfig(content, fallbackName);
            if (string.IsNullOrWhiteSpace(imported.Server)
                || string.IsNullOrWhiteSpace(imported.GetWireGuardPrivateKey())
                || string.IsNullOrWhiteSpace(imported.WireGuardPeerPublicKey))
            {
                await _dialogService.ShowErrorAsync(
                    DialogError.VpnImport,
                    "Missing Endpoint, PrivateKey, or PublicKey in WireGuard configuration file.");
                return;
            }

            Profiles.Add(imported);
            PersistProfiles();
            SelectedProfile = imported;
            SyncProfileStates();
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "VpnViewModel: ImportWireGuardAsync");
            await _dialogService.ShowErrorAsync(DialogError.VpnImport, ex.Message);
        }
    }

    [RelayCommand]
    private async Task ToggleConnectAsync()
    {
        if (IsBusy)
        {
            return;
        }

        var active = _vpnController.ActiveProfile;
        if (active is not null && (SelectedProfile is null || string.Equals(active.Id, SelectedProfile.Id, StringComparison.OrdinalIgnoreCase)))
        {
            await DisconnectAsync();
            return;
        }

        if (SelectedProfile is null)
        {
            return;
        }

        await ConnectProfileAsync(SelectedProfile);
    }

    [RelayCommand]
    private async Task ConnectSelectedAsync()
    {
        if (IsBusy || SelectedProfile is null)
        {
            return;
        }

        await ConnectProfileAsync(SelectedProfile);
    }

    [RelayCommand]
    private async Task DisconnectAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await _vpnController.DisconnectAsync();
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "VpnViewModel: DisconnectAsync");
            await _dialogService.ShowErrorAsync(DialogError.VpnOperation, ex.Message);
        }
        finally
        {
            IsBusy = false;
            RefreshStatusSummary();
        }
    }

    [RelayCommand]
    private async Task SaveSplitRulesAsync()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        try
        {
            SelectedProfile.SplitTunnelOnly = SelectedSplitTunnelOnly;
            SelectedProfile.RouteDomains = SelectedRouteDomains.Trim();
            SelectedProfile.RouteCidrs = SelectedRouteCidrs.Trim();
            SelectedProfile.DnsServers = SelectedDnsServers.Trim();

            PersistProfiles();
            UpdateSplitPreview(SelectedProfile);

            if (_vpnController.ActiveProfile is { } active
                && string.Equals(active.Id, SelectedProfile.Id, StringComparison.OrdinalIgnoreCase))
            {
                await _vpnController.RefreshActivePolicyAsync(SelectedProfile);
            }

            await _dialogService.ShowInfoAsync(
                _localizationService.GetString("Text_VpnSplitSavedTitle", "Split-Tunnel Rules Saved"),
                _localizationService.GetString("Text_VpnSplitSavedBody", "VPN split-tunnel rules have been saved and applied."));
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "VpnViewModel: SaveSplitRulesAsync");
            await _dialogService.ShowErrorAsync(DialogError.VpnSave, ex.Message);
        }
    }

    [RelayCommand]
    private void ClearLogs()
    {
        _vpnController.ClearLogs();
        RecentLogs.Clear();
    }

    [RelayCommand]
    private void CopyLogs()
    {
        if (RecentLogs.Count == 0)
        {
            return;
        }

        try
        {
            System.Windows.Clipboard.SetText(string.Join(Environment.NewLine, RecentLogs));
        }
        catch
        {
        }
    }

    private async Task ConnectProfileAsync(VpnProfile profile)
    {
        IsBusy = true;
        profile.IsConnecting = true;
        try
        {
            profile.TransientOtpCode = OtpCode.Trim();
            await _vpnController.ConnectAsync(profile);
            OtpCode = string.Empty;
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "VpnViewModel: ConnectProfileAsync");
            await _dialogService.ShowErrorAsync(DialogError.VpnOperation, ex.Message);
        }
        finally
        {
            profile.IsConnecting = false;
            profile.TransientOtpCode = string.Empty;
            IsBusy = false;
            RefreshStatusSummary();
        }
    }

    private void LoadProfiles()
    {
        Profiles.Clear();
        foreach (var profile in _vpnStore.Load())
        {
            Profiles.Add(profile);
        }

        SyncProfileStates();
        SelectedProfile = Profiles.FirstOrDefault(p => p.IsConnected) ?? Profiles.FirstOrDefault();
    }

    private void LoadLogs()
    {
        RecentLogs.Clear();
        foreach (var line in _vpnController.GetRecentLogs())
        {
            RecentLogs.Add(line);
        }
    }

    private void PersistProfiles()
    {
        try
        {
            _vpnStore.Save(Profiles);
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "VpnViewModel: PersistProfiles");
            _ = _dialogService.ShowErrorAsync(DialogError.VpnSave, ex.Message);
        }
    }

    private void SyncProfileStates()
    {
        var activeId = _vpnController.ActiveProfile?.Id;
        var connectedLabel = _localizationService.GetString("Text_VpnStatusConnected", "Connected");
        var disconnectedLabel = _localizationService.GetString("Text_VpnStatusDisconnected", "Disconnected");

        foreach (var item in Profiles)
        {
            var match = !string.IsNullOrWhiteSpace(activeId)
                        && string.Equals(item.Id, activeId, StringComparison.OrdinalIgnoreCase);
            item.IsConnected = match;
            item.StatusText = match ? connectedLabel : disconnectedLabel;
        }
    }

    private void RefreshStatusSummary()
    {
        SyncProfileStates();
        var active = _vpnController.ActiveProfile;
        IsConnected = active is not null;

        if (active is null)
        {
            ActiveVpnTitle = _localizationService.GetString("Text_VpnStatusDisconnected", "Disconnected");
            ActiveVpnSubtitle = _localizationService.GetString(
                "Text_VpnNoActiveHint",
                "Select a VPN profile below to connect with proxy split-tunnel coexistence.");
        }
        else
        {
            ActiveVpnTitle = active.Name;
            ActiveVpnSubtitle = $"{active.ProtocolDisplayName} · {active.EndpointDisplay}";
        }

        CoexistenceStatusText = BuildCoexistenceStatus(active, _coreController.IsRunning);
        RefreshConnectButtonLabel();

        if (SelectedProfile is not null)
        {
            UpdateSplitPreview(SelectedProfile);
        }
    }

    private string BuildCoexistenceStatus(VpnProfile? active, bool isProxyRunning)
    {
        if (active is null)
        {
            return isProxyRunning
                ? _localizationService.GetString("Text_VpnCoexist_ProxyOnly", "Proxy core is running · Ready for split-tunnel VPN")
                : _localizationService.GetString("Text_VpnCoexist_Idle", "Proxy core stopped · VPN disconnected");
        }

        if (active.SplitTunnelOnly)
        {
            return isProxyRunning
                ? _localizationService.GetString("Text_VpnCoexist_ActiveBoth", "Coexistence active: Intranet -> VPN, Other traffic -> Proxy Core")
                : _localizationService.GetString("Text_VpnCoexist_VpnSplitOnly", "Split-tunnel VPN active (Intranet -> VPN · Proxy core stopped)");
        }

        return _localizationService.GetString("Text_VpnCoexist_FullTunnel", "Full-tunnel VPN mode enabled");
    }

    private void RefreshConnectButtonLabel()
    {
        var active = _vpnController.ActiveProfile;
        var isSelectedConnected = active is not null
                                  && SelectedProfile is not null
                                  && string.Equals(active.Id, SelectedProfile.Id, StringComparison.OrdinalIgnoreCase);

        ConnectButtonLabel = isSelectedConnected
            ? _localizationService.GetString("Text_VpnDisconnect", "Disconnect")
            : _localizationService.GetString("Text_VpnConnect", "Connect");
    }

    private void UpdateSplitPreview(VpnProfile profile)
    {
        var policy = VpnRoutingService.BuildPolicy(profile);
        var domainCount = policy.ExactDomains.Count + policy.DomainSuffixes.Count + policy.DomainKeywords.Count;
        var cidrCount = policy.IpCidrsV4.Count + policy.IpCidrsV6.Count;
        var dnsCount = policy.DnsServers.Count;

        var modeText = profile.SplitTunnelOnly
            ? _localizationService.GetString("Text_VpnPreviewSplit", "Split Tunnel: Matched intranet traffic -> VPN, all other traffic -> Proxy")
            : _localizationService.GetString("Text_VpnPreviewFull", "Full Tunnel: Default gateway routed through VPN");

        var tunnelPlane = policy.UsesCoreWireGuardOutbound
            ? _localizationService.GetString("Text_VpnPlaneCore", "Engine: Built-in Proxy Core WireGuard Outbound")
            : _localizationService.GetString("Text_VpnPlaneOs", "Engine: OS Split-Tunnel Adapter + Core/System Proxy Bypass");

        SplitPreviewText = $"{modeText} | {tunnelPlane} ({domainCount} domains, {cidrCount} CIDRs, {dnsCount} DNS)";
    }

    private void OnVpnConnectionChanged(object? sender, VpnProfile? active)
    {
        Dispatch(RefreshStatusSummary);
    }

    private void OnCoreRunningChanged(object? sender, bool isRunning)
    {
        Dispatch(RefreshStatusSummary);
    }

    [RelayCommand]
    private async Task PrepareClientCoreAsync()
    {
        if (IsBusy || SelectedProfile is null || !CanPrepareSelectedClient)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _vpnController.EnsureClientCoreAsync(SelectedProfile);
            var title = _localizationService.GetString("Text_VpnCoreReadyTitle", "VPN Client Core Ready");
            var body = result.WasDownloaded
                ? string.Format(
                    _localizationService.GetString("Text_VpnCoreDownloadedBody", "VPN client core was automatically downloaded and configured:\n{0}"),
                    result.ExecutablePath)
                : string.Format(
                    _localizationService.GetString("Text_VpnCoreDetectedBody", "Detected installed VPN client core:\n{0}"),
                    result.ExecutablePath);
            await _dialogService.ShowInfoAsync(title, body);
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "VpnViewModel: PrepareClientCoreAsync");
            await _dialogService.ShowErrorAsync(DialogError.VpnOperation, ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void OnClientExecutableConfigured(object? sender, (string ProfileId, string ExecutablePath) args)
    {
        Dispatch(() =>
        {
            var target = Profiles.FirstOrDefault(p => string.Equals(p.Id, args.ProfileId, StringComparison.OrdinalIgnoreCase));
            if (target is null)
            {
                return;
            }

            if (!string.Equals(target.ClientExecutablePath, args.ExecutablePath, StringComparison.OrdinalIgnoreCase))
            {
                target.ClientExecutablePath = args.ExecutablePath;
                PersistProfiles();
            }
        });
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        Dispatch(RefreshStatusSummary);
    }

    private void OnVpnLogReceived(object? sender, string line)
    {
        Dispatch(() =>
        {
            RecentLogs.Add(line);
            while (RecentLogs.Count > 200)
            {
                RecentLogs.RemoveAt(0);
            }
        });
    }

    private static void Dispatch(Action action)
    {
        if (Application.Current is null)
        {
            action();
            return;
        }

        if (Application.Current.Dispatcher.CheckAccess())
        {
            action();
            return;
        }

        Application.Current.Dispatcher.BeginInvoke(action, System.Windows.Threading.DispatcherPriority.Background);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _vpnController.ConnectionChanged -= OnVpnConnectionChanged;
        _vpnController.VpnLogReceived -= OnVpnLogReceived;
        _vpnController.ClientExecutableConfigured -= OnClientExecutableConfigured;
        _coreController.RunningChanged -= OnCoreRunningChanged;
        _localizationService.LanguageChanged -= OnLanguageChanged;
    }
}
