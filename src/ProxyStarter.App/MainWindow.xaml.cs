using System;
using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using ProxyStarter.App.Helpers;
using ProxyStarter.App.Services;
using ProxyStarter.App.ViewModels;
using Forms = System.Windows.Forms;
using Wpf.Ui;
using Wpf.Ui.Abstractions;
using Wpf.Ui.Controls;

namespace ProxyStarter.App;

public partial class MainWindow : FluentWindow
{
    private const double WindowDragRegionHeight = 32.0;
    private const int PaneWidthAnimationDurationMs = 180;
    private const int WmNcLeftButtonDown = 0x00A1;
    private const int HtCaption = 0x0002;

    private readonly MainWindowViewModel _viewModel;
    private readonly INavigationService _navigationService;
    private readonly LocalizationService _localizationService;
    private readonly CoreController _coreController;
    private readonly IDialogService _dialogService;
    private readonly AppSettingsStore _settingsStore;
    private readonly ProxyCatalogStore _proxyCatalogStore;
    private readonly SoftwareAutoUpdateService _softwareAutoUpdateService;
    private readonly SoftwareUpdateService _softwareUpdateService;
    private readonly VpnController _vpnController;

    private Forms.NotifyIcon? _notifyIcon;
    private Views.TrayMenuWindow? _trayMenuWindow;
    private SoftwareUpdateCheckResult? _pendingAutoUpdatePrompt;
    private bool _isHandlingAutoUpdatePrompt;
    private System.Threading.CancellationTokenSource? _memoryTrimCts;

    public MainWindow(
        MainWindowViewModel viewModel,
        INavigationService navigationService,
        INavigationViewPageProvider pageProvider,
        LocalizationService localizationService,
        CoreController coreController,
        IDialogService dialogService,
        AppSettingsStore settingsStore,
        ProxyCatalogStore proxyCatalogStore,
        SoftwareAutoUpdateService softwareAutoUpdateService,
        SoftwareUpdateService softwareUpdateService,
        VpnController vpnController)
    {
        _viewModel = viewModel;
        _navigationService = navigationService;
        _localizationService = localizationService;
        _coreController = coreController;
        _dialogService = dialogService;
        _settingsStore = settingsStore;
        _proxyCatalogStore = proxyCatalogStore;
        _softwareAutoUpdateService = softwareAutoUpdateService;
        _softwareUpdateService = softwareUpdateService;
        _vpnController = vpnController;

        InitializeComponent();
        DataContext = _viewModel;

        RootNavigation.SetPageProviderService(pageProvider);
        RootNavigation.SetServiceProvider(App.Services);
        _navigationService.SetNavigationControl(RootNavigation);

        InitializePaneBackdropSync();
        InitializeTrayIcon();
        InitializeLocalization();
        InitializeAutoUpdateNotifications();

        Loaded += OnLoaded;
        Closing += OnClosing;
        StateChanged += OnStateChanged;
        IsVisibleChanged += OnIsVisibleChanged;
        PreviewMouseLeftButtonDown += OnPreviewMouseLeftButtonDown;
        PreviewMouseRightButtonUp += OnPreviewMouseRightButtonUp;

        UpdateMaximizeButtonType();
    }

    private void InitializeLocalization()
    {
        _localizationService.LanguageChanged += (_, _) => Dispatch(RefreshNavigationText);
        RefreshNavigationText();
    }

    private void RefreshNavigationText()
    {
        var appName = _localizationService.GetString("Text_AppName", "Proxy Starter");
        Title = appName;
        RootNavigation.PaneTitle = appName;

        if (_notifyIcon is not null)
        {
            _notifyIcon.Text = appName;
        }

        if (NavDashboard is not null)
        {
            NavDashboard.Content = _localizationService.GetString("Text_Dashboard", "Dashboard");
        }

        if (NavProfiles is not null)
        {
            NavProfiles.Content = _localizationService.GetString("Text_Profiles", "Profiles");
        }

        if (NavNodes is not null)
        {
            NavNodes.Content = _localizationService.GetString("Text_Nodes", "Nodes");
        }

        if (NavVpn is not null)
        {
            NavVpn.Content = _localizationService.GetString("Text_Vpn", "VPN");
        }

        if (NavRules is not null)
        {
            NavRules.Content = _localizationService.GetString("Text_Rules", "Rules");
        }

        if (NavConnections is not null)
        {
            NavConnections.Content = _localizationService.GetString("Text_Connections", "Connections");
        }

        if (NavLogs is not null)
        {
            NavLogs.Content = _localizationService.GetString("Text_Logs", "Logs");
        }

        if (NavSettings is not null)
        {
            NavSettings.Content = _localizationService.GetString("Text_Settings", "Settings");
        }
    }

    private void OnMinimizeButtonClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            SystemCommands.MinimizeWindow(this);
        }
        catch
        {
            WindowState = WindowState.Minimized;
        }
    }

    private void OnMaximizeButtonClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            if (WindowState == WindowState.Maximized)
            {
                SystemCommands.RestoreWindow(this);
            }
            else
            {
                SystemCommands.MaximizeWindow(this);
            }
        }
        catch
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }

        UpdateMaximizeButtonType();
    }

    private void OnCloseButtonClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            SystemCommands.CloseWindow(this);
        }
        catch
        {
            Close();
        }
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        UpdateMaximizeButtonType();
    }

    private void UpdateMaximizeButtonType()
    {
        if (MaximizeButton is null)
        {
            return;
        }

        MaximizeButton.ButtonType = WindowState == WindowState.Maximized
            ? TitleBarButtonType.Restore
            : TitleBarButtonType.Maximize;
    }

    private void InitializePaneBackdropSync()
    {
        SyncPaneBackdropWidth(animated: false);

        RootNavigation.Loaded += (_, _) => SyncPaneBackdropWidth(animated: false);

        try
        {
            DependencyPropertyDescriptor
                .FromProperty(NavigationView.IsPaneOpenProperty, typeof(NavigationView))
                .AddValueChanged(RootNavigation, (_, _) =>
                    Dispatcher.BeginInvoke(() => SyncPaneBackdropWidth(animated: true), DispatcherPriority.Loaded));
        }
        catch
        {
        }
    }

    private void SyncPaneBackdropWidth(bool animated)
    {
        var targetWidth = GetPaneBackdropTargetWidth();

        if (!animated)
        {
            PaneBackdrop.BeginAnimation(WidthProperty, null);
            PaneBackdrop.Width = targetWidth;
            return;
        }

        var animation = new DoubleAnimation
        {
            To = targetWidth,
            Duration = TimeSpan.FromMilliseconds(PaneWidthAnimationDurationMs),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        };

        animation.Completed += (_, _) =>
        {
            PaneBackdrop.BeginAnimation(WidthProperty, null);
            PaneBackdrop.Width = targetWidth;
        };

        PaneBackdrop.BeginAnimation(WidthProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    private double GetPaneBackdropTargetWidth()
    {
        var width = RootNavigation.IsPaneOpen ? RootNavigation.OpenPaneLength : RootNavigation.CompactPaneLength;
        if (double.IsNaN(width) || double.IsInfinity(width) || width < 0)
        {
            width = RootNavigation.IsPaneOpen ? 240 : 48;
        }

        return width;
    }

    private void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        var position = e.GetPosition(this);
        if (position.Y > WindowDragRegionHeight)
        {
            return;
        }

        var originalSource = e.OriginalSource as DependencyObject;
        if (IsDescendantOf(originalSource, WindowButtons) || IsInteractiveElement(originalSource))
        {
            return;
        }

        e.Handled = true;

        if (e.ClickCount >= 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            return;
        }

        BeginSystemDragMove();
    }

    private void OnPreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Right)
        {
            return;
        }

        var position = e.GetPosition(this);
        if (position.Y > WindowDragRegionHeight)
        {
            return;
        }

        var originalSource = e.OriginalSource as DependencyObject;
        if (IsDescendantOf(originalSource, WindowButtons) || IsInteractiveElement(originalSource))
        {
            return;
        }

        e.Handled = true;

        try
        {
            var cursor = Forms.Cursor.Position;
            var scale = DpiHelper.GetScaleForPoint(cursor.X, cursor.Y);
            var screenPoint = new System.Windows.Point(cursor.X / scale, cursor.Y / scale);
            SystemCommands.ShowSystemMenu(this, screenPoint);
        }
        catch
        {
        }
    }

    private void BeginSystemDragMove()
    {
        try
        {
            var handle = new WindowInteropHelper(this).Handle;
            if (handle == IntPtr.Zero)
            {
                DragMove();
                return;
            }

            ReleaseCapture();
            SendMessage(handle, WmNcLeftButtonDown, (IntPtr)HtCaption, IntPtr.Zero);
        }
        catch
        {
            try
            {
                DragMove();
            }
            catch
            {
            }
        }
    }

    private static bool IsDescendantOf(DependencyObject? element, DependencyObject? ancestor)
    {
        if (element is null || ancestor is null)
        {
            return false;
        }

        var current = element;
        while (current is not null)
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }

            current = GetParent(current);
        }

        return false;
    }

    private static bool IsInteractiveElement(DependencyObject? element)
    {
        var current = element;
        while (current is not null)
        {
            if (current is System.Windows.Controls.Primitives.ButtonBase
                or System.Windows.Controls.Primitives.TextBoxBase
                or System.Windows.Controls.Primitives.Thumb
                or System.Windows.Controls.Primitives.ScrollBar
                or System.Windows.Controls.Primitives.RepeatButton
                or System.Windows.Controls.Primitives.Selector
                or System.Windows.Documents.Hyperlink)
            {
                return true;
            }

            current = GetParent(current);
        }

        return false;
    }

    private static DependencyObject? GetParent(DependencyObject element)
    {
        return element switch
        {
            Visual => VisualTreeHelper.GetParent(element),
            System.Windows.Media.Media3D.Visual3D => VisualTreeHelper.GetParent(element),
            FrameworkContentElement frameworkContentElement => frameworkContentElement.Parent,
            _ => null
        };
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _navigationService.Navigate(typeof(Views.DashboardPage));
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_viewModel.IsExitRequested)
        {
            DisposeTrayIcon();
            return;
        }

        e.Cancel = true;
        Hide();
    }

    private void InitializeTrayIcon()
    {
        _notifyIcon = new Forms.NotifyIcon
        {
            Text = "Proxy Starter",
            Icon = LoadTrayIcon(),
            Visible = true,
        };

        _notifyIcon.MouseUp += (_, e) =>
        {
            switch (e.Button)
            {
                case Forms.MouseButtons.Left:
                    Dispatch(() => _viewModel.ShowWindowCommand.Execute(null));
                    break;
                case Forms.MouseButtons.Right:
                    Dispatch(ShowTrayMenu);
                    break;
            }
        };

        _notifyIcon.BalloonTipClicked += (_, _) =>
        {
            Dispatch(() =>
            {
                _viewModel.ShowWindowCommand.Execute(null);
                TryFlushPendingAutoUpdatePrompt();
            });
        };

        if (Application.Current is not null)
        {
            Application.Current.Exit += (_, _) => DisposeTrayIcon();
        }
    }

    private void InitializeAutoUpdateNotifications()
    {
        _softwareAutoUpdateService.UpdateDetected += (_, result) =>
        {
            Dispatch(() => OnAutoUpdateDetected(result));
        };
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
        {
            CancelPendingMemoryTrim();
            NotifyActivePageLifecycle(activate: true);

            if (WindowState != WindowState.Minimized)
            {
                TryFlushPendingAutoUpdatePrompt();
            }

            return;
        }

        NotifyActivePageLifecycle(activate: false);
        ScheduleTrayMemoryTrim();
    }

    private void NotifyActivePageLifecycle(bool activate)
    {
        try
        {
            var activePage = FindCurrentNavigationPage(RootNavigation);
            if (activePage?.DataContext is IPageLifecycleAware aware)
            {
                if (activate)
                {
                    aware.OnPageActivated();
                }
                else
                {
                    aware.OnPageDeactivated();
                }
            }
        }
        catch
        {
        }
    }

    private static FrameworkElement? FindCurrentNavigationPage(DependencyObject? root)
    {
        if (root is null)
        {
            return null;
        }

        if (root is System.Windows.Controls.Frame frame && frame.Content is FrameworkElement content)
        {
            return content;
        }

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var found = FindCurrentNavigationPage(VisualTreeHelper.GetChild(root, i));
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private void ScheduleTrayMemoryTrim()
    {
        CancelPendingMemoryTrim();
        var cts = new System.Threading.CancellationTokenSource();
        var token = cts.Token;
        _memoryTrimCts = cts;

        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                await System.Threading.Tasks.Task.Delay(1500, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested)
                {
                    MemoryTrimHelper.TrimProcessMemory();
                }
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    private void CancelPendingMemoryTrim()
    {
        var cts = _memoryTrimCts;
        _memoryTrimCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
            }
            finally
            {
                cts.Dispose();
            }
        }
    }

    private void OnAutoUpdateDetected(SoftwareUpdateCheckResult result)
    {
        if (_softwareAutoUpdateService.IsVersionDismissed(result.AvailableVersion))
        {
            return;
        }

        if (IsVisible && WindowState != WindowState.Minimized)
        {
            _ = PromptAutoUpdateAsync(result);
            return;
        }

        _pendingAutoUpdatePrompt = result;

        try
        {
            if (_notifyIcon is not null)
            {
                var version = string.IsNullOrWhiteSpace(result.AvailableVersion) ? "latest" : result.AvailableVersion;
                var title = _localizationService.GetString("Text_UpdateBalloonTitle", "Proxy Starter Update Available");
                var bodyFormat = _localizationService.GetString("Text_UpdateBalloonBody", "Version {0} is available. Click here to update.");
                _notifyIcon.ShowBalloonTip(5000, title, string.Format(bodyFormat, version), Forms.ToolTipIcon.Info);
            }
        }
        catch
        {
        }
    }

    private void TryFlushPendingAutoUpdatePrompt()
    {
        var pending = _pendingAutoUpdatePrompt;
        if (pending is null || _isHandlingAutoUpdatePrompt)
        {
            return;
        }

        _pendingAutoUpdatePrompt = null;
        _ = PromptAutoUpdateAsync(pending);
    }

    private async System.Threading.Tasks.Task PromptAutoUpdateAsync(SoftwareUpdateCheckResult result)
    {
        if (_isHandlingAutoUpdatePrompt || _softwareAutoUpdateService.IsVersionDismissed(result.AvailableVersion))
        {
            return;
        }

        _isHandlingAutoUpdatePrompt = true;
        try
        {
            var version = string.IsNullOrWhiteSpace(result.AvailableVersion) ? "latest" : result.AvailableVersion;
            string title;
            string body;

            if (result.Status == SoftwareUpdateStatus.PendingRestart)
            {
                title = _localizationService.GetString("Text_UpdateReadyTitle", "Update Ready");
                var bodyFormat = _localizationService.GetString(
                    "Text_UpdateReadyBody",
                    "Proxy Starter {0} is downloaded and ready. Restart now to apply the update?");
                body = string.Format(bodyFormat, version);
            }
            else
            {
                title = _localizationService.GetString("Text_UpdateAvailableTitle", "New Version Available");
                var bodyFormat = _localizationService.GetString(
                    "Text_UpdateAvailableBody",
                    "Proxy Starter {0} is available (current: {1}). Download and restart now to update?");
                body = string.Format(bodyFormat, version, result.CurrentVersion);
            }

            var confirmed = await _dialogService.ShowConfirmAsync(title, body);
            if (!confirmed)
            {
                _softwareAutoUpdateService.MarkVersionDismissed(result.AvailableVersion);
                return;
            }

            if (result.Status != SoftwareUpdateStatus.PendingRestart)
            {
                try
                {
                    _navigationService.Navigate(typeof(Views.SettingsPage));
                }
                catch
                {
                }

                var prepared = await _softwareUpdateService.CheckAndPrepareUpdateAsync(_settingsStore.Settings.UpdateFeedUrl);
                if (prepared.Status is not (SoftwareUpdateStatus.UpdateReady or SoftwareUpdateStatus.PendingRestart))
                {
                    return;
                }
            }

            await StopActiveServicesBeforeUpdateRestartAsync();
            _softwareUpdateService.ApplyPreparedUpdateAndRestart();
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "MainWindow: Apply auto-detected update");
            await _dialogService.ShowErrorAsync(DialogError.UpdateCheck, ex.Message);
        }
        finally
        {
            _isHandlingAutoUpdatePrompt = false;
        }
    }

    private async System.Threading.Tasks.Task StopActiveServicesBeforeUpdateRestartAsync()
    {
        try
        {
            await _vpnController.DisconnectAsync();
        }
        catch
        {
        }

        try
        {
            await _coreController.StopAsync();
        }
        catch
        {
        }
    }

    private void ShowTrayMenu()
    {
        CloseTrayMenu();

        if (_notifyIcon is null)
        {
            return;
        }

        var cursor = Forms.Cursor.Position;
        var screen = Forms.Screen.FromPoint(cursor);
        var scale = DpiHelper.GetScaleForPoint(cursor.X, cursor.Y);

        var workingArea = screen.WorkingArea;
        var workingLeft = workingArea.Left / scale;
        var workingTop = workingArea.Top / scale;
        var workingRight = workingArea.Right / scale;
        var workingBottom = workingArea.Bottom / scale;

        var cursorX = cursor.X / scale;
        var cursorY = cursor.Y / scale;

        var menuWindow = new Views.TrayMenuWindow(_viewModel, _coreController, _dialogService, _settingsStore, _proxyCatalogStore, _localizationService)
        {
            Topmost = true,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual
        };

        _trayMenuWindow = menuWindow;
        menuWindow.Closed += (_, _) =>
        {
            if (ReferenceEquals(_trayMenuWindow, menuWindow))
            {
                _trayMenuWindow = null;
            }
        };

        var width = menuWindow.Width;
        if (double.IsNaN(width) || width <= 0)
        {
            width = menuWindow.MinWidth > 0 ? menuWindow.MinWidth : 360;
        }

        var height = menuWindow.Height;
        if (double.IsNaN(height) || height <= 0)
        {
            height = menuWindow.MinHeight > 0 ? menuWindow.MinHeight : 520;
        }

        const double offset = 8;
        var left = cursorX + offset;
        var top = cursorY + offset;

        if (left + width > workingRight)
        {
            left = cursorX - width - offset;
        }

        if (top + height > workingBottom)
        {
            top = cursorY - height - offset;
        }

        var maxLeft = Math.Max(workingLeft, workingRight - width);
        var maxTop = Math.Max(workingTop, workingBottom - height);
        left = Math.Clamp(left, workingLeft, maxLeft);
        top = Math.Clamp(top, workingTop, maxTop);

        menuWindow.Left = left;
        menuWindow.Top = top;
        menuWindow.Show();
        menuWindow.Activate();
    }

    private void CloseTrayMenu()
    {
        try
        {
            _trayMenuWindow?.Close();
        }
        catch
        {
        }
        finally
        {
            _trayMenuWindow = null;
        }
    }

    private void DisposeTrayIcon()
    {
        CancelPendingMemoryTrim();

        if (_notifyIcon is null)
        {
            return;
        }

        CloseTrayMenu();
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _notifyIcon = null;
    }

    private static System.Drawing.Icon LoadTrayIcon()
    {
        try
        {
            var streamInfo = Application.GetResourceStream(new Uri("pack://application:,,,/ProxyStarter.ico", UriKind.Absolute));
            if (streamInfo?.Stream is null)
            {
                return SystemIcons.Application;
            }

            using var icon = new System.Drawing.Icon(streamInfo.Stream);
            return (System.Drawing.Icon)icon.Clone();
        }
        catch
        {
            return SystemIcons.Application;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    private void Dispatch(Action action)
    {
        if (Dispatcher.CheckAccess())
        {
            action();
            return;
        }

        Dispatcher.BeginInvoke(action, DispatcherPriority.Background);
    }
}

