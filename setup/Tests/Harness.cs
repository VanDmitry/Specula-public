using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Globalization;
using Specula.Setup;

internal class Harness
{
    sealed class Fake : ISetup
    {
        public SetupMode Mode;
        public int Checks;
        public int Writes;
        public Task<Assessment> CheckAsync(bool russian, CancellationToken token)
        {
            Interlocked.Increment(ref Checks);
            return Task.FromResult(new Assessment(Mode,"summary","details","Тестовый путь","0.1.1",
                Mode is SetupMode.Repair or SetupMode.Upgrade or SetupMode.Installed));
        }
        public Task<Outcome> ApplyAsync(SetupMode mode,bool remove,bool ru,IProgress<Step> progress,CancellationToken token)
        {
            Interlocked.Increment(ref Writes);
            progress.Report(new("check"));
            return Task.FromResult(new Outcome(true,"result"));
        }
    }

    [STAThread]
    static void Main(string[] args)
    {
        if (args is ["--layout", var folder]) { FrameReview.Run(folder,true);return; }
        if (args is ["--frames", var output]) { FrameReview.Run(output); return; }
        if (args is ["--icon", var file]) { InstallerIcon.Verify(file); return; }
        if (args is ["--motion",var dest]) { MotionReview.Run(dest);return; }
        MsiProgressChecks.Run();
        PreflightChecks.Run();
        int n=0;
        void Need(bool b) { if(!b)throw new Exception($"verification {n+1}"); n++; }
        string data=Path.Combine(AppContext.BaseDirectory,Guid.NewGuid().ToString("N"));
        FileRow Make(string name)
        {
            string path=Path.Combine(data,name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path,"mock");
            return new(name,4,Engine.HashFile(path));
        }
        var pkg=new Package("1.2.3","current","testing",[Make(@"Desktop\Specula.exe"), Make(@"CLI\Specula.Cli.exe")]);
        var old=new Registration("old",Version.Parse("1.2.2"),"old");
        var same=new Registration("current",Version.Parse("1.2.3"),"hash");
        Need(Engine.Select(null,pkg,"hash",false)==SetupMode.Install);
        Need(Engine.Select(old,pkg,"hash",true)==SetupMode.Upgrade);
        Need(Engine.Select(same,pkg,"hash",false)==SetupMode.Repair);
        Need(Engine.Select(same,pkg,"hash",true)==SetupMode.Installed);
        Need(Engine.Select(same,pkg,"other",true)==SetupMode.Blocked);
        Need(Engine.Select(old with {Version=new(1,2,4)},pkg,"hash",true)==SetupMode.Blocked);
        Need(Engine.VerifyFiles(data,pkg,default));
        try {Engine.VerifyFiles(data,pkg with { Files=[new(@"CLI\..\file",4,"")]},default); Need(false);}
        catch(InvalidDataException){Need(true);}
        File.WriteAllText(Path.Combine(data,pkg.Files[0].Path),"xxxx");
        Need(!Engine.VerifyFiles(data,pkg,default));
        using(var cts=new CancellationTokenSource())
        {
            cts.Cancel();
            try {Engine.VerifyFiles(data,pkg,cts.Token);Need(false);}catch(OperationCanceledException){Need(true);}
        }
        Console.WriteLine($"Engine {n}");
        if(args.Length==3)
        {
            var files = System.Text.Json.JsonSerializer.Deserialize<Package>(File.ReadAllText(Path.Combine(args[0],"installed.json")))!;
            Need(Engine.VerifyFiles(args[0],files,default));
            Need(files.Files.Count(f=>f.Path.EndsWith("Specula.AwgControl.exe",StringComparison.OrdinalIgnoreCase))==1);
            Need(files.Files.Any(f=>f.Path==@"CLI\Specula.AwgControl.exe" &&
                f.Sha256=="9B8A9742DA58F7F7E1549F8CEC09F1095FAE11AFDE691039E0284994D37CFF57"));
            Need(Release.Commit == files.Source && Release.Version == files.Version);
            InstallerIcon.Verify(args[1]);
            var exe=File.ReadAllBytes(args[1]);
            var msi=File.ReadAllBytes(args[2]);
            Need(exe.AsSpan().IndexOf(msi)>=0);
            Need(exe.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(Engine.HashFile(args[2])))>=0);
            Need(exe.AsSpan().IndexOf(File.ReadAllBytes(Path.Combine(args[0],"installed.json")))>=0);
            Console.WriteLine($"Complete embedded MSI, digest, manifest and {files.Files.Length} verified payload files");
        }
        // Only the window class, never show, no engine/installer entry point.
        var app=new Application {ShutdownMode=ShutdownMode.OnExplicitShutdown};
        Exception? fault=null;
        app.Dispatcher.BeginInvoke(async () => {
            try
            {
                foreach(string lang in new[]{"ru-RU","en-US"})
                foreach (var mode in Enum.GetValues<SetupMode>())
                {
                    CultureInfo.CurrentUICulture=CultureInfo.GetCultureInfo(lang);
                    if(mode==SetupMode.Install)
                    {
                        var untouched=new Fake{Mode=mode};
                        var decline=new SetupWindow(untouched);
                        decline.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                        Need(decline.Summary.Text.Contains(lang=="ru-RU"?"Автообновления":"Automatic updates"));
                        Need(decline.ActionButton.Content.ToString()==(lang=="ru-RU"?"_Принять и продолжить":"_Accept and continue"));
                        Need(decline.ExitButton.Visibility==Visibility.Visible &&
                            decline.ExitButton.Content.ToString()==(lang=="ru-RU"?"_Отказаться":"_Decline"));
                        bool closed=false;
                        decline.Closed+=(_,_)=>closed=true;
                        decline.ExitButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Need(closed && untouched.Writes==0 && untouched.Checks==0);
                        Console.WriteLine($"Decline {lang} before checks, no writes");
                    }
                    var fake=new Fake{Mode=mode};
                    var w=new SetupWindow(fake,mode==SetupMode.Installed);
                    w.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                    if (mode != SetupMode.Installed) w.ActionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var end=DateTime.UtcNow.AddSeconds(5);
                    while(!w.LanguageButton.IsEnabled && DateTime.UtcNow<end) await Task.Delay(20);
                    await Task.Delay(75);
                    Need(!w.IsVisible && fake.Writes==0 && w.Nameplate.Source != null && w.Iris.Source != null);
                    if (mode==SetupMode.Installed) {
                        Need(w.Acknowledge.Visibility==Visibility.Visible && !w.ActionButton.IsEnabled);
                        w.Acknowledge.IsChecked=true;
                    }
                    w.ActionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    for (int i=0;i<60 && mode!=SetupMode.Blocked && fake.Writes==0;i++) await Task.Delay(15);
                    await Task.Delay(70);
                    Need(fake.Writes==(mode==SetupMode.Blocked?0:1));
                    Console.WriteLine($"Window {lang} {mode} OK");
                }
            }
            catch(Exception e){fault=e;}
            finally {app.Shutdown();}
        });
        app.Run();
        if(fault!=null)throw fault;
        Console.WriteLine("OK");
    }
}
