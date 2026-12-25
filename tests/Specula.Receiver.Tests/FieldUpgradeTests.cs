using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed class FieldUpgradeTests : IDisposable
{
    readonly string folder=Directory.CreateTempSubdirectory("specula-upgrade-").FullName;
    public void Dispose()=>Directory.Delete(folder,true);

    [Fact]
    public void LocalEngineStampOnlyJoinsItsExactCommittedRow()
    {
        var start=DateTimeOffset.UnixEpoch.AddDays(1);
        var node=Guid.NewGuid();
        var row=Observation.Create(Guid.NewGuid(),start,ObservationKind.Measurement,Channel.Awg,"2",
            new Settings().Profile,ProbeState.Healthy,"https_verified",300,
            new(){["tx_bytes"]=200,["rx_bytes"]=300,["attempts"]=1,["http_status"]=200,["https_ms"]=240},
            new(){["nodeId"]=node.ToString(),["collectionSessionId"]=Guid.NewGuid().ToString(),
                ["agent_version"]="1-awg",["stage"]="https_verified",["egress"]="verified",
                ["path"]="physical",["interface_index"]="7"}) with {CompletedAt=start.AddMilliseconds(300)};
        long us=AwgTiming.Us(start);
        var measured=new Dictionary<string,double>(row.Metrics!){[AwgTiming.Begin]=us+1000,
            [AwgTiming.Sent]=us+2000,[AwgTiming.Handshake]=us+81000,[AwgTiming.End]=us+251000};
        LocalPhaseTiming.Append(folder,row,measured);
        var input=new[]{row,row with {Id=Guid.NewGuid()},row with {DurationMs=301}};
        LocalPhaseTiming.Attach(folder,input);
        Assert.False(row.Metrics!.ContainsKey(AwgTiming.Handshake));
        Assert.Equal(us+81000,input[0].Metrics![AwgTiming.Handshake]);
        Assert.All(input.Skip(1),r=>Assert.False(r.Metrics!.ContainsKey(AwgTiming.Handshake)));
        FieldArchive.Validate(JsonSerializer.SerializeToUtf8Bytes(input[0],Json.Options),node);
        Assert.False(AwgTiming.Valid(row with {Metrics=new(measured){[AwgTiming.Handshake]=us+999}}));
    }

    [Fact]
    public async Task RelayPhaseJoinsOnlyRecordedTcpAttempt()
    {
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener=new System.Net.Sockets.TcpListener(IPAddress.Loopback,0);
        listener.Start();
        var start=DateTimeOffset.UtcNow;
        await using var relay=new TcpRelay(IPAddress.Loopback,((IPEndPoint)listener.LocalEndpoint).Port,null,null,limit.Token);
        Assert.Null(relay.Phase);
        using var client=new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(IPAddress.Loopback,relay.Port,limit.Token);
        using var remote=await listener.AcceptTcpClientAsync(limit.Token);
        await client.GetStream().WriteAsync(new byte[]{1},limit.Token);
        await remote.GetStream().ReadExactlyAsync(new byte[1],limit.Token);
        await relay.FinishAsync();
        var phase=Assert.IsType<XrayPhase>(relay.Phase);
        Assert.NotNull(phase.Connected);
        var end=DateTimeOffset.UtcNow;
        var row=Observation.Create(Guid.NewGuid(),start,ObservationKind.Measurement,Channel.Xray,"2",
            new Settings().Profile,ProbeState.Failed,"proxy_no_data",(end-start).TotalMilliseconds,
            new(){["tx_bytes"]=1,["rx_bytes"]=0,["attempts"]=1},
            new(){["agent_version"]="1-xray",["stage"]="outer_tcp_connected",["path"]="physical"})
            with {CompletedAt=end};
        Assert.True(phase.Valid(row));
        Assert.False((phase with {Connected=null}).Valid(row));
        Assert.False((phase with {End=phase.Begin-1}).Valid(row));
        var failed=row with {Id=Guid.NewGuid(),Code="tcp_failed",Evidence=new(row.Evidence!){["stage"]="tcp_attempt"},
            Metrics=new(row.Metrics!){["tx_bytes"]=0}};
        Assert.False(phase.Valid(failed));
        LocalPhaseTiming.AppendXray(folder,row,phase);
        LocalPhaseTiming.AppendXray(folder,failed,phase with {Connected=null});
        Observation[] input=[row,failed,row with {Id=Guid.NewGuid()}];
        LocalPhaseTiming.Attach(folder,input);
        Assert.Equal(phase.Connected.Value,input[0].Metrics![XrayPhase.ConnectedKey]);
        Assert.Equal(phase.Begin,input[1].Metrics![XrayPhase.StartKey]);
        Assert.False(input[1].Metrics!.ContainsKey(XrayPhase.ConnectedKey));
        Assert.False(input[2].Metrics!.ContainsKey(XrayPhase.StartKey));
        Assert.False(row.Metrics!.ContainsKey(XrayPhase.StartKey));
    }

    sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; }=now;
        public override DateTimeOffset GetUtcNow()=>Now;
    }

    sealed class Observer(Clock clock) : IProbe
    {
        public bool Timeout { get; set; }
        public string Id=>Channel.Awg;
        public string Version=>"2";
        public int Calls { get; private set; }
        public Task<ProbeResult> MeasureAsync(Guid round,CancellationToken token)
        {
            Calls++;
            if (Timeout) throw new ProbeCancellation("awg_reply",token);
            var us=(clock.Now.UtcTicks-DateTimeOffset.UnixEpoch.Ticks)/10;
            return Task.FromResult(new ProbeResult(ProbeState.Failed,"handshake_timeout",
                new(){["attempts"]=1,["tx_bytes"]=148,["rx_bytes"]=0,
                    ["awg_write_begin_us"]=us,["awg_write_end_us"]=us,["awg_control_end_us"]=us},
                new(){["stage"]="udp_attempt",["path"]="physical",["agent_version"]="1-awg",
                    ["interface_index"]="7"}));
        }
    }

    sealed class Proxy : IProbe
    {
        public string Id=>Channel.Xray;
        public string Version=>"2";
        public int Calls { get; private set; }
        public Task<ProbeResult> MeasureAsync(Guid round,CancellationToken token)
        {
            var request=new AgentRequest(1,Guid.NewGuid(),Id,"192.0.2.2",7,"192.0.2.3",443,"192.0.2.4");
            bool ok=++Calls%2==1;
            return Task.FromResult(AgentProbe.Interpret(request,new(1,request.Nonce,Id,"1-xray",
                ok?"ok":"failed",ok?null:"tcp_failed",request.SourceAddress,7,request.Destination,443,
                true,true,true,ok?request.ExpectedAddress:null,ok?120:null,ok?100:0,ok?200:0,1,
                ok?"https_verified":"tcp_attempt",ok?200:null)));
        }
    }

    sealed class FailedMetrics(bool timeout) : IProbe
    {
        public string Id=>Channel.Server;
        public string Version=>"2";
        public Task<ProbeResult> MeasureAsync(Guid round,CancellationToken token) =>
            timeout ? throw new ProbeCancellation("ssh_connect",token) :
            Task.FromResult(new ProbeResult(ProbeState.Unavailable,"ssh_unavailable",
                Evidence:new(){["path"]="system",["ssh_reason"]="host_key"}));
    }

    sealed class Transition(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public string Mode { get; set; }="legacy";
        string? previous;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message,CancellationToken ct)
        {
            var response=await base.SendAsync(message,ct);
            if (message.Method!=HttpMethod.Post) return response;
            response.EnsureSuccessStatusCode();
            string field=FieldArchive.CapabilityHeader;
            var header=Assert.Single(response.Headers.GetValues(field));
            var body=await response.Content.ReadAsByteArrayAsync(ct);
            var reply=Wire.Decode<HeartbeatReply>(body);
            Assert.Equal(FieldArchive.FreshCapability(reply.Beat),header);
            Assert.Equal(reply.Beat,reply.Centre?.Beat);
            const string ssh=FieldArchive.SshHeader;
            var detail=Assert.Single(response.Headers.GetValues(ssh));
            Assert.Equal(FieldArchive.SshCapability(reply.Beat),detail);
            const string phase=FieldArchive.PhaseHeader;
            const string timing=FieldArchive.TimingHeader;
            if (Mode is "fresh-only" or "phase-disabled") Assert.False(response.Headers.Contains(timing));
            else
            {
                var time=Assert.Single(response.Headers.GetValues(timing));
                Assert.Equal(FieldArchive.TimingCapability(reply.Beat),time);
                if (Mode=="ssh-replay")
                {
                    response.Headers.Remove(timing);
                    response.Headers.Add(timing,FieldArchive.TimingCapability(Guid.NewGuid()));
                }
                if (Mode=="ssh-duplicate") response.Headers.Add(timing,time);
            }
            if (Mode is "phase-old" or "phase-disabled") Assert.False(response.Headers.Contains(phase));
            else
            {
                var value=Assert.Single(response.Headers.GetValues(phase));
                Assert.Equal(FieldArchive.PhaseCapability(reply.Beat),value);
                if (Mode=="phase-replay")
                {
                    response.Headers.Remove(phase);
                    response.Headers.Add(phase,FieldArchive.PhaseCapability(Guid.NewGuid()));
                }
                if (Mode=="phase-duplicate") response.Headers.Add(phase,value);
            }
            if (Mode is "legacy" or "fresh-only" or "ssh-replay") response.Headers.Remove(ssh);
            if (Mode=="ssh-replay") response.Headers.Add(ssh,FieldArchive.SshCapability(Guid.NewGuid()));
            if (Mode=="ssh-duplicate") response.Headers.Add(ssh,detail);
            if (Mode=="legacy") response.Headers.Remove(field);
            if (Mode=="duplicate") response.Headers.Add(field,header);
            if (Mode=="replayed")
            {
                response.Headers.Remove(field);
                response.Headers.Add(field,previous!);
            }
            if (Mode=="missing-ack")
                response.Content=new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(
                    reply with {Centre=null},Wire.Options));
            previous=header;
            return response;
        }
    }

    [Fact]
    public async Task OnlyCurrentCentreCanOpenExtendedRowsAndMixedArchiveIsAcknowledgedOnce()
    {
        using var key=RSA.Create(2048);
        var request=new CertificateRequest("CN=localhost",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var names=new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") },false));
        using var temporary=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddMinutes(10));
        var pfx=temporary.Export(X509ContentType.Pfx);
        using var cert=X509CertificateLoader.LoadPkcs12(pfx,null,X509KeyStorageFlags.UserKeySet);
        CryptographicOperations.ZeroMemory(pfx);
        var builder=WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k=>k.Listen(IPAddress.Loopback,0,options=>options.UseHttps(cert)));
        await using var app=builder.Build();
        var hub=Path.Combine(folder,"hub");
        using var store=new Store(hub,isCentre:true);
        var feature=Path.Combine(hub,"timeout-phase.enabled");
        var timing=Path.Combine(hub,"awg-time.enabled");
        Assert.False(store.AdvertiseAwgTiming());
        File.WriteAllText(timing,"1");
        Assert.True(store.AdvertiseAwgTiming());
        Assert.False(store.AdvertiseTimeoutPhase());
        File.WriteAllText(feature,"1");
        Assert.True(store.AdvertiseTimeoutPhase());
        var clock=new Clock(DateTimeOffset.UtcNow.AddSeconds(1));
        Endpoint.Configure(app,store,clock);
        await app.StartAsync();
        var url=new Uri(Assert.Single(app.Urls));
        File.WriteAllBytes(Path.Combine(folder,$"{url.Host}-{url.Port}.cer"),cert.RawData);
        var home=new RuntimeState(Path.Combine(folder,"home"));
        Guid id=home.Initialize();
        home.EnsureProfile();
        home.Decide(id,"accepted");
        home.SetMode("paused");
        Participation.Record(home,url,"fixture");
        home.SetMode("running");
        var link=Participation.Active(home)!;
        string token=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        File.WriteAllText(Path.Combine(hub,id.ToString("N")+".sha256"),FieldArchive.Digest(Encoding.ASCII.GetBytes(token)));
        var handler=new Transition(LanTls.Handler(url,folder));
        using var exchange=new Exchange(url,id,()=>link.Allowed(home),()=>token,handler);
        var journal=new Journal(home.JournalPath,5000000);
        var profile=new Settings {AwgBinding=Guid.NewGuid(),
            XrayBinding=Guid.NewGuid(),Working=new(new Uri("https://control.invalid:8443/echo"),
                "192.0.2.4","192.0.2.3",TrustRootPem:Path.Combine(folder,"fixture.pem")),
            Ssh=new("192.0.2.1","specula-metrics",SshTarget.MetricsStore)};
        var proxy=new Proxy();
        var awg=new Observer(clock);
        var all=new List<Observation>();
        async Task Round(string mode,bool expected)
        {
            clock.Now=clock.Now.AddSeconds(321);
            if (mode!="initial")
            {
                handler.Mode=mode;
                var cycle=new DeliveryCycle(home,id,link.RegisteredUtc,link.JoinedUtc,exchange,clock);
                Assert.True((await cycle.Tick(null,default)).Sent);
            }
            var state=link.Clock(home).Load();
            Assert.Equal(expected,state.AcceptsAwg(link.JoinedUtc));
            bool timed=expected && mode is not ("fresh-only" or "ssh-duplicate" or "ssh-replay" or "phase-disabled");
            Assert.Equal(timed,state.AcceptsAwgTiming(link.JoinedUtc));
            Assert.Equal(timed,state.AcceptsAwgHandshake(link.JoinedUtc));
            Assert.False(state.AcceptsAwgTiming(clock.Now.AddTicks(1)));
            awg.Timeout=mode.StartsWith("phase-",StringComparison.Ordinal);
            Assert.Equal(mode=="current" || awg.Timeout,state.AcceptsSshDetails(link.JoinedUtc));
            bool phaseAllowed=expected && mode is not ("phase-old" or "phase-disabled" or "phase-replay" or "phase-duplicate");
            Assert.Equal(phaseAllowed,state.AcceptsTimeoutPhase(link.JoinedUtc));
            Assert.False(state.AcceptsTimeoutPhase(clock.Now.AddTicks(1)));
            Assert.False(state.AcceptsAwg(clock.Now.AddTicks(1)));
            int calls=awg.Calls;
            var rows=new List<Observation>();
            var collector=new Collector(profile,journal,[new UnconfiguredProbe(Channel.Network),
                new UnconfiguredProbe(Channel.Internet),new FailedMetrics(awg.Timeout),
                new UnconfiguredProbe(Channel.Working),awg,proxy],clock,home);
            collector.Recorded+=rows.Add;
            await collector.RunAsync(true,null,default);
            Assert.Equal(6,rows.Count(row=>row.Kind==ObservationKind.Measurement));
            Assert.Equal(expected?2:0,rows.Count(row=>row.Code=="fresh_reserved"));
            Assert.Equal(calls+(expected?1:0),proxy.Calls);
            var xray=Assert.Single(rows,r=>r.Source==Channel.Xray);
            Assert.Equal(!expected?"unconfigured":proxy.Calls%2==1?"https_verified":"tcp_failed",xray.Code);
            if (expected) Assert.Equal("1-xray",xray.Evidence!["agent_version"]);
            Assert.Equal(calls+(expected?1:0),awg.Calls);
            var metric=Assert.Single(rows,r=>r.Source==Channel.Server);
            Assert.Equal(awg.Timeout?"probe_timeout_unclassified":"ssh_unavailable",metric.Code);
            Assert.Equal(mode=="current"?"host_key":null,metric.Evidence!.GetValueOrDefault("ssh_reason"));
            Assert.Null(metric.Metrics);
            var row=Assert.Single(rows,r=>r.Source==Channel.Awg);
            if (awg.Timeout)
            {
                Assert.Equal("probe_timeout_unclassified",row.Code);
                foreach (var sample in new[]{metric,row})
                {
                    Assert.Equal(ProbeState.Unavailable,sample.State);
                    Assert.Null(sample.Metrics);
                    var evidence=sample.Evidence!;
                    string operation=sample.Source==Channel.Server?"ssh_connect":"awg_reply";
                    Assert.Equal(phaseAllowed?operation:null,evidence.GetValueOrDefault("timeout_phase"));
                    void Invalid(string name)
                    {
                        var bad=sample with {Evidence=new(evidence){["timeout_phase"]=name}};
                        Assert.Throws<InvalidDataException>(()=>FieldArchive.Validate(
                            JsonSerializer.SerializeToUtf8Bytes(bad,Json.Options),id));
                    }
                    Invalid(sample.Source==Channel.Server?"awg_reply":"ssh_connect");
                    Invalid("ssh_arbitrary");
                    Invalid("awg_arbitrary");
                }
            }
            else if (expected)
            {
                Assert.Equal("handshake_timeout",row.Code);
                Assert.Equal(timed?6:3,row.Metrics!.Count);
                if (timed)
                {
                    var us=row.Metrics["awg_write_begin_us"];
                    void Reject(Observation bad)=>Assert.Throws<InvalidDataException>(()=>
                        FieldArchive.Validate(JsonSerializer.SerializeToUtf8Bytes(bad,Json.Options),id));
                    var partial=new Dictionary<string,double>(row.Metrics);
                    partial.Remove("awg_write_end_us");
                    Reject(row with {Metrics=partial});
                    Reject(row with {Metrics=new(row.Metrics){["awg_write_begin_us"]=us-1}});
                    Reject(row with {Metrics=new(row.Metrics){["awg_control_end_us"]=us+1}});
                    Reject(row with {Metrics=new(row.Metrics){["awg_write_end_us"]=us-1}});
                    Reject(row with {Source=Channel.Xray});
                }
            }
            else
            {
                Assert.Equal(("unconfigured",ProbeState.Skipped),(row.Code,row.State));
                Assert.Null(row.DurationMs);
                Assert.Null(row.Metrics);
                var invalid=row with {Metrics=new(){["attempts"]=1}};
                Assert.Throws<InvalidDataException>(()=>FieldArchive.Validate(
                    JsonSerializer.SerializeToUtf8Bytes(invalid,Json.Options),id));
            }
            foreach (var item in rows)
                FieldArchive.Validate(JsonSerializer.SerializeToUtf8Bytes(item,Json.Options),id);
            all.AddRange(rows);
        }
        try
        {
            await Round("initial",false);
            await Round("legacy",false);
            await Round("duplicate",false);
            await Round("replayed",false);
            await Round("missing-ack",false);
            await Round("current",true);
            await Round("legacy",false);
            File.WriteAllText(timing,"1x");
            await Round("fresh-only",true);
            File.WriteAllText(timing,"1");
            await Round("ssh-duplicate",true);
            await Round("ssh-replay",true);
            await Round("current",true);
            await Round("phase-current",true);
            File.WriteAllText(feature,"1x");
            await Round("phase-old",true);
            File.WriteAllText(feature,"1");
            await Round("phase-duplicate",true);
            await Round("phase-replay",true);
            await Round("phase-current",true);
            File.Delete(feature);
            File.Delete(timing);
            await Round("phase-disabled",true);
            Assert.Equal(11,awg.Calls);
            Assert.Equal(102,all.Count(r=>r.Kind==ObservationKind.Measurement));
            store.Confirm(id,new ReadBeat(store.Find(id)!.Last.Beat,true),clock.Now);
            clock.Now=clock.Now.AddSeconds(321);
            var next=new DeliveryCycle(home,id,link.RegisteredUtc,link.JoinedUtc,exchange,clock);
            Assert.True((await next.Tick(null,default)).Sent);
            await DeliveryCycle.SealAtBoundary(home,id,journal,clock.Now,default);
            var outbox=new Outbox(home,id,link.JoinedUtc);
            foreach(var segment in Directory.GetFiles(home.JournalPath,"specula-*.jsonl.gz"))
                outbox.Enqueue(Path.GetFileName(segment),default);
            var parts=outbox.Parts().ToArray();
            Assert.NotEmpty(parts);
            // Simulate losing the response after the centre stored each part.
            foreach(var part in parts) await exchange.Push(outbox.Read(part),default);
            var receipts=store.List(id).OrderBy(r=>r.Part).ToArray();
            Assert.Equal(parts.Length,receipts.Length);
            await next.Drain(default);
            Assert.Empty(outbox.Parts());
            Assert.Equal(receipts,store.List(id).OrderBy(r=>r.Part));
            var delivered=receipts.SelectMany(r=>FieldArchive.Verify(store.Get(id,r.Part)!,id)).Order();
            Assert.Equal(all.Select(r=>r.Id).Order(),delivered);
        }
        finally { await app.StopAsync(); }
    }
}
