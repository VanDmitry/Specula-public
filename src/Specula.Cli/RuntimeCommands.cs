using System.Diagnostics;
using System.Text.Json;

namespace Specula;

internal static class RuntimeCommands
{
    internal static int Control(string[] arguments)
    {
        const string help="runtime status|contact|queue|stop|exit|pause|resume|withdraw|check-rollback|rollback-binding";
        if (arguments.Length != 2) throw new ArgumentException(help);
        var runtime = RuntimeState.Local;
        switch (arguments[1])
        {
            case "check-rollback":
            case "rollback-binding":
                bool apply=arguments[1]=="rollback-binding";
                LocalActivation.RecoverPaused(runtime,apply);
                Console.WriteLine(apply?"Предыдущий профиль восстановлен. Пауза сохранена.":
                    "Запись восстановления соответствует текущему профилю. Изменений нет.");
                break;
            case "contact":
                var link=Delivery.Participation.Load(runtime);
                if(link==null || !link.HasConsent(runtime))
                    throw new InvalidOperationException();
                Console.WriteLine(Delivery.ContactSummary.Read(runtime,link,DateTimeOffset.UtcNow).Display());
                break;
            case "queue":
                var member=Delivery.Participation.Load(runtime);
                if(member==null || !member.HasConsent(runtime)) throw new InvalidOperationException();
                var queue=new Delivery.Outbox(runtime,member.Node,member.JoinedUtc);
                var snapshot=queue.Inspect(default);
                if(!member.HasConsent(runtime)) throw new InvalidOperationException();
                Console.WriteLine(snapshot.Display());
                return snapshot.Held==0?0:3;
            case "status":
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    runtime.Mode, runtime.Identity, runtime.Consent,
                    activity = ObservationControl.Read(runtime, DateTimeOffset.UtcNow),
                    checkpoint = Checkpoint.Load<CollectorState>(Path.Combine(runtime.JournalPath, "state", "collector.json"))
                }, Json.Options));
                break;
            case "withdraw":
                runtime.Decide(runtime.Identity?.NodeId ?? Guid.Empty, "withdrawn");
                break;
            case "stop": runtime.SetMode("stopped"); break;
            case "pause": runtime.SetMode("paused"); break;
            case "resume":
                if (ObservationControl.HasLease(runtime))
                {
                    if (runtime.Mode == "running") return 0;
                    throw new InvalidOperationException("Дождитесь завершения предыдущего сбора.");
                }
                LocalObservation.Authorize(runtime, Delivery.Participation.ForResume(runtime));
                runtime.SetMode("running");
                Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "..", "Desktop", "Specula.exe"))
                {
                    UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "--watch" }
                })?.Dispose();
                break;
            default: throw new ArgumentException(help);
        }
        return 0;
    }

    internal static async Task<int> RunAsync(Func<CancellationToken, Task<int>> work,
        CancellationToken token, int supervisor, Settings settings)
    {
        var runtime = RuntimeState.Local;
        var id = runtime.Identity?.NodeId ?? Guid.Empty;
        if (!runtime.CanCollect(id))
            throw new InvalidOperationException("Сбор отключён. Проверьте согласие и режим запуска в Specula.");
        using var owner = Process.GetProcessById(supervisor);
        // Keep the original process handle even if its PID is reused.
        _ = owner.SafeHandle;
        var local = RuntimeState.ReadConfig(runtime.Config);
        if (owner.HasExited || Delivery.Participation.Effective(runtime) != settings) return 3;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var task = work(stop.Token);
        try
        {
            while (!task.IsCompleted)
            {
                if (await Task.WhenAny(task, Task.Delay(ObservationParameters.PermissionPoll, token)) == task) break;
                if (token.IsCancellationRequested || !runtime.CanCollect(id) || owner.HasExited ||
                    RuntimeState.ReadConfig(runtime.Config) != local)
                {
                    await stop.CancelAsync();
                    try { await task.WaitAsync(ObservationParameters.StopGrace); }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                    catch (TimeoutException) { return 4; }
                    return 3;
                }
            }
            return await task;
        }
        finally { await stop.CancelAsync(); }
    }
}
