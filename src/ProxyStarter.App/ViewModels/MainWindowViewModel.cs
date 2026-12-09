using System;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProxyStarter.App.Helpers;
using ProxyStarter.App.Services;

namespace ProxyStarter.App.ViewModels;

public partial class MainWindowViewModel : ObservableObject
{
    private readonly CoreController _coreController;
    private readonly VpnController? _vpnController;
    private readonly IWindowService _windowService;
    private readonly LocalizationService _localizationService;
    private readonly AppSettingsStore _settingsStore;
    private readonly IDialogService _dialogService;

    [ObservableProperty]
    private bool _isCoreRunning;

    [ObservableProperty]
    private string _coreToggleLabel = "Start Core";

    public bool IsExitRequested { get; private set; }

    public MainWindowViewModel(
        CoreController coreController,
        IWindowService windowService,
        LocalizationService localizationService,
        AppSettingsStore settingsStore,
        IDialogService dialogService,
        VpnController? vpnController = null)
    {
        _coreController = coreController;
        _vpnController = vpnController;
        _windowService = windowService;
        _localizationService = localizationService;
        _settingsStore = settingsStore;
        _dialogService = dialogService;
        _isCoreRunning = _coreController.IsRunning;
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
    }

    [RelayCommand]
    private void ShowWindow()
    {
        _windowService.ShowMainWindow();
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
