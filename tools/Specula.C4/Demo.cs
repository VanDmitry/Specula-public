using System.Security.Cryptography;
using System.Text.Json;
using Specula;
using Specula.Multinode;

internal static class Demo
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    public static object Create(string directory)
    {
        if (Directory.Exists(directory)) throw new IOException("Для демо укажите новый каталог.");
        Directory.CreateDirectory(directory);
        string FileAt(string name) => Path.Combine(directory, name);
        List<Participant> trust = [];
        List<IndependentCase> cases = [];
        foreach (string node in new[] { "NodeA", "NodeB", "Guest" })
        {
            bool guest = node == "Guest";
            Capture capture = new(Guid.NewGuid(), guest ? "isp-b" : "isp-a", guest ? "wan-b" : "wan-a",
                DataClass.Synthetic, Guid.NewGuid(), guest ? "mobile" : "ethernet", 50, 60, 300);
            using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            trust.Add(new(capture.NodeId, node, capture.ProviderId, capture.UnderlayId, capture.DataClass,
                Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo())));
            File.WriteAllBytes(FileAt(node + ".capture.json"), JsonSerializer.SerializeToUtf8Bytes(capture, Json.Options));
            string journal = FileAt(node + ".jsonl");
            using (var file = new FileStream(journal, FileMode.CreateNew))
            {
                void Append(Observation row)
                {
                    file.Write(JsonSerializer.SerializeToUtf8Bytes(row, Json.Options));
                    file.WriteByte(10);
                }
                var tracker = new DiagnosticTracker();
                for (int i = 0; i < 38; i++)
                {
                    if (node == "NodeB" && i is 22 or 23) continue;
                    var at = Start.AddMinutes(i * 5).AddMilliseconds(node switch
                    {
                        "NodeA" => 0, "NodeB" => 400, _ => 800
                    });
                    var state = (node, i) switch
                    {
                        ("NodeA", >= 14 and <= 16 or >= 30 and <= 32) => ProbeState.Failed,
                        ("NodeB", 15) => ProbeState.Skipped,
                        ("NodeB", >= 14 and <= 18) => ProbeState.Failed,
                        _ => ProbeState.Healthy
                    };
                    double latency = node == "NodeA" && i is 12 or 28 ? 350 : 90 + i % 5;
                    var row = Observation.Create(Guid.NewGuid(), at, ObservationKind.Measurement,
                        guest ? Channel.Xray : Channel.Awg, "synthetic-1",
                        new(capture.UnderlayId, "lab", guest ? "config-b" : "config-a"),
                        state, state == ProbeState.Skipped ? "budget" : "synthetic_sample",
                        state == ProbeState.Skipped ? null : 500,
                        state == ProbeState.Healthy ? new() { ["https_ms"] = latency } : null,
                        new() { ["origin"] = "simulation" }) with { CompletedAt = at.AddMilliseconds(500) };
                    Append(row);
                    if (node == "NodeA" && i is 14 or 30) cases.Add(new($"demo-{i}", capture.NodeId, row.Id));
                    foreach (var forecast in tracker.Accept(row).Where(r => r.Kind == ObservationKind.Forecast))
                        Append(forecast with { At = row.AvailableAt.AddMilliseconds(25) });
                }
            }
            Packages.Seal(journal, FileAt(node), capture, signer, Start.AddHours(4));
        }
        Study study = new("demo-only", DiagnosticTracker.AlgorithmVersion, "synthetic-reviewer",
            Start.AddMinutes(95), Start.AddMinutes(105), DataClass.Synthetic, cases.ToArray());
        File.WriteAllBytes(FileAt("study.json"), JsonSerializer.SerializeToUtf8Bytes(study, Json.Options));
        File.WriteAllBytes(FileAt("trust.json"), JsonSerializer.SerializeToUtf8Bytes(trust, Json.Options));
        return new { directory, Nodes = trust.Select(t => t.NodeId), study.DataClass, study.HypothesisId };
    }
}
