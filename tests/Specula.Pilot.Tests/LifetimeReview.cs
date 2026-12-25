using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using Specula.Desktop;

namespace Specula.Pilot.Tests;

internal static class LifetimeReview
{
    internal static int Run(string action)
    {
        var home = RuntimeState.Local;
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "State"));
        if (App.ReviewOnly || action is not ("first" or "again") || home.Root != root ||
            typeof(Collector).Assembly.GetType("Specula.NoNetworkSample") == null ||
            typeof(App).Assembly.GetType("Specula.Desktop.WindowsLogonTasks") != null) return 2;

        var settings = new Settings { Network = "fixture", Configuration = "synthetic", ControlIntervalSeconds = 15 };
        if (action == "first")
        {
            if (Directory.Exists(root)) return 2;
            var id = home.Initialize();
            home.EnsureProfile();
            RuntimeState.SaveConfig(home.Config, settings);
            home.Decide(id, "accepted");
        }
        else if (!ObservationControl.HasLease(home)) return 2;
        if (RuntimeState.ReadConfig(home.Config) != settings || !home.CanCollect(home.Identity!.NodeId)) return 2;

        void Log(string text) => File.AppendAllText(Path.Combine(root, "review.log"), action + " " + text + Environment.NewLine);
        bool ran = false;
        var app = new App { BeforeShow = window =>
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.ShowActivated = window.ShowInTaskbar = false;
            window.Left = SystemParameters.VirtualScreenLeft - 12000;
            window.Top = -6000;
            window.ContentRendered += async (_, _) =>
            {
                if (ran) return;
                ran = true;
                var deadline = Environment.TickCount64 + 20000;
                while (ObservationControl.Read(home, DateTimeOffset.UtcNow).Color != Iris.Running)
                {
                    if (Environment.TickCount64 >= deadline) throw new TimeoutException("Iris");
                    await Task.Delay(150);
                }
                Log("running");
                window.Close();
                if (window.IsVisible || !ObservationControl.HasLease(home)) throw new InvalidOperationException("hide");
                Log("hidden with active watchdog");
                window.TrayMenu!.Items[5].PerformClick();
                Log("exit GUI");
            };
        }};
        app.InitializeComponent();
        app.DispatcherUnhandledException += (_, e) =>
        {
            Log(e.Exception.ToString());
            e.Handled = true;
            app.Shutdown(1);
        };
        int exitCode = app.Run();
        return ran && exitCode == 0 && ObservationControl.HasLease(home) ? 0 : 1;
    }
}
