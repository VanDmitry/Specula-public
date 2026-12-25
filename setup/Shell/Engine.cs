using Microsoft.Win32;
using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace Specula.Setup;

internal record FileRow(string Path, long Length, string Sha256);
internal record Package(string Version, string ProductCode, string Source, FileRow[] Files);
internal record Registration(string Code, Version Version, string Hash);
internal sealed class Engine : ISetup
{
    const string SetupMutex = @"Local\Specula-Partner-Setup-MSI";
    int freshInstall;
    internal static Stream Resource(string name) =>
        typeof(Engine).Assembly.GetManifestResourceStream("App." + name) ?? throw new InvalidDataException();
    internal static string Hash(Stream stream) => Convert.ToHexString(SHA256.HashData(stream));
    internal static string HashFile(string path)
    {
        using var s = File.OpenRead(path);
        return Hash(s);
    }
    static string Local => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    static string Root => Path.Combine(Local,"Programs","Specula-Partner");
    static string Cache => Path.Combine(Local,"Specula-Partner-Setup");
    static string OwnerPath => Path.Combine(Cache,"owner.sha256");
    static string Owner()
    {
        using var machine = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
        using var id = WindowsIdentity.GetCurrent();
        if (machine?.GetValue("MachineGuid") is not string value || !Guid.TryParse(value, out var guid)
            || id.User == null) throw new InvalidDataException();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{guid:D}/{id.User.Value}")));
    }
    static bool Plain(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
    internal static bool VerifyFiles(string root, Package pkg, CancellationToken token, List<FileStream>? retain = null, Action<int,int>? verified = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in pkg.Files)
        {
            token.ThrowIfCancellationRequested();
            string[] parts = row.Path.Split('\\');
            if (parts.Length < 2 || parts[0] is not ("Desktop" or "CLI") ||
                parts.Any(x => x is "" or "." or ".." || x.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                               x.EndsWith('.') || x.EndsWith(' ')) || !seen.Add(row.Path))
                throw new InvalidDataException("Invalid package path");
            string target = root;
            foreach (var part in parts)
            {
                target = Path.Combine(target, part);
                if (!Path.Exists(target)) return false;
                if (!Plain(target)) throw new InvalidDataException("Link in target");
            }
            if (!File.Exists(target)) return false;
            var file = File.Open(target, FileMode.Open, FileAccess.Read, FileShare.Read);
            retain?.Add(file);
            try
            {
                if (file.Length != row.Length || Hash(file) != row.Sha256) return false;
            }
            finally { if (retain == null) file.Dispose(); }
            verified?.Invoke(seen.Count,pkg.Files.Length);
        }
        return seen.Contains(@"Desktop\Specula.exe") && seen.Contains(@"CLI\Specula.Cli.exe");
    }

    internal static SetupMode Select(Registration? prior, Package pkg, string expected, bool intact)
    {
        if (prior == null) return SetupMode.Install;
        int order = prior.Version.CompareTo(Version.Parse(pkg.Version));
        if (order > 0) return SetupMode.Blocked;
        if (order < 0) return prior.Code == pkg.ProductCode ? SetupMode.Blocked : SetupMode.Upgrade;
        if (prior.Code != pkg.ProductCode || prior.Hash != expected) return SetupMode.Blocked;
        return intact ? SetupMode.Installed : SetupMode.Repair;
    }

    readonly Package package;
    readonly string manifest, digest;
    readonly long need;
    (Assessment Result, Registration? Prior)? snapshot;
    public Engine()
    {
        using var meta = Resource("json");
        package = JsonSerializer.Deserialize<Package>(meta) ?? throw new InvalidDataException();
        if (package.Source != Release.Commit || package.Version != Release.Version) throw new InvalidDataException();
        meta.Position = 0;
        manifest = Hash(meta);
        using var hash = new StreamReader(Resource("sha"));
        digest = hash.ReadToEnd().Trim();
        using var msi = Resource("msi");
        if (digest.Length != 64 || package.Files.Length < 2 || package.Files.Length > 5000 ||
            !Guid.TryParseExact(package.ProductCode,"B",out _) || !Version.TryParse(package.Version,out _))
            throw new InvalidDataException();
        need = checked(2 * package.Files.Sum(f=>f.Length) + 2 * msi.Length + 64L*1024*1024);
    }

    (Assessment Result, Registration? Prior) Examine(bool ru, bool skipStagingSpace, CancellationToken token,
        List<FileStream>? retain = null)
    {
        string T(string a,string b)=>ru?a:b;
        (Assessment,Registration?) Stop(string reason,string details = "") =>
            (new(SetupMode.Blocked, reason, details, Root, package.Version,false),null);
        try
        {
            token.ThrowIfCancellationRequested();
            var reg = WindowsInstaller.Read();
            if (string.IsNullOrEmpty(Local) || !Path.IsPathFullyQualified(Local) || Local.StartsWith(@"\\") ||
                (Directory.Exists(Cache) && !Plain(Cache)) || File.Exists(Cache))
                throw new InvalidDataException();
            bool owner = File.Exists(OwnerPath) && Plain(OwnerPath) && new FileInfo(OwnerPath).Length == 64 &&
                File.ReadAllText(OwnerPath) == Owner();
            if (reg != null && !owner)
                return Stop(T("Проверьте исходную учётную запись и компьютер. Установку нельзя заменить автоматически.",
                              "Check the original account and PC. Ownership could not be verified."));
            var check = Preflight.Inspect(ru,Root,skipStagingSpace ? 0 : need,reg != null || owner);
            if (!check.Allowed) return Stop(check.Summary,check.Details);
            if (reg == null && Directory.Exists(Root) && Directory.EnumerateFileSystemEntries(Root).Any())
                return Stop(T("В папке программы есть неизвестные файлы. Сохраните их и проверьте предыдущую установку.",
                              "Unknown files in the application folder. Preserve them and check the previous installation."));
            var file = Path.Combine(Root,"installed.json");
            bool same = reg != null && reg.Hash == manifest && File.Exists(file) && Plain(file) &&
                HashFile(file) == manifest && VerifyFiles(Root,package,token,retain);
            var mode = Select(reg,package,manifest,same);
            if (mode == SetupMode.Blocked)
                return Stop(T("Обнаружена более новая или другая сборка. Используйте её исходный установщик.",
                              "A later or different build is installed. Use its original setup package."));
            if (reg != null && mode == SetupMode.Upgrade && (!File.Exists(file) || !Plain(file) || HashFile(file) != reg.Hash))
                return Stop(T("Сначала восстановите текущую версию её установщиком.","First repair the current version with its original installer."));
            using var msi = Resource("msi");
            if (Hash(msi) != digest) throw new InvalidDataException("MSI");
            token.ThrowIfCancellationRequested();
            return (new(mode,check.Summary,check.Details + Environment.NewLine +
                   (reg != null
                       ? T("Обновление и восстановление сохраняют профиль и действующие согласия.",
                           "Updating or repairing keeps your profile and existing permissions.")
                       : T("Данные сохраняются отдельно. Доступно локальное наблюдение после согласия.",
                           "Data is kept separately. Local observation is available after consent.")),Root,package.Version,reg != null),reg);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Stop(T("Проверьте целостность пакета и регистрацию прежней версии. Установка остановлена.",
                          "Check package integrity and the previous installation. Setup stopped."), ex.GetType().Name);
        }
    }

    public Task<Assessment> CheckAsync(bool russian, CancellationToken token)
    {
        var state=Examine(russian,false,token);
        snapshot=state;
        return Task.FromResult(state.Result);
    }

    public Task<Outcome> ApplyAsync(SetupMode mode,bool remove,bool russian,IProgress<Step> progress,CancellationToken token)
        => Task.FromResult(Apply(mode,remove,russian,progress,token));

    // One explicit click after a fresh install. Keep verified files read-only
    // through CreateProcess and serialize with every other Setup transaction.
    internal bool TryOpenVerified()
    {
        if (Interlocked.Exchange(ref freshInstall, 0) != 1) return false;
        try
        {
            using var mutex = new Mutex(false, SetupMutex);
            try { if (!mutex.WaitOne(0)) return false; }
            catch (AbandonedMutexException) { mutex.ReleaseMutex(); return false; }
            var retained = new List<FileStream>();
            try
            {
                var state = Examine(false, true, CancellationToken.None, retained);
                if (state.Result.Mode != SetupMode.Installed || state.Prior == null) return false;
                using var metadata = File.OpenRead(Path.Combine(Root, "installed.json"));
                if (Hash(metadata) != manifest) return false;
                var known = package.Files.Select(row => row.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                known.Add("installed.json");
                foreach (var path in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
                    if (!known.Remove(Path.GetRelativePath(Root, path))) return false;
                if (known.Count != 0 || WindowsInstaller.Read() != state.Prior) return false;
                var desktop = Path.Combine(Root, "Desktop");
                using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = Path.Combine(desktop, "Specula.exe"),
                    WorkingDirectory = desktop,
                    UseShellExecute = false
                });
                return process != null;
            }
            finally
            {
                try { foreach (var stream in retained) stream.Dispose(); }
                finally { mutex.ReleaseMutex(); }
            }
        }
        catch (Exception) { return false; }
    }

    Outcome Apply(SetupMode mode,bool remove,bool ru,IProgress<Step> progress,CancellationToken token)
    {
        Interlocked.Exchange(ref freshInstall, 0);
        string T(string a,string b)=>ru?a:b;
        string? log=null, stage=null;
        bool entered=false;
        void Note(string code)
        {
            if (log==null) return;
            try { File.AppendAllText(log,$"{DateTimeOffset.UtcNow:O} {code}\n"); } catch (IOException) { }
        }
        try
        {
            using var mutex=new Mutex(false,SetupMutex);
            bool locked;
            try { locked=mutex.WaitOne(0); } catch(AbandonedMutexException) {locked=true;}
            if (!locked) return new(false,T("Установка уже выполняется.","Setup is already running."));
            try
            {
                if(snapshot is not { } prev || mode==SetupMode.Blocked || mode!=prev.Result.Mode ||
                    (remove ? !prev.Result.CanRemove : mode==SetupMode.Installed))
                    throw new InvalidOperationException();
                progress.Report(new(T("Повторная проверка условий","Rechecking conditions")));
                var now=Examine(ru,remove,token);
                if (now.Result.Mode==SetupMode.Blocked) return new(false,now.Result.Summary);
                if (now.Prior!=prev.Prior || now.Result.Mode!=mode) throw new InvalidOperationException();
                Directory.CreateDirectory(Cache);
                if (!Plain(Cache)) throw new IOException();
                var id=Guid.NewGuid().ToString("N");
                log=Path.Combine(Cache,id+".log");
                using(File.Open(log,FileMode.CreateNew,FileAccess.Write,FileShare.None)) { }
                Note($"{Release.Identity} {(remove?"Remove":mode.ToString())}");
                string path=Path.Combine(Cache,id+".msi");
                var overall=new OperationProgress(progress,ru);
                FileStream? hold=null;
                try
                {
                    if(!remove)
                    {
                        progress.Report(new(T("Подготовка и проверка пакета","Preparing and verifying package")));
                        using var msi=Resource("msi");
                        using(var output=File.Open(path,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                        {
                            stage=path;
                            msi.CopyTo(output);
                            output.Flush(true);
                        }
                        hold=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read);
                        if(Hash(hold)!=digest) throw new InvalidDataException();
                    }
                    var last=Preflight.Inspect(ru,Root,remove?0:need,now.Prior!=null || File.Exists(OwnerPath));
                    if(!last.Allowed) return new(false,last.Summary,log);
                    if (WindowsInstaller.Read()!=now.Prior) throw new InvalidOperationException();
                    var meter = new MsiProgress(overall,ru,remove);
                    meter.CloseCancellation(token);
                    entered=true;
                    uint code=WindowsInstaller.Execute(path,now.Prior?.Code ?? package.ProductCode,mode,remove,meter);
                    Note($"MSI {code} rollbackObserved={meter.RollingBack}");
                    if (code!=0 || meter.RollingBack)
                    {
                        string message=code switch {
                            1602 => T("Windows Installer сообщил об отмене. Проверьте состояние программы.","Windows Installer reported cancellation. Check application status."),
                            1618 => T("Дождитесь завершения другой установки.","Wait for the other installation to finish."),
                            1625 => T("Правила Windows запрещают установку. Обратитесь к администратору.","Windows policy blocks installation. Contact your administrator."),
                            3010 => T("Windows запросила перезагрузку. После неё запустите проверку повторно.","Windows requested a restart. Check again afterwards."),
                            _ => T("Операция не подтверждена. Закройте SPECULA и повторно проверьте состояние.",
                                   "Operation unconfirmed. Close SPECULA and check its status again.")
                        };
                        return new(false,$"{message} (MSI {code})",log, Canceled:code == 1602);
                    }
                }
                finally {hold?.Dispose();}
                overall.Verify();
                var current=WindowsInstaller.Read();
                if (remove)
                {
                    if(current!=null || File.Exists(Path.Combine(Root,"Desktop","Specula.exe")) ||
                        File.Exists(Path.Combine(Root,"CLI","Specula.Cli.exe"))) throw new InvalidDataException();
                }
                else
                {
                    if(current!=new Registration(package.ProductCode,Version.Parse(package.Version),manifest))
                        throw new InvalidDataException();
                    var mark=Path.Combine(Cache,id+".owner");
                    using (var file=File.Open(mark,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    {
                        file.Write(Encoding.ASCII.GetBytes(Owner()));
                        file.Flush(true);
                    }
                    File.Move(mark,OwnerPath,true);
                    if(HashFile(Path.Combine(Root,"installed.json"))!=manifest || !VerifyFiles(Root,package,CancellationToken.None,verified:overall.Verify))
                        throw new InvalidDataException();
                }
                Note("verified");
                if (!remove && mode == SetupMode.Install) Interlocked.Exchange(ref freshInstall, 1);
                return new(true,remove?T("Программа удалена. Данные и история сохранены.","Application removed. Your data and history are preserved."):
                    T("Файлы проверены. Откройте SPECULA в меню «Пуск». Участие подтверждается в приложении.",
                      "Files verified. Open SPECULA from Start. Choose participation in the application."),log);
            }
            finally { mutex.ReleaseMutex(); }
        }
        catch(OperationCanceledException) when(!entered)
        {
            Note("cancelled");
            return new(false,T("Отменено до начала установки.","Cancelled before installation."),log);
        }
        catch(Exception ex)
        {
            Note($"{ex.GetType().Name} {ex.HResult}");
            return new(false,entered?T("Не удалось подтвердить результат. Не запускайте приложение до повторной проверки.",
                                       "Could not verify the result. Check again before launching the application."):
                T("Условия изменились. Проверьте права и свободное место и повторите проверку.",
                  "Conditions changed. Check permissions and disk space, then check again."),log);
        }
        finally
        {
            if(stage!=null) try { File.Delete(stage); } catch(Exception) {Note("stage cleanup pending");}
        }
    }
}
