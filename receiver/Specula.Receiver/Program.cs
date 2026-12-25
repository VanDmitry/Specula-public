using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Specula;
using Specula.Delivery;
using Specula.Receiver;

if (args.Length>1) return await Operator.Run(args);

// The only executable deployment is the co-located LAN centre. No default
// public listener, no HTTP fallback, no filesystem paths in the network API.
if (args.Length != 1 || !Path.IsPathFullyQualified(args[0])) return 2;
var site = Wire.Decode<Site>(File.ReadAllBytes(args[0]));
var address = System.Net.IPAddress.Parse(site.Address);
if (!site.Valid(address)) return 2;
using var certificates = new System.Security.Cryptography.X509Certificates.X509Store(
    System.Security.Cryptography.X509Certificates.StoreName.My,
    System.Security.Cryptography.X509Certificates.StoreLocation.CurrentUser);
certificates.Open(System.Security.Cryptography.X509Certificates.OpenFlags.ReadOnly);
using var certificate = certificates.Certificates.Single(c => c.HasPrivateKey &&
    c.GetCertHashString(HashAlgorithmName.SHA256) == site.CertificateSha256);
if (!LanTls.Server(new Uri($"https://{site.Address}:{site.Port}/"),certificate)) return 2;
var builder = WebApplication.CreateSlimBuilder();
builder.Configuration.Sources.Clear();
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(k =>
{
    k.Limits.MaxRequestBodySize = FieldArchive.MaxWire;
    k.Listen(address,site.Port,options=>options.UseHttps(certificate));
});
var app = builder.Build();
app.Use(async (context,next) =>
{
    if (context.Connection.LocalIpAddress?.Equals(address) != true ||
        context.Connection.RemoteIpAddress is not { } client ||
        client.ToString()!=site.Address && !site.Clients.Contains(client.ToString(),StringComparer.Ordinal))
    { context.Response.StatusCode=403; return; }
    await next(context);
});
using var store = new Store(Path.Combine(site.Root,"Data","Observations"),
    Path.Combine(site.Root,"Data","Metadata"),site.AccessDirectory,true);
var alerts=store.WatchContact(app.Lifetime.ApplicationStopping);
using var responders=ResponderInbox.Open(site.AccessDirectory,Path.Combine(site.Root,"Data","Responders"));
Specula.Receiver.Endpoint.Configure(app, store,responders:responders);
await app.RunAsync();
await alerts;
return 0;

namespace Specula.Receiver
{
    public sealed record Site(string Root,string Address,int Port,string[] Clients,string CertificateSha256,string AccessDirectory)
    {
        public bool Valid(System.Net.IPAddress address)
        {
            static bool Private(System.Net.IPAddress ip) => ip.GetAddressBytes() is
                [10,_,_,_] or [172,>=16 and <=31,_,_] or [192,168,_,_];
            return address.ToString()==Address && Private(address) && Port is > 0 and <= 65535 &&
                Clients.Length>0 && Clients.All(s=>System.Net.IPAddress.TryParse(s,out var ip) && Private(ip) && s==ip.ToString()) &&
                CertificateSha256.Length==64 && CertificateSha256.All(char.IsAsciiHexDigit) &&
                Path.IsPathFullyQualified(Root) && Path.IsPathFullyQualified(AccessDirectory) &&
                !Root.StartsWith(@"\\") && !AccessDirectory.StartsWith(@"\\") &&
                Directory.Exists(Root) && Directory.Exists(AccessDirectory) &&
                !Path.GetFullPath(AccessDirectory).StartsWith(Path.GetFullPath(Root),StringComparison.OrdinalIgnoreCase);
        }
    }

    // One instance, one directory on a local volume. Never store raw tokens on this host.
    public sealed partial class Store : IDisposable
    {
        internal ProfileCentre? Profiles { get; init; }
        internal ProfileSchedule? Schedule { get; init; }
        internal ReleaseFeed? Releases { get; init; }
        internal RelayMonitor? Routes { get; init; }
        readonly string root, metadata, access;
        readonly bool central;
        readonly FileStream lease;
        readonly Lock write = new();
        string Folder(Guid node) => Path.Combine(root, node.ToString("N"));
        string Index(Guid node) => Path.Combine(metadata, node.ToString("N"), "station.json");
        string Blob(Guid node, string id) => Path.Combine(Folder(node), id + ".gz");

        // Stop advertising the extension before draining old observers. Decoding
        // stays enabled so the last mixed segments can still be acknowledged.
        internal bool AdvertiseTimeoutPhase()=>Advertise("timeout-phase.enabled");
        internal bool AdvertiseAwgTiming()=>Advertise("awg-time.enabled");
        private bool Advertise(string marker)
        {
            if (!central) return false;
            var file=Path.Combine(access,marker);
            try
            {
                if (!File.Exists(file) || File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
                    return false;
                using var input=File.Open(file,FileMode.Open,FileAccess.Read,FileShare.Read);
                return input.Length==1 && input.ReadByte()=='1';
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }

        public Store(string directory, string? indexPath=null, string? accessPath=null, bool isCentre=false)
        {
            root = Path.GetFullPath(directory);
            metadata=Path.GetFullPath(indexPath??root);
            access=Path.GetFullPath(accessPath??root);
            central=isCentre;
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(metadata);
            lease = File.Open(Path.Combine(root,"receiver.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        public void Dispose() => lease.Dispose();

        public bool Authorized(Guid? node, string header, bool publishing=false)
        {
            if (!publishing && node is Guid id && Profiles?.AuthorizeDelivery(id,header) is bool result) return result;
            if (node == Guid.Empty || header.Length != 71 || !header.StartsWith("Bearer ", StringComparison.Ordinal)
                || !header[7..].All(char.IsAsciiHexDigit)) return false;
            string file = Path.Combine(access, (node?.ToString("N") ?? (publishing ? "publisher" : "centre")) + ".sha256");
            if (!File.Exists(file)) return false;
            string hash = File.ReadAllText(file).Trim();
            if (hash.Length != 64 || !hash.All(char.IsAsciiHexDigit)) return false;
            return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(hash),
                SHA256.HashData(Encoding.ASCII.GetBytes(header[7..])));
        }

        public Station? Find(Guid node)
        {
            if (!File.Exists(Index(node))) return null;
            return Wire.Decode<Station>(File.ReadAllBytes(Index(node)));
        }
        string FaultPath(Guid node)=>Path.Combine(metadata,node.ToString("N"),"policy-fault.json");

        internal StationFault? Fault(Station station)
        {
            var beat=station.Last;
            var saved=Checkpoint.Current<StationFault>(FaultPath(beat.Node));
            return saved?.Node==beat.Node && saved.Beat==beat.Beat && saved.Fault?.Matches(station.Config)==true
                ? saved:null;
        }

        internal void SaveFault(Heartbeat beat,PolicyFault fault)
        {
            lock(write)
            {
                if (Find(beat.Node) is not { } station || station.Last!=beat || !fault.Matches(station.Config)) return;
                var entry=new StationFault(beat.Node,beat.Beat,fault);
                if (Fault(station) is { } prior)
                {
                    if (prior!=entry) throw new InvalidDataException();
                    return;
                }
                Checkpoint.Replace(FaultPath(beat.Node),JsonSerializer.SerializeToUtf8Bytes(entry,Wire.Options));
            }
        }

        public Station[] Stations() => Directory.EnumerateDirectories(metadata).Select(Path.GetFileName)
            .Where(s => Guid.TryParseExact(s, "N", out _)).Select(s => Find(Guid.Parse(s!))).OfType<Station>().ToArray();

        void Save(Station station) => Checkpoint.Replace(Index(station.Last.Node),JsonSerializer.SerializeToUtf8Bytes(station,Wire.Options));

        // Optional telemetry cannot change the legacy station record. A
        // missing write, restart or later legacy beat leaves status unknown.
        sealed record BuildStamp(Guid Node,Guid Beat,DateTimeOffset SentUtc,UpdateStatus Report);
        string BuildPath(Guid node)=>Path.Combine(Path.GetDirectoryName(Index(node))!,"build.json");
        void RecordBuild(Heartbeat beat,UpdateStatus? report)
        {
            if(report==null || !report.Valid(beat.SentUtc)) return;
            try
            {
                var stamp=new BuildStamp(beat.Node,beat.Beat,beat.SentUtc,report);
                Checkpoint.Replace(BuildPath(beat.Node),JsonSerializer.SerializeToUtf8Bytes(stamp,Wire.Options));
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException) {}
        }

        internal StationStatus Status(Station station)
        {
            var beat=station.Last;
            try
            {
                var path=BuildPath(beat.Node);
                if(File.Exists(path) && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                {
                    using var file=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
                    if(file.Length is >0 and <=2048)
                    {
                        byte[] bytes=new byte[file.Length];
                        file.ReadExactly(bytes);
                        var entry=Wire.Decode<BuildStamp>(bytes);
                        if(entry.Node==beat.Node && entry.Beat==beat.Beat && entry.SentUtc==beat.SentUtc &&
                            entry.Report?.Valid(beat.SentUtc)==true) return new(station,entry.Report);
                    }
                }
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException) {}
            return new(station,null);
        }

        public HeartbeatReply Receive(Heartbeat beat, DateTimeOffset now)=>Receive(beat,now,null);
        internal HeartbeatReply Receive(Heartbeat beat, DateTimeOffset now,UpdateStatus? report,PolicyFault? fault=null)
        {
            // In-process exchanges do not pass through the HTTP header adapter.
            // Keep transport metadata out of the stored identity and replay comparison.
            if (beat.Fault is { } attached)
            {
                if (fault!=null && fault!=attached) throw new InvalidDataException();
                fault=attached;
                beat=beat with { Fault=null };
            }
            if (fault is { Valid:false }) throw new InvalidDataException();
            if (beat.Node == Guid.Empty || beat.Beat == Guid.Empty || beat.SentUtc.Offset != TimeSpan.Zero ||
                beat.SentUtc <= DateTimeOffset.UnixEpoch || beat.SentUtc - now > ContactState.ClockTolerance ||
                beat.State is not ("observing" or "expired" or "restored") || beat.AppliedVersion < 0 ||
                (beat.AppliedVersion == 0) != (beat.AppliedUtc == null)) throw new InvalidDataException();
            lock (write)
            {
                var old = Find(beat.Node);
                if (old != null && (old.Last.SentUtc > beat.SentUtc || old.Last.Beat == beat.Beat && old.Last != beat))
                    throw new InvalidDataException();
                // A retry can recover a lost ACK, but must not move the last-contact time.
                if (old?.Last == beat && (!central || old.Centre?.Beat == beat.Beat))
                {
                    if (fault!=null) SaveFault(beat,fault);
                    return new(beat.Beat,old.Centre,old.Request,old.Config);
                }
                if (old != null && old.Last != beat && old.Last.SentUtc == beat.SentUtc) throw new InvalidDataException();
                var station = old?.Last == beat ? old : new Station(beat, now, old?.Centre, old?.Request, old?.Config, old?.LastArchiveUtc);
                Directory.CreateDirectory(Folder(beat.Node));
                if (old==null || old.Last!=beat && (old.Last.State!=beat.State ||
                    old.Last.AppliedVersion!=beat.AppliedVersion || now-old.ReceivedUtc>TimeSpan.FromDays(7)))
                    Note(beat.Node,$"beat-{beat.Beat:N}",new {code=old==null?"joined":"heartbeat_change",
                        utc=now,beat.State,beat.AppliedVersion,beat.AppliedUtc,previousUtc=old?.ReceivedUtc});
                // Store the diagnostic before making the new heartbeat eligible for renewal.
                if (fault?.Matches(station.Config)==true)
                    Checkpoint.Replace(FaultPath(beat.Node),JsonSerializer.SerializeToUtf8Bytes(
                        new StationFault(beat.Node,beat.Beat,fault),Wire.Options));
                Save(station);
                if(old?.Last!=beat) RecordBuild(beat,report);
                if (central && station.Centre?.Beat!=beat.Beat)
                {
                    // This very host is the centre. Re-read the committed station before
                    // confirming it. A relay or an archive PUT cannot take this path.
                    var committed=Find(beat.Node);
                    if (committed?.Last != beat) throw new InvalidDataException();
                    station=committed with { Centre = new(beat.Node,beat.Beat,now) };
                    Save(station);
                }
                return new(beat.Beat, station.Centre, station.Request, station.Config);
            }
        }

        // Durable transition events. No polling of participants and no inference about
        // their local process from the absence of a heartbeat.
        bool Note(Guid node, string eventId, object fact)
        {
            var path=Path.Combine(metadata,node.ToString("N"),"events",eventId+".json");
            if (File.Exists(path)) return false;
            Checkpoint.Replace(path,JsonSerializer.SerializeToUtf8Bytes(fact,Wire.Options));
            return true;
        }

        internal void CheckContact(DateTimeOffset now, Action<string> alert)
        {
            lock(write)
            {
                foreach(var s in Stations())
                {
                    var age=now-s.ReceivedUtc;
                    var days=age>TimeSpan.FromDays(30)?30:age>TimeSpan.FromDays(7)?7:0;
                    if(days==0) continue;
                    if(Note(s.Last.Node,$"missing-{days}-{s.Last.Beat:N}",new { code="unreachable",days,utc=now,s.ReceivedUtc }))
                        alert(Operator.Describe(s,now));
                }
            }
        }

        internal IReadOnlyDictionary<Assignment,Renewal>? MaintainProfiles(CancellationToken ct)
        {
            if (!central || Schedule is not { } schedule || ct.IsCancellationRequested) return null;
            var rules=schedule.Snapshot();
            if (ct.IsCancellationRequested) return null;
            return ProfileMaintenance.Run(this,schedule.Clock,schedule.Preparation,rules);
        }

        internal async Task WatchContact(CancellationToken ct)
        {
            using var timer=new PeriodicTimer(DeliveryCycle.Cadence);
            try
            {
                do
                {
                    try { CheckContact(DateTimeOffset.UtcNow,Console.Error.WriteLine); }
                    catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
                    { Console.Error.WriteLine("SPECULA · проверьте состояние индекса центра."); }
                    // The station write lock must be released before consulting the issuer.
                    try
                    {
                        if (MaintainProfiles(ct)?.Values.Any(v=>v is Renewal.Unknown or Renewal.Review)==true)
                            Console.Error.WriteLine("SPECULA · требуется сверка назначений.");
                    }
                    catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException or
                        InvalidDataException or HttpRequestException or TimeoutException or InvalidOperationException)
                    { Console.Error.WriteLine("SPECULA · обслуживание назначений не подтверждено."); }
                } while(await timer.WaitForNextTickAsync(ct));
            }
            catch(OperationCanceledException) when(ct.IsCancellationRequested) { }
        }

        public Station Update(Guid node, Func<Station,Station> update)
        {
            lock (write)
            {
                var station = update(Find(node) ?? throw new InvalidDataException());
                Save(station);
                return station;
            }
        }
        public void Confirm(Guid node, ReadBeat read, DateTimeOffset now) => Update(node, s =>
        {
            if (read.Beat != s.Last.Beat || now < s.ReceivedUtc) throw new InvalidDataException();
            // The same old heartbeat can never refresh an offline node's clock.
            return s with { Centre = s.Centre?.Beat == read.Beat ? s.Centre : new(node,read.Beat,now),
                Request = read.RequestArchive ? read.Beat : s.Request };
        });
        public void Publish(Guid node, Policy policy, DateTimeOffset now) =>
            Update(node, s =>
            {
                policy.CheckNext(s.Config,now);
                if (policy!=s.Config)
                {
                    var key="config-"+policy.Version.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if(!Note(node,key,new {code="published",utc=now,policy}))
                    {
                        using var previous=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(metadata,node.ToString("N"),"events",key+".json")));
                        if(previous.RootElement.GetProperty("policy").Deserialize<Policy>(Wire.Options)!=policy)
                            throw new InvalidDataException();
                    }
                }
                return s with { Config = policy };
            });

        public static bool ValidId(string id) => id.Length == 64 && id.All(char.IsAsciiHexDigit) && id == id.ToUpperInvariant();
        public StorageReceipt? Put(Guid node, string id, byte[] bytes, string sha, DateTimeOffset now)
        {
            if (!ValidId(id) || sha != FieldArchive.Digest(bytes)) throw new InvalidDataException();
            lock (write)
            {
                _ = Find(node) ?? throw new InvalidDataException();
                archiveRevision++;
                string path = Blob(node,id);
                if (File.Exists(path + ".hold")) return null;
                var receipt = new StorageReceipt(node,id,sha);
                HashSet<SshRoundKey>? rounds=ReviewLedger==null?null:[];
                bool present=File.Exists(path),recorded=File.Exists(path+".ack");
                if (!present)
                {
                    if (recorded && Wire.Decode<StorageReceipt>(File.ReadAllBytes(path+".ack"))!=receipt)
                        throw new InvalidDataException();
                    ReviewLedger?.CheckRestore(receipt);
                }
                if (present)
                {
                    if (FieldArchive.Digest(File.ReadAllBytes(path)) != sha)
                    {
                        Checkpoint.Replace(path + ".hold", Encoding.ASCII.GetBytes(sha));
                        return null;
                    }
                }
                else
                {
                    FieldArchive.Verify(bytes,node,null,rounds);
                    if (new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace < Journal.WriteReserve + bytes.Length)
                        throw new IOException("Storage unavailable.");
                    Checkpoint.Replace(path,bytes);
                }
                if (recorded && Wire.Decode<StorageReceipt>(File.ReadAllBytes(path+".ack")) != receipt)
                    throw new InvalidDataException();
                if (present && rounds!=null) FieldArchive.Verify(bytes,node,null,rounds);
                ReviewLedger?.ConfirmPart(receipt,rounds,restored:!present || !recorded);
                if (!recorded)
                    Checkpoint.Replace(path+".ack",JsonSerializer.SerializeToUtf8Bytes(receipt,Wire.Options));
                Update(node, s => s with { LastArchiveUtc = now });
                return new(node,id,sha);
            }
        }
        public StorageReceipt[] List(Guid node) => Directory.GetFiles(Folder(node), "*.gz.ack")
            .Where(f => !File.Exists(f[..^4]+".hold") && File.Exists(f[..^4]))
            .Select(f=>Wire.Decode<StorageReceipt>(File.ReadAllBytes(f))).ToArray();
        public byte[]? Get(Guid node, string id)
        {
            if (!ValidId(id)) throw new InvalidDataException();
            string path = Blob(node,id);
            return File.Exists(path) && !File.Exists(path + ".hold") ? File.ReadAllBytes(path) : null;
        }
    }

    public static class Endpoint
    {
        internal static async Task<byte[]> Body(HttpRequest request, int limit)
        {
            if (request.ContentLength is not long length)
            {
                var bounded = new byte[limit+1];
                int n = await request.Body.ReadAtLeastAsync(bounded,bounded.Length,false,request.HttpContext.RequestAborted);
                if (n == 0 || n > limit) throw new InvalidDataException();
                return bounded[..n];
            }
            if (length <= 0 || length > limit) throw new InvalidDataException();
            byte[] data = new byte[length];
            await request.Body.ReadExactlyAsync(data, request.HttpContext.RequestAborted);
            return data;
        }

        internal static void ConfigureRelay(WebApplication app,Store store,TimeProvider? time=null,SshInbox? evidence=null)
        {
            var monitor=store.Routes??throw new InvalidOperationException();
            app.Use(async (context,next)=>
            {
                if (context.Connection.LocalIpAddress is not { } address ||
                    !System.Net.IPAddress.IsLoopback(address) || monitor.Via(context)==null)
                { context.Response.StatusCode=403; return; }
                await next(context);
            });
            ProfileEndpoint.ConfigurePath(app);
            evidence?.Configure(app);
            ConfigureDelivery(app,store,time,null,true);
        }

        public static void Configure(WebApplication app, Store store, TimeProvider? time=null,ResponderInbox? responders=null)
            => ConfigureDelivery(app,store,time,responders,false);

        static void ConfigureDelivery(WebApplication app, Store store,TimeProvider? time,ResponderInbox? responders,bool relayOnly)
        {
            var clock=time ?? TimeProvider.System;
            app.UseRouting();
            app.Use(async (context,next) =>
            {
                try
                {
                    if (!context.Request.IsHttps) { context.Response.StatusCode=400; return; }
                    context.Response.Headers.CacheControl = "no-store";
                    var token = context.Request.Headers.Authorization.ToString();
                    if (context.Request.Path=="/c6/v1/ssh-evidence" && HttpMethods.IsPost(context.Request.Method))
                    {
                        var source=responders?.Authenticate(token);
                        if(source==null){context.Response.StatusCode=401;return;}
                        context.Items[typeof(SshSource)]=source;
                        await next(context);
                        return;
                    }
                    bool control=context.Request.Path.StartsWithSegments("/v1/centre");
                    if (control && (relayOnly || store.Routes?.Via(context)!=null))
                    { context.Response.StatusCode=403; return; }
                    Guid? actor = control ? null :
                        Guid.TryParse(context.Request.RouteValues["node"]?.ToString(), out var id) ? id : Guid.Empty;
                    bool publishing = actor == null && HttpMethods.IsPut(context.Request.Method);
                    if (!store.Authorized(actor,token,publishing)) { context.Response.StatusCode=401; return; }
                    await next(context);
                }
                catch (Exception ex) when (ex is InvalidDataException or JsonException or ArgumentException)
                { context.Response.StatusCode=422; }
                catch (UnauthorizedAccessException) { context.Response.StatusCode=403; }
                catch (IOException) { context.Response.StatusCode=503; }
            });
            if(responders!=null) app.MapPost("/c6/v1/ssh-evidence",async (HttpRequest r)=>
            {
                if (!r.HasJsonContentType()) return Results.StatusCode(415);
                if(r.HttpContext.Items[typeof(SshSource)] is not SshSource source) return Results.Unauthorized();
                var ack=responders.Receive(source,await Body(r,16384));
                return ack==null ? Results.Conflict() : Results.Json(ack,Wire.Options);
            });
            store.Releases?.Map(app,store,clock);
            app.MapPost("/v1/{node:guid}/beat", async (Guid node,HttpRequest r) =>
            {
                var beat = Wire.Decode<Heartbeat>(await Body(r,8192));
                if (beat.Node != node) return Results.BadRequest();
                PolicyFault? fault=null;
                if (r.Headers.TryGetValue(PolicyFault.Header,out var raw))
                {
                    if (raw.Count!=1 || raw[0] is not {Length:>0 and <=512} value) return Results.BadRequest();
                    try { fault=Wire.Decode<PolicyFault>(Convert.FromBase64String(value)); }
                    catch (FormatException) { return Results.BadRequest(); }
                    if (!fault.Valid) return Results.BadRequest();
                }
                var build=r.Headers[UpdateStatus.Header];
                var reply=store.Receive(beat,clock.GetUtcNow(),build.Count==1?
                    UpdateStatus.Decode(build[0],beat.SentUtc):null,fault);
                if (reply.Centre?.Beat==beat.Beat)
                {
                    r.HttpContext.Response.Headers[FieldArchive.CapabilityHeader]=FieldArchive.FreshCapability(beat.Beat);
                    r.HttpContext.Response.Headers[FieldArchive.SshHeader]=FieldArchive.SshCapability(beat.Beat);
                    if (store.AdvertiseTimeoutPhase())
                        r.HttpContext.Response.Headers[FieldArchive.PhaseHeader]=FieldArchive.PhaseCapability(beat.Beat);
                    if (store.AdvertiseAwgTiming())
                    {
                        r.HttpContext.Response.Headers[FieldArchive.TimingHeader]=FieldArchive.TimingCapability(beat.Beat);
                        r.HttpContext.Response.Headers[FieldArchive.HandshakeHeader]=FieldArchive.HandshakeCapability(beat.Beat);
                    }
                }
                if (r.Headers["X-Specula-Profiles"]=="1" && store.Profiles?.Notice(node) is long revision)
                    r.HttpContext.Response.Headers["X-Specula-Profiles"]=revision.ToString(System.Globalization.CultureInfo.InvariantCulture);
                store.Routes?.Received(r.HttpContext,node,false);
                return Results.Json(reply,Wire.Options);
            });
            app.MapPut("/v1/{node:guid}/archive/{part}", async (Guid node,string part,HttpRequest r) =>
            {
                var bytes = await Body(r,FieldArchive.MaxWire);
                if (!store.Authorized(node,r.Headers.Authorization.ToString())) return Results.Unauthorized();
                var receipt = store.Put(node,part,bytes,r.Headers["X-Specula-SHA256"].ToString(),clock.GetUtcNow());
                if (receipt!=null) store.Routes?.Received(r.HttpContext,node,true);
                return receipt == null ? Results.Conflict() : Results.Json(receipt,Wire.Options);
            });
            if (relayOnly) return;
            app.MapGet("/v1/centre/policy-faults",()=>Results.Json(
                store.Stations().Select(store.Fault).OfType<StationFault>().ToArray(),Wire.Options));
            app.MapGet("/v1/centre", (HttpRequest request) =>
            {
                var stations=store.Stations();
                if(request.Headers[UpdateStatus.Header]!="1") return Results.Json(stations,Wire.Options);
                request.HttpContext.Response.Headers[UpdateStatus.Header]="1";
                var includeFault=request.Headers[PolicyFault.Header]=="1";
                return Results.Json(stations.Select(s=>includeFault
                    ? store.Status(s) with { Fault=store.Fault(s) }
                    : store.Status(s)).ToArray(),Wire.Options);
            });
            app.MapPost("/v1/centre/{node:guid}/read", async (Guid node,HttpRequest r) =>
            {
                store.Confirm(node,Wire.Decode<ReadBeat>(await Body(r,1024)),clock.GetUtcNow());
                return Results.NoContent();
            });
            app.MapPut("/v1/centre/{node:guid}/config", async (Guid node,HttpRequest r) =>
            {
                store.Publish(node,Wire.Decode<Policy>(await Body(r,8192)),clock.GetUtcNow());
                return Results.NoContent();
            });
            app.MapGet("/v1/centre/{node:guid}/archives", (Guid node) => Results.Json(store.List(node)));
            app.MapGet("/v1/centre/{node:guid}/archives/{part}", (Guid node,string part,HttpResponse response) =>
            {
                byte[]? body = store.Get(node,part);
                if (body == null) return Results.NotFound();
                response.Headers["X-Specula-SHA256"] = FieldArchive.Digest(body);
                return Results.Bytes(body,"application/gzip");
            });
        }
    }
}
