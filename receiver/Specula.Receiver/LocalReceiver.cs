using System.Net;
using System.Net.NetworkInformation;

namespace Specula.Receiver;

// Passive, local evidence only. No centre role, credential store or network request.
// A socket and a sharing violation do not identify their owner or prove delivery.
internal static class LocalReceiver
{
    static void CheckDirectory(string path)
    {
        if(string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") ||
           new DriveInfo(Path.GetPathRoot(path)!).DriveType!=DriveType.Fixed) throw new InvalidDataException();
        var dir=new DirectoryInfo(path);
        foreach(var current in Ancestors(dir).Reverse())
            if(!current.Exists || current.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException();

        static IEnumerable<DirectoryInfo> Ancestors(DirectoryInfo start)
        {
            for(DirectoryInfo? next=start;next!=null;next=next.Parent) yield return next;
        }
    }

    internal static int Inspect(Site site,Action<string> output,Func<IPEndPoint[]>? listeners=null)
    {
        CheckDirectory(site.Root);
        CheckDirectory(site.AccessDirectory);
        if(site.CertificateSha256==null || site.Clients==null ||
           !IPAddress.TryParse(site.Address,out var address) || !site.Valid(address))
            throw new InvalidDataException();
        listeners ??= ()=>IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
        var expected=new IPEndPoint(address,site.Port);
        bool Bound()
        {
            try { return listeners().Contains(expected); }
            catch(NetworkInformationException e) { throw new IOException("TCP",e); }
        }
        // Never create a lock or open it during normal startup before Kestrel binds.
        if(!Bound())
        {
            output("Слушающий сокет приёмника отсутствует. Блокировка не проверялась.");
            return 3;
        }
        var dir=Path.Combine(site.Root,"Data","Observations");
        CheckDirectory(dir);
        var path=Path.Combine(dir,"receiver.lock");
        if(File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        try
        {
            using var file=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
        }
        catch(IOException e) when (OperatingSystem.IsWindows() && e.HResult==unchecked((int)0x80070020))
        {
            if(!Bound())
            {
                output("Во время проверки сокет исчез. Повторите проверку.");
                return 3;
            }
            output("Сокет слушает, файл блокировки занят. Отдельно сверьте процесс, маяки и квитанции архивов.");
            return 0;
        }
        output("Сокет слушает, файл блокировки свободен. Проверьте владельца сокета.");
        return 3;
    }
}
