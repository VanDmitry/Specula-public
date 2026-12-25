using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed partial class DeliveryTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("Specula-Field-").FullName;
    readonly Guid node = Guid.NewGuid(), session = Guid.NewGuid();
    readonly DateTimeOffset start = new(2026,1,1,0,0,0,TimeSpan.Zero);
    RuntimeState Home => new(Path.Combine(folder,"observer"));
    string Hub => Path.Combine(folder,"hub");
    public void Dispose() => Directory.Delete(folder,true);

    Observation Row(int index) => Observation.Create(Guid.NewGuid(),start.AddSeconds(index),ObservationKind.Measurement,
        Channel.Network,"1",new Settings().Profile,ProbeState.Healthy,"interfaces_up",
        metrics:new(){["interfaces_up"]=1},evidence:new(){["nodeId"]=node.ToString(),["collectionSessionId"]=session.ToString()})
        with { CompletedAt=start.AddSeconds(index+1) };

    async Task<Outbox> Queue(int count=1)
    {
        var journal = new Journal(Home.JournalPath,5000000);
        for (int i=0;i<count;i++) await journal.AppendAsync(Row(i));
        await journal.CompressAsync(new(2026,1,1),true,default);
        var queue = new Outbox(Home,node,start);
        queue.Enqueue("specula-2026-01-01.jsonl.gz",default);
        return queue;
    }

    [Fact]
    public void FreshEvidenceMustMatchTheTransportAndRecordedOutcome()
    {
        var q = new AgentRequest(1,Guid.NewGuid(),Channel.Awg,"192.0.2.1",2,"192.0.2.2",443,"192.0.2.3");
        var r = new AgentReply(1,q.Nonce,q.Channel,"fixture","ok",null,q.SourceAddress,2,q.Destination,
            443,true,true,true,q.ExpectedAddress,100,150,230,1,"https_verified",200);
        Observation Capture(AgentRequest request,AgentReply reply)
        {
            var result=AgentProbe.Interpret(request,reply);
            var row=Row(1) with { Source=request.Channel, State=result.State, Code=result.Code, Metrics=result.Metrics };
            foreach(var pair in result.Evidence!) row.Evidence!.Add(pair.Key,pair.Value);
            return row;
        }
        Observation Validate(Observation row)=>FieldArchive.Validate(JsonSerializer.SerializeToUtf8Bytes(row,Json.Options),node);
        void Reject(Observation row)=>Assert.Throws<InvalidDataException>(()=>Validate(row));
        var good=Capture(q,r);
        Assert.Equal(ProbeState.Healthy,Validate(good).State);
        Reject(good with { Source=Channel.Xray });
        good.Metrics!["tx_bytes"]=0;
        Reject(good);
        var timeout=r with { Status="failed", Stage="udp_attempt", Code="handshake_timeout",
            ObservedAddress=null, HttpStatus=null, HttpsMs=null, ReceivedBytes=0 };
        var fail=Capture(q,timeout);
        Assert.Equal(ProbeState.Failed,Validate(fail).State);
        fail.Evidence!["stage"]="tcp_attempt";
        Reject(fail);
        var tcp=Capture(q with { Channel=Channel.Xray },timeout with { Channel=Channel.Xray,
            Stage="tcp_attempt", Code="tcp_failed", SentBytes=0 });
        Assert.Equal(ProbeState.Failed,Validate(tcp).State);
        var xray = q with { Channel=Channel.Xray };
        var blocked = timeout with { Channel=Channel.Xray, Stage="tcp_attempt", SentBytes=0,
            Status="unavailable", Code="connect_denied_10013" };
        var local = Validate(Capture(xray,blocked));
        Assert.Equal(ProbeState.Unavailable,local.State);
        Assert.False(local.Metrics!.ContainsKey("https_ms"));
        var lamp = UiLab.PrecisionSeries.FromObservations([local],start.AddSeconds(3)).Latest(0,5).Display;
        Assert.True(lamp.LocalConnectDenied);
        Assert.Null(lamp.Value);
        Assert.Contains("10013",lamp.Detail);
        Assert.False(UiLab.PrecisionSeries.FromObservations([tcp],start.AddSeconds(3)).Latest(0,5).Display.LocalConnectDenied);
        Assert.Equal("agent_invalid_reply",AgentProbe.Interpret(xray,blocked with { SentBytes=1 }).Code);
        Assert.Equal("agent_invalid_reply",AgentProbe.Interpret(xray,blocked with { HttpsMs=0 }).Code);
        Assert.Equal("agent_path_unverified",AgentProbe.Interpret(xray,blocked with { Isolated=false }).Code);
        tcp.Metrics!["http_status"]=200;
        Reject(tcp);
        var inconclusive=Capture(q,timeout with { Code="agent_probe_failed" });
        Assert.Equal(ProbeState.Unavailable,Validate(inconclusive).State);
        Reject(inconclusive with { State=ProbeState.Failed });
    }

    [Fact]
    public async Task FreshReservationAndIntervalSkipCanBeDeliveredWithoutInventingAnAttempt()
    {
        var journal=new Journal(Home.JournalPath,5000000);
        var reservation=Row(1) with { Kind=ObservationKind.Event, Source="scheduler",
            Code="fresh_reserved", Metrics=null };
        reservation.Evidence!["channel"]=Channel.Awg;
        var skip=Row(2) with { Source=Channel.Xray, State=ProbeState.Skipped,
            Code="fresh_not_due", Metrics=null };
        foreach (var item in new[]{reservation,skip}) await journal.AppendAsync(item);
        await journal.CompressAsync(new(2026,1,1),true,default);
        var box=new Outbox(Home,node,start);
        box.Enqueue("specula-2026-01-01.jsonl.gz",default);
        var part=box.Read(Assert.Single(box.Parts()));
        Assert.Equal(2,FieldArchive.Verify(part.Body,node).Count);
        using var store=new Store(Hub,isCentre:true);
        store.Receive(new(node,Guid.NewGuid(),start,null,0,null,"observing"),start);
        box.Acknowledge(part,store.Put(node,part.Part,part.Body,part.Sha256,start)!);
        Assert.Single(store.List(node));
        Assert.Empty(box.Parts());
        void Reject(Observation row) => Assert.Throws<InvalidDataException>(() =>
            FieldArchive.Validate(JsonSerializer.SerializeToUtf8Bytes(row,Json.Options),node));
        Reject(skip with { DurationMs=0 });
        Reject(skip with { Source=Channel.Server });
        Reject(skip with { State=ProbeState.Healthy });
        Reject(skip with { Evidence=reservation.Evidence });
        reservation.Evidence["channel"]=Channel.Network;
        Reject(reservation);
    }

    [Fact]
    public void LanHostConfirmsOnlyCommittedHeartbeatAtTheCentre()
    {
        var index=Path.Combine(folder,"metadata");
        var access=Path.Combine(folder,"access");
        var site=new Site(Hub,"192.168.240.8",8443,["192.168.240.9"],new string('A',64),access);
        Directory.CreateDirectory(Hub);
        Directory.CreateDirectory(access);
        Assert.True(site.Valid(IPAddress.Parse(site.Address)));
        Assert.False((site with { Clients=["0.0.0.0"] }).Valid(IPAddress.Parse(site.Address)));
        Assert.False((site with { Address="0.0.0.0" }).Valid(IPAddress.Any));
        var beat=new Heartbeat(node,Guid.NewGuid(),start,null,0,null,"observing");
        using var store=new Store(Hub,index,access,true);
        var receipt=store.Receive(beat,start);
        Assert.Equal(beat.Beat,receipt.Centre?.Beat);
        Assert.Equal(start,store.Receive(beat,start.AddDays(1)).Centre?.ReadUtc);
        Assert.Single(store.Stations());
        Assert.True(File.Exists(Path.Combine(index,node.ToString("N"),"station.json")));
        Assert.Empty(store.List(node));
    }

    [Fact]
    public async Task ParticipationRequiresLocalChoiceAndCannotCollectAfterLongSleep()
    {
        var home=Home;
        var id=home.Initialize();
        home.EnsureProfile();
        home.Decide(id,"accepted");
        Assert.False(home.CanTransmit);
        var service=new Uri("https://192.168.240.8:8443");
        Assert.Throws<InvalidDataException>(()=>Participation.Record(home,service,"fixture"));
        home.SetMode("paused");
        Assert.Throws<InvalidDataException>(()=>Participation.Record(home,new Uri("https://example.invalid"),"fixture"));
        Participation.Record(home,service,"fixture");
        Assert.False(home.CanTransmit);
        home.SetMode("running");
        Assert.True(home.CanTransmit);
        var registration=Participation.Active(home)!;
        var time=new Clock(registration.RegisteredUtc.AddDays(31));
        var profile=RuntimeState.ReadConfig(home.Config);
        var journal=new Journal(home.JournalPath,5000000);
        await new Collector(profile,journal,[new UnconfiguredProbe(Channel.Network)],time,home).RunAsync(true,null,default);
        var rows=new List<Observation>();
        await foreach (var row in journal.ReadAsync(time.Now.AddMinutes(-1),time.Now.AddMinutes(1))) rows.Add(row);
        Assert.Equal("stop",Assert.Single(rows).Code);
        Assert.True(home.CanTransmit);
        home.Decide(id,"withdrawn");
        Assert.False(home.CanTransmit);
        home.Decide(id,"accepted");
        Assert.False(home.CanTransmit);
    }

    [Fact]
    public async Task ConsentDuringDayExcludesEarlierRowsAndRetainsLocalBytes()
    {
        var journal=new Journal(Home.JournalPath,5000000);
        var later=Row(10);
        await journal.AppendAsync(Row(1) with { Evidence=null });
        await journal.AppendAsync(later);
        await journal.CompressAsync(new(2026,1,1),true,default);
        var file="specula-2026-01-01.jsonl.gz";
        var path=Path.Combine(Home.JournalPath,file);
        var original=File.ReadAllBytes(path);
        var queue=new Outbox(Home,node,start.AddSeconds(5));
        queue.Enqueue(file,default);
        queue.Enqueue(file,default);
        var part=queue.Read(Assert.Single(queue.Parts()));
        using var gzip=new System.IO.Compression.GZipStream(new MemoryStream(part.Body),System.IO.Compression.CompressionMode.Decompress);
        using var lines=new StreamReader(gzip);
        Assert.Equal(JsonSerializer.Serialize(later,Json.Options),await lines.ReadLineAsync());
        Assert.Null(await lines.ReadLineAsync());
        Assert.Equal(original,File.ReadAllBytes(path));
        var after=new Outbox(Home,node,start.AddSeconds(50));
        after.Enqueue(file,default);
        Assert.Empty(after.Parts());
    }

    [Fact]
    public async Task ConfigReopensAtBoundaryWithHistoryAndRejectedVersionDoesNotStopObservation()
    {
        var home=Home;
        var id=home.Initialize();
        home.EnsureProfile();
        home.Decide(id,"accepted");
        home.SetMode("paused");
        Participation.Record(home,new Uri("https://127.0.0.1:8443"),"fixture");
        home.SetMode("running");
        var link=Participation.Active(home)!;
        var journal=new Journal(home.JournalPath,5000000);
        var config=new Policy(1,1,link.JoinedUtc,240,15,3,5000000,12,null,null,null,null);
        async Task<Collector> Run(Policy proposal)
        {
            Checkpoint.Replace(home.PathFor("proposal"),JsonSerializer.SerializeToUtf8Bytes(new Proposal(id,proposal),Wire.Options));
            var collector=new Collector(Participation.Effective(home),journal,[new UnconfiguredProbe(Channel.Network)],
                TimeProvider.System,home);
            await collector.RunAsync(true,null,default);
            return collector;
        }
        Assert.True((await Run(config)).ReloadRequested);
        Assert.Equal(240,Participation.Effective(home).ControlIntervalSeconds);
        Assert.False((await Run(config with { Version=2,Dns="not-authorized.invalid" })).ReloadRequested);
        Assert.Equal(config,Checkpoint.Current<Policy>(Path.Combine(home.Root,"state","versions","1.json")));
        var rows=new List<Observation>();
        await foreach(var row in journal.ReadAsync(link.JoinedUtc,DateTimeOffset.UtcNow.AddSeconds(1)))
        {
            FieldArchive.Validate(JsonSerializer.SerializeToUtf8Bytes(row,Json.Options),id);
            rows.Add(row);
        }
        Assert.Equal(new[]{"applied","rejected","unconfigured"},rows.Select(r=>r.Code));
        Assert.Equal("1",rows.Last().Evidence!["configVersion"]);
        Assert.Null(Participation.Effective(home).DnsName);
    }

    sealed class Waiting : HttpMessageHandler
    {
        internal readonly TaskCompletionSource Started=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Cancelled;
        internal int Calls;
        internal UpdateStatus? Report;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)
        {
            Calls++;
            var beat=Wire.Decode<Heartbeat>(await req.Content!.ReadAsByteArrayAsync(ct));
            Report=UpdateStatus.Decode(req.Headers.GetValues(UpdateStatus.Header).Single(),beat.SentUtc);
            Started.SetResult();
            try { await Task.Delay(Timeout.Infinite,ct); }
            finally { Cancelled=ct.IsCancellationRequested; }
            throw new InvalidOperationException();
        }
    }

    [Fact]
    public async Task WithdrawalCancelsOutstandingRequestAndTypedNoteIsRecordedByWriter()
    {
        var home=Home;
        var id=home.Initialize();
        home.EnsureProfile();
        home.Decide(id,"accepted");
        home.SetMode("paused");
        Participation.Record(home,new Uri("https://127.0.0.1:8443"),"fixture");
        home.SetMode("running");
        var link=Participation.Active(home)!;
        ParticipantMark.Record(home,"interruption_noticed");
        var journal=new Journal(home.JournalPath,5000000);
        await new Collector(RuntimeState.ReadConfig(home.Config),journal,[new UnconfiguredProbe(Channel.Network)],
            TimeProvider.System,home).RunAsync(true,null,default);
        var rows=new List<Observation>();
        await foreach(var row in journal.ReadAsync(link.JoinedUtc,DateTimeOffset.UtcNow.AddSeconds(1)))
        {
            FieldArchive.Validate(JsonSerializer.SerializeToUtf8Bytes(row,Json.Options),id);
            rows.Add(row);
        }
        Assert.Single(rows,r=>r.Source=="participant" && r.Code=="interruption_noticed");
        Assert.False(File.Exists(ParticipantMark.FileName(home)));
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var handler=new Waiting();
        var runtime=new FieldRuntime(home,link,()=>new string('A',64),TimeProvider.System,_=>{},handler);
        var task=runtime.Run(stop.Token);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        home.Decide(id,"withdrawn");
        await task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(handler.Cancelled);
        Assert.Equal(1,handler.Calls);
        Assert.Equal(new UpdateStatus(Row(1).AppVersion),handler.Report);
        Assert.False(home.CanTransmit);
    }

    [Theory]
    [InlineData(-30)]
    [InlineData(30)]
    public void ConfirmReadWithSmallClockDifferenceDoesNotCountReplay(int seconds)
    {
        var clock=new ContactClock(Home,node,start);
        var beat=Guid.NewGuid();
        var sent=start.AddMinutes(5);
        var received=sent.AddMilliseconds(10);
        var ack=new CentreReceipt(node,beat,sent.AddSeconds(seconds));
        var state=clock.Change(c=>c.Confirm(ack,beat,sent,received));
        Assert.NotNull(state.ConfirmedUtc);
        Assert.InRange(state.ConfirmedUtc.Value,sent,received);
        var later=new ContactClock(Home,node,start);
        Assert.Equal(state,later.Change(c=>c.Confirm(ack,beat,sent,received.AddMinutes(5))));
        var id=Guid.NewGuid();
        Assert.Equal(state,later.Change(c=>c.Confirm(new(node,id,sent.AddMinutes(10)),id,sent,received)));
    }

    [Fact]
    public void RetriedHeartbeatDoesNotIndicateFreshContact()
    {
        using var store=new Store(Hub,isCentre:true);
        var message=new Heartbeat(node,Guid.NewGuid(),start,null,0,null,"observing");
        var first=store.Receive(message,start);
        var duplicate=store.Receive(message,start.AddDays(31));
        Assert.Equal(first,duplicate);
        Assert.Equal(start,store.Find(node)!.ReceivedUtc);
        var alerts=new List<string>();
        store.CheckContact(start.AddDays(7),alerts.Add);
        Assert.Empty(alerts);
        store.CheckContact(start.AddDays(8),alerts.Add);
        store.CheckContact(start.AddDays(30),alerts.Add);
        Assert.Single(alerts);
        store.CheckContact(start.AddDays(31),alerts.Add);
        store.CheckContact(start.AddDays(31).AddMinutes(5),alerts.Add);
        Assert.Equal(2,alerts.Count);
        Assert.Contains("состояние неизвестно",alerts.Last());
        Assert.Equal("observing",store.Find(node)!.Last.State);
        store.Receive(message with {Beat=Guid.NewGuid(),SentUtc=start.AddDays(32)},start.AddDays(32));
        store.CheckContact(start.AddDays(33),alerts.Add);
        Assert.Equal(2,alerts.Count);
        Assert.Equal(4,Directory.GetFiles(Path.Combine(Hub,node.ToString("N"),"events")).Length);
    }

    [Fact]
    public async Task RoleDigestIsCreateOnlyAndNoRequestForBadInput()
    {
        Directory.CreateDirectory(Hub);
        var value=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        string[] cmd=["authorize",Hub,node.ToString()];
        Assert.Equal(0,await Operator.Execute(cmd,_=>value));
        await Assert.ThrowsAsync<IOException>(()=>Operator.Execute(cmd,_=>value));
        var stored=File.ReadAllText(Path.Combine(Hub,node.ToString("N")+".sha256"));
        Assert.Equal(FieldArchive.Digest(Encoding.ASCII.GetBytes(value)),stored);
        Assert.DoesNotContain(value,stored);
        var draft=Path.Combine(folder,"draft.json");
        File.WriteAllText(draft,"{}");
        string Never(string _) => throw new InvalidOperationException();
        await Assert.ThrowsAsync<JsonException>(()=>Operator.Execute(["publish","https://127.0.0.1",node.ToString(),draft],Never));
        await Assert.ThrowsAsync<InvalidDataException>(()=>Operator.Execute(["status","https://example.invalid"],Never));
    }

    [Fact]
    public async Task FirstReadOnWakeStillRecordsStopAndOnlyOneRestoredNotice()
    {
        var home=Home;
        var id=home.Initialize();
        home.EnsureProfile();
        home.Decide(id,"accepted");
        home.SetMode("paused");
        Participation.Record(home,new Uri("https://127.0.0.1:8443"),"fixture");
        home.SetMode("running");
        var link=Participation.Active(home)!;
        var clock=link.Clock(home);
        var time=new Clock(link.JoinedUtc.AddDays(31));
        var journal=new Journal(home.JournalPath,5000000);
        for(int i=0;i<2;i++)
        {
            var nonce=Guid.NewGuid();
            var stamp=time.Now;
            clock.Change(c=>c.Evaluate(stamp).Confirm(new(id,nonce,stamp),nonce,stamp,stamp));
            await new Collector(RuntimeState.ReadConfig(home.Config),journal,[new UnconfiguredProbe(Channel.Network)],
                time,home).RunAsync(true,null,default);
            time.Now=time.Now.AddMinutes(5);
        }
        var events=new List<string>();
        await foreach(var row in journal.ReadAsync(time.Now.AddMinutes(-11),time.Now))
            events.Add(row.Code);
        Assert.Equal(new[]{"stop","restored"},events);
        Assert.True(clock.Load().Expired);
    }

    [Fact]
    public void OfflineBoundaryWarnsOperatorOnceAndReconnectionKeepsStop()
    {
        var clock = new ContactClock(Home,node,start);
        var seven = start.AddDays(7);
        var thirty = start.AddDays(30);
        Assert.Equal(ContactNotice.None,clock.Load().Evaluate(seven).Pending);
        Assert.Null(clock.Load().Evaluate(seven).LastGap);
        var silent = clock.Change(c => c.Evaluate(seven.AddTicks(1)));
        Assert.Equal(ContactNotice.None,silent.Pending);
        Assert.False(silent.Asked);
        Assert.Equal(new ContactGap(start,seven.AddTicks(1)),silent.LastGap);
        Assert.False(ContactSummary.Describe(new(node,start),new(node,[]),seven).LongGap);
        Assert.Contains("Более 7 суток",ContactSummary.Describe(silent,new(node,[]),seven.AddTicks(1)).Display());
        Assert.False(ContactSummary.Describe(silent,new(node,[]),thirty).ProtectiveStop);
        Assert.False(silent.Evaluate(thirty).Expired);
        var legacy=silent with { Pending=ContactNotice.Ask, Asked=true };
        Assert.Equal(ContactNotice.None,legacy.Evaluate(seven.AddHours(1)).Pending);
        Assert.False(legacy.Evaluate(seven.AddHours(1)).Expired);
        var reboot = new ContactClock(Home,node,start);
        var stopped = reboot.Change(c => c.Evaluate(thirty.AddTicks(1)));
        Assert.True(stopped.Expired);
        Assert.Equal(ContactNotice.Stopped,stopped.Pending);
        var beat = Guid.NewGuid();
        var later = thirty.AddDays(2);
        Assert.Equal(stopped,stopped.Confirm(new(node,Guid.NewGuid(),later),beat,thirty,later));
        var back = reboot.Change(c => c.Confirm(new(node,beat,later),beat,thirty,later));
        Assert.True(back.Expired);
        Assert.True(back.Restored);
        var next=Guid.NewGuid();
        var again=back.Confirm(new(node,next,later.AddMinutes(6)),next,later.AddMinutes(5),later.AddMinutes(6));
        Assert.Equal(back.NoticeKey,again.NoticeKey);
        Assert.NotEqual(back.Anchor,again.Anchor);
        Assert.Equal(ContactNotice.Restored,clock.Load().Pending);
        Assert.True(again.Expired);
        var summary=ContactSummary.Describe(again,new(node,[new(next,later.AddMinutes(5))]),later.AddMinutes(6));
        Assert.True(summary.ProtectiveStop);
        Assert.False(summary.LongGap);
        Assert.False(summary.Stale);
        Assert.True(clock.Load().Evaluate(later.AddDays(31)).Expired);
        var path=Assert.Single(Directory.GetFiles(Path.Combine(Home.Root,"state"),"centre-gap-*.json"));
        Assert.Equal(silent.LastGap,Checkpoint.Current<ContactGap>(path));
        File.WriteAllText(Home.PathFor("central-contact"),"{");
        Assert.Throws<InvalidDataException>(()=>clock.Load());
    }

    [Fact]
    public async Task SevenDaysDoesNotAskOrFabricateAnAnswerAndDoesNotStopObservation()
    {
        var home=Home;
        var id=home.Initialize();
        home.EnsureProfile();
        home.Decide(id,"accepted");
        home.SetMode("paused");
        Participation.Record(home,new Uri("https://127.0.0.1/"),"fixture");
        home.SetMode("running");
        var link=Participation.Active(home)!;
        var time=new Clock(link.JoinedUtc.AddDays(8));
        var journal=new Journal(home.JournalPath,5000000);
        var old=new ContactState(id,link.RegisteredUtc,Asked:true,Pending:ContactNotice.Ask);
        Checkpoint.Replace(home.PathFor("contact-seen"),JsonSerializer.SerializeToUtf8Bytes(old,Json.Options));
        var clock=link.Clock(home);
        clock.Change(_=>old);
        for(int i=0;i<2;i++)
        {
            var state=clock.Change(c=>c.Evaluate(time.Now));
            Assert.Equal(ContactNotice.None,state.Pending);
            Assert.False(state.Expired);
            await new Collector(RuntimeState.ReadConfig(home.Config),journal,[new UnconfiguredProbe(Channel.Network)],
                time,home).RunAsync(true,null,default);
            time.Now=time.Now.AddMinutes(3);
        }
        var rows=new List<Observation>();
        await foreach(var row in journal.ReadAsync(time.Now.AddMinutes(-7),time.Now))rows.Add(row);
        Assert.Equal(2,rows.Count(r=>r.Kind==ObservationKind.Measurement));
        Assert.DoesNotContain(rows,r=>r.Source=="centre");
        var gap=Assert.Single(Directory.GetFiles(Path.Combine(home.Root,"state"),"centre-gap-*.json"));
        Assert.Equal(link.RegisteredUtc,Checkpoint.Current<ContactGap>(gap)!.SinceUtc);
        var nonce=Guid.NewGuid();
        clock.Change(c=>c.Confirm(new(id,nonce,time.Now),nonce,time.Now,time.Now));
        Assert.NotNull(link.Clock(home).Load().LastGap);
        Assert.True(home.CanTransmit);
        Assert.Equal("running",home.Mode);
    }

    [Fact]
    public async Task LostAckRestartDuplicateConflictAndIsolation()
    {
        var queue=await Queue();
        string id=Assert.Single(queue.Parts());
        var first=queue.Read(id);
        using(var store=new Store(Hub))
        {
            store.Receive(new(node,Guid.NewGuid(),start,null,0,null,"observing"),start);
            Assert.NotNull(store.Put(node,id,first.Body,first.Sha256,start));
            Assert.Null(store.Find(node)!.Centre);
        }
        queue=new Outbox(Home,node,start);
        var retry=queue.Read(Assert.Single(queue.Parts()));
        Assert.Equal(first.Body,retry.Body);
        using var restarted=new Store(Hub);
        var ack=restarted.Put(node,id,retry.Body,retry.Sha256,start)!;
        Assert.Throws<InvalidDataException>(()=>queue.Acknowledge(first,ack with { Node=Guid.NewGuid() }));
        Assert.Single(queue.Parts());
        queue.Acknowledge(retry,ack);
        queue.Enqueue("specula-2026-01-01.jsonl.gz",default);
        Assert.Empty(queue.Parts());
        Assert.Single(restarted.List(node));
        Assert.Equal(first.Body,restarted.Get(node,id));
        byte[] other=[..first.Body,0];
        Assert.Null(restarted.Put(node,id,other,FieldArchive.Digest(other),start));
        Assert.Null(restarted.Put(node,id,first.Body,first.Sha256,start));
        Assert.Empty(restarted.List(node));
        Assert.Null(restarted.Get(node,id));
        Assert.Equal(first.Body,File.ReadAllBytes(Path.Combine(Hub,node.ToString("N"),id+".gz")));
    }

    [Fact]
    public async Task SplitLargeDayWithoutLosingOneByteAndRejectTamperedRetry()
    {
        var journal=new Journal(Home.JournalPath,10000000);
        var settings=new Settings();
        var sample=Row(10);
        var metrics=Enumerable.Range(1,1500).ToDictionary(n=>"if_"+n+"_rx_bytes",n=>(double)n);
        var raw=new MemoryStream();
        for(int i=1;i<=130;i++)
        {
            var row=sample with { Id=Guid.NewGuid(), Round=Guid.NewGuid(), Metrics=metrics, Profile=settings.Profile };
            raw.Write(JsonSerializer.SerializeToUtf8Bytes(row,Json.Options));
            raw.WriteByte(10);
            await journal.AppendAsync(row);
        }
        Assert.True(raw.Length > FieldArchive.MaxPlain);
        await journal.CompressAsync(new(2026,1,1),true,default);
        var queue=new Outbox(Home,node,start);
        string file="specula-2026-01-01.jsonl.gz";
        queue.Enqueue(file,default);
        var parts=queue.Parts().ToArray();
        Assert.Equal(2,parts.Length);
        using var joined=new MemoryStream();
        for(int i=0;i<parts.Length;i++)
        {
            using var source=new MemoryStream(queue.Read(FieldArchive.PartId(node,file,i)).Body);
            using var reader=new System.IO.Compression.GZipStream(source,System.IO.Compression.CompressionMode.Decompress);
            await reader.CopyToAsync(joined);
        }
        Assert.True(raw.ToArray().AsSpan().SequenceEqual(joined.ToArray()));
        var path=Path.Combine(Home.Root,"exchange","field",node.ToString("N"),start.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture),parts[0]+".gz");
        File.WriteAllBytes(path,queue.Read(parts[1]).Body);
        Assert.Throws<InvalidDataException>(()=>queue.Read(parts[0]));
    }

    [Fact]
    public async Task UnnamedWindowsInterfaceTypeSurvivesJournalOutboxAndCentre()
    {
        var row=Row(10) with {Code="interfaces_partial"};
        row.Evidence!["if_1"]="53";
        row.Evidence["if_1_address_status"]="unavailable";
        row.Evidence["if_2"]="21/53";
        row.Evidence["if_3"]="27/Ethernet";
        row.Metrics!["if_1_rx_errors"]=0;
        var journal=new Journal(Home.JournalPath,5000000);
        await journal.AppendAsync(row);
        await journal.CompressAsync(new(2026,1,1),true,default);
        var queue=new Outbox(Home,node,start);
        queue.Enqueue("specula-2026-01-01.jsonl.gz",default);
        var packet=queue.Read(Assert.Single(queue.Parts()));
        using var store=new Store(Hub,isCentre:true);
        store.Receive(new(node,Guid.NewGuid(),start,null,0,null,"observing"),start);
        var receipt=store.Put(node,packet.Part,packet.Body,packet.Sha256,start)!;
        queue.Acknowledge(packet,receipt);
        var received=store.Get(node,packet.Part)!;
        Assert.Equal(packet.Body,received);
        Assert.Equal(row.Id,Assert.Single(FieldArchive.Verify(received,node)));
        Assert.Empty(queue.Parts());
    }

    [Theory]
    [InlineData("053")]
    [InlineData("6")]
    [InlineData("0")]
    [InlineData("31/65536")]
    [InlineData("10/-1")]
    [InlineData("vEthernet/53")]
    [InlineData("2/53/53")]
    [InlineData("1/53 ")]
    [InlineData("2/53\\n")]
    public void InterfaceTypeRejectsFreeTextAliasesAndOutOfRangeValues(string malformed)
    {
        var row=Row(0);
        row.Evidence!["if_1"]=malformed;
        Assert.Throws<InvalidDataException>(()=>FieldArchive.Validate(JsonSerializer.SerializeToUtf8Bytes(row,Json.Options),node));
    }

    [Fact]
    public void NoUnknownFieldsCrossNodeOrSimulations()
    {
        var row=Row(1);
        byte[] Raw(Observation r)=>JsonSerializer.SerializeToUtf8Bytes(r,Json.Options);
        Assert.Throws<InvalidDataException>(()=>FieldArchive.Validate(Raw(row),Guid.NewGuid()));
        Assert.Throws<InvalidDataException>(()=>FieldArchive.Validate(Raw(row with { Code="synthetic_sample" }),node));
        Assert.Throws<InvalidDataException>(()=>FieldArchive.Validate(Raw(row with { Profile=new("personal","default",row.Profile.Configuration) }),node));
        row.Evidence!["comment"]="fixture";
        Assert.Throws<InvalidDataException>(()=>FieldArchive.Validate(Raw(row),node));
    }

    [Fact]
    public void DeclarativeConfigOnlyAndNoReplay()
    {
        var policy=new Policy(1,1,start,180,15,3,5000000,12,null,null,null,null);
        policy.CheckNext(null,start);
        (policy with { IssuedUtc=start.AddSeconds(30) }).CheckNext(null,start);
        Assert.Throws<InvalidDataException>(()=>(policy with { IssuedUtc=start.AddMinutes(2).AddTicks(1) }).CheckNext(null,start));
        policy.CheckNext(policy,start);
        Assert.Throws<InvalidDataException>(()=>(policy with { Version=0 }).CheckNext(policy,start));
        Assert.Throws<InvalidDataException>(()=>(policy with { Parallelism=2 }).CheckNext(policy,start));
        Assert.Throws<InvalidDataException>(()=>(policy with { IntervalSeconds=15 }).Validate(start));
        Assert.Throws<InvalidDataException>(()=>(policy with { Dns="other.invalid" }).Bind(new()));
        string json=JsonSerializer.Serialize(policy,Wire.Options);
        Assert.Throws<JsonException>(()=>Wire.Decode<Policy>(Encoding.UTF8.GetBytes(json.Insert(1,"\"run\":true,"))));
        Assert.Equal(180,policy.Bind(new()).ControlIntervalSeconds);
    }

    sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void ConfigKeepsLastGoodStateOnRejectionAndRollbackNeedsNewVersion()
    {
        var file=new PolicyFile(Home,node);
        var local=new Settings();
        var first=new Policy(1,1,start,180,15,3,5000000,12,null,null,null,null);
        Assert.Equal(ApplyResult.Applied,file.Apply(first,local,start));
        Assert.Equal(ApplyResult.Unchanged,file.Apply(first,local,start));
        Assert.Equal(ApplyResult.Rejected,file.Apply(first with { TimeoutSeconds=25 },local,start));
        Assert.Equal(ApplyResult.Rejected,file.Apply(first with { Version=2, Dns="other.invalid" },local,start));
        Assert.Equal(15,file.Effective(local).TimeoutSeconds);
        Assert.Equal(ApplyResult.Applied,file.Apply(first with { Version=2,TimeoutSeconds=25 },local,start));
        Assert.Equal(25,new PolicyFile(Home,node).Effective(local).TimeoutSeconds);
        Assert.Equal(first,Checkpoint.Current<AppliedPolicy>(Home.PathFor("applied-policy")+".previous")!.Policy);
        Assert.Equal(ApplyResult.Rejected,file.Apply(first,local,start));
        Assert.Equal(ApplyResult.Applied,file.Apply(first with { Version=3 },local,start));
        Assert.Equal(15,file.Effective(local).TimeoutSeconds);
    }

    [Fact]
    public async Task TwoObserversOnLocalTls()
    {
        using var key = RSA.Create(2048);
        var request=new CertificateRequest("CN=localhost",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var names=new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") },false));
        using var ephemeral=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddMinutes(10));
        // Schannel needs a key container for a server handshake. No certificate-store import.
        byte[] pfx=ephemeral.Export(X509ContentType.Pfx);
        using var cert=X509CertificateLoader.LoadPkcs12(pfx,null,X509KeyStorageFlags.UserKeySet);
        CryptographicOperations.ZeroMemory(pfx);
        var builder=WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k=>k.Listen(IPAddress.Loopback,0,options=>options.UseHttps(cert)));
        await using var app=builder.Build();
        using var store=new Store(Hub);
        var time=new Clock(DateTimeOffset.UtcNow);
        string a=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        string b=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var sourceA=new SshSource(1,"vad",1,1);
        var sourceB=new SshSource(2,"control",1,2);
        using var inbox=new ResponderInbox(Path.Combine(folder,"responders"),[
            new(sourceA,FieldArchive.Digest(Encoding.ASCII.GetBytes(a))),
            new(sourceB,FieldArchive.Digest(Encoding.ASCII.GetBytes(b)))]);
        Endpoint.Configure(app,store,time,inbox);
        await app.StartAsync();
        var url=new Uri(Assert.Single(app.Urls));
        string Provision(string name)
        {
            string value=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            File.WriteAllText(Path.Combine(Hub,name+".sha256"),FieldArchive.Digest(Encoding.ASCII.GetBytes(value)));
            return value;
        }
        var binding=Path.Combine(folder,$"{url.Host}-{url.Port}.cer");
        SocketsHttpHandler Handler() => LanTls.Handler(url,folder);
        using (var ordinary=Handler()) Assert.Null(ordinary.SslOptions.RemoteCertificateValidationCallback);
        File.WriteAllBytes(binding,[1,2,3]);
        Assert.ThrowsAny<CryptographicException>(()=>Handler());
        using (var expired=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2),DateTimeOffset.UtcNow.AddDays(-1)))
        {
            File.WriteAllBytes(binding,expired.RawData);
            Assert.Throws<InvalidDataException>(()=>Handler());
        }
        using (var impostor=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-2),DateTimeOffset.UtcNow.AddMinutes(5)))
        {
            File.WriteAllBytes(binding,impostor.RawData);
            Assert.False(LanTls.Server(url,cert,folder));
            using var rejected=new HttpClient(Handler());
            await Assert.ThrowsAsync<HttpRequestException>(()=>rejected.GetAsync(url));
        }
        File.WriteAllBytes(binding,cert.RawData);
        Assert.True(LanTls.Server(url,cert,folder));
        File.WriteAllBytes(Path.Combine(folder,"192.168.240.2-49123.cer"),cert.RawData);
        Assert.Throws<InvalidDataException>(()=>LanTls.Handler(new Uri("https://192.168.240.2:49123/"),folder));
        Guid other=Guid.NewGuid();
        string one=Provision(node.ToString("N")),two=Provision(other.ToString("N")),central=Provision("centre"),editor=Provision("publisher");
        using(var reports=new HttpClient(Handler()){BaseAddress=url})
        {
            var report=new SshReport(Guid.NewGuid(),null,new SshCoverage(1,"vad",1,Guid.NewGuid(),1,
                start,start.AddMinutes(1),true,0,0,0,0,false));
            async Task<HttpResponseMessage> Send(string token,SshReport payload)
            {
                reports.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",token);
                using var body=new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(payload,Wire.Options));
                body.Headers.ContentType=new("application/json");
                return await reports.PostAsync("c6/v1/ssh-evidence",body);
            }
            foreach(var value in new[]{one,two,central,editor})
            {
                using var denied=await Send(value,report);
                Assert.Equal(HttpStatusCode.Unauthorized,denied.StatusCode);
            }
            using var mismatch=await Send(b,report);
            Assert.Equal(HttpStatusCode.Forbidden,mismatch.StatusCode);
            var reportB=report with { Coverage=report.Coverage! with { Source=2,Role="control" } };
            using var fromB=await Send(b,reportB);
            Assert.Equal(reportB.Verify(sourceB),Wire.Decode<SshAck>(await fromB.Content.ReadAsByteArrayAsync()));
            async ValueTask<Stream> Loopback(CancellationToken token)
            {
                var socket=new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream,System.Net.Sockets.ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(IPAddress.Loopback,url.Port,token);
                    return new System.Net.Sockets.NetworkStream(socket,true);
                }
                catch { socket.Dispose(); throw; }
            }
            var eventId=Guid.NewGuid();
            var evidence=new SshReport(eventId,new SshServerEvent(eventId,1,"vad",1,1,start,1,
                [new("accepted",1)],"accepted","eof",null),null);
            using var sourceSender=new SshReportSender(url,folder,Loopback,sourceA,()=>a);
            Assert.Equal(evidence.Verify(sourceA),await sourceSender.Send(evidence,default));
            Assert.Equal(evidence.Verify(sourceA),await sourceSender.Send(evidence,default));
            for(int retry=0;retry<2;retry++)
            {
                using var committed=await Send(a,report);
                Assert.Equal(HttpStatusCode.OK,committed.StatusCode);
                Assert.Equal(report.Verify(sourceA),Wire.Decode<SshAck>(await committed.Content.ReadAsByteArrayAsync()));
            }
            using var noAdmin=await reports.GetAsync("v1/centre");
            Assert.Equal(HttpStatusCode.Unauthorized,noAdmin.StatusCode);
            using var conflict=await Send(a,report with { Coverage=report.Coverage! with {Missing=1} });
            Assert.Equal(HttpStatusCode.Conflict,conflict.StatusCode);
            using var held=await Send(a,report);
            Assert.Equal(HttpStatusCode.Conflict,held.StatusCode);
        }
        bool enabled=true;
        using var sender=new Exchange(url,node,()=>enabled,()=>one,Handler());
        using var peer=new Exchange(url,other,()=>true,()=>two,Handler());
        using var publisher=new HttpClient(Handler()){BaseAddress=url};
        var msg=new Heartbeat(node,Guid.NewGuid(),DateTimeOffset.UtcNow,null,0,null,"observing");
        Assert.Null((await sender.Beat(msg,default)).Centre);
        Assert.Null((await peer.Beat(msg with { Node=other,Beat=Guid.NewGuid() },default)).Centre);
        var queue=await Queue();
        var packet=queue.Read(Assert.Single(queue.Parts()));
        var ack=await sender.Push(packet,default);
        Assert.Equal(ack,await sender.Push(packet,default));
        Assert.Null(store.Find(node)!.Centre);
        publisher.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",two);
        Assert.Equal(HttpStatusCode.Unauthorized,(await publisher.GetAsync("v1/centre")).StatusCode);
        publisher.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",central);
        var states=Wire.Decode<Station[]>(await publisher.GetByteArrayAsync("v1/centre"));
        Assert.Equal(2,states.Length);
        Assert.Equal(packet.Body,await publisher.GetByteArrayAsync($"v1/centre/{node}/archives/{packet.Part}"));
        string hdd=Path.Combine(folder,"archive");
        using var centre=new Centre(hdd,url,()=>central,Handler());
        Assert.Equal(2,(await centre.Read(true,default)).Length);
        Assert.Equal(1,await centre.Pull(node,default));
        Assert.Equal(0,await centre.Pull(node,default));
        Assert.Equal(packet.Body,File.ReadAllBytes(Path.Combine(hdd,node.ToString("N"),packet.Part+".gz")));
        var config=new Policy(1,1,start,180,15,3,5000000,12,null,null,null,null);
        var noEdit=await Assert.ThrowsAsync<HttpRequestException>(()=>centre.Publish(node,config,()=>central,default));
        Assert.Equal(HttpStatusCode.Unauthorized,noEdit.StatusCode);
        await centre.Publish(node,config,()=>editor,default);
        sender.BuildStatus=sent=>new UpdateStatus("0.1.16","NodeA","0.1.18",sent,"verified");
        var reply=await sender.Beat(msg with { Beat=Guid.NewGuid(),SentUtc=DateTimeOffset.UtcNow },default);
        Assert.Equal(msg.Beat,reply.Centre?.Beat);
        Assert.Equal(msg.Beat,reply.Request);
        Assert.Equal(config,reply.Config);
        // Use the real NodeA command entry points without an interactive credential or a second archive.
        var lines=new List<string>();
        var draft=Path.Combine(folder,"edit.json");
        var otherId=other.ToString();
        Task<int> Admin(params string[] args)=>Operator.Execute(args,
            role=>role switch { "centre"=>central,"publisher"=>editor,_=>throw new InvalidOperationException() },Handler(),lines.Add);
        var before=store.Find(other)!;
        Assert.Equal(0,await Admin("status",url.AbsoluteUri));
        Assert.Equal(2,lines.Count);
        Assert.Single(lines,l=>l.Contains("Версия программы по маяку 0.1.16 · группа NodeA · цель 0.1.18") &&
            l.Contains("установка не подтверждена"));
        Assert.Single(lines,l=>l.Contains("Версия программы по маяку неизвестна"));
        Assert.Equal(2,(await centre.Inspect(default)).Length);
        Assert.Equal(before,store.Find(other));
        Assert.Contains("текущее состояние неизвестно",Operator.Describe(before,before.ReceivedUtc.AddDays(31)));
        Assert.Equal(0,await Admin("draft",url.AbsoluteUri,otherId,draft));
        var pending=Operator.ReadDraft(draft,DateTimeOffset.UtcNow);
        Assert.Equal(1,pending.Version);
        Assert.Null(store.Find(other)!.Config);
        Assert.Equal(0,await Admin("publish",url.AbsoluteUri,otherId,draft));
        Assert.Equal(pending,store.Find(other)!.Config);
        Assert.Contains("нет подтверждения",Operator.Describe(store.Find(other)!,time.Now));
        Assert.Equal(0,await Admin("request",url.AbsoluteUri,otherId));
        Assert.Equal(before.Last.Beat,store.Find(other)!.Request);
        var after=await peer.Beat(new Heartbeat(other,Guid.NewGuid(),DateTimeOffset.UtcNow,null,1,
            DateTimeOffset.UtcNow,"observing"),default);
        Assert.Equal(pending,after.Config);
        Assert.Contains("применение подтверждено",Operator.Describe(store.Find(other)!,time.Now));
        var edit2=Path.Combine(folder,"next.json");
        Assert.Equal(0,await Admin("draft",url.AbsoluteUri,otherId,edit2));
        Assert.Equal(2,Operator.ReadDraft(edit2,DateTimeOffset.UtcNow).Version);
        Assert.DoesNotContain(lines,s=>s.Contains(central) || s.Contains(editor) || s.Contains(two));
        Assert.Equal(config,store.Find(node)!.Config);
        // A scheduled heartbeat and seal use the same persistent state after restart.
        time.Now=DateTimeOffset.UtcNow;
        var cycle=new DeliveryCycle(Home,node,start,start,sender,time);
        var (due,transmitted)=await cycle.Tick(start,default);
        Assert.True(transmitted);
        Assert.Equal(time.Now.AddSeconds(300),due);
        var sent=store.Find(node)!.Last;
        Assert.NotEqual(reply.Beat,sent.Beat);
        Assert.Equal(config,Checkpoint.Current<Proposal>(Home.PathFor("proposal"))!.Config);
        var journal=new Journal(Home.JournalPath,5000000);
        await journal.AppendAsync(Row(11));
        await DeliveryCycle.SealAtBoundary(Home,node,journal,time.Now,default);
        await cycle.Drain(default);
        Assert.Equal(2,store.List(node).Length);
        Assert.Equal(1,await centre.Pull(node,default));
        await centre.Read(false,default);
        cycle=new DeliveryCycle(Home,node,start,start,sender,time);
        time.Now=time.Now.AddSeconds(299);
        Assert.Equal((due,false),await cycle.Tick(start,default));
        time.Now=due.AddTicks(-1);
        Assert.Equal((due,false),await cycle.Tick(start,default));
        Assert.Equal(sent.Beat,store.Find(node)!.Last.Beat);
        time.Now=due;
        Assert.Equal((due.AddSeconds(300),true),await cycle.Tick(start,default));
        Assert.NotEqual(sent.Beat,store.Find(node)!.Last.Beat);
        Assert.NotNull(new ContactClock(Home,node,start).Load().ConfirmedUtc);
        enabled=false;
        await Assert.ThrowsAsync<InvalidOperationException>(()=>sender.Push(packet,default));
        File.Delete(Path.Combine(Hub,other.ToString("N")+".sha256"));
        var refused=await Assert.ThrowsAsync<HttpRequestException>(()=>peer.Beat(msg with { Node=other },default));
        Assert.Equal(HttpStatusCode.Unauthorized,refused.StatusCode);
        await app.StopAsync();
    }
}
