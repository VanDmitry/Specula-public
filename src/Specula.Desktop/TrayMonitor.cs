using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Iris.Tests")]

namespace Specula.Desktop;

// The UI lease is independent of the collector and spans logon sessions. A second manual launch only asks the current session to show its window.
internal sealed class WindowLease : IDisposable
{
    private readonly FileStream _file;
    private readonly EventWaitHandle _open;
    private readonly RegisteredWaitHandle _listener;

    private WindowLease(FileStream file, EventWaitHandle open, Action restore)
    {
        _file = file;
        _open = open;
        _listener = ThreadPool.RegisterWaitForSingleObject(open, (_, _) => restore(), null, -1, false);
    }

    public static WindowLease? Acquire(RuntimeState home, bool silent, Action restore)
    {
        var path = home.PathFor("desktop") + ".lock";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string name = @"Local\Specula.Open." + Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
        var open = new EventWaitHandle(false, EventResetMode.AutoReset, name);
        try
        {
            var file = File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return new(file, open, restore);
        }
        catch (IOException ex) when ((ex.HResult & 65535) == 32)
        {
            if (!silent) open.Set();
            open.Dispose();
            return null;
        }
    }

    public void Dispose()
    {
        _listener.Unregister(null);
        _open.Dispose();
        _file.Dispose();
    }
}
