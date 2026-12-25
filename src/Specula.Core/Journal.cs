using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Specula;

public sealed partial class Journal(string directory, int maxBytes)
{
    private readonly SemaphoreSlim _writer = new(1, 1);
    public string DirectoryPath { get; } = Path.GetFullPath(directory);

    public FileStream LockCollector()
    {
        Directory.CreateDirectory(DirectoryPath);
        return new FileStream(Path.Combine(DirectoryPath, "collector.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
    }

    // Reserve room for a full round, fault record and checkpoint, even during compression.
    public const long WriteReserve = 10L * (ObservationParameters.RecordBytes + 1);
    internal Func<string, long> FreeBytes { get; init; } =
        path => new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace;
    internal bool SpaceForRound => FreeBytes(DirectoryPath) >= WriteReserve;
    private (DateOnly Day, int Part)? _tail;
    internal bool RotationPending { get; private set; }

    private string SelectSegment(DateOnly day, int size)
    {
        int part = _tail is { } known && known.Day == day ? known.Part :
            Files().Where(f => f.Day == day).Select(f => f.Part).DefaultIfEmpty().Max();
        while (true)
        {
            string path = DayFile(day, part);
            var file = new FileInfo(path);
            if (file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Ссылка вместо сегмента журнала.");
            if (!File.Exists(path + ".gz") && (!file.Exists || file.Length == 0 || file.Length + size <= maxBytes))
            {
                _tail = (day, part);
                return path;
            }
            if (part >= 999999) throw new IOException("Исчерпана нумерация сегментов.");
            RotationPending = true;
            part++;
        }
    }

    // One whole record per append, including a record larger than the target segment.
    public async Task<bool> AppendAsync(Observation row, CancellationToken token = default)
    {
        byte[] line = JsonSerializer.SerializeToUtf8Bytes(row, Json.Options);
        if (line.Length > ObservationParameters.RecordBytes) throw new InvalidDataException("Запись журнала превышает 64 КиБ.");
        await _writer.WaitAsync(token);
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            string path = SelectSegment(DateOnly.FromDateTime(row.At.UtcDateTime), line.Length + 1);
            await using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.Read, bufferSize: 4096, useAsync: true);
            long length = file.Length;
            bool dangling = false;
            if (length > 0)
            {
                file.Position = length - 1;
                dangling = file.ReadByte() != '\n';
            }
            file.Position = length;
            byte[] framed = new byte[line.Length + (dangling ? 2 : 1)];
            if (dangling) framed[0] = (byte)'\n';
            line.CopyTo(framed, dangling ? 1 : 0);
            framed[^1] = (byte)'\n';
            await file.WriteAsync(framed, CancellationToken.None);
            file.Flush(flushToDisk: true);
            if (file.Length >= maxBytes) RotationPending = true;
            return true;
        }
        finally
        {
            _writer.Release();
        }
    }

    public async IAsyncEnumerable<Observation> ReadAsync(DateTimeOffset from, DateTimeOffset until,
        Action<string, int>? onDamagedLine = null, [EnumeratorCancellation] CancellationToken token = default)
    {
        var days = Files().Where(x => x.Day >= DateOnly.FromDateTime(from.UtcDateTime)
            && x.Day <= DateOnly.FromDateTime(until.UtcDateTime));
        foreach (var group in days.GroupBy(x => x.Day).OrderBy(g => g.Key))
        {
            // A late append or an interrupted archive can leave both files for a day.
            var seen = new HashSet<Guid>();
            foreach (var (path, _, isArchive, _) in group.OrderBy(x => x.Part).ThenByDescending(x => x.Compressed))
            {
                bool compressed = isArchive;
                FileStream file;
                try
                {
                    file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                }
                catch (FileNotFoundException)
                {
                    string archive = path + ".gz";
                    if (compressed || !File.Exists(archive)) continue;
                    file = File.Open(archive, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    compressed = true;
                }
                await using var ownedFile = file;
                using var gzip = compressed ? new GZipStream(file, CompressionMode.Decompress, leaveOpen: true) : null;
                using var reader = new StreamReader(gzip ?? (Stream)file, Encoding.UTF8, leaveOpen: true);
                int number = 0;
                while (true)
                {
                    string? line;
                    try { line = await reader.ReadLineAsync(token); }
                    catch (InvalidDataException)
                    {
                        onDamagedLine?.Invoke(path, number + 1);
                        break;
                    }
                    if (line is null) break;
                    number++;
                    Observation? row = null;
                    try { row = JsonSerializer.Deserialize<Observation>(line, Json.Options); }
                    catch (JsonException) { }
                    if (row is not { Schema: 1 } || row.Id == Guid.Empty || row.Profile is null
                        || string.IsNullOrEmpty(row.Source) || string.IsNullOrEmpty(row.Code))
                        onDamagedLine?.Invoke(path, number);
                    else if (row.At >= from && row.At < until && seen.Add(row.Id))
                        yield return row;
                }
            }
        }
    }

    public void Pin(DateOnly day)
    {
        Directory.CreateDirectory(DirectoryPath);
        using var pin = File.Open(DayFile(day) + ".pin", FileMode.OpenOrCreate);
    }

    public async Task MaintainAsync(DateOnly today, int archiveDays, int retentionDays, CancellationToken token)
        => await CompressAsync(today, false, token);

    // Used by the writer at a record boundary for scheduled or requested delivery.
    public async Task CompressAsync(DateOnly today, bool sealToday, CancellationToken token)
    {
        await _writer.WaitAsync(token);
        try
        {
            var segments = Files().ToArray();
            int latest = segments.Where(f => f.Day == today).Select(f => f.Part).DefaultIfEmpty().Max();
            foreach (var (path, date, compressed, part) in segments)
            {
                token.ThrowIfCancellationRequested();
                if (compressed || date > today || File.Exists(path + ".gz")) continue;
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Ссылка вместо сегмента журнала.");
                long size = new FileInfo(path).Length;
                if (!sealToday && date == today && part == latest && size < maxBytes) continue;
                if (FreeBytes(DirectoryPath) - WriteReserve < size + size / 100 + 4096)
                    throw new IOException("Недостаточно места для проверочной копии.");
                string temporary = path + "." + Guid.NewGuid().ToString("N") + ".gz.tmp";
                try
                {
                    await using var source = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    await using (var output = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        await using (var archive = new GZipStream(output, CompressionLevel.Fastest, leaveOpen:true))
                            await source.CopyToAsync(archive, token);
                        output.Flush(flushToDisk:true);
                    }
                    // Verify the exact stream, including malformed and unfinished lines.
                    await using var candidate = File.Open(temporary, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    await VerifyArchiveAsync(source, candidate, token);
                    token.ThrowIfCancellationRequested();
                    File.Move(temporary, path + ".gz");
                    // Failure here leaves two readable copies. ReadAsync deduplicates by ID.
                    File.Delete(path);
                }
                finally
                {
                    if (File.Exists(temporary)) File.Delete(temporary);
                }
            }
            RotationPending = false;
        }
        finally
        {
            _writer.Release();
        }
    }

    internal static async Task VerifyArchiveAsync(Stream source, Stream candidate, CancellationToken token)
    {
        source.Position = 0;
        var expected = await SHA256.HashDataAsync(source, token);
        await using var decoded = new GZipStream(candidate, CompressionMode.Decompress, leaveOpen:true);
        var actual = await SHA256.HashDataAsync(decoded, token);
        if (!expected.AsSpan().SequenceEqual(actual))
            throw new InvalidDataException("Содержимое архива отличается от первичного журнала.");
    }

    private string DayFile(DateOnly day, int part = 0)
    {
        string suffix = part == 0 ? "" : "-" + part.ToString("D6", CultureInfo.InvariantCulture);
        return Path.Combine(DirectoryPath, $"specula-{day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}{suffix}.jsonl");
    }

    public static bool TrySegment(string name, out DateOnly day, out int part, out bool archive)
    {
        var match = JournalName().Match(name);
        day = default;
        part = 0;
        archive = match.Groups[3].Success;
        return match.Success && DateOnly.TryParseExact(match.Groups[1].Value, "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out day) && (!match.Groups[2].Success ||
            int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out part) && part > 0);
    }

    private IEnumerable<(string Path, DateOnly Day, bool Compressed, int Part)> Files()
    {
        if (!Directory.Exists(DirectoryPath)) yield break;
        foreach (string file in Directory.EnumerateFiles(DirectoryPath, "specula-*.jsonl*"))
            if (TrySegment(Path.GetFileName(file), out var day, out var part, out var archive))
                yield return (file, day, archive, part);
    }

    [GeneratedRegex(@"^specula-([0-9]{4}-[0-9]{2}-[0-9]{2})(?:-([0-9]{6}))?\.jsonl(\.gz)?\z")]
    private static partial Regex JournalName();
}
