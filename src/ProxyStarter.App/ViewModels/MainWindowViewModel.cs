using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProxyStarter.App.Helpers;
using ProxyStarter.App.Models;
using ProxyStarter.App.Services;
using Wpf.Ui;

namespace ProxyStarter.App.ViewModels;

public partial class MainWindowViewModel : ObservableObject
{
    private readonly CoreController _coreController;
    private readonly VpnController? _vpnController;
    private readonly VpnStore? _vpnStore;
    private readonly IWindowService _windowService;
    private readonly INavigationService? _navigationService;
    private readonly LocalizationService _localizationService;
    private readonly AppSettingsStore _settingsStore;
    private readonly IDialogService _dialogService;

    [ObservableProperty]
    private bool _isCoreRunning;

    [ObservableProperty]
    private string _coreToggleLabel = "Start Core";

    [ObservableProperty]
    private bool _isVpnConnected;

    [ObservableProperty]
    private bool _isVpnBusy;

    [ObservableProperty]
    private string? _selectedTrayVpnProfileId;

    public bool IsExitRequested { get; private set; }

    public MainWindowViewModel(
        CoreController coreController,
        IWindowService windowService,
        LocalizationService localizationService,
        AppSettingsStore settingsStore,
        IDialogService dialogService,
        VpnController? vpnController = null,
        VpnStore? vpnStore = null,
        INavigationService? navigationService = null)
    {
        _coreController = coreController;
        _vpnController = vpnController;
        _vpnStore = vpnStore;
        _windowService = windowService;
        _navigationService = navigationService;
        _localizationService = localizationService;
        _settingsStore = settingsStore;
        _dialogService = dialogService;
        _isCoreRunning = _coreController.IsRunning;
        _isVpnConnected = _vpnController?.IsConnected ?? false;
        _selectedTrayVpnProfileId = _vpnController?.ActiveProfile?.Id;
        UpdateCoreLabel();

        _localizationService.LanguageChanged += (_, _) => Dispatch(UpdateCoreLabel);

        _coreController.RunningChanged += (_, isRunning) =>
        {
            Dispatch(() =>
            {
                IsCoreRunning = isRunning;
                UpdateCoreLabel();
            });
        };

        if (_vpnController is not null)
        {
            _vpnController.ConnectionChanged += (_, activeProfile) =>
            {
                Dispatch(() =>
                {
                    IsVpnConnected = activeProfile is not null;
                    if (activeProfile is not null)
                    {
                        SelectedTrayVpnProfileId = activeProfile.Id;
                    }
                });
            };
        }
    }

    public IReadOnlyList<VpnProfile> GetVpnProfiles()
    {
        return (IReadOnlyList<VpnProfile>?)_vpnStore?.Load() ?? Array.Empty<VpnProfile>();
    }

    public VpnProfile? ResolveTrayVpnProfile()
    {
        if (_vpnController?.ActiveProfile is { } active)
        {
            return active;
        }

        var profiles = GetVpnProfiles();
        if (profiles.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(SelectedTrayVpnProfileId))
        {
            var matched = profiles.FirstOrDefault(p =>
                string.Equals(p.Id, SelectedTrayVpnProfileId, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
            {
                return matched;
            }
        }

        return profiles[0];
    }

    public VpnProfile? CycleTrayVpnProfile()
    {
        var profiles = GetVpnProfiles();
        if (profiles.Count <= 1 || IsVpnConnected || IsVpnBusy)
        {
            return ResolveTrayVpnProfile();
        }

        var current = ResolveTrayVpnProfile();
        var currentIndex = current is null
            ? -1
            : profiles.ToList().FindIndex(p => string.Equals(p.Id, current.Id, StringComparison.OrdinalIgnoreCase));
        var next = profiles[(currentIndex + 1) % profiles.Count];
        SelectedTrayVpnProfileId = next.Id;
        return next;
    }

    [RelayCommand]
    private void ShowWindow()
    {
        _windowService.ShowMainWindow();
    }

    [RelayCommand]
    private void OpenVpnPage()
    {
        _windowService.ShowMainWindow();
        try
        {
            _navigationService?.Navigate(typeof(Views.VpnPage));
        }
        catch
        {
        }
    }

    [RelayCommand]
    private async Task ToggleVpnAsync()
    {
        if (_vpnController is null || IsVpnBusy)
        {
            return;
        }

        if (_vpnController.IsConnected)
        {
            IsVpnBusy = true;
            try
            {
                await _vpnController.DisconnectAsync();
            }
            catch (Exception ex)
            {
                CrashLogger.Log(ex, "MainWindowViewModel: Disconnect VPN from tray");
                await _dialogService.ShowErrorAsync(DialogError.VpnOperation, ex.Message);
            }
            finally
            {
                IsVpnBusy = false;
                IsVpnConnected = _vpnController.IsConnected;
            }

            return;
        }

        var target = ResolveTrayVpnProfile();
        if (target is null)
        {
            OpenVpnPage();
            return;
        }

        SelectedTrayVpnProfileId = target.Id;
        IsVpnBusy = true;
        try
        {
            await _vpnController.ConnectAsync(target);
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "MainWindowViewModel: Connect VPN from tray");
            await _dialogService.ShowErrorAsync(DialogError.VpnOperation, ex.Message);
        }
        finally
        {
            IsVpnBusy = false;
            IsVpnConnected = _vpnController.IsConnected;
        }
    }

    [RelayCommand]
    private async Task ToggleCoreAsync()
    {
        if (!_coreController.IsRunning
            && _settingsStore.Settings.TunEnabled
            && !ElevationHelper.IsRunningAsAdministrator())
        {
            var confirmed = await _dialogService.ShowConfirmAsync(
                _localizationService.GetString("Text_TunElevationTitle", "TUN Requires Administrator"),
                _localizationService.GetString("Text_TunElevationBody", "TUN mode requires administrator privileges. Restart Proxy Starter as administrator now?"));

            if (!confirmed)
            {
                return;
            }

            if (ElevationHelper.TryRestartAsAdministrator())
            {
                await RequestShutdownAsync();
                return;
            }

            await _dialogService.ShowErrorAsync(DialogError.Elevation);
            return;
        }

        try
        {
            await _coreController.ToggleAsync();
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "MainWindowViewModel: Toggle core");
            await _dialogService.ShowErrorAsync(DialogError.CoreOperation, ex.Message);
        }
    }

    [RelayCommand]
    private async Task ExitAsync()
    {
        await RequestShutdownAsync();
    }

    public async Task RequestShutdownAsync()
    {
        IsExitRequested = true;
        try
        {
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (_vpnController is not null)
            {
                await _vpnController.DisconnectAsync(cts.Token);
            }

            await _coreController.StopAsync(cts.Token);
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "MainWindowViewModel: RequestShutdownAsync");
        }

        Application.Current?.Shutdown();
    }

    private void UpdateCoreLabel()
    {
        CoreToggleLabel = IsCoreRunning
            ? _localizationService.GetString("Text_StopCore", "Stop Core")
            : _localizationService.GetString("Text_StartCore", "Start Core");
    }

    private static void Dispatch(Action action)
    {
        if (Application.Current is null)
        {
            action();
            return;
        }

        Application.Current.Dispatcher.BeginInvoke(action, System.Windows.Threading.DispatcherPriority.Background);
    }
}
