using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Security.Principal;
using Specula;
using Specula.Delivery;

if(args.Length!=0 || !Console.IsInputRedirected || !Console.IsOutputRedirected ||
   !OperatingSystem.IsWindows() || !ParentIsCollector(out var owner))return 2;
try
{
    using var user=WindowsIdentity.GetCurrent();
    if(new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))return 3;
    using var parent=Process.GetProcessById(owner);
    using var lifetime=new CancellationTokenSource(TimeSpan.FromSeconds(16));
    parent.EnableRaisingEvents=true;
    parent.Exited+=(_,_)=>lifetime.Cancel();
    if(parent.HasExited)return 3;
    var home=new RuntimeState(RuntimePaths.Root);
    using var permit=new PhysicalPermit();
    permit.Verify(home,true);
    var text=await SmallBody.ReadAsync(Console.OpenStandardInput(),256,lifetime.Token);
    var request=JsonSerializer.Deserialize<PhysicalPermit.Request>(text);
    if(request is null || request.Round==Guid.Empty || request.Channel is not (Channel.Internet or Channel.Xray))return 4;
    var config=Participation.Effective(home);
    var local=RuntimeState.ReadConfig(home.Config);
    if(config.Working!=local.Working || config.Direct!=local.Direct ||
       config.Ssh?.Host!=local.Ssh?.Host || config.XrayBinding!=local.XrayBinding)return 5;
    LocalObservation.Authorize(home,config);
    if(config.Working is not {ConnectAddress:{} ip,TrustRootPem:not null,SocksAddress:null} working ||
       !IPAddress.TryParse(ip,out var address) || IPAddress.IsLoopback(address) ||
       working.Url is not {Scheme:"https",Port:8443,AbsolutePath:"/echo",Query:"",Fragment:"",UserInfo:""} ||
       home.Identity is not {} identity || !home.CanCollect(identity.NodeId))return 5;
    IProbe probe=request.Channel switch {
        Channel.Internet when config.Direct is {InterfaceIndex:>0,SourceAddress:not null,SocksAddress:null} direct &&
            direct.ConnectAddress==ip && direct.Url==working.Url && direct.TrustRootPem==working.TrustRootPem =>
                new HttpsProbe(Channel.Internet,direct){DenialFile=home.PathFor("direct-denial"),EchoToken=EchoCredential.For(home,ip)},
        Channel.Xray when config.XrayBinding is Guid slot && config.Ssh is {Restricted:true} server =>
                new XraySession(home,slot,working,server.Host),
        _=>throw new InvalidDataException()
    };
    lifetime.Token.ThrowIfCancellationRequested();
    // Let Direct report the actual stage before the collector's 15 s process deadline.
    using var measurement=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
    if(request.Channel==Channel.Internet)measurement.CancelAfter(TimeSpan.FromSeconds(12));
    var result=await probe.MeasureAsync(request.Round,measurement.Token);
    if(parent.HasExited || !home.CanCollect(identity.NodeId))return 6;
    Console.Write(JsonSerializer.Serialize(new PhysicalPermit.Reply(request,result,result.XrayPhase)));
    return 0;
}
catch(Exception){return 7;}

static bool ParentIsCollector(out int id)
{
    id=0;
    if(!GetNamedPipeClientProcessId(GetStdHandle(-10),out int input) ||
       !GetNamedPipeServerProcessId(GetStdHandle(-11),out int output) ||
       input!=output || input<=0 || input==Environment.ProcessId)return false;
    using var parent=Process.GetProcessById(input);
    id=input;
    return string.Equals(parent.MainModule?.FileName,Path.Combine(PhysicalPermit.Folder,"Specula.Cli.exe"),
        StringComparison.OrdinalIgnoreCase);
}
[DllImport("kernel32.dll")]static extern IntPtr GetStdHandle(int n);
[DllImport("kernel32.dll")]static extern bool GetNamedPipeClientProcessId(IntPtr handle,out int id);
[DllImport("kernel32.dll")]static extern bool GetNamedPipeServerProcessId(IntPtr handle,out int id);
