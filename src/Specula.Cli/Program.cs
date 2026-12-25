using System.Globalization;
using System.Text;
using System.Text.Json;
using Specula;

Console.OutputEncoding = Encoding.UTF8;
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
try
{
    if (args is [] or ["help"] or ["--help"])
    {
        Console.WriteLine("Specula CLI · runtime status|contact|queue|stop|exit|pause|resume|withdraw|check-rollback|rollback-binding");
        return 0;
    }
    if (args is ["runtime", "exit"])
    {
        bool done;
        try { done = await ObserverExit.RequestAsync(RuntimeState.Local, TimeSpan.FromSeconds(90), stop.Token); }
        catch (OperationCanceledException) { done = false; }
        Console.WriteLine(done ? "Сбор остановлен, интерфейс закрыт." : "Остановка и выход не подтверждены.");
        return done ? 0 : 4;
    }
    if (args is ["runtime", _]) return RuntimeCommands.Control(args);
    if (args is not ["collect", "--supervisor", var owner] ||
        !int.TryParse(owner, NumberStyles.None, CultureInfo.InvariantCulture, out int pid) ||
        pid <= 0 || pid == Environment.ProcessId)
    {
        Console.Error.WriteLine("Неизвестная команда. Запустите Specula.Cli help.");
        return 2;
    }

    var runtime = RuntimeState.Local;
    var settings = Specula.Delivery.Participation.Effective(runtime);
    LocalObservation.Authorize(runtime, settings);
    var journal = new Journal(runtime.JournalPath, settings.DailyLogBytes);
    var collector = new Collector(settings, journal, RestrictedMetrics.Probes(runtime,settings), runtime: runtime);
    collector.Recorded += record =>
    {
        if (record.Kind == ObservationKind.Measurement || record.Code is "storage_low_stop" or "archive_deferred")
            Console.WriteLine(JsonSerializer.Serialize(record with { Evidence = null, Metrics = null, Pair=null }, Json.Options));
    };
    return await RuntimeCommands.RunAsync(async ct =>
    {
        await collector.RunAsync(false, null, ct);
        return collector.ReloadRequested ? 3 : 0;
    }, stop.Token, pid, settings);
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 0; }
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine("SPECULA · storage_failure");
    return 5;
}
catch (Exception ex)
{
    // Do not echo a profile, command line, endpoint or path to a diagnostic stream.
    Console.Error.WriteLine($"SPECULA · {ex.GetType().Name}");
    return 2;
}
