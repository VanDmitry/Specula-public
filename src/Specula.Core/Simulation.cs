namespace Specula;

public static class Simulation
{
    public static async Task WriteAsync(Journal journal, DateTimeOffset end, CancellationToken token)
    {
        using var lease = journal.LockCollector();
        if (Directory.EnumerateFiles(journal.DirectoryPath, "specula-*.jsonl*").Any())
            throw new IOException("Каталог симуляции уже содержит данные.");
        var profile = new ProfileKey("симуляция", "лабораторный", "synthetic");
        var start = end.AddHours(-6);
        var tracker = new DiagnosticTracker();
        for (int i = 0; i < 69; i++)
        {
            var at = start.AddMinutes(i * 5);
            Guid round = Guid.NewGuid();
            if (i is 20 or 43 or 56)
                await journal.AppendAsync(HistoryTools.Event(profile, "note", i switch
                {
                    20 => "Изолированный сценарий задержки",
                    43 => "Сценарий внезапного отказа",
                    _ => "Краткий выброс без последующего отказа"
                }, at), token);
            foreach (string channel in new[] { Channel.Network, Channel.Internet, Channel.Server, Channel.Working, Channel.Awg, Channel.Xray })
            {
                bool failing = channel == Channel.Awg && i is >= 26 and <= 29 || channel == Channel.Xray && i is >= 43 and <= 45;
                bool missing = channel == Channel.Server && i is 26 or 27;
                string code = failing ? channel == Channel.Awg ? "handshake_timeout" : "proxy_no_data"
                    : missing ? "ssh_unavailable" : "synthetic_sample";
                double? latency = channel is Channel.Network or Channel.Server || failing ? null : channel switch
                {
                    Channel.Awg when i is 21 or 56 => 410,
                    Channel.Awg => 126 + i % 11,
                    Channel.Xray => 83 + i % 7,
                    Channel.Internet => 40 + i % 5,
                    _ => 91 + i % 9
                };
                var row = Observation.Create(round, at, ObservationKind.Measurement, channel, "synthetic-1", profile,
                    failing ? ProbeState.Failed : missing ? ProbeState.Unavailable : ProbeState.Healthy, code, latency,
                    latency.HasValue ? new() { ["https_ms"] = latency.Value } : null,
                    new() { ["origin"] = "simulation" });
                if (!await journal.AppendAsync(row, token)) throw new IOException("Недостаточный бюджет журнала для симуляции.");
                foreach (var finding in tracker.Accept(row)) await journal.AppendAsync(finding, token);
            }
        }
    }
}
