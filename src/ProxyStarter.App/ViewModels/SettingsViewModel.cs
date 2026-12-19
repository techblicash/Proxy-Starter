using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProxyStarter.App.Helpers;
using ProxyStarter.App.Services;

namespace ProxyStarter.App.ViewModels;

public partial class SettingsViewModel : ObservableObject, IPageLifecycleAware
{
    private readonly AppSettingsStore _settingsStore;
    private readonly MihomoLogService _logService;
    private readonly AppThemeService _themeService;
    private readonly AutoStartService _autoStartService;
    private readonly CoreController _coreController;
    private readonly LocalizationService _localizationService;
    private readonly QosPolicyService _qosPolicyService;
    private readonly IDialogService _dialogService;
    private readonly CoreDownloadService _coreDownloadService;
    private readonly SoftwareUpdateService _softwareUpdateService;
    private readonly MainWindowViewModel _mainWindowViewModel;
    private readonly VpnController? _vpnController;
    private bool _isLoading;
    private bool _isSubscribed;

    [ObservableProperty]
    private string _coreType = string.Empty;

    [ObservableProperty]
    private string _corePath = string.Empty;

    [ObservableProperty]
    private string _configPath = string.Empty;

    [ObservableProperty]
    private int _mixedPort;

    [ObservableProperty]
    private int _httpPort;

    [ObservableProperty]
    private int _socksPort;

    [ObservableProperty]
    private int _apiPort;

    [ObservableProperty]
    private string _apiSecret = string.Empty;

    [ObservableProperty]
    private bool _allowLan;

    [ObservableProperty]
    private bool _systemProxyEnabled = true;

    [ObservableProperty]
    private bool _tunEnabled;

    [ObservableProperty]
    private string _logLevel = "info";

    [ObservableProperty]
    private int _logRetentionCount;

    [ObservableProperty]
    private bool _autoStart;

    [ObservableProperty]
    private bool _autoStartCore;

    [ObservableProperty]
    private bool _hideToTrayOnWindowsStartup;

    [ObservableProperty]
    private bool _autoCheckUpdates = true;

    [ObservableProperty]
    private int _autoCheckUpdateIntervalHours = 24;

    [ObservableProperty]
    private string _updateFeedUrl = string.Empty;

    [ObservableProperty]
    private string _currentVersion = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckSoftwareUpdateCommand))]
    private bool _isCheckingSoftwareUpdate;

    [ObservableProperty]
    private string _softwareUpdateStatus = string.Empty;

    [ObservableProperty]
    private string _theme = "Light";

    [ObservableProperty]
    private int _paneAcrylicOpacity;

    [ObservableProperty]
    private int _contentAcrylicOpacity;

    [ObservableProperty]
    private int _fontSize;

    [ObservableProperty]
    private string _blockedSites = string.Empty;

    [ObservableProperty]
    private int _downloadLimitKbps;

    [ObservableProperty]
    private int _uploadLimitKbps;

    [ObservableProperty]
    private string _language = "English";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DownloadSelectedCoreCommand))]
    [NotifyCanExecuteChangedFor(nameof(DownloadAllCoresCommand))]
    private bool _isCoreDownloading;

    [ObservableProperty]
    private string _coreDownloadStatus = string.Empty;

    public sealed record UpdateIntervalOption(int Hours, string Label);

    public ObservableCollection<UpdateIntervalOption> UpdateIntervalOptions { get; } = new();

    public ObservableCollection<CoreDefinition> CoreTypes { get; } = new(CoreCatalog.All);

    public ObservableCollection<string> LogLevels { get; } = new()
    {
        "debug",
        "info",
        "warning",
        "error"
    };

    public ObservableCollection<string> Themes { get; } = new()
    {
        "Light",
        "Dark",
        "System"
    };

    public ObservableCollection<string> Languages { get; } = new()
    {
        "English",
        "中文"
    };

    public SettingsViewModel(
        AppSettingsStore settingsStore,
        MihomoLogService logService,
        AppThemeService themeService,
        AutoStartService autoStartService,
        CoreController coreController,
        LocalizationService localizationService,
        QosPolicyService qosPolicyService,
        IDialogService dialogService,
        CoreDownloadService coreDownloadService,
        SoftwareUpdateService softwareUpdateService,
        MainWindowViewModel mainWindowViewModel,
        VpnController? vpnController = null)
    {
        _settingsStore = settingsStore;
        _logService = logService;
        _themeService = themeService;
        _autoStartService = autoStartService;
        _coreController = coreController;
        _localizationService = localizationService;
        _qosPolicyService = qosPolicyService;
        _dialogService = dialogService;
        _coreDownloadService = coreDownloadService;
        _softwareUpdateService = softwareUpdateService;
        _mainWindowViewModel = mainWindowViewModel;
        _vpnController = vpnController;

        RefreshUpdateIntervalOptions();
        LoadFromSettingsStore();
    }

    public void OnPageActivated()
    {
        if (!_isSubscribed)
        {
            _softwareUpdateService.StatusChanged += OnSoftwareUpdateStatusChanged;
            _localizationService.LanguageChanged += OnLanguageChanged;
            _isSubscribed = true;
        }

        RefreshUpdateIntervalOptions();
        LoadFromSettingsStore();
    }

    public void OnPageDeactivated()
    {
        if (_isSubscribed)
        {
            _softwareUpdateService.StatusChanged -= OnSoftwareUpdateStatusChanged;
            _localizationService.LanguageChanged -= OnLanguageChanged;
            _isSubscribed = false;
        }
    }

    private void OnSoftwareUpdateStatusChanged(object? sender, string status)
    {
        SetSoftwareUpdateStatus(status);
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (Application.Current is null)
        {
            RefreshUpdateIntervalOptions();
            return;
        }

        Application.Current.Dispatcher.BeginInvoke(RefreshUpdateIntervalOptions);
    }

    private void RefreshUpdateIntervalOptions()
    {
        var current = AutoCheckUpdateIntervalHours;
        var options = new[]
        {
            new UpdateIntervalOption(6, _localizationService.GetString("Text_UpdateInterval6Hours", "Every 6 hours")),
            new UpdateIntervalOption(12, _localizationService.GetString("Text_UpdateInterval12Hours", "Every 12 hours")),
            new UpdateIntervalOption(24, _localizationService.GetString("Text_UpdateInterval24Hours", "Every 24 hours")),
            new UpdateIntervalOption(72, _localizationService.GetString("Text_UpdateInterval72Hours", "Every 3 days")),
            new UpdateIntervalOption(168, _localizationService.GetString("Text_UpdateInterval168Hours", "Every 7 days"))
        };

        UpdateIntervalOptions.Clear();
        foreach (var option in options)
        {
            UpdateIntervalOptions.Add(option);
        }

        AutoCheckUpdateIntervalHours = NormalizeSupportedIntervalHours(current);
    }

    private static int NormalizeSupportedIntervalHours(int hours)
    {
        return hours switch
        {
            <= 6 => 6,
            <= 12 => 12,
            <= 24 => 24,
            <= 72 => 72,
            _ => 168
        };
    }

    private void LoadFromSettingsStore()
    {
        _isLoading = true;
        try
        {
            var settings = _settingsStore.Settings;

            CoreType = settings.CoreType;
            CorePath = settings.CorePath;
            ConfigPath = settings.ConfigPath;
            MixedPort = settings.MixedPort;
            HttpPort = settings.HttpPort;
            SocksPort = settings.SocksPort;
            ApiPort = settings.ApiPort;
            ApiSecret = settings.ApiSecret;
            AllowLan = settings.AllowLan;
            SystemProxyEnabled = settings.SystemProxyEnabled;
            TunEnabled = settings.TunEnabled;
            LogLevel = settings.LogLevel;
            LogRetentionCount = settings.LogRetentionCount;
            AutoStart = _autoStartService.IsEnabled();
            AutoStartCore = settings.AutoStartCore;
            HideToTrayOnWindowsStartup = settings.HideToTrayOnWindowsStartup;
            AutoCheckUpdates = settings.AutoCheckUpdates;
            AutoCheckUpdateIntervalHours = NormalizeSupportedIntervalHours(settings.AutoCheckUpdateIntervalHours);
            UpdateFeedUrl = settings.UpdateFeedUrl ?? string.Empty;
            CurrentVersion = _softwareUpdateService.CurrentVersion;
            if (!string.IsNullOrWhiteSpace(_softwareUpdateService.LastStatusMessage))
            {
                SoftwareUpdateStatus = _softwareUpdateService.LastStatusMessage;
            }
            else if (string.IsNullOrWhiteSpace(SoftwareUpdateStatus))
            {
                SoftwareUpdateStatus = $"Current version: {CurrentVersion}";
            }
            Theme = settings.Theme;
            PaneAcrylicOpacity = settings.PaneAcrylicOpacity;
            ContentAcrylicOpacity = settings.ContentAcrylicOpacity;
            FontSize = settings.FontSize;
            BlockedSites = settings.BlockedSites ?? string.Empty;
            DownloadLimitKbps = settings.DownloadLimitKbps;
            UploadLimitKbps = settings.UploadLimitKbps;
            Language = string.IsNullOrWhiteSpace(settings.Language) ? "English" : settings.Language;
            CoreDownloadStatus = BuildInstalledCoreStatus();
        }
        finally
        {
            _isLoading = false;
        }
    }

    partial void OnCoreTypeChanged(string value)
    {
        if (_isLoading)
        {
            return;
        }

        var core = CoreCatalog.Get(value);
        if (CoreCatalog.IsDefaultPath(CorePath))
        {
            CorePath = ProxyCorePath.GetDefaultCorePath(value);
        }

        ConfigPath = core.DefaultConfigPath;
        CoreDownloadStatus = BuildInstalledCoreStatus();
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        try
        {
            var settings = _settingsStore.Settings;
            var wasRunning = _coreController.IsRunning;
            var needsRestart =
                settings.CoreType != CoreType
                || settings.CorePath != CorePath
                || settings.ConfigPath != ConfigPath
                || settings.MixedPort != MixedPort
                || settings.HttpPort != HttpPort
                || settings.SocksPort != SocksPort
                || settings.ApiPort != ApiPort
                || settings.ApiSecret != ApiSecret
                || settings.AllowLan != AllowLan
                || settings.SystemProxyEnabled != SystemProxyEnabled
                || settings.LogLevel != LogLevel
                || settings.BlockedSites != BlockedSites
                || settings.TunEnabled != TunEnabled;
            var needsLogReconnect =
                settings.LogLevel != LogLevel
                || settings.ApiSecret != ApiSecret
                || settings.ApiPort != ApiPort;

            settings.CoreType = CoreType;
            settings.CorePath = CorePath;
            settings.ConfigPath = ConfigPath;
            settings.MixedPort = MixedPort;
            settings.HttpPort = HttpPort;
            settings.SocksPort = SocksPort;
            settings.ApiPort = ApiPort;
            settings.ApiSecret = ApiSecret;
            settings.AllowLan = AllowLan;
            settings.SystemProxyEnabled = SystemProxyEnabled;
            settings.TunEnabled = TunEnabled;
            settings.LogLevel = LogLevel;
            settings.LogRetentionCount = Math.Clamp(LogRetentionCount, 1, MihomoLogService.MaxRetentionLimit);
            settings.AutoStart = AutoStart;
            settings.AutoStartCore = AutoStartCore;
            settings.HideToTrayOnWindowsStartup = HideToTrayOnWindowsStartup;
            settings.AutoCheckUpdates = AutoCheckUpdates;
            settings.AutoCheckUpdateIntervalHours = NormalizeSupportedIntervalHours(AutoCheckUpdateIntervalHours);
            settings.UpdateFeedUrl = UpdateFeedUrl ?? string.Empty;
            settings.Theme = Theme;
            settings.PaneAcrylicOpacity = Math.Clamp(PaneAcrylicOpacity, 0, 255);
            settings.ContentAcrylicOpacity = Math.Clamp(ContentAcrylicOpacity, 0, 255);
            settings.FontSize = Math.Clamp(FontSize, 10, 24);
            settings.BlockedSites = BlockedSites ?? string.Empty;
            settings.DownloadLimitKbps = Math.Max(0, DownloadLimitKbps);
            settings.UploadLimitKbps = Math.Max(0, UploadLimitKbps);
            settings.Language = Language;

            _settingsStore.Save();
            _autoStartService.Apply(AutoStart, runElevated: TunEnabled || ElevationHelper.IsRunningAsAdministrator());
            _themeService.ApplyTheme(Theme);
            _localizationService.ApplyLanguage(Language);
            _logService.TrimToRetention();

            if (needsLogReconnect)
            {
                _logService.Stop();
                _logService.Start();
            }

            var qosResult = await _qosPolicyService.ApplyAsync(settings);
            if (!qosResult.IsSuccess)
            {
                await _dialogService.ShowErrorAsync(DialogError.QosApply, qosResult.Message);
            }

            if (wasRunning && needsRestart)
            {
                if (settings.TunEnabled && !ElevationHelper.IsRunningAsAdministrator())
                {
                    var relaunched = await RequestElevationForTunAsync();
                    if (relaunched)
                    {
                        await _mainWindowViewModel.RequestShutdownAsync();
                        return;
                    }

                    await _dialogService.ShowErrorAsync(DialogError.RestartRequired);
                    return;
                }

                await _coreController.StopAsync();
                await _coreController.StartAsync();
            }
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "SettingsViewModel: Save");
            await _dialogService.ShowErrorAsync(DialogError.SettingsSave, ex.Message);
            Reload();
        }
    }

    [RelayCommand]
    private void Reload()
    {
        _settingsStore.Reload();
        SoftwareUpdateStatus = string.Empty;
        LoadFromSettingsStore();

        _themeService.ApplyTheme(Theme);
        _localizationService.ApplyLanguage(Language);
    }

    [RelayCommand]
    private void BrowseCorePath()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Executable (*.exe)|*.exe|All files (*.*)|*.*",
            CheckFileExists = true
        };

        var resolved = ProxyCorePath.ResolveExecutable(CorePath);
        var dir = Path.GetDirectoryName(resolved);
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
        {
            dialog.InitialDirectory = dir;
        }

        if (dialog.ShowDialog() == true)
        {
            CorePath = dialog.FileName;
        }
    }

    [RelayCommand]
    private void BrowseConfigPath()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Config files (*.yaml;*.yml;*.json)|*.yaml;*.yml;*.json|All files (*.*)|*.*",
            CheckFileExists = false
        };

        var resolved = ProxyCorePath.ResolveDataPath(ConfigPath);
        var dir = Path.GetDirectoryName(resolved);
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
        {
            dialog.InitialDirectory = dir;
        }

        if (dialog.ShowDialog() == true)
        {
            ConfigPath = dialog.FileName;
        }
    }

    [RelayCommand]
    private void GenerateApiSecret()
    {
        ApiSecret = AppSettingsStore.GenerateApiSecret();
    }

    [RelayCommand(CanExecute = nameof(CanDownloadCore))]
    private async Task DownloadSelectedCoreAsync()
    {
        await DownloadCoresAsync(new[] { CoreCatalog.Get(CoreType) });
    }

    [RelayCommand(CanExecute = nameof(CanDownloadCore))]
    private async Task DownloadAllCoresAsync()
    {
        await DownloadCoresAsync(CoreCatalog.All);
    }

    private bool CanDownloadCore()
    {
        return !IsCoreDownloading;
    }

    [RelayCommand(CanExecute = nameof(CanCheckSoftwareUpdate))]
    private async Task CheckSoftwareUpdateAsync()
    {
        if (IsCheckingSoftwareUpdate)
        {
            return;
        }

        IsCheckingSoftwareUpdate = true;
        try
        {
            SetSoftwareUpdateStatus("Checking for updates...");
            var result = await _softwareUpdateService.CheckAndPrepareUpdateAsync(
                UpdateFeedUrl,
                progress => SetSoftwareUpdateStatus($"Downloading update... {progress}%"));

            if (result.Status is ProxyStarter.App.Services.SoftwareUpdateStatus.NoUpdate
                or ProxyStarter.App.Services.SoftwareUpdateStatus.UpdateReady
                or ProxyStarter.App.Services.SoftwareUpdateStatus.PendingRestart)
            {
                _settingsStore.RecordLastUpdateCheckUtc(DateTimeOffset.UtcNow);
            }

            CurrentVersion = result.CurrentVersion;
            SetSoftwareUpdateStatus(result.AvailableVersion is null
                ? result.Message
                : $"{result.Message} Latest: {result.AvailableVersion}");

            switch (result.Status)
            {
                case ProxyStarter.App.Services.SoftwareUpdateStatus.FeedNotConfigured:
                    await _dialogService.ShowErrorAsync(DialogError.UpdateFeedMissing);
                    break;
                case ProxyStarter.App.Services.SoftwareUpdateStatus.NotInstalled:
                    await _dialogService.ShowErrorAsync(DialogError.UpdateUnavailable);
                    break;
                case ProxyStarter.App.Services.SoftwareUpdateStatus.NoUpdate:
                    await _dialogService.ShowInfoAsync("No Updates", result.Message);
                    break;
                case ProxyStarter.App.Services.SoftwareUpdateStatus.PendingRestart:
                case ProxyStarter.App.Services.SoftwareUpdateStatus.UpdateReady:
                    var versionText = string.IsNullOrWhiteSpace(result.AvailableVersion)
                        ? "the downloaded update"
                        : $"version {result.AvailableVersion}";
                    var restart = await _dialogService.ShowConfirmAsync(
                        _localizationService.GetString("Text_UpdateReadyTitle", "Update Ready"),
                        string.Format(
                            _localizationService.GetString("Text_UpdateReadyBody", "{0} is ready. Restart Proxy Starter now to apply it?"),
                            versionText));
                    if (!restart)
                    {
                        return;
                    }

                    if (_vpnController is not null)
                    {
                        try
                        {
                            await _vpnController.DisconnectAsync();
                        }
                        catch
                        {
                        }
                    }

                    try
                    {
                        await _coreController.StopAsync();
                    }
                    catch
                    {
                    }

                    _softwareUpdateService.ApplyPreparedUpdateAndRestart();
                    break;
            }
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "SettingsViewModel: Check software update");
            SetSoftwareUpdateStatus("Update check failed.");
            await _dialogService.ShowErrorAsync(DialogError.UpdateCheck, ex.Message);
        }
        finally
        {
            IsCheckingSoftwareUpdate = false;
        }
    }

    private bool CanCheckSoftwareUpdate()
    {
        return !IsCheckingSoftwareUpdate;
    }

    private void SetSoftwareUpdateStatus(string value)
    {
        if (Application.Current is null)
        {
            SoftwareUpdateStatus = value;
            return;
        }

        Application.Current.Dispatcher.BeginInvoke(() => SoftwareUpdateStatus = value);
    }

    private async Task DownloadCoresAsync(IEnumerable<CoreDefinition> cores)
    {
        if (IsCoreDownloading)
        {
            return;
        }

        IsCoreDownloading = true;
        try
        {
            var installed = new List<CoreDownloadResult>();
            foreach (var core in cores)
            {
                CoreDownloadStatus = $"Downloading {core.DisplayName}...";
                installed.Add(await _coreDownloadService.DownloadAsync(core));
            }

            var defaultPath = ProxyCorePath.GetDefaultCorePath(CoreType);
            if (CoreCatalog.IsDefaultPath(CorePath) || !File.Exists(ProxyCorePath.ResolveExecutable(CorePath)))
            {
                CorePath = defaultPath;
                _settingsStore.Settings.CorePath = defaultPath;
                _settingsStore.Save();
            }

            CoreDownloadStatus = BuildInstalledCoreStatus();
            var message = string.Join(Environment.NewLine, installed.Select(result =>
                $"{result.Core.DisplayName} {result.Version}: {result.InstalledPath}"));
            await _dialogService.ShowInfoAsync("Core Download Complete", message);
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "SettingsViewModel: Download core");
            CoreDownloadStatus = BuildInstalledCoreStatus();
            await _dialogService.ShowErrorAsync(DialogError.CoreDownload, ex.Message);
        }
        finally
        {
            IsCoreDownloading = false;
        }
    }

    private static string BuildInstalledCoreStatus()
    {
        var parts = CoreCatalog.All.Select(core =>
        {
            var path = ProxyCorePath.ResolveExecutable(ProxyCorePath.GetDefaultCorePath(core.CoreType));
            return $"{core.DisplayName}: {(File.Exists(path) ? "installed" : "missing")}";
        });

        return string.Join("  |  ", parts);
    }

    private async Task<bool> RequestElevationForTunAsync()
    {
        var confirmed = await _dialogService.ShowConfirmAsync(
            _localizationService.GetString("Text_TunElevationTitle", "TUN Requires Administrator"),
            _localizationService.GetString("Text_TunElevationBody", "TUN mode requires administrator privileges. Restart Proxy Starter as administrator now?"));

        if (!confirmed)
        {
            return false;
        }

        if (ElevationHelper.TryRestartAsAdministrator())
        {
            return true;
        }

        await _dialogService.ShowErrorAsync(DialogError.Elevation);
        return false;
    }
}
