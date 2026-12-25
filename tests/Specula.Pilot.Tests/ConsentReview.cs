using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Specula.Delivery;
using Specula.Desktop;

namespace Specula.Pilot.Tests;

internal static class ConsentReview
{
    static IEnumerable<DependencyObject> Controls(DependencyObject root)
    {
        yield return root;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var item in Controls(child)) yield return item;
    }

    internal static int Run()
    {
        string folder = Path.Combine(AppContext.BaseDirectory, "consent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string log = Path.Combine(folder, "checks.txt");
        void Check(bool success, string name)
        {
            File.AppendAllText(log, (success ? "PASS " : "FAIL ") + name + Environment.NewLine);
            if (!success) throw new InvalidDataException(name);
        }
        try
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var owner = new Window { ShowInTaskbar=false, ShowActivated=false, Width=1, Height=1,
                WindowStartupLocation=WindowStartupLocation.Manual, Left=-12000, Top=-6000 };
            owner.Show();
            var home = new RuntimeState(folder);
            var id = home.Initialize();
            home.EnsureProfile();
            home.Decide(id,"accepted");
            home.SetMode("paused");
            var settings = RuntimeState.ReadConfig(home.Config) with { DnsName = "example.invalid" };
            RuntimeState.SaveConfig(home.Config,settings);
            LocalObservation.SaveChoice(home,settings,true);
            var receiver = new Uri("https://127.0.0.1:48794/");
            void Inspect(bool saved)
            {
                bool? matched = null;
                owner.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,new Action(() =>
                {
                    var dialog = owner.OwnedWindows.OfType<Window>().Single(w => w.IsVisible);
                    var fields = Controls(dialog).ToArray();
                    var box = fields.OfType<IndicatorCheck>().SingleOrDefault();
                    var address = fields.OfType<TextBox>().Single();
                    matched = fields.OfType<PasswordBox>().Single().Password.Length == 0 &&
                        (saved ? box == null && address.IsReadOnly && address.Text == receiver.AbsoluteUri &&
                                 fields.OfType<TextBlock>().Any(t => t.Text.Contains("Согласие на передачу сохранено"))
                               : box?.IsChecked == false);
                    dialog.Close();
                }));
                Specula.Desktop.Enrollment.Open(owner,home);
                Check(matched == true, saved ? "existing grant shown without new prompt" : "explicit opt-in required");
            }
            Inspect(false);
            Participation.Record(home,receiver,"synthetic-only");
            var original = Participation.Load(home)!;
            var decision = home.Consent!;
            var paths = new[] { home.ConsentPath, home.PathFor("dns-choice"), home.PathFor("participation") };
            var before = paths.Select(File.ReadAllBytes).ToArray();
            home = new RuntimeState(folder);
            Check(home.Initialize()==id && RuntimeState.Permitted(home.Consent,id,DateTimeOffset.UtcNow),
                "reopen same node and terms");
            LocalObservation.Authorize(home,settings);
            Check(LocalObservation.HasDnsPermission(home,settings), "same DNS scope accepted");
            var other=settings with { DnsName="different.invalid" };
            RuntimeState.SaveConfig(home.Config,other);
            Check(!LocalObservation.HasDnsPermission(home,other), "DNS change requires new permission");
            RuntimeState.SaveConfig(home.Config,settings);
            Check(!home.CanTransmit, "pause retained");
            Inspect(true);
            Check(paths.Select((p,i) => File.ReadAllBytes(p).SequenceEqual(before[i])).All(b => b),
                "inspection preserves all three decisions byte for byte");
            home.SetMode("running");
            Check(home.CanTransmit && Participation.Active(home)==original, "same enrollment after restart");
            Check(!RuntimeState.Permitted(decision with { TermsVersion="superseded" },id,DateTimeOffset.UtcNow) &&
                  !RuntimeState.Permitted(decision,Guid.NewGuid(),DateTimeOffset.UtcNow), "other terms and UUID rejected");
            home.SetMode("paused");
            bool rejected=false;
            try { Participation.Record(home,new Uri("https://127.0.0.1:48795/"),"fixture",original); }
            catch (InvalidOperationException) { rejected=true; }
            Check(rejected && Participation.Load(home)==original,"other recipient rejected");
            Participation.Record(home,receiver,"replacement-fixture",original);
            var updated=Participation.Load(home)!;
            Check(updated == (original with { ProtectedToken="replacement-fixture" }), "token rotation preserves consent boundary");
            home.Decide(id,"withdrawn");
            Check(!home.CanTransmit && !home.CanCollect(id), "withdrawal respected");
            home.Decide(id,"accepted");
            Check(!home.CanTransmit, "local rejoin never restores transmission");
            Check(!LocalObservation.HasDnsPermission(home,settings), "rejoin never restores DNS permission");
            home.SetMode("stopped");
            rejected=false;
            try { Participation.Record(home,receiver,"stale-dialog",updated); }
            catch (InvalidOperationException) { rejected=true; }
            Check(rejected && Participation.Load(home)==updated,"stale token form cannot renew participation");
            Inspect(false);
            owner.Close();
            app.Shutdown();
            return 0;
        }
        catch(Exception ex) { File.AppendAllText(log,ex.ToString()); return 3; }
    }
}
