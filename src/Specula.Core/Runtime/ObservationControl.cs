using System.Security.Cryptography;
using System.Text.Json;

namespace Specula;

internal enum Iris { Unknown, Running, Paused, Fault }
internal sealed record Display(Iris Color, string Text, string Mode, bool CanToggle);
internal sealed record Signal(int Schema, Guid Node, string Profile, DateTimeOffset Stamp, Health Health,
    DateTimeOffset? Coverage, DateTimeOffset? Until)
{
    internal static string Key(Settings settings) => Convert.ToHexString(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(settings, Json.Options)));

    // Sole writer is the owner of watchdog.lock. A status write failure must never stop observations.
    internal void Publish(RuntimeState home)
    {
        try { Checkpoint.Replace(home.PathFor("iris"), JsonSerializer.SerializeToUtf8Bytes(this, Json.Options)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static Display Read(RuntimeState home, Guid id, DateTimeOffset now, bool watcher, bool collector)
    {
        string mode = home.Mode;
        Display Show(Iris color, string text, bool toggle = true) => new(color, "SPECULA · " + text, mode, toggle);
        var decision = home.Consent;
        if (!RuntimeState.Permitted(decision, id, now))
            return Show(Iris.Unknown, "нет согласия · сбор отключён", false);
        if (mode == "paused") return Show(Iris.Paused, "мониторинг приостановлен");
        if (mode != "running") return Show(Iris.Unknown, "мониторинг остановлен");
        if (Delivery.Participation.Active(home) is { } link && link.Clock(home).Load().Evaluate(now).Expired)
            return Show(Iris.Paused, "сбор остановлен · ожидается связь или ручное возобновление");
        var pulse = Checkpoint.Current<Signal>(home.PathFor("iris"));
        var profile = Delivery.Participation.Effective(home);
        if (pulse is not { Schema: 1 } || pulse.Node != id || pulse.Stamp > now ||
            pulse.Stamp < decision!.AcceptedAtUtc || pulse.Profile != Key(profile))
            return Show(Iris.Unknown, "нет актуальных измерений");
        bool recent = now - pulse.Stamp <= ObservationParameters.PulseLifetime;
        if (recent && pulse.Health is Health.Stalled or Health.Budget)
        {
            string issue = pulse.Health == Health.Budget ? "исчерпан лимит журнала" : "сбой сбора измерений";
            return Show(Iris.Fault, $"{issue} · сводка {(long)(now - pulse.Stamp).TotalSeconds} с назад");
        }
        if (pulse.Coverage is not { } at || at > pulse.Stamp || at < decision.AcceptedAtUtc)
            return Show(Iris.Unknown, "ожидание измерений");
        string age = (long)(now - at).TotalSeconds + " с назад";
        if (!watcher || !collector || !recent || pulse.Health != Health.Current || !(now <= pulse.Until) ||
            pulse.Until - at != Freshness.Window(profile))
            return Show(Iris.Unknown, "нет подтверждения · данные " + age);
        return Show(Iris.Running, "мониторинг выполняется · данные " + age);
    }
}

internal sealed class ObservationControl(RuntimeState home, Func<Func<bool>> launch)
{
    private Func<bool>? _active;
    private DateTimeOffset _retry;
    public bool Closing { get; private set; }
    internal static bool AllowSilent(RuntimeState home, bool custom) =>
        !custom && RuntimeState.Permitted(home.Consent, home.Identity?.NodeId ?? Guid.Empty, DateTimeOffset.UtcNow);

    public static bool HideOnClose(bool history, bool ending) => !history && !ending;
    public static bool Render(bool visible, bool minimized) => visible && !minimized;

    private static bool Busy(string file)
    {
        try { using var probe = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (IOException ex) when ((ex.HResult & 65535) == 32) { return true; }
        return false;
    }

    private static bool Watching(RuntimeState state) => Busy(Path.Combine(state.Root, "operations", "watchdog.lock"));
    private static bool Collecting(RuntimeState state) => Busy(Path.Combine(state.JournalPath, "collector.lock"));
    public static bool HasLease(RuntimeState state) => Watching(state) || Collecting(state);
    internal static bool DesktopOpen(RuntimeState home) => Busy(home.PathFor("desktop") + ".lock");
    public bool Active => _active?.Invoke() == true || HasLease(home);

    internal static Display Read(RuntimeState home, DateTimeOffset now) =>
        Signal.Read(home, home.Identity?.NodeId ?? Guid.Empty, now, Watching(home), Collecting(home));

    public Display Tick(DateTimeOffset now)
    {
        var id = home.Identity?.NodeId ?? Guid.Empty;
        var view = Read(home, now);
        if (!Closing && view.CanToggle && view.Mode == "running" && now >= _retry && !Active)
        {
            LocalObservation.Authorize(home, Delivery.Participation.Effective(home));
            if (home.CanCollect(id))
            {
                _retry = now + ObservationParameters.WatchLaunchRetry;
                _active = launch();
            }
        }
        return view;
    }

    public void Toggle(string expected)
    {
        if (Closing || home.Mode != expected) return;
        if (expected == "running") home.SetMode("paused");
        else
        {
            if (Active) throw new InvalidOperationException("Дождитесь завершения предыдущего сбора.");
            LocalObservation.Authorize(home, Delivery.Participation.ForResume(home));
            home.SetMode("running");
            _retry = default;
        }
    }

    public async Task<bool> FinishAsync(bool confirmed, bool withdraw, TimeSpan timeout)
    {
        if (!confirmed || Closing) return false;
        Closing = true;
        bool complete = false;
        try
        {
            if (withdraw) home.Decide(home.Identity?.NodeId ?? Guid.Empty, "withdrawn");
            else home.SetMode("stopped");
            long started = Environment.TickCount64;
            while (Active)
            {
                if (Environment.TickCount64 - started >= timeout.TotalMilliseconds) return false;
                await Task.Delay(ObservationParameters.TrayPoll);
            }
            return complete = home.Mode == "stopped";
        }
        finally { Closing = complete; }
    }
}
