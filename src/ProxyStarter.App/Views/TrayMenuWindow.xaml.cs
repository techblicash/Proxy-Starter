using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using ProxyStarter.App.Models;
using ProxyStarter.App.Services;
using ProxyStarter.App.ViewModels;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace ProxyStarter.App.Views;

public partial class TrayMenuWindow : FluentWindow
{
    private readonly MainWindowViewModel _viewModel;
    private readonly CoreController _coreController;
    private readonly IDialogService _dialogService;
    private readonly AppSettingsStore _settingsStore;
    private readonly ProxyCatalogStore _proxyCatalogStore;
    private readonly LocalizationService _localizationService;

    private readonly List<ProxyNode> _allNodes = new();
    private readonly ObservableCollection<ProxyNode> _filteredNodes = new();

    private bool _suppressSelection;

    public TrayMenuWindow(
        MainWindowViewModel viewModel,
        CoreController coreController,
        IDialogService dialogService,
        AppSettingsStore settingsStore,
        ProxyCatalogStore proxyCatalogStore,
        LocalizationService localizationService)
    {
        _viewModel = viewModel;
        _coreController = coreController;
        _dialogService = dialogService;
        _settingsStore = settingsStore;
        _proxyCatalogStore = proxyCatalogStore;
        _localizationService = localizationService;

        InitializeComponent();
        DataContext = _viewModel;
        NodesList.ItemsSource = _filteredNodes;

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;

        Loaded += (_, _) =>
        {
            ApplicationThemeManager.Apply(this);
            UpdateModeButtons();
            UpdateVpnControls();
            LoadNodes();
        };

        Closed += (_, _) =>
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        };

        Deactivated += (_, _) => Close();
        PreviewKeyDown += OnPreviewKeyDown;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.IsVpnConnected)
            or nameof(MainWindowViewModel.IsVpnBusy)
            or nameof(MainWindowViewModel.SelectedTrayVpnProfileId))
        {
            Dispatcher.BeginInvoke(UpdateVpnControls);
        }
    }

    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape)
        {
            Close();
        }
    }

    private void OnOpenClicked(object sender, RoutedEventArgs e)
    {
        _viewModel.ShowWindowCommand.Execute(null);
        Close();
    }

    private void OnToggleCoreClicked(object sender, RoutedEventArgs e)
    {
        if (_viewModel.ToggleCoreCommand.CanExecute(null))
        {
            _viewModel.ToggleCoreCommand.Execute(null);
        }

        Close();
    }

    private void OnVpnSwitchClicked(object sender, RoutedEventArgs e)
    {
        if (_viewModel.ToggleVpnCommand.CanExecute(null))
        {
            _viewModel.ToggleVpnCommand.Execute(null);
        }

        UpdateVpnControls();
    }

    private void OnCycleVpnProfileClicked(object sender, RoutedEventArgs e)
    {
        _viewModel.CycleTrayVpnProfile();
        UpdateVpnControls();
    }

    private void OnVpnInfoClicked(object sender, MouseButtonEventArgs e)
    {
        _viewModel.OpenVpnPageCommand.Execute(null);
        Close();
    }

    private void OnExitClicked(object sender, RoutedEventArgs e)
    {
        _viewModel.ExitCommand.Execute(null);
        Close();
    }

    private void OnRefreshNodesClicked(object sender, RoutedEventArgs e)
    {
        UpdateVpnControls();
        LoadNodes();
    }

    private async void OnModeClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.FrameworkElement element || element.Tag is not string mode)
        {
            return;
        }

        try
        {
            await _coreController.SetRoutingModeAsync(mode);
            UpdateModeButtons();
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "TrayMenuWindow: Set routing mode");
            await _dialogService.ShowErrorAsync(DialogError.ModeUpdate, ex.Message);
        }
        finally
        {
            Close();
        }
    }

    private void UpdateVpnControls()
    {
        var vpnLabel = _localizationService.GetString("Text_Vpn", "VPN");
        var profiles = _viewModel.GetVpnProfiles();
        var activeOrSelected = _viewModel.ResolveTrayVpnProfile();
        var isConnected = _viewModel.IsVpnConnected;
        var isBusy = _viewModel.IsVpnBusy;

        if (activeOrSelected is null)
        {
            VpnTitleText.Text = vpnLabel;
            VpnSubtitleText.Text = _localizationService.GetString("Text_TrayVpnNoProfile", "No VPN profile (click to add)");
            VpnToggleSwitch.IsChecked = false;
            VpnToggleSwitch.IsEnabled = false;
            VpnCycleProfileButton.Visibility = Visibility.Collapsed;
            VpnStatusIcon.ClearValue(ForegroundProperty);
            return;
        }

        VpnTitleText.Text = $"{vpnLabel} · {activeOrSelected.Name}";
        if (isBusy)
        {
            VpnSubtitleText.Text = isConnected
                ? _localizationService.GetString("Text_VpnDisconnecting", "Disconnecting...")
                : _localizationService.GetString("Text_VpnConnecting", "Connecting...");
        }
        else
        {
            VpnSubtitleText.Text = isConnected
                ? _localizationService.GetString("Text_VpnStatusConnected", "Connected")
                : _localizationService.GetString("Text_VpnStatusDisconnected", "Disconnected");
        }

        VpnToggleSwitch.IsChecked = isBusy ? !isConnected : isConnected;
        VpnToggleSwitch.IsEnabled = !isBusy;
        VpnCycleProfileButton.Visibility = !isConnected && !isBusy && profiles.Count > 1
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (isConnected && TryFindResource("AccentFillColorDefaultBrush") is System.Windows.Media.Brush accentBrush)
        {
            VpnStatusIcon.Foreground = accentBrush;
        }
        else
        {
            VpnStatusIcon.ClearValue(ForegroundProperty);
        }
    }

    private void UpdateModeButtons()
    {
        var currentMode = _settingsStore.Settings.Mode;
        ModeRuleButton.Appearance = string.Equals(currentMode, "rule", StringComparison.OrdinalIgnoreCase)
            ? ControlAppearance.Primary
            : ControlAppearance.Secondary;
        ModeGlobalButton.Appearance = string.Equals(currentMode, "global", StringComparison.OrdinalIgnoreCase)
            ? ControlAppearance.Primary
            : ControlAppearance.Secondary;
        ModeDirectButton.Appearance = string.Equals(currentMode, "direct", StringComparison.OrdinalIgnoreCase)
            ? ControlAppearance.Primary
            : ControlAppearance.Secondary;
    }

    private void LoadNodes()
    {
        var nodes = _proxyCatalogStore.LoadNodes();
        var activeName = _coreController.IsRunning
            ? _coreController.ActiveNodeName
            : RoutingDefaults.FindSelectedNode(_settingsStore.Settings, nodes)?.Name;
        _allNodes.Clear();
        foreach (var node in nodes)
        {
            node.IsActive = string.Equals(node.Name, activeName, StringComparison.Ordinal);
            _allNodes.Add(node);
        }

        ApplyFilter(NodeSearchBox.Text);
        NodesStatusText.Text = $"{_allNodes.Count}";
    }

    private void ApplyFilter(string? query)
    {
        query = (query ?? string.Empty).Trim();
        _filteredNodes.Clear();

        IEnumerable<ProxyNode> source = _allNodes;
        if (!string.IsNullOrWhiteSpace(query))
        {
            source = source.Where(node => node.Name.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var node in source)
        {
            _filteredNodes.Add(node);
        }
    }

    private void OnNodeSearchTextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        ApplyFilter(NodeSearchBox.Text);
    }

    private async void OnNodeSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_suppressSelection)
        {
            return;
        }

        if (NodesList.SelectedItem is not ProxyNode node)
        {
            return;
        }

        if (node.IsActive)
        {
            Close();
            return;
        }

        _suppressSelection = true;
        try
        {
            await _coreController.SelectNodeAsync(node);
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "TrayMenuWindow: Select node");
            await _dialogService.ShowErrorAsync(DialogError.NodeSelection, ex.Message);
        }
        finally
        {
            _suppressSelection = false;
            Close();
        }
    }

}
