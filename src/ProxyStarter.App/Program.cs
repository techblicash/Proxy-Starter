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
}
