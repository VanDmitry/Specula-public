using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Specula;

// One writer per component. Replacements and their temporary files share a volume.
public static class Checkpoint
{
    public const int Seconds = ObservationParameters.CheckpointSeconds;
    private sealed record Envelope(int Schema, DateTimeOffset SavedAtUtc, string Sha256, JsonElement Value);

    // On Windows a reader sharing deletion can still prevent an overwrite.
    // Coordinate our own readers and the final rename across user sessions.
    // Never hold this mutex across an await, a flush, or a full rotation.
    private sealed class Lease(Mutex mutex) : IDisposable
    {
        public void Dispose()
        {
            try { mutex.ReleaseMutex(); }
            finally { mutex.Dispose(); }
        }
    }

    private static Lease? Enter(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        string key = Digest(Encoding.UTF8.GetBytes(Path.GetFullPath(path).Replace('/', '\\').ToUpperInvariant()));
        var mutex = new Mutex(false, "Specula.Checkpoint." + key,
            new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false });
        try
        {
            try
            {
                if (!mutex.WaitOne(TimeSpan.FromSeconds(5)))
                    throw new IOException("Checkpoint access timed out.");
            }
            catch (AbandonedMutexException)
            {
                // Ownership transferred. The read still validates the stored envelope.
            }
            return new Lease(mutex);
        }
        catch
        {
            mutex.Dispose();
            throw;
        }
    }

    public static void Replace(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            using var lease = Enter(path);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private static byte[]? Read(string path)
    {
        try
        {
            using var lease = Enter(path);
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > 4_194_304) throw new InvalidDataException("Слишком большой файл состояния.");
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static T? Decode<T>(byte[] bytes) where T : class
    {
        var entry = JsonSerializer.Deserialize<Envelope>(bytes, Json.Options);
        if (entry is not { Schema: 1 } || entry.Value.ValueKind == JsonValueKind.Undefined ||
            entry.Sha256 != Digest(Encoding.UTF8.GetBytes(entry.Value.GetRawText()))) return null;
        return entry.Value.Deserialize<T>(Json.Options);
    }

    // Only the current validated envelope can prove live scheduler state.
    internal static T? Head<T>(string path) where T : class =>
        Read(path) is { } bytes ? Decode<T>(bytes) : null;

    // For non-repeatable operations, only an unused path is empty. A historical
    // generation can establish prior use, but cannot authorize another attempt.
    internal static T? StrictHead<T>(string path) where T : class
    {
        try
        {
            if (Read(path) is { } bytes)
                return Decode<T>(bytes)??throw new InvalidDataException();
            if (Read(path+".initialized")!=null || Paths(path).Skip(1).Any(p=>Read(p)!=null))
                throw new InvalidDataException();
            return null;
        }
        catch (JsonException ex) { throw new InvalidDataException("Повреждён журнал состояния.",ex); }
    }

    internal static void SaveStrict<T>(string path,T value) where T : class
    {
        // Complete both durable writes before the caller can start an operation.
        // A crash between them leaves a valid head, never a false completion.
        Save(path,value);
        if (!File.Exists(path+".initialized")) Replace(path+".initialized",[1]);
    }

    public static T? Load<T>(string path) where T : class => Recover(path, Decode<T>);
    public static T? Current<T>(string path) where T : class
    {
        try { return Read(path) is { } bytes ? JsonSerializer.Deserialize<T>(bytes, Json.Options) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        { return null; }
    }

    private static IEnumerable<string> Paths(string path) => [path, path + ".1", path + ".2", path + ".3"];

    internal static T? Recover<T>(string path, Func<byte[], T?> decode) where T : class
    {
        bool damaged = false;
        foreach (var file in Paths(path))
        {
            try
            {
                if (Read(file) is not { } bytes) continue;
                if (decode(bytes) is { } value) return value;
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException) { }
            damaged = true;
        }
        if (damaged) throw new InvalidDataException($"Нет корректного поколения {Path.GetFileName(path)}.");
        return null;
    }

    public static void Save<T>(string path, T value) where T : class
    {
        var payload = JsonSerializer.SerializeToElement(value, Json.Options);
        var entry = new Envelope(1, DateTimeOffset.UtcNow, Digest(JsonSerializer.SerializeToUtf8Bytes(payload, Json.Options)), payload);
        Rotate(path, JsonSerializer.SerializeToUtf8Bytes(entry, Json.Options), Decode<T>);
    }

    internal static void Rotate<T>(string path, byte[] bytes, Func<byte[], T?> decode) where T : class
    {
        if (bytes.Length > 4_194_304 || decode(bytes) is null) throw new InvalidDataException("Некорректное состояние.");
        // Never rotate a broken head into the valid history.
        List<byte[]> valid = [];
        foreach (string file in Paths(path).Take(3))
        {
            try
            {
                if (Read(file) is { } previous && decode(previous) is not null) valid.Add(previous);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException) { }
        }
        for (int i = valid.Count; i > 0; i--) Replace(path + "." + i, valid[i - 1]);
        Replace(path, bytes);
    }
}
