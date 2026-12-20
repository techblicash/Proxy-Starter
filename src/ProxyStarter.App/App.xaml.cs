using System;
using System.Linq;
using System.Windows;
using System.Threading.Tasks;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using ProxyStarter.App.Helpers;
using ProxyStarter.App.Services;
using ProxyStarter.App.ViewModels;
using ProxyStarter.App.Views;
using Wpf.Ui;
using Wpf.Ui.Abstractions;

namespace ProxyStarter.App;

public partial class App : System.Windows.Application
{
    private readonly ServiceProvider _serviceProvider;
    private readonly SingleInstanceService? _singleInstance;

    public static IServiceProvider Services => ((App)Current)._serviceProvider;

    public App() : this(null)
    {
    }

    public App(SingleInstanceService? singleInstance)
    {
        _singleInstance = singleInstance;
        var services = new ServiceCollection();
        ConfigureServices(services);
        _serviceProvider = services.BuildServiceProvider();
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        services.AddHttpClient();
        services.AddHttpClient("MihomoApi", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            ConnectTimeout = TimeSpan.FromSeconds(3)
        });
        services.AddHttpClient("SubscriptionDirect")
            .ConfigureHttpClient(client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
            })
            .ConfigurePrimaryHttpMessageHandler(() =>
            {
                return new System.Net.Http.HttpClientHandler
                {
                    AutomaticDecompression = System.Net.DecompressionMethods.All,
                    UseProxy = false
                };
            });

        services.AddHttpClient("SubscriptionSystemProxy")
            .ConfigureHttpClient(client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
            })
            .ConfigurePrimaryHttpMessageHandler(() =>
            {
                return new System.Net.Http.WinHttpHandler
                {
                    AutomaticDecompression = System.Net.DecompressionMethods.All,
                    WindowsProxyUsePolicy = System.Net.Http.WindowsProxyUsePolicy.UseWinInetProxy
                };
            });
        services.AddSingleton<AppSettingsStore>();
        services.AddSingleton<SubscriptionStore>();
        services.AddSingleton<DefaultRulesService>();
        services.AddSingleton<SubscriptionCacheStore>();
        services.AddSingleton<ProxyCatalogStore>();
        services.AddSingleton<SubscriptionParser>();
        services.AddSingleton<SubscriptionService>();
        services.AddSingleton<RulesStore>();
        services.AddSingleton<VpnStore>();
        services.AddSingleton<VpnRoutingState>();
        services.AddSingleton<VpnClientDownloadService>();
        services.AddSingleton<ConfigWriter>();
        services.AddSingleton<SingBoxConfigWriter>();
        services.AddSingleton<MihomoCoreAdapter>();
        services.AddSingleton<SingBoxCoreAdapter>();
        services.AddSingleton<ProxyCoreAdapterFactory>();
        services.AddSingleton<CoreDownloadService>();
        services.AddSingleton<SoftwareUpdateService>();
        services.AddSingleton<SoftwareAutoUpdateService>();
        services.AddSingleton<SystemProxyService>();
        services.AddSingleton<IMihomoProcessService, MihomoProcessService>();
        services.AddSingleton<CoreController>();
        services.AddSingleton<CoreHealthMonitorService>();
        services.AddSingleton<TrafficMonitorService>();
        services.AddSingleton<ConnectionMonitorService>();
        services.AddSingleton<ConnectionsMonitorService>();
        services.AddSingleton<MihomoLogService>();
        services.AddSingleton<VpnController>();
        services.AddSingleton<MihomoApiClient>();
        services.AddSingleton<LatencyTestService>();
        services.AddSingleton<SubscriptionAutoUpdateService>();
        services.AddSingleton<AutoStartService>();
        services.AddSingleton<QosPolicyService>();
        services.AddSingleton<IDialogService, DialogService>();
        services.AddSingleton<AppThemeService>();
        services.AddSingleton<LocalizationService>();
        services.AddSingleton<IWindowService, WindowService>();
        services.AddSingleton<INavigationViewPageProvider, NavigationViewPageProvider>();
        services.AddSingleton<INavigationService, NavigationService>();
        services.AddSingleton<MainWindowViewModel>();
        services.AddSingleton<MainWindow>();

        services.AddTransient<DashboardViewModel>();
        services.AddTransient<ProfilesViewModel>();
        services.AddSingleton<NodesViewModel>();
        services.AddSingleton<VpnViewModel>();
        services.AddTransient<RulesViewModel>();
        services.AddTransient<LogsViewModel>();
        services.AddTransient<ConnectionsViewModel>();
        services.AddTransient<SettingsViewModel>();

        services.AddTransient<DashboardPage>();
        services.AddTransient<ProfilesPage>();
        services.AddTransient<NodesPage>();
        services.AddTransient<VpnPage>();
        services.AddTransient<RulesPage>();
        services.AddTransient<LogsPage>();
        services.AddTransient<ConnectionsPage>();
        services.AddTransient<SettingsPage>();
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        RegisterCrashHandlers();

        try
        {
            System.Windows.Forms.Application.SetHighDpiMode(System.Windows.Forms.HighDpiMode.PerMonitorV2);
        }
        catch
        {
        }

        try
        {
            DpiHelper.EnsurePerMonitorV2();

            var settingsStore = _serviceProvider.GetRequiredService<AppSettingsStore>();
            var settings = settingsStore.Settings;

            var localizationService = _serviceProvider.GetRequiredService<LocalizationService>();
            localizationService.ApplyLanguage(settings.Language);

            var window = _serviceProvider.GetRequiredService<MainWindow>();
            Current.MainWindow = window;

            var windowService = _serviceProvider.GetRequiredService<IWindowService>();
            _singleInstance?.StartListening(() =>
            {
                Dispatcher.BeginInvoke(() => windowService.ShowMainWindow(), DispatcherPriority.Normal);
            });

            var themeService = _serviceProvider.GetRequiredService<AppThemeService>();
            themeService.ApplyTheme(settings.Theme, window);

            var startInTray = settings.HideToTrayOnWindowsStartup
                && e.Args.Contains(AutoStartService.StartupArgument, StringComparer.OrdinalIgnoreCase);
            if (!startInTray)
            {
                window.Show();
            }

            base.OnStartup(e);

            // Run non-UI startup preparation asynchronously so the main window/tray appears immediately.
            var startupPrepTask = Task.Run(() =>
            {
                try
                {
                    var systemProxyService = _serviceProvider.GetRequiredService<SystemProxyService>();
                    systemProxyService.Restore();
                }
                catch (Exception ex)
                {
                    CrashLogger.Log(ex, "Startup: Restore system proxy");
                }

                try
                {
                    var autoStartService = _serviceProvider.GetRequiredService<AutoStartService>();
                    autoStartService.SyncOnStartup(settings);
                }
                catch (Exception ex)
                {
                    CrashLogger.Log(ex, "Startup: Sync auto-start");
                }

                try
                {
                    var subscriptionStore = _serviceProvider.GetRequiredService<SubscriptionStore>();
                    var subscriptionService = _serviceProvider.GetRequiredService<SubscriptionService>();
                    subscriptionService.RebuildCatalogFromCacheIfNeeded(subscriptionStore.Load());
                }
                catch (Exception ex)
                {
                    CrashLogger.Log(ex, "Startup: RebuildCatalogFromCache");
                }
            });

            var qosPolicyService = _serviceProvider.GetRequiredService<QosPolicyService>();
            _ = qosPolicyService.ApplyAsync(settings, silent: true);

            var subscriptionAutoUpdate = _serviceProvider.GetRequiredService<SubscriptionAutoUpdateService>();
            subscriptionAutoUpdate.Start();

            var softwareAutoUpdate = _serviceProvider.GetRequiredService<SoftwareAutoUpdateService>();
            softwareAutoUpdate.Start();

            var logService = _serviceProvider.GetRequiredService<MihomoLogService>();
            logService.Start();

            var coreHealthMonitor = _serviceProvider.GetRequiredService<CoreHealthMonitorService>();
            coreHealthMonitor.Start();

            if (settings.AutoStartCore)
            {
                await startupPrepTask;
                var viewModel = _serviceProvider.GetRequiredService<MainWindowViewModel>();
                await viewModel.ToggleCoreCommand.ExecuteAsync(null);
            }
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "Startup: Unhandled exception");
            try
            {
                System.Windows.MessageBox.Show(
                    $"Proxy Starter failed to start:\n\n{ex.Message}",
                    "Proxy Starter",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch
            {
            }

            Shutdown(-1);
        }
    }

    private void RegisterCrashHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            if (args.Exception is not null)
            {
                CrashLogger.Log(args.Exception, "DispatcherUnhandledException");
            }

            if (args.Exception is OutOfMemoryException or StackOverflowException or AccessViolationException)
            {
                return;
            }

            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                CrashLogger.Log(ex, "AppDomain.UnhandledException");
            }

            try
            {
                _serviceProvider.GetService<SystemProxyService>()?.Restore();
            }
            catch
            {
            }
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            if (args.Exception is not null)
            {
                CrashLogger.Log(args.Exception, "TaskScheduler.UnobservedTaskException");
            }

            args.SetObserved();
        };
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            using var shutdownCts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(5));
            var vpnController = _serviceProvider.GetService<VpnController>();
            if (vpnController is not null)
            {
                Task.Run(() => vpnController.DisconnectAsync(shutdownCts.Token)).GetAwaiter().GetResult();
            }

            var coreController = _serviceProvider.GetService<CoreController>();
            if (coreController is not null)
            {
                Task.Run(() => coreController.StopAsync(shutdownCts.Token)).GetAwaiter().GetResult();
            }
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "OnExit: Stop core");
        }
        finally
        {
            try
            {
                _serviceProvider.GetService<SystemProxyService>()?.Restore();
            }
            catch (Exception ex)
            {
                CrashLogger.Log(ex, "OnExit: Restore system proxy");
            }
        }

        try
        {
            _serviceProvider.Dispose();
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "OnExit: Dispose service provider");
        }

        base.OnExit(e);
    }
}
