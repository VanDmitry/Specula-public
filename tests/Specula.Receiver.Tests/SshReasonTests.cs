using System.Net.Sockets;
using System.Text.Json;
using Renci.SshNet.Common;
using Specula.Delivery;
using Specula.UiLab;

namespace Specula.Receiver.Tests;

public sealed partial class DeliveryTests
{
    [Fact]
    public void RestrictedErrorsDoNotGuessFromOrCopyMessages()
    {
        if (!OperatingSystem.IsWindows()) return;
        var auth=new SshAuthenticationException("timeout");
        Assert.Equal("host_key",RestrictedMetrics.Reason(true,auth));
        Assert.Equal("authentication",RestrictedMetrics.Reason(false,auth));
        Assert.Equal("timeout",RestrictedMetrics.Reason(false,new SshOperationTimeoutException("fixture")));
        Assert.Equal("timeout",RestrictedMetrics.Reason(false,new TimeoutException()));
        Assert.Equal("refused",RestrictedMetrics.Reason(false,new SocketException((int)SocketError.ConnectionRefused)));
        Assert.Equal("unreachable",RestrictedMetrics.Reason(false,new SocketException((int)SocketError.HostUnreachable)));
        Assert.Null(RestrictedMetrics.Reason(false,new IOException("host key rejected")));
        Assert.Null(RestrictedMetrics.Reason(false,new SocketException((int)SocketError.ConnectionReset)));
        Assert.Null(RestrictedMetrics.Reason(false,null));
    }

    [Theory]
    [InlineData("host_key","ключ сервера")]
    [InlineData("authentication","отклонил вход")]
    [InlineData("timeout","время ожидания")]
    [InlineData("refused","TCP")]
    [InlineData("unreachable","недоступности")]
    [InlineData("command_exit","Команда")]
    public void ArchiveAndPrecisionKeepOnlyKnownSshReasonsWithoutLatency(string reason,string text)
    {
        var row=Row(1) with { Source=Channel.Server,Version="2",State=ProbeState.Unavailable,
            Code="ssh_unavailable",Metrics=null,DurationMs=42 };
        row.Evidence!["path"]="system";
        row.Evidence["ssh_reason"]=reason;
        Observation Validate(Observation item)=>FieldArchive.Validate(JsonSerializer.SerializeToUtf8Bytes(item,Json.Options),node);
        var reading=PrecisionSeries.FromObservations([Validate(row)],start.AddSeconds(3)).Latest(0,2).Display;
        Assert.Equal(ReadingState.NoData,reading.State);
        Assert.Null(reading.Value);
        Assert.Contains(text,reading.Detail);
        Assert.Throws<InvalidDataException>(()=>Validate(row with { Version="1" }));
        Assert.Throws<InvalidDataException>(()=>Validate(row with { Source=Channel.Network }));
        Assert.Throws<InvalidDataException>(()=>Validate(row with { Metrics=new(){["ssh_ms"]=42} }));
        Assert.Throws<InvalidDataException>(()=>Validate(row with { Code="ssh_sample" }));
        row.Evidence["ssh_reason"]="arbitrary-text";
        Assert.Throws<InvalidDataException>(()=>Validate(row));
    }
}
