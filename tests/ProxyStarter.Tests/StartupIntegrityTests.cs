using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Markup;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using ProxyStarter.App;
using ProxyStarter.App.Services;
using ProxyStarter.App.ViewModels;
using Xunit;
using ProxyApp = ProxyStarter.App.App;

namespace ProxyStarter.Tests;

public sealed class StartupIntegrityTests
{
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void LocalizationDictionaries_HaveNoDuplicateKeys_HaveExactParity_AndLoadInWpf()
    {
        var appDir = LocateAppSourceDirectory();
        var enPath = Path.Combine(appDir, "Resources", "Strings.en-US.xaml");
        var zhPath = Path.Combine(appDir, "Resources", "Strings.zh-CN.xaml");

        var enKeys = ReadResourceKeys(enPath);
        var zhKeys = ReadResourceKeys(zhPath);

        AssertNoDuplicates(enPath, enKeys);
        AssertNoDuplicates(zhPath, zhKeys);

        var enSet = new HashSet<string>(enKeys, StringComparer.Ordinal);
        var zhSet = new HashSet<string>(zhKeys, StringComparer.Ordinal);
        Assert.Empty(enSet.Except(zhSet));
        Assert.Empty(zhSet.Except(enSet));

        // Actually parse both ResourceDictionaries through WPF's XamlReader on an STA thread.
        RunOnStaThread(() =>
        {
            using var enStream = File.OpenRead(enPath);
            var enDict = Assert.IsType<ResourceDictionary>(XamlReader.Load(enStream));
            Assert.Equal(enSet.Count, enDict.Count);

            using var zhStream = File.OpenRead(zhPath);
            var zhDict = Assert.IsType<ResourceDictionary>(XamlReader.Load(zhStream));
            Assert.Equal(zhSet.Count, zhDict.Count);
        });
    }

    [Fact]
    public void AllAppXamlFiles_HaveNoDuplicateKeysInAnyResourceDictionary()
    {
        var appDir = LocateAppSourceDirectory();
        foreach (var file in Directory.EnumerateFiles(appDir, "*.xaml", SearchOption.AllDirectories))
        {
            var doc = XDocument.Load(file);
            foreach (var rd in doc.Descendants().Where(e => e.Name.LocalName == "ResourceDictionary"))
            {
                var keys = rd.Elements()
                    .Select(e => e.Attribute(XamlNs + "Key")?.Value)
                    .Where(k => !string.IsNullOrWhiteSpace(k))
                    .Cast<string>()
                    .ToList();
                AssertNoDuplicates(file, keys);
            }
        }
    }

    [Fact]
    public void App_InitializeComponent_And_CoreDiGraph_ResolvesWithoutError()
    {
        RunOnStaThread(() =>
        {
            var app = System.Windows.Application.Current as ProxyApp ?? new ProxyApp();
            if (app.Resources.MergedDictionaries.Count == 0)
            {
                app.InitializeComponent();
            }

            var services = ProxyApp.Services;
            Assert.NotNull(services.GetRequiredService<AppSettingsStore>());
            Assert.NotNull(services.GetRequiredService<VpnStore>());
            Assert.NotNull(services.GetRequiredService<VpnRoutingState>());
            Assert.NotNull(services.GetRequiredService<VpnClientDownloadService>());
            Assert.NotNull(services.GetRequiredService<ConfigWriter>());
            Assert.NotNull(services.GetRequiredService<SingBoxConfigWriter>());
            Assert.NotNull(services.GetRequiredService<SystemProxyService>());
            Assert.NotNull(services.GetRequiredService<CoreController>());
            Assert.NotNull(services.GetRequiredService<VpnController>());
            Assert.NotNull(services.GetRequiredService<MainWindowViewModel>());
            Assert.NotNull(services.GetRequiredService<VpnViewModel>());
            Assert.NotNull(services.GetRequiredService<DashboardViewModel>());
            Assert.NotNull(services.GetRequiredService<ProfilesViewModel>());
            Assert.NotNull(services.GetRequiredService<NodesViewModel>());
            Assert.NotNull(services.GetRequiredService<RulesViewModel>());
            Assert.NotNull(services.GetRequiredService<LogsViewModel>());
            Assert.NotNull(services.GetRequiredService<ConnectionsViewModel>());
            Assert.NotNull(services.GetRequiredService<SettingsViewModel>());
            Assert.NotNull(services.GetRequiredService<ProxyStarter.App.Views.DashboardPage>());
            Assert.NotNull(services.GetRequiredService<ProxyStarter.App.Views.VpnPage>());
            Assert.NotNull(services.GetRequiredService<MainWindow>());
            var trayMenu = new ProxyStarter.App.Views.TrayMenuWindow(
                services.GetRequiredService<MainWindowViewModel>(),
                services.GetRequiredService<CoreController>(),
                services.GetRequiredService<IDialogService>(),
                services.GetRequiredService<AppSettingsStore>(),
                services.GetRequiredService<ProxyCatalogStore>(),
                services.GetRequiredService<LocalizationService>());
            Assert.NotNull(trayMenu);
        });
    }

    private static List<string> ReadResourceKeys(string path)
    {
        var doc = XDocument.Load(path);
        return doc.Root!
            .Elements()
            .Select(e => e.Attribute(XamlNs + "Key")?.Value)
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Cast<string>()
            .ToList();
    }

    private static void AssertNoDuplicates(string path, IReadOnlyList<string> keys)
    {
        var duplicates = keys
            .GroupBy(k => k, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => $"{g.Key} ({g.Count()}x)")
            .ToList();

        Assert.True(duplicates.Count == 0, $"Duplicate x:Key found in {path}: {string.Join(", ", duplicates)}");
    }

    private static string LocateAppSourceDirectory()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "src", "ProxyStarter.App");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate src/ProxyStarter.App directory from test output path.");
    }

    private static void RunOnStaThread(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            throw new AggregateException("STA test execution failed.", failure);
        }
    }
}
