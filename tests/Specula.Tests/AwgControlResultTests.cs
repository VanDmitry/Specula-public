using System.Text;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Tests;

public sealed class AwgControlResultTests
{
    [Fact]
    public void WriteRequiresFullOrderedIntervalInsideChildLifetime()
    {
        var start=DateTimeOffset.UnixEpoch.AddSeconds(1);
        ProbeResult Read(string tail)=>AwgControlResult.Read(Encoding.UTF8.GetBytes(Success[..^1]+","+tail+"}"),
            0,7,start,start.AddSeconds(1));
        const string first="\"FirstWriteUs\":1000000,";
        const string rest="\"FirstSentUs\":1000001,\"ControlEndUs\":1500000";
        var timed=Read(first+rest);
        Assert.Equal("https_verified",timed.Code);
        Assert.Equal(1000001,timed.Metrics!["awg_write_end_us"]);
        Assert.Equal(1200000,Read(first+rest+",\"HandshakeUs\":1200000").Metrics!["awg_handshake_us"]);
        Assert.Equal("agent_invalid_reply",Read(first+rest+",\"HandshakeUs\":1000000").Code);
        Assert.Equal("agent_invalid_reply",Read(first+rest+",\"HandshakeUs\":1500001").Code);
        Assert.Equal("agent_invalid_reply",Read(rest).Code);
        Assert.Equal("agent_invalid_reply",Read(first+first+rest).Code);
        Assert.Equal("agent_invalid_reply",Read("\"FirstWriteUs\":1000002,"+rest).Code);
        var skewed=Read("\"FirstWriteUs\":999999,"+rest);
        Assert.Equal("https_verified",skewed.Code);
        Assert.DoesNotContain("awg_write_begin_us",skewed.Metrics!.Keys);
    }

    private const string Success = """{"Handshake":true,"Sent":3300,"Received":3000,"Code":"verified","Status":200,"ElapsedMs":420.25}""";

    [Theory]
    [InlineData(true, "verified", 200, ProbeState.Healthy, "https_verified")]
    [InlineData(true, "unexpected_egress", 200, ProbeState.Failed, "unexpected_egress")]
    [InlineData(true, "invalid_body", 200, ProbeState.Failed, "unexpected_https_body")]
    [InlineData(true, "http_status", 301, ProbeState.Failed, "http_status")]
    [InlineData(true, "tls_failed", 0, ProbeState.Failed, "tls_failed")]
    [InlineData(true, "tcp_timeout", 0, ProbeState.Failed, "https_timeout")]
    [InlineData(false, "tcp_timeout", 0, ProbeState.Failed, "handshake_timeout")]
    [InlineData(false, "tcp_failed", 0, ProbeState.Unavailable, "agent_inconclusive")]
    [InlineData(true, "local_error", 0, ProbeState.Unavailable, "agent_inconclusive")]
    public void MapsClosedProofToField(bool handshake, string code, int status, ProbeState state, string expected)
    {
        var wire = JsonSerializer.SerializeToUtf8Bytes(new { Handshake = handshake, Sent = 3300,
            Received = handshake ? 3000 : 0, Code = code, Status = status, ElapsedMs = 420.25 });
        var result = AwgControlResult.Read(wire, 0, 7);
        Assert.Equal(state, result.State);
        Assert.Equal(expected, result.Code);
        Assert.Equal(state == ProbeState.Healthy, result.Evidence!.ContainsKey("egress"));
        Assert.Equal(state == ProbeState.Healthy, result.Metrics!.ContainsKey("https_ms"));
        var owner = Guid.NewGuid();
        result.Evidence["nodeId"] = owner.ToString();
        result.Evidence["collectionSessionId"] = Guid.NewGuid().ToString();
        var now = DateTimeOffset.UtcNow;
        var row = Observation.Create(Guid.NewGuid(), now, ObservationKind.Measurement, Channel.Awg,
            "1", new Settings().Profile, state, result.Code, 500, result.Metrics, result.Evidence)
            with { CompletedAt = now.AddMilliseconds(500) };
        Assert.Equal(expected, FieldArchive.Validate(JsonSerializer.SerializeToUtf8Bytes(row, Json.Options), owner).Code);
    }

    [Theory]
    [InlineData("true", "false")]
    [InlineData("3300", "0")]
    [InlineData("3000", "0")]
    [InlineData("3000", "1048577")]
    [InlineData("200", "204")]
    [InlineData("420.25", "1e9999")]
    [InlineData("420.25", "-1")]
    [InlineData("verified", "extra")]
    [InlineData("ElapsedMs", "Other")]
    [InlineData("{", "{\"Sent\":0,")]
    [InlineData("{", "{\"Unknown\":true,")]
    [InlineData("\"Status\":200,", "")]
    [InlineData("}", "}{")]
    public void MissingContradictoryOrExtraEvidenceIsNeverAnAttempt(string find, string replacement)
    {
        var wire = Encoding.UTF8.GetBytes(Success.Replace(find, replacement));
        var result = AwgControlResult.Read(wire, 0, 7);
        Assert.Equal(ProbeState.Unavailable, result.State);
        Assert.Null(result.Metrics);
        Assert.Null(result.Evidence);
    }

    [Fact]
    public void SuccessRequiresBoundedPipeConfirmedExitAndPhysicalBinding()
    {
        var wire = Encoding.UTF8.GetBytes(Success);
        Assert.Equal(ProbeState.Healthy, AwgControlResult.Read(wire, 0, 7).State);
        Assert.Equal(AwgSafety.Unknown, AwgControlResult.Read(wire, null, 7).Code);
        Assert.Equal(ProbeState.Unavailable, AwgControlResult.Read(wire, 1, 7).State);
        Assert.Equal(ProbeState.Unavailable, AwgControlResult.Read(wire, 0, 0).State);
        Assert.Equal(ProbeState.Unavailable, AwgControlResult.Read(Encoding.UTF8.GetBytes(Success.PadRight(513)), 0, 7).State);
    }
}
