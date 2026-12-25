using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Specula.Desktop.Tests;

internal static partial class Program
{
    private static int _checks;

    private static void Check(bool ok, string description)
    {
        if (!ok) throw new Exception(description);
        _checks++;
    }

    private static void Refuses(Action operation)
    {
        try { operation(); }
        catch (InvalidOperationException) { _checks++; return; }
        throw new Exception("Expected refusal");
    }

    private static async Task Main(string[] args)
    {
        if (typeof(Logon).Assembly.GetType("Specula.Desktop.WindowsLogonTasks") != null)
            throw new InvalidOperationException("Run the Debug fixtures only. Windows adapter must be absent.");
        Check(Logon.ForInstalledDesktop() == null, "registration disabled");
        var root = Path.Combine(Path.GetFullPath(args.Single()), Guid.NewGuid().ToString("N"));
        var home = new RuntimeState(root);
        var id = home.Initialize();
        var config = new Settings { Network = "fixture" };
        RuntimeState.SaveConfig(home.Config, config);
        Directory.CreateDirectory(home.JournalPath);
        Directory.CreateDirectory(Path.Combine(root, "operations"));
        await Lifecycle(home, id);
        await CommandExit(new RuntimeState(Path.Combine(root, "exit")));
        LogonCases(home, id);
        Coverage(home, id, config);
        Icons();
        Console.WriteLine($"PASS {_checks} checks. No system scheduler, desktop windows, probes or child processes.");
    }

    private static async Task CommandExit(RuntimeState home)
    {
        var limit = TimeSpan.FromSeconds(5);
        Check(!await ObserverExit.RequestAsync(home, limit, default) && !Directory.Exists(home.Root), "no bootstrap");
        home.Decide(home.Initialize(), "accepted");
        var consent = home.Consent;
        using (var desktop = WindowLease.Acquire(home, true, () => { }))
        {
            using var writer = new Journal(home.JournalPath, 5000000).LockCollector();
            Check(!await ObserverExit.RequestAsync(home, TimeSpan.FromMilliseconds(10), default)
                && home.Mode == "running" && !ObserverExit.Requested(home), "timeout leaves live round alone");
            var exit = ObserverExit.RequestAsync(home, limit, default);
            Check(ObserverExit.Requested(home) && !ObserverExit.Requested(new RuntimeState(home.Root + "-other"))
                && !exit.IsCompleted && home.Mode == "running", "profile-scoped drain");
            Check(!await ObserverExit.RequestAsync(home, limit, default), "duplicate request");
            writer.Dispose();
            for (int i = 0; i < 30 && home.Mode != "stopped"; i++) await Task.Delay(50);
            Check(home.Mode == "stopped" && !exit.IsCompleted, "desktop must exit too");
            desktop!.Dispose();
            Check(await exit && !ObserverExit.Requested(home) && home.Consent == consent, "exit retains consent");
        }
        Check(await ObserverExit.RequestAsync(home, limit, default), "idempotent exit");
    }

    private static async Task Lifecycle(RuntimeState home, Guid id)
    {
        using var shown = new AutoResetEvent(false);
        using (var first = WindowLease.Acquire(home, false, () => shown.Set()))
        {
            Check(first != null, "primary");
            Check(WindowLease.Acquire(home, true, () => { }) == null && !shown.WaitOne(120), "silent duplicate");
            Check(WindowLease.Acquire(home, false, () => { }) == null && shown.WaitOne(3000), "restore primary");
        }
        using var reopened = WindowLease.Acquire(home, true, () => { });
        Check(reopened != null, "lease released");
        Check(ObservationControl.HideOnClose(false, false) && !ObservationControl.HideOnClose(false, true) &&
            !ObservationControl.HideOnClose(true, false), "close / logoff / history");
        Check(!ObservationControl.Render(false, false) && !ObservationControl.Render(true, true) &&
            ObservationControl.Render(true, false), "hidden work");
        var now = DateTimeOffset.UtcNow;
        bool active = false;
        int starts = 0;
        Func<bool> Start()
        {
            starts++;
            active = true;
            return () => active;
        }
        var tray = new ObservationControl(home, Start);
        Check(!ObservationControl.AllowSilent(home, false), "no silent initialization");
        Check(!tray.Tick(now).CanToggle && starts == 0, "missing");
        home.Decide(id, "declined");
        Check(!tray.Tick(now.AddSeconds(1)).CanToggle && starts == 0, "declined");
        home.Decide(id, "accepted");
        now = DateTimeOffset.UtcNow;
        Check(ObservationControl.AllowSilent(home, false) && !ObservationControl.AllowSilent(home, true), "default only at login");
        Check(tray.Tick(now).Color == Iris.Unknown && starts == 1, "start is not evidence");
        tray.Tick(now.AddMinutes(1));
        Check(starts == 1, "pending supervisor");
        active = false;
        using (var writer = new Journal(home.JournalPath, 5000000).LockCollector())
        {
            tray.Tick(now.AddMinutes(2));
            Check(starts == 1, "orphan writer");
        }
        tray.Tick(now.AddMinutes(3));
        Check(starts == 2, "supervisor crash");
        var decision = home.Consent;
        tray.Toggle("running");
        Refuses(() => tray.Toggle("paused"));
        active = false;
        var reload = new ObservationControl(new RuntimeState(home.Root), Start);
        Check(reload.Tick(now.AddHours(1)).Color == Iris.Paused && starts == 2 && home.Consent == decision,
            "no resume after crash or login");
        reload.Toggle("paused");
        reload.Tick(now.AddHours(1));
        reload.Tick(now.AddHours(2));
        Check(starts == 3 && home.Mode == "running", "explicit resume once");
        Check(!await reload.FinishAsync(false, false, TimeSpan.Zero) && home.Mode == "running", "cancel exit");
        Check(!await reload.FinishAsync(true, false, TimeSpan.Zero) && home.Mode == "stopped", "busy timeout");
        active = false;
        Check(await reload.FinishAsync(true, false, TimeSpan.Zero) && home.Consent == decision, "confirmed exit");
        var later = new ObservationControl(home, Start);
        Check(later.Tick(now.AddHours(3)).Mode == "stopped" && starts == 3, "stop preserved");
        string history = Path.Combine(home.JournalPath, "fixture.txt");
        File.WriteAllText(history, "retained");
        later.Toggle("stopped");
        using (var lease = File.Open(Path.Combine(home.Root, "operations", "watchdog.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            later.Tick(now.AddHours(4));
            Check(starts == 3, "existing watcher");
            Check(!await later.FinishAsync(true, true, TimeSpan.Zero), "withdraw waits");
            Check(home.Consent?.Status == "withdrawn" && !home.CanCollect(id) && !home.CanTransmit,
                "withdraw effective before drain");
        }
        Check(await later.FinishAsync(true, false, TimeSpan.Zero) && File.ReadAllText(history) == "retained",
            "history preserved");
        var blocked = new ObservationControl(home, Start);
        Refuses(() => blocked.Toggle("stopped"));
        Check(!ObservationControl.AllowSilent(home, false), "withdrawal blocks logon");
        Check(!blocked.Tick(now.AddDays(1)).CanToggle && starts == 3, "renewal required");
        Console.WriteLine("PASS window lease, hide policy, locks, recovery, pause, drain, withdrawal");
    }

    private static void Coverage(RuntimeState home, Guid id, Settings settings)
    {
        home.Decide(id, "accepted");
        settings = settings with { Ssh = new("test.invalid", "synthetic", Path.Combine(home.Root, "unused")) };
        RuntimeState.SaveConfig(home.Config, settings);
        var now = DateTimeOffset.UtcNow;
        var freshness = new Freshness(settings, now);
        var key = Signal.Key(settings);
        Observation Sample(string source, ProbeState state) =>
            Observation.Create(Guid.NewGuid(), now, ObservationKind.Measurement, source, "1",
                settings.Profile, state, "fixture") with { CompletedAt = now };
        void Save(Health health) =>
            new Signal(1, id, key, now, health, freshness.Coverage, freshness.ValidUntil).Publish(home);
        Display Read(int age = 0) => Signal.Read(home, id, now.AddSeconds(age), true, true);
        freshness.Record(Sample(Channel.Network, ProbeState.Healthy), now);
        Save(freshness.Evaluate(now));
        Check(Read().Color == Iris.Unknown, "partial data");
        freshness.Record(Sample(Channel.Server, ProbeState.Failed), now);
        Save(freshness.Evaluate(now));
        Check(Read(5).Color == Iris.Running && Read(5).Text.Contains("5 с назад"), "failed target still measured");
        Check(Read(51).Color == Iris.Unknown && Read(-1).Color == Iris.Unknown, "expired or future heartbeat");
        Check(Signal.Read(home, id, now, true, false).Color == Iris.Unknown, "lost writer");
        new Signal(1, id, key, now, Health.Current, now, now.AddYears(1)).Publish(home);
        Check(Read().Color == Iris.Unknown, "tampered freshness window");
        new Signal(1, Guid.NewGuid(), key, now, Health.Current, now, freshness.ValidUntil).Publish(home);
        Check(Read().Color == Iris.Unknown, "wrong node");
        now = now.AddSeconds(571);
        Save(freshness.Evaluate(now));
        Check(Read().Color == Iris.Unknown, "suspect");
        now = now.AddSeconds(30);
        Save(freshness.Evaluate(now));
        Check(Read().Color == Iris.Fault, "confirmed stall");
        freshness.Resume(now);
        Save(freshness.Evaluate(now));
        Check(Read().Color == Iris.Unknown, "resume grace");
        Save(Health.Budget);
        Check(Read().Color == Iris.Fault, "budget");
        RuntimeState.SaveConfig(home.Config, settings with { Network = "other" });
        Check(Read().Color == Iris.Unknown, "changed settings");
        File.WriteAllText(home.PathFor("iris"), "{");
        Check(Read().Color == Iris.Unknown, "malformed snapshot");
        File.WriteAllText(home.PathFor("control"), "{");
        Check(Read().Mode == "stopped", "damaged mode fails closed");
        Console.WriteLine("PASS coverage, heartbeat, profile, stall, budget and corrupt status");
    }

    private static void Icons()
    {
        var hashes = new Dictionary<Iris, string>
        {
            [Iris.Fault] = "40d8159f5cd7fb19acef8baca651491988070c7bd8a532e729d113d52020160b",
            [Iris.Paused] = "6c144f42eaf68206db2acda514ccfc7ea897c1eb8633fbd940170dfe69a45a97",
            [Iris.Running] = "9a3dbd435382efc9660a74e2ea57e1d2f8ad5bcfb17612b56c1d9ceb1294e387",
            [Iris.Unknown] = "59c933d9df82d2bee0a7e4ef6f0082f777926291d589992e7fae196a4f77a857"
        };
        foreach (var (color, hash) in hashes)
        {
            Check(Convert.ToHexStringLower(SHA256.HashData(IrisIcon.Resource(color))) == hash, "embedded hash");
            foreach (int size in new[] { 16, 20, 24, 32, 48, 64, 128, 256 })
            {
                var (png, width) = IrisIcon.Frame(color, size);
                using var stream = new MemoryStream(png);
                using var bitmap = new Bitmap(stream);
                using var icon = IrisIcon.Load(color, size);
                Check(width == size && bitmap.Width == size && bitmap.Height == size &&
                    icon.Value.Width == size && icon.Value.Height == size, "native frame");
                foreach (int panel in new[] { 32, 245 })
                {
                    int visible = 0;
                    for (int x = 0; x < size; x++)
                    for (int y = 0; y < size; y++)
                    {
                        var pixel = bitmap.GetPixel(x, y);
                        var luma = (pixel.R * 0.213 + pixel.G * 0.715 + pixel.B * 0.072);
                        if (Math.Abs(luma - panel) * pixel.A / 255 > 50) visible++;
                    }
                    Check(visible > size * size / 8, "contrast proxy");
                }
            }
            foreach (var (request, source) in new[] { (17,20), (22,24), (28,32), (40,48), (192,256), (300,256) })
            {
                using var icon = IrisIcon.Load(color, request);
                Check(icon.Value.Width == source && icon.Value.Height == source, "never resample");
            }
        }
        Console.WriteLine("PASS four hashes, 32 native frames, 24 nonstandard requests, light/dark pixel contrast");
    }
}
