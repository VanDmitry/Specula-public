using System.Security.Cryptography;
using System.Text;

namespace Specula;

// Only the requesting CLI keeps the signal alive. No persistent exit flag on reboot.
internal static class ObserverExit
{
    private static readonly NamedWaitHandleOptions Scope = new() { CurrentUserOnly = true, CurrentSessionOnly = true };
    private static string Name(RuntimeState home) => "Specula.Exit." + Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(home.PathFor("desktop").ToUpperInvariant())));

    internal static bool Requested(RuntimeState home)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            if (!EventWaitHandle.TryOpenExisting(Name(home), Scope, out var signal)) return false;
            using (signal) return signal.WaitOne(0);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            return false; // An inaccessible signal must never stop a working observer.
        }
    }

    internal static async Task<bool> RequestAsync(RuntimeState home, TimeSpan timeout, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows() || home.Identity is null) return false;
        token.ThrowIfCancellationRequested();
        using var request = new EventWaitHandle(true, EventResetMode.ManualReset, Name(home), Scope, out bool own);
        if (!own) return false;
        long start = Environment.TickCount64;
        do
        {
            // A live collector finishes its own round and returns normally to the watchdog.
            if (!ObservationControl.HasLease(home))
            {
                if (home.Mode != "stopped") home.SetMode("stopped");
                if (!ObservationControl.DesktopOpen(home) && !ObservationControl.HasLease(home)
                    && home.Mode == "stopped") return true;
            }
            await Task.Delay(ObservationParameters.TrayPoll, token);
        } while (Environment.TickCount64 - start < timeout.TotalMilliseconds);
        return false;
    }
}
