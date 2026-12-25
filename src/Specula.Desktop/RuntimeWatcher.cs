using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;

namespace Specula.Desktop;

// P5 watchdog in the user session. The owned CLI reports only committed rows on its private pipe.
internal sealed class RuntimeWatcher(RuntimeState runtime)
{
    private sealed record Boot(DateTimeOffset BootUtc, int Session);
    private readonly CancellationTokenSource _end = new();
    private readonly object _log = new();
    private int _reset;
    private bool _fault;

    private void Publish(Guid node, string key, DateTimeOffset now, Health health, Freshness? rows = null)
    {
        if (health == Health.Current) _fault = false;
        if (health == Health.Stalled) _fault = true;
        new Signal(1, node, key, now, _fault ? Health.Stalled : health,
            rows?.Coverage, rows?.ValidUntil).Publish(runtime);
    }
    private volatile bool _suspended;
    private string Operations => Path.Combine(runtime.Root, "operations");

    private void Log(string message)
    {
        lock (_log)
        {
            string path = Path.Combine(Operations, "watchdog.log");
            if (File.Exists(path) && new FileInfo(path).Length > ObservationParameters.WatcherLogBytes) File.Move(path, path + ".1", true);
            File.AppendAllText(path, $"{DateTimeOffset.UtcNow:O} {message}{Environment.NewLine}");
        }
    }

    private void OnPower(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.StatusChange) return;
        _suspended = e.Mode == PowerModes.Suspend;
        Interlocked.Exchange(ref _reset, 1);
        Log($"power_{e.Mode}");
    }

    private void OnSession(object sender, SessionSwitchEventArgs e) => Log($"session_{e.Reason}");

    private void OnEnding(object sender, SessionEndingCancelEventArgs e)
    {
        _end.Cancel();
        Log($"ending_{e.ReasonSessionEnding}");
    }

    public async Task<int> RunAsync()
    {
        if (runtime.Mode != "running") return 0;
        Directory.CreateDirectory(Operations);
        FileStream lease;
        try { lease = File.Open(Path.Combine(Operations, "watchdog.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return 0; }
        using var owned = lease;
        SystemEvents.PowerModeChanged += OnPower;
        SystemEvents.SessionSwitch += OnSession;
        Application.Current.SessionEnding += OnEnding;
        try
        {
            string path = runtime.PathFor("boot");
            Boot? previous;
            try { previous = Checkpoint.Load<Boot>(path); }
            catch (InvalidDataException) { previous = null; Log("boot_marker_damaged"); }
            var boot = new Boot(DateTimeOffset.UtcNow.AddMilliseconds(-Environment.TickCount64), Process.GetCurrentProcess().SessionId);
            if (previous != null && (boot.BootUtc - previous.BootUtc).Duration().TotalMinutes > 2) Log("new_boot_inferred");
            Checkpoint.Save(path, boot);
            Log($"supervisor_started pid={Environment.ProcessId} session={boot.Session}");
            var id = runtime.Identity?.NodeId ?? Guid.Empty;
            var link = Delivery.Participation.Active(runtime);
            using var fieldStop=CancellationTokenSource.CreateLinkedTokenSource(_end.Token);
            var delivery=link == null ? Task.CompletedTask :
                Task.Run(()=>new Delivery.FieldRuntime(runtime,link,()=>Enrollment.Read(link),TimeProvider.System,Log).Run(fieldStop.Token));
            try
            {
            int attempts = 0;
            while (!_end.IsCancellationRequested && runtime.CanCollect(id))
            {
                var settings = Delivery.Participation.Effective(runtime);
                try { LocalObservation.Authorize(runtime, settings); }
                catch (InvalidDataException)
                {
                    Log("unsupported_background_profile");
                    return 2;
                }
                var start = DateTimeOffset.UtcNow;
                string key = Signal.Key(settings);
                string outcome;
                try { outcome = await WatchAsync(settings, id, key); }
                catch (Exception) when (!_end.IsCancellationRequested)
                {
                    Publish(id, key, DateTimeOffset.UtcNow, Health.Stalled);
                    throw;
                }
                Log(outcome);
                if (_end.IsCancellationRequested || !runtime.CanCollect(id)) break;
                if (outcome.StartsWith("unexpected_exit", StringComparison.Ordinal))
                    Publish(id, key, DateTimeOffset.UtcNow, Health.Stalled);
                if (outcome == "storage_failure")
                {
                    runtime.SetMode("stopped");
                    return 5;
                }
                if (outcome == "normal_stop")
                {
                    runtime.SetMode("stopped");
                    break;
                }
                if (outcome == "configuration_changed" || DateTimeOffset.UtcNow - start > ObservationParameters.RestartReset) attempts = 0;
                int seconds = outcome == "configuration_changed" ? 1 : ObservationParameters.RestartSeconds(attempts++);
                for (int i = 0; i < seconds && runtime.CanCollect(id); i++)
                {
                    if (_fault && i > 0 && i % (int)ObservationParameters.PulsePeriod.TotalSeconds == 0) Publish(id, key, DateTimeOffset.UtcNow, Health.Stalled);
                    await Task.Delay(ObservationParameters.PermissionPoll, _end.Token);
                }
            }
            }
            finally
            {
                await fieldStop.CancelAsync();
                try { await delivery; }
                catch(OperationCanceledException) when(fieldStop.IsCancellationRequested) { }
                catch(Exception ex) { Log("delivery_ended_"+ex.GetType().Name); }
            }
            Log($"supervisor_stopped mode={runtime.Mode}");
            return 0;
        }
        catch (OperationCanceledException) when (_end.IsCancellationRequested) { return 0; }
        catch (Exception ex) { Log($"supervisor_error {ex.GetType().Name}"); return 2; }
        finally
        {
            SystemEvents.PowerModeChanged -= OnPower;
            SystemEvents.SessionSwitch -= OnSession;
            Application.Current.SessionEnding -= OnEnding;
        }
    }

    private async Task<string> WatchAsync(Settings settings, Guid id, string key)
    {
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "..", "CLI", "Specula.Cli.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = runtime.Root,
            ArgumentList = { "collect", "--supervisor", Environment.ProcessId.ToString() }
        };
        var rows = new ConcurrentQueue<Observation>();
        using var child = new Process { StartInfo = info };
        child.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not { Length: > 0 and < ObservationParameters.RecordBytes } line) return;
            try { if (JsonSerializer.Deserialize<Observation>(line, Json.Options) is { } row) rows.Enqueue(row); }
            catch (JsonException) { }
        };
        child.ErrorDataReceived += (_, _) => { }; // Never log settings or command output.
        var lastCheck = DateTimeOffset.UtcNow;
        var freshness = new Freshness(settings, lastCheck);
        var previous = Health.Starting;
        var published = lastCheck;
        DateTimeOffset? coverage = null;
        Publish(id, key, lastCheck, previous);
        child.Start();
        try
        {
            child.BeginOutputReadLine();
            child.BeginErrorReadLine();
            Log($"collector_started pid={child.Id}");
            var exit = child.WaitForExitAsync();
            while (!exit.IsCompleted)
            {
                if (await Task.WhenAny(exit, Task.Delay(ObservationParameters.WatchPoll, _end.Token)) == exit) break;
                if (_end.IsCancellationRequested) return "session_ending";
                if (!runtime.CanCollect(id))
                {
                    await Task.WhenAny(exit, Task.Delay(ObservationParameters.WatchStop));
                    return "requested_" + runtime.Mode;
                }
                var now = DateTimeOffset.UtcNow;
                if (Interlocked.Exchange(ref _reset, 0) != 0 || now < lastCheck || now - lastCheck > ObservationParameters.ResumeGap)
                {
                    freshness.Resume(now);
                    Log("freshness_grace_reset");
                }
                lastCheck = now;
                while (rows.TryDequeue(out var row)) freshness.Record(row, now);
                if (_suspended) continue;
                if (Delivery.Participation.Active(runtime) is { } member && member.Clock(runtime).Load().Evaluate(now).Expired)
                {
                    freshness.Resume(now);
                    continue;
                }
                var health = freshness.Evaluate(now);
                if (health != previous) Log($"measurements_{health}");
                if (health != previous || freshness.Coverage != coverage || now < published ||
                    now - published >= ObservationParameters.PulsePeriod)
                {
                    Publish(id, key, now, health, freshness);
                    published = now;
                    coverage = freshness.Coverage;
                }
                previous = health;
                if (health == Health.Stalled) return "confirmed_stall";
            }
            await exit;
            if (!runtime.CanCollect(id)) return "requested_" + runtime.Mode;
            return child.ExitCode switch
            {
                0 => "normal_stop",
                3 => "configuration_changed",
                5 => "storage_failure",
                _ => $"unexpected_exit code={child.ExitCode}"
            };
        }
        finally
        {
            if (!child.HasExited)
            {
                try { child.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (child.HasExited) { }
                await child.WaitForExitAsync().WaitAsync(ObservationParameters.WatchExit);
            }
        }
    }
}
