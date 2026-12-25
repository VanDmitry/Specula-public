namespace Specula.Tests;

public sealed class SegmentTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    static readonly DateOnly Day = new(2026, 12, 15);
    static readonly DateTimeOffset Start = new(Day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
    static Observation Sample(int index) => Observation.Create(Guid.NewGuid(), Start.AddSeconds(index),
        ObservationKind.Measurement, Channel.Network, "1", new("fixture","local","test"),
        ProbeState.Healthy, "synthetic_sample", evidence:new(){["value"]=new string('x', 3500)});

    [Fact]
    public async Task RotateReopenSealAndHandleLateCommitsWithoutRewritingArchives()
    {
        var rows = Enumerable.Range(0, 7).Select(Sample).ToArray();
        var journal = new Journal(root, 10000);
        foreach (var sample in rows.Take(5)) await journal.AppendAsync(sample);
        var files = Directory.GetFiles(root, "*.jsonl");
        Assert.Equal(3, files.Length);
        var source = files.ToDictionary(f => f, File.ReadAllBytes);
        await journal.CompressAsync(Day, false, default);
        Assert.Equal(2, Directory.GetFiles(root, "*.gz").Length);
        await journal.CompressAsync(Day, true, default);
        Assert.Empty(Directory.GetFiles(root, "*.jsonl"));
        foreach (var pair in source)
        {
            using var input = new MemoryStream(pair.Value);
            using var gzip = File.OpenRead(pair.Key + ".gz");
            await Journal.VerifyArchiveAsync(input, gzip, default);
        }
        var stable = Directory.GetFiles(root, "*.gz").ToDictionary(f => f, File.ReadAllBytes);
        journal = new(root, 10000);
        await journal.AppendAsync(rows[5]);
        await journal.CompressAsync(Day.AddDays(1), false, default);
        await journal.AppendAsync(rows[6]);
        foreach (var pair in stable) Assert.Equal(pair.Value, File.ReadAllBytes(pair.Key));
        var all = await HistoryTools.LoadAsync(journal, Start, Start.AddDays(1));
        Assert.Equal(rows.Select(s => s.Id), all.Select(s => s.Id));
        Assert.True(File.Exists(Path.Combine(root,"specula-2026-12-15-000004.jsonl")));
        Assert.False(Journal.TrySegment("specula-2026-12-15-000000.jsonl",out _,out _,out _));
        Assert.False(Journal.TrySegment("specula-2026-12-15-000004.jsonl.gz.tmp",out _,out _,out _));
    }

    [Fact]
    public async Task InsufficientScratchSpacePreservesInput()
    {
        var journal = new Journal(root, 10000) { FreeBytes = _ => Journal.WriteReserve + 500 };
        await journal.AppendAsync(Sample(0));
        var path = Assert.Single(Directory.GetFiles(root));
        byte[] raw = File.ReadAllBytes(path);
        await Assert.ThrowsAsync<IOException>(() => journal.CompressAsync(Day, true, default));
        Assert.Equal(raw, File.ReadAllBytes(path));
        Assert.Single(Directory.GetFiles(root));
    }

    [Fact]
    public async Task NoRoomForRoundStopsBeforeAnyProbe()
    {
        var home = new RuntimeState(root);
        home.Decide(home.Initialize(), "accepted");
        var journal = new Journal(home.JournalPath, 10000) { FreeBytes = _ => Journal.WriteReserve - 1 };
        var settings = new Settings();
        var collector = new Collector(settings, journal, [new UnconfiguredProbe(Channel.Network)], runtime:home);
        await Assert.ThrowsAsync<IOException>(() => collector.RunAsync(true, null, default));
        Assert.Equal("stopped", home.Mode);
        var rows = await HistoryTools.LoadAsync(journal, DateTimeOffset.UtcNow.AddMinutes(-2), DateTimeOffset.UtcNow.AddMinutes(2));
        Assert.Equal("storage_low_stop", Assert.Single(rows).Code);
    }
}
