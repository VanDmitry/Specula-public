using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Tests;

public sealed class LocalAwgRetryTests : IDisposable
{
    private readonly RuntimeState home = new(Directory.CreateTempSubdirectory("specula-retry-").FullName);
    public void Dispose() => Directory.Delete(home.Root, true);
    private const string Success = """{"Handshake":true,"Sent":3300,"Received":3000,"Code":"verified","Status":200,"ElapsedMs":420.25}""";
    private static ProbeResult Parse(string s, int? exit = 0, int index = 7) =>
        AwgControlResult.Read(Encoding.UTF8.GetBytes(s), exit, index);
    private static string WithProof(string reply, string text) => reply[..^1] + ",\"RetryProof\":\"" + text + "\"}";
    private static string Trace(params byte[] codes)
    {
        var proof = new byte[2 + 5 * codes.Length];
        proof[0] = proof[1] = 1;
        for (int i = 0; i < codes.Length; i++)
        {
            proof[2 + i * 5] = codes[i];
            BinaryPrimitives.WriteUInt32LittleEndian(proof.AsSpan(3 + 5 * i), (uint)i);
        }
        return Convert.ToBase64String(proof);
    }
    private static readonly string Good = Trace(3, 1, 4, 7, 12, 14, 16);
    private static readonly string Max = Trace(3, 1, 4, 1, 4, 1, 4, 1, 4, 1, 4, 1, 4, 1, 4, 1, 7, 12, 14, 16);

    [Theory]
    [InlineData("null")]
    [InlineData("false")]
    [InlineData("[[[[]]]]")]
    [InlineData("42")]
    [InlineData("\"bad!\"")]
    [InlineData("\"\\uD800\"")]
    [InlineData("\"AQE=\"")]
    [InlineData("\"AQE=\",\"RetryProof\":false")]
    public void BadSupplementIsIgnored(string json)
    {
        var actual = Parse(Success[..^1] + ",\"RetryProof\":" + json + "}");
        Assert.Null(actual.RetryProof);
        Assert.Equal(JsonSerializer.Serialize(Parse(Success)), JsonSerializer.Serialize(actual));
    }

    [Fact]
    public void StrictFramingAndBounds()
    {
        Assert.Null(Parse(Success).RetryProof);
        Assert.Equal(136, Max.Length);
        var all = WithProof(Success[..^1] + ""","FirstWriteUs":1797650000123456,"FirstSentUs":1797650000123457,"ControlEndUs":1797650001123456,"HandshakeUs":1797650000123458}""", Max);
        Assert.True(Encoding.UTF8.GetByteCount(all + "\n") <= 512);
        Assert.Equal(Max, Parse(all.PadRight(512)).RetryProof);
        Assert.Equal("agent_invalid_reply", Parse(all.PadRight(513)).Code);
        Assert.Equal("agent_invalid_reply", Parse(WithProof(Success, Good).Replace("{", "{\"Sent\":2,")).Code);
        Assert.Equal("agent_invalid_reply", Parse(WithProof(Success, Good).Replace("{", "{\"Other\":2,")).Code);
        Assert.Null(Parse(WithProof(Success, Good), 1).RetryProof);
        Assert.Null(Parse(WithProof(Success, Good), null).RetryProof);
        Assert.Null(Parse(WithProof(Success, Good), 0, 0).RetryProof);
        Assert.Equal("agent_invalid_reply", Parse(WithProof(Success, Good), 5).Code);
        Assert.Null(Parse(WithProof(Success, Good), 5).RetryProof);
        Assert.Equal(JsonSerializer.Serialize(Parse(Success)), JsonSerializer.Serialize(Parse(WithProof(Success, Good))));
        var failed = Success.Replace("verified", "tls_failed").Replace("200", "0");
        var proof = Trace(3, 7, 13, 16);
        Assert.Equal(proof, Parse(WithProof(failed, proof)).RetryProof);
        Assert.Equal(JsonSerializer.Serialize(Parse(failed)), JsonSerializer.Serialize(Parse(WithProof(failed, proof))));
    }

    [Fact]
    public void InvalidBinaryIsNeverSaved()
    {
        foreach (var invalid in new[] { Trace(0, 16), Trace(17, 16), Trace(16, 16), Trace(7, 4, 16),
            Trace(3), Trace(new byte[21]), Good + " ", "AQAB", "AQI=", "AgA=" })
            Assert.Null(Parse(WithProof(Success, invalid)).RetryProof);
        var data = Convert.FromBase64String(Good);
        foreach (var us in new uint[] { 120_000_001, 3 })
        {
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8, 4), us);
            Assert.Null(LocalAwgRetry.Decode(Convert.ToBase64String(data)));
        }
        var incomplete = Convert.FromBase64String(Trace(3, 1));
        incomplete[1] = 0;
        Assert.Equal(incomplete, LocalAwgRetry.Decode(Convert.ToBase64String(incomplete)));
    }

    private sealed class Fixture(ProbeResult result) : IProbe
    {
        public string Id => Channel.Awg;
        public string Version => "2";
        public int Calls;
        public Task<ProbeResult> MeasureAsync(Guid round, CancellationToken token)
        {
            Calls++;
            return Task.FromResult(result);
        }
    }

    [Theory]
    [InlineData("verified")]
    [InlineData("no_send")]
    [InlineData("legacy")]
    [InlineData("blocked")]
    public async Task OptionalDetailNeverChangesJournalOrArchive(string test)
    {
        var owner = home.Initialize();
        home.Decide(owner, "accepted");
        var settings = new Settings();
        var journal = new Journal(home.JournalPath, settings.DailyLogBytes);
        var proof = test == "no_send" ? Trace(10, 13, 16) : Max;
        var outcome = test switch
        {
            "no_send" => Parse("{\"RetryProof\":\"" + proof + "\"}", 5),
            "legacy" => Parse(Success),
            _ => Parse(WithProof(Success, proof))
        };
        var fixture = new Fixture(outcome);
        var clock = new Fixed(DateTimeOffset.UtcNow);
        string file = Path.Combine(home.JournalPath, FormattableString.Invariant($"awg-retry-{clock.Now:yyyy-MM-dd}.log"));
        if (test == "blocked") Directory.CreateDirectory(file);
        var collector = new Collector(settings, journal, [fixture], clock, home);
        await collector.RunAsync(true, null, default);
        Assert.Equal(1, fixture.Calls);
        var raw = Directory.EnumerateFiles(home.JournalPath, "*.jsonl").SelectMany(File.ReadLines).ToArray();
        Assert.All(raw, line => Assert.DoesNotContain("retry", line, StringComparison.OrdinalIgnoreCase));
        var serialized = Assert.Single(raw, line => line.Contains("\"source\":\"awg-new\""));
        var bytes = Encoding.UTF8.GetBytes(serialized);
        var row = FieldArchive.Validate(bytes, owner);
        Assert.Equal(test == "no_send" ? "agent_invalid_reply" : "https_verified", row.Code);
        if (test is "blocked" or "legacy")
        {
            Assert.False(File.Exists(file));
            return;
        }
        Assert.Equal($"1|{Convert.ToHexString(SHA256.HashData(bytes))}|{clock.Now.UtcTicks}|{proof}\n", File.ReadAllText(file));
        Assert.InRange(new FileInfo(file).Length, 1, 224);
        Assert.Equal(Convert.FromBase64String(proof), LocalAwgRetry.Read(home.JournalPath, [row])[row.Id].Proof);
        Assert.Empty(LocalAwgRetry.Read(home.JournalPath, [row with { Code = "other" }]));
        Assert.Empty(LocalAwgRetry.Read(home.JournalPath, [row], clock.Now.AddTicks(-1)));
        Assert.DoesNotContain(proof, serialized);
    }

    private sealed class Fixed(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void TornConflictAndSpace()
    {
        var clock = new Fixed(DateTimeOffset.UtcNow);
        var row = Observation.Create(Guid.NewGuid(), clock.Now, ObservationKind.Measurement, Channel.Awg, "2",
            new Settings().Profile, ProbeState.Healthy, "https_verified") with { CompletedAt = clock.Now };
        Directory.CreateDirectory(home.JournalPath);
        var log = new Journal(home.JournalPath, 65536);
        LocalAwgRetry.Append(new Journal(home.JournalPath, 65536) { FreeBytes = _ => Journal.WriteReserve }, row, Good, clock);
        LocalAwgRetry.Append(new Journal(home.JournalPath, 65536) { FreeBytes = _ => throw new IOException() }, row, Good, clock);
        LocalAwgRetry.Append(log, row with { Source = Channel.Xray }, Good, clock);
        LocalAwgRetry.Append(log, row with { State = ProbeState.Skipped }, Good, clock);
        LocalAwgRetry.Append(log, row, Good, new Fixed(clock.Now.AddTicks(-1)));
        Assert.Empty(LocalAwgRetry.Read(home.JournalPath, [row]));
        LocalAwgRetry.Append(log, row, Good, clock);
        var sidecar = Assert.Single(Directory.GetFiles(home.JournalPath, "awg-retry-*.log"));
        var torn = File.ReadAllText(sidecar).TrimEnd('\n');
        File.WriteAllText(sidecar, torn);
        Assert.Empty(LocalAwgRetry.Read(home.JournalPath, [row]));
        LocalAwgRetry.Append(log, row, Max, clock);
        Assert.Equal(Convert.FromBase64String(Max), LocalAwgRetry.Read(home.JournalPath, [row])[row.Id].Proof);
        LocalAwgRetry.Append(log, row, Good, new Fixed(clock.Now.AddSeconds(1)));
        Assert.Single(LocalAwgRetry.Read(home.JournalPath, [row], clock.Now));
        Assert.Empty(LocalAwgRetry.Read(home.JournalPath, [row]));
    }
}
