using System;
using ProxyStarter.App.Services;
using Velopack;

namespace ProxyStarter.App;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        try
        {
            VelopackApp.Build().Run();
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "Startup: Velopack");
        }

        try
        {
            using var singleInstance = SingleInstanceService.Acquire(args);
            if (!singleInstance.IsPrimaryInstance)
            {
                singleInstance.NotifyExistingInstance();
                return;
            }

            var app = new App(singleInstance);
            app.InitializeComponent();
            app.Run();
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "Program.Main: Fatal startup error");
            try
            {
                System.Windows.MessageBox.Show(
                    $"Proxy Starter failed to start:\n\n{ex.Message}",
                    "Proxy Starter",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Error);
            }
            catch
            {
            }
        }
    }
}
