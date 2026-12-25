using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Specula;

// The receipt directory is independent of the selected journal and profile.
// A crash anywhere after reservation leaves the fail-closed marker in place.
internal sealed class AwgSafety : IDisposable
{
    internal static string Root => Path.Combine(RuntimePaths.Root, "safety", "awg-v2");
    internal const string Unknown = "cleanup_unknown";
    private readonly string _marker;
    private readonly string _receipt;
    private readonly string _run;
    private readonly string _distro;
    private bool _cleared;

    private AwgSafety(string root, Guid id, string distro)
    {
        _marker = Path.Combine(root, "unresolved.json");
        _run = id.ToString("N");
        _distro = distro;
        _receipt = Path.Combine(root, _run + ".json");
    }

    private static void Create(string path, object data)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(file, data);
        file.Flush(true);
    }

    internal static AwgSafety? Begin(string root, Guid id, string distro)
    {
        var guard = new AwgSafety(root, id, distro);
        try
        {
            Directory.CreateDirectory(root);
            Create(guard._marker, new { run = guard._run, distro, onRecovery = Unknown,
                planned = new[] { "udp", "wsl", "pid", "mnt", "relay", "device", "target", "echo" },
                at = DateTimeOffset.UtcNow, owner = Environment.ProcessId });
            if (File.Exists(guard._receipt))
            {
                guard.Dispose();
                return null;
            }
            return guard;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    // An abrupt process death cannot call Dispose. The unresolved marker is itself
    // sufficient to diagnose an interrupted run and refuses all subsequent starts.
    public void Dispose()
    {
        if (_cleared) return;
        try
        {
            Create(_receipt + ".incident", new { kind = "event", code = Unknown, run = _run,
                at = DateTimeOffset.UtcNow, source = Channel.Awg });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Never remove the original unresolved marker on an incident write failure.
        }
    }

    internal static bool Blocked => File.Exists(Path.Combine(Root, "unresolved.json"));

    internal static ProcessStartInfo Command(string distro)
    {
        // Keep configuration and the entire protected profile out of argv.
        return ChildProcess.Info(Path.Combine(Environment.SystemDirectory, "wsl.exe"),
            "-d", distro, "-u", "root", "--exec", "/usr/bin/python3", "-I", "-S", "-B", "-u",
            "-c", "import sys;exec(compile(sys.stdin.buffer.read(int(sys.stdin.buffer.readline())), 'specula', 'exec'))");
    }

    internal static async Task StartAsync(Stream input, object request, CancellationToken token)
    {
        using var script = typeof(AwgSafety).Assembly.GetManifestResourceStream("Specula.AwgLifecycle.py")
            ?? throw new InvalidDataException("AWG lifecycle resource missing.");
        await input.WriteAsync(Encoding.ASCII.GetBytes(FormattableString.Invariant($"{script.Length}\n")), token);
        await script.CopyToAsync(input, token);
        byte[] line = JsonSerializer.SerializeToUtf8Bytes(request);
        try
        {
            if (line.Length > 65535) throw new InvalidDataException("Oversize AWG input.");
            await input.WriteAsync(line, token);
            await input.WriteAsync("\n"u8.ToArray(), token);
            await input.FlushAsync(token);
        }
        finally { Array.Clear(line); }
    }

    internal bool Complete(string report, int exit, out string output)
    {
        output = "";
        try
        {
            using var json = JsonDocument.Parse(report);
            var root = json.RootElement;
            if (exit != 0 || root.GetProperty("code").GetString() != "clean") return false;
            var proof = root.GetProperty("proof");
            if (proof.GetProperty("run").GetString() != _run ||
                proof.GetProperty("distro").GetString() != _distro ||
                !Guid.TryParse(proof.GetProperty("boot").GetString(), out var boot) || boot == Guid.Empty ||
                proof.GetProperty("device").GetString() != "sp" + _run[..12] ||
                !proof.GetProperty("ownerVerified").GetBoolean() ||
                !proof.GetProperty("empty").GetBoolean() || !proof.GetProperty("reaped").GetBoolean() ||
                proof.GetProperty("pid").GetInt64() <= 1 || proof.GetProperty("birth").GetInt64() <= 0 ||
                proof.GetProperty("group").GetInt64() <= 0 || proof.GetProperty("origin").GetInt64() <= 0 ||
                proof.GetProperty("cleanupMs").GetDouble() is < 0 or > 3000 ||
                proof.GetProperty("elapsedMs").GetDouble() is < 0 or > 43000) return false;

            var stages = proof.GetProperty("stages").EnumerateArray().Select(x => x.GetString()).ToArray();
            if (stages.FirstOrDefault() != "armed" || stages.Contains("fault")) return false;
            if (proof.GetProperty("status").GetInt32() == 0)
            {
                string[] expected = ["armed", "source", "bound", "engine", "created", "target", "moved",
                    "arrived", "result", "done"];
                if (!stages.SequenceEqual(expected) ||
                    proof.GetProperty("sourceIndex").GetInt32() <= 0 || proof.GetProperty("targetIndex").GetInt32() <= 0 ||
                    proof.GetProperty("relaySocket").GetInt64() <= 0 ||
                    new[] { "mount", "enginePid", "engineBirth", "targetPid", "targetBirth", "source", "target" }
                        .Any(k => proof.GetProperty(k).GetInt64() <= 0) ||
                    new[] { "origin", "source", "target" }.Select(k => proof.GetProperty(k).GetInt64()).Distinct().Count() != 3)
                    return false;
                var r = root.GetProperty("result");
                string? body = r.GetProperty("body").GetString();
                if (!IPAddress.TryParse(body, out _)) body = "";
                output = string.Join('\n', "SPECULA-AWG-1", r.GetProperty("handshake").GetBoolean() ? "handshake=1" : "handshake=0",
                    "http=" + r.GetProperty("http").GetInt32(), r.GetProperty("seconds").GetString() + "/" +
                    r.GetProperty("status").GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture), body);
            }
            // Store only the lifecycle evidence. Never persist the echo or the profile.
            Create(_receipt, new { code = "cleanup_verified", completed = DateTimeOffset.UtcNow, proof });
            using (var marker = JsonDocument.Parse(File.ReadAllBytes(_marker)))
                if (marker.RootElement.GetProperty("run").GetString() != _run) return false;
            File.Delete(_marker);
            _cleared = true;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or KeyNotFoundException or FormatException or OverflowException) { return false; }
    }
}
