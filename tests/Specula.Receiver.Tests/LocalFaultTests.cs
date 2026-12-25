using System.Net.Sockets;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed class LocalFaultTests : IDisposable
{
    readonly string folder=Directory.CreateTempSubdirectory("specula-fault-").FullName;
    readonly Guid node=Guid.NewGuid(),session=Guid.NewGuid();
    readonly DateTimeOffset start=new(2026,1,1,0,0,0,TimeSpan.Zero);
    public void Dispose()=>Directory.Delete(folder,true);

    Observation Row(string source,string code="probe_error")=>
        Observation.Create(Guid.NewGuid(),start,ObservationKind.Measurement,source,"2",new Settings().Profile,
            ProbeState.Unavailable,code,2,evidence:new(){["nodeId"]=node.ToString(),["collectionSessionId"]=session.ToString()})
            with { CompletedAt=start.AddMilliseconds(2) };
    static byte[] Bytes(Observation row)=>JsonSerializer.SerializeToUtf8Bytes(row,Json.Options);
    static ProbeFault Read(Observation row)=>Assert.IsType<ProbeFault>(LocalFaults.Describe(row));

    [Theory]
    [InlineData(10013,"denied")]
    [InlineData(10054,"os")]
    [InlineData(10060,"timeout")]
    [InlineData(10061,"os")]
    public void FastSshDoesNotGuessFromDuration(int native,string category)
    {
        if(!OperatingSystem.IsWindows()) return;
        var error=new SocketException(native);
        var result=RestrictedMetrics.Failure(false,error,new("ssh_connect"));
        Assert.Equal("ssh_unavailable",result.Code);
        if(native is 10013 or 10054)
        {
            Assert.Null(RestrictedMetrics.Reason(false,error));
            Assert.False(result.Evidence!.ContainsKey("ssh_reason"));
        }
        foreach(int duration in new[]{1,2,3})
        {
            var row=Row(Channel.Server,result.Code) with {DurationMs=duration, Evidence=result.Evidence,Trace=result.LocalFault};
            var detail=Read(row);
            Assert.Equal(native,detail.SystemCode);
            Assert.Equal("ssh_connect",detail.Stage);
            Assert.Equal(category,detail.Category);
            Assert.Null(detail.InterfaceIndex);
            Assert.Empty(detail.CompletedMs);
            Assert.Equal("unverified",detail.Route);
            Assert.Equal(Bytes(row with {Trace=null}),Bytes(row));
        }
    }

    [Fact]
    public void WrappedSocketAndMissingReasonNeverUseText()
    {
        if(!OperatingSystem.IsWindows()) return;
        var error=new IOException("timeout host_key secret-marker",new SocketException(10054));
        var result=RestrictedMetrics.Failure(false,error,new("ssh_command",ConnectMs:1.25));
        Assert.False(result.Evidence!.ContainsKey("ssh_reason"));
        Assert.DoesNotContain("secret-marker",JsonSerializer.Serialize(result));
        var row=Row(Channel.Server,result.Code) with {Trace=result.LocalFault};
        Assert.Equal(1.25,Read(row).CompletedMs.Single().Value);
        Assert.Equal(10054,Read(row).SystemCode);
        Assert.Equal("unknown",Read(row with {Trace=null}).Confidence);
        Assert.Null(Read(row with {Trace=null}).SystemCode);
        Assert.Null(FaultTrace.Native(new AggregateException(error,new SocketException(10013))));
        Assert.Equal("denied",Read(row with {Trace=new("preflight",Reason:"not_allowed")}).Category);
        Assert.Equal("service",Read(row with {Trace=new("ssh_command",Reason:"command_exit")}).Category);
    }

    [Fact]
    public void SeparateSocketObservationFromBindingAndTimeoutFromComposite()
    {
        var row=Row(Channel.Internet,"tls_timeout") with {Evidence=new(){["path"]="bound",["interface_index"]="7"},
            Metrics=new(){["tcp_ms"]=0.7,["negotiation_ms"]=0.5,["tx_bytes"]=1}};
        var info=Read(row);
        Assert.Null(info.InterfaceIndex);
        Assert.Equal(7,info.BoundIndex);
        Assert.Equal("unverified",info.Route);
        Assert.Equal("timeout",info.Category);
        Assert.Equal(2,info.CompletedMs.Count);
        Assert.False(info.CompletedMs.ContainsKey("tls"));
        row.Evidence!["socket_interface"]="8";
        Assert.Equal("mismatch",Read(row).Route);
        Assert.Equal(8,Read(row).InterfaceIndex);
        Assert.Equal("instrument",Read(Row(Channel.Awg,"agent_invalid_reply")).Category);
        Assert.Equal("missing",Read(Row(Channel.Xray,"unconfigured")).Category);
        Assert.Equal("dns",Read(Row(Channel.Network,"interfaces_up") with { State=ProbeState.Healthy,
            Evidence=new(){["dns_status"]="resolver_error"} }).Stage);
        Assert.Null(LocalFaults.Describe(Row(Channel.Network,"interfaces_up") with {State=ProbeState.Healthy}));
        Assert.Equal("unknown",Read(Row(Channel.Server,"ssh_unavailable")).Category);
    }

    [Fact]
    public async Task HistoryAndArchiveStayIndependentOfLocalSupplement()
    {
        var home=new RuntimeState(folder);
        var journal=new Journal(home.JournalPath,5000000);
        string[] channels=[Channel.Network,Channel.Internet,Channel.Working,Channel.Server,Channel.Awg,Channel.Xray];
        string[] stages=["dns","tcp","tls","ssh_connect","awg_input","tcp_attempt"];
        List<Observation> rows=[];
        for(int i=0;i<channels.Length;i++)
        {
            var row=Row(channels[i],i==3?"ssh_unavailable":"probe_error");
            if(i==3) row.Evidence!["path"]="system";
            rows.Add(row);
            var traced=row with { Trace=new(stages[i],10054) };
            Assert.Equal(Bytes(row),Bytes(traced));
            await journal.AppendAsync(traced);
            LocalFaults.Append(journal,traced,traced.Trace!);
        }
        var original=File.ReadAllBytes(Directory.GetFiles(home.JournalPath,"specula-*.jsonl").Single());
        await journal.CompressAsync(new(2026,1,1),true,default);
        var box=new Outbox(home,node,start);
        box.Enqueue("specula-2026-01-01.jsonl.gz",default);
        var part=box.Read(box.Parts().Single());
        Assert.Equal(6,FieldArchive.Verify(part.Body,node).Distinct().Count());
        List<Observation> history=[];
        await foreach(var row in journal.ReadAsync(start,start.AddDays(1)))history.Add(row);
        var loaded=history.ToArray();
        Assert.Equal(6,loaded.Length);
        Assert.All(loaded,r=>Assert.Null(r.Trace));
        LocalFaults.Attach(home.JournalPath,loaded);
        for(int i=0;i<loaded.Length;i++)
        {
            Assert.Equal(stages[i],Read(loaded[i]).Stage);
            Assert.Equal(10054,Read(loaded[i]).SystemCode);
            Assert.Equal(Bytes(rows[i]),Bytes(loaded[i]));
        }
        Assert.Equal(original,loaded.SelectMany(r=>Bytes(r).Append((byte)10)).ToArray());
    }

    [Fact]
    public void MissingTornConflictingOrUntrustedDetailIsNotEvidence()
    {
        var row=Row(Channel.Server,"ssh_unavailable");
        var journal=new Journal(folder,5000000);
        var rows=new[]{row};
        LocalFaults.Attach(folder,rows);
        Assert.Null(rows[0].Trace);
        LocalFaults.Append(journal,row,new("secret-marker",10013));
        LocalFaults.Append(journal,row,new("dns",10013));
        LocalFaults.Append(journal,row,new("ssh_output",10013,ConnectMs:7));
        Assert.Empty(Directory.GetFiles(folder));
        LocalFaults.Append(journal,row,new("ssh_connect",10013));
        string path=Directory.GetFiles(folder).Single();
        var bytes=File.ReadAllBytes(path);
        File.WriteAllBytes(path,bytes[..^1]);
        LocalFaults.Attach(folder,rows);
        Assert.Null(rows[0].Trace);
        File.WriteAllBytes(path,bytes);
        var changed=new[]{row with {DurationMs=1}};
        LocalFaults.Attach(folder,changed);
        Assert.Null(changed[0].Trace);
        LocalFaults.Append(journal,row,new("ssh_connect",10054));
        LocalFaults.Attach(folder,rows);
        Assert.Null(rows[0].Trace);
        using var locked=File.Open(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None);
        LocalFaults.Append(journal,row,new("ssh_connect",10054));
        LocalFaults.Attach(folder,rows);
        Assert.Null(rows[0].Trace);
    }

    sealed class Sample : IProbe
    {
        public string Id=>Channel.Server;
        public string Version=>"2";
        public Task<ProbeResult> MeasureAsync(Guid round,CancellationToken token)=>
            Task.FromResult(new ProbeResult(ProbeState.Unavailable,"ssh_unavailable",Evidence:new(){["path"]="system"})
                {LocalFault=new("ssh_connect",10054)});
    }

    [Fact]
    public async Task CollectorWritesPrimaryEvenWhenOptionalFileIsUnavailable()
    {
        var j=new Journal(folder,5000000);
        await new Collector(new Settings(),j,[new Sample()]).RunAsync(true,null,default);
        var file=Directory.GetFiles(folder,"faults-*.log").Single();
        using(var held=File.Open(file,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
            await new Collector(new Settings(),j,[new Sample()]).RunAsync(true,null,default);
        List<Observation> rows=[];
        await foreach(var row in j.ReadAsync(DateTimeOffset.UtcNow.AddDays(-1),DateTimeOffset.UtcNow.AddDays(1)))
            if(row.Source==Channel.Server) rows.Add(row);
        var history=rows.ToArray();
        Assert.Equal(2,history.Length);
        LocalFaults.Attach(folder,history);
        Assert.Equal(10054,Read(history[0]).SystemCode);
        Assert.Null(Read(history[1]).SystemCode);
    }

    sealed class Fake(string id,ProbeResult result):IProbe
    {
        public string Id=>id;
        public string Version=>Channel.IsFreshVpn(Id)||Id==Channel.Server?"2":"1";
        public Task<ProbeResult> MeasureAsync(Guid round,CancellationToken token)=>Task.FromResult(result);
    }

    [Fact]
    public async Task PhysicalPipeThroughCollectorAndGzipPreservesOnlyLocalDetails()
    {
        if(!OperatingSystem.IsWindows()) return;
        static ProbeResult Pipe(string channel,ProbeResult result)
        {
            var request=new PhysicalPermit.Request(Guid.NewGuid(),channel);
            var json=JsonSerializer.Serialize(new PhysicalPermit.Reply(request,result,null));
            var reply=JsonSerializer.Deserialize<PhysicalPermit.Reply>(json)!;
            Assert.Equal(request,reply.Request);
            Assert.Equal(result.LocalFault,reply.Result.LocalFault);
            return reply.Result;
        }
        var direct=Pipe(Channel.Internet,new ProbeResult(ProbeState.Unavailable,"probe_error",
            Evidence:new(){["path"]="bound",["address_source"]="pinned",["interface_index"]="7",["exception_type"]="SocketException"})
            {LocalFault=new("tcp",10013)});
        var xray=Pipe(Channel.Xray,new ProbeResult(ProbeState.Failed,"tcp_failed",
            new(){["tx_bytes"]=0,["rx_bytes"]=0,["attempts"]=1},
            new(){["stage"]="tcp_attempt",["path"]="physical",["agent_version"]="1-xray",["interface_index"]="7"})
            {LocalFault=new("tcp_attempt",10054)});
        var ssh=RestrictedMetrics.Failure(false,new SocketException(10054),new("ssh_connect"));
        var windows=new ProbeResult(ProbeState.Healthy,"interfaces_up",new(){["interfaces_up"]=1,["dns_ms"]=0},
            new(){["dns_status"]="resolver_error"}){LocalFault=new("dns",11001)};
        var working=new ProbeResult(ProbeState.Failed,"http_status",new(){["tcp_ms"]=0,["http_status"]=503},
            new(){["socket_interface"]="8",["path"]="system"});
        var awg=new ProbeResult(ProbeState.Unavailable,"probe_timeout_unclassified",Evidence:new(){["timeout_phase"]="awg_reply"})
            {LocalFault=new("awg_reply",Reason:"timeout")};
        var home=new RuntimeState(folder);
        home.Decide(home.Initialize(),"accepted");
        var journal=new Journal(home.JournalPath,5000000);
        IProbe[] probes=[new Fake(Channel.Network,windows),new Fake(Channel.Internet,direct),
            new Fake(Channel.Working,working),new Fake(Channel.Server,ssh),new Fake(Channel.Awg,awg),new Fake(Channel.Xray,xray)];
        var at=DateTimeOffset.UtcNow;
        await new Collector(new Settings(),journal,probes,runtime:home).RunAsync(true,null,default);
        var end=DateTimeOffset.UtcNow.AddSeconds(1);
        await journal.CompressAsync(DateOnly.FromDateTime(end.UtcDateTime),true,default);
        List<Observation> history=[];
        await foreach(var row in journal.ReadAsync(at.AddSeconds(-1),end))
        {
            Assert.Null(row.Trace);
            FieldArchive.Validate(Bytes(row),home.Identity!.NodeId);
            if(row.Kind==ObservationKind.Measurement) history.Add(row);
        }
        var loaded=history.ToArray();
        Assert.Equal(6,loaded.Length);
        LocalFaults.Attach(home.JournalPath,loaded);
        var outgoing=new Outbox(home,home.Identity!.NodeId,home.Consent!.AcceptedAtUtc!.Value);
        foreach(var file in Directory.GetFiles(home.JournalPath,"specula-*.jsonl.gz"))
            outgoing.Enqueue(Path.GetFileName(file),default);
        var packets=outgoing.Parts().Select(outgoing.Read).ToArray();
        Assert.Equal(8,packets.Sum(packet=>FieldArchive.Verify(packet.Body,packet.Node).Count));
        var views=loaded.Select(Read).ToDictionary(x=>x.Source);
        Assert.Equal(11001,views[Channel.Network].SystemCode);
        Assert.Equal(10013,views[Channel.Internet].SystemCode);
        Assert.Equal("denied",views[Channel.Internet].Category);
        Assert.Null(views[Channel.Internet].InterfaceIndex);
        Assert.Equal(7,views[Channel.Internet].BoundIndex);
        Assert.Equal(503,views[Channel.Working].HttpStatus);
        Assert.Equal(8,views[Channel.Working].InterfaceIndex);
        Assert.Equal("service",views[Channel.Working].Category);
        Assert.Equal(10054,views[Channel.Server].SystemCode);
        Assert.Equal("ssh_connect",views[Channel.Server].Stage);
        Assert.Equal("timeout",views[Channel.Awg].Category);
        Assert.Equal("awg_reply",views[Channel.Awg].Stage);
        Assert.Equal(10054,views[Channel.Xray].SystemCode);
        Assert.Equal("tcp_attempt",views[Channel.Xray].Stage);
        for(int i=0;i<6;i++) Assert.Equal(Bytes(history[i]),Bytes(loaded[i]));
    }

    [Fact]
    public void FreshHttpDoesNotNeedTimingToRetainStatusAndCannotImplyExit()
    {
        var row=Row(Channel.Awg,"http_status") with {State=ProbeState.Failed,Trace=new("http",HttpStatus:503),
            Evidence=new(){["path"]="physical",["interface_index"]="7"}};
        Assert.Equal(503,Read(row).HttpStatus);
        Assert.Equal("unverified",Read(row).Route);
        Assert.Null(Read(row).InterfaceIndex);
        Assert.Null(Read(row with {Trace=new("http",HttpStatus:777)}).HttpStatus);
        Assert.Equal("mismatch",Read(row with {Code="unexpected_egress"}).Route);
    }

}
