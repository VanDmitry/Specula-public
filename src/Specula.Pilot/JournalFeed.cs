using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using IOPath = System.IO.Path;

namespace Specula.UiLab;

internal sealed record FeedResult(IReadOnlyList<global::Specula.Observation> Rows, bool Incomplete, bool Changed)
{
    internal IReadOnlyList<Observation> LampHistory {get;init;}=[];
}

// Called serially on a background thread. No open handles survive Read, including
// on a partial append or an interrupted daily rotation.
internal sealed class JournalFeed(string directory,bool lampHistory=false)
{
    private const int Window = ObservationParameters.FeedRounds, MaxBytes = ObservationParameters.FeedBytes,
        MaxFiles = ObservationParameters.FeedFiles;
    private const FileAttributes Unsafe = FileAttributes.ReparsePoint | FileAttributes.Offline;
    private static readonly JsonSerializerOptions Options = new(global::Specula.Json.Options)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };
    private sealed record Stamp(string File, DateOnly Day, int Part, bool Archive, long Length, long Written, long Created);
    private Stamp[]? snapshot;
    private FeedResult? previous;

    internal FeedResult Read()
    {
        try
        {
            var files = Inventory();
            if (previous != null && snapshot != null && snapshot.SequenceEqual(files))
                return previous with { Changed = false };
            var result=Load(files);
            if(lampHistory && result.Rows.Count>=Window)
            {
                // Optional, bounded second pass. Rotation or an unreadable older
                // archive must never displace or invalidate the visible tail.
                try
                {
                    var prefix=Load(files,window:ObservationParameters.FeedRows/6);
                    var rounds=result.Rows.Select(r=>r.Round).ToHashSet();
                    var ids=result.Rows.Select(r=>r.Id).ToHashSet();
                    var first=result.Rows[0].At;
                    var older=prefix.Rows.Where(r=>r.At<first && !rounds.Contains(r.Round) && !ids.Contains(r.Id));
                    result=result with { LampHistory=older.ToArray() };
                }
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException)
                { /* Report the shorter coverage from the retained rows. */ }
            }
            snapshot = files;
            return previous = result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            bool changed = previous is not { Incomplete: true, Rows.Count: 0 };
            snapshot = null; // Retry transient I/O errors, never retain a vanished source.
            return previous = new([], true, changed);
        }
    }

    internal DateTimeOffset? TailTime()=>new JournalFeed(directory).Read().Rows.LastOrDefault()?.At;

    // Independent history reads never change the live tail cache.
    internal FeedResult History(DateTimeOffset from,DateTimeOffset until)
    {
        if(until<=from)throw new ArgumentOutOfRangeException(nameof(until));
        try
        {
            var first=DateOnly.FromDateTime(from.UtcDateTime);
            var last=DateOnly.FromDateTime(until.UtcDateTime);
            var files=Inventory().Where(f=>f.Day>=first && f.Day<=last).ToArray();
            var result=Load(files,true);
            var rows=result.Rows.ToArray();
            LocalFaults.Attach(directory,rows);
            LocalPhaseTiming.Attach(directory,rows);
            return result with { Rows=rows };
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or NotSupportedException or System.Security.SecurityException)
        { return new([],true,true); }
    }

    private Stamp[] Inventory()
    {
        if (string.IsNullOrEmpty(directory) || directory.Length < 3 || !char.IsAsciiLetter(directory[0])
            || directory[1] != ':' || directory[2] is not ('\\' or '/') || directory.AsSpan(2).Contains(':')
            || new DriveInfo(directory[..3]).DriveType != DriveType.Fixed)
            throw new InvalidDataException();
        string path = IOPath.TrimEndingDirectorySeparator(IOPath.GetFullPath(directory));
        // Inspect ancestors from the volume down, before entering any descendant.
        for (int i = 3; i <= path.Length; i++)
            if ((i == path.Length || path[i] == '\\') &&
                (File.GetAttributes(path[..i]) & (Unsafe | FileAttributes.Directory)) != FileAttributes.Directory)
                throw new InvalidDataException();

        var files = new List<Stamp>();
        foreach (var file in new DirectoryInfo(path).EnumerateFiles("specula-*.jsonl*"))
        {
            if (!global::Specula.Journal.TrySegment(file.Name, out var day, out int part, out bool archive)) continue;
            if (files.Count >= MaxFiles || (file.Attributes & Unsafe) != 0) throw new InvalidDataException();
            files.Add(new(file.FullName, day, part, archive, file.Length, file.LastWriteTimeUtc.Ticks, file.CreationTimeUtc.Ticks));
        }
        return files.OrderByDescending(f => f.Day).ThenByDescending(f => f.Part).ThenBy(f => f.Archive).ToArray();
    }

    private static FeedResult Load(Stamp[] files,bool history=false,int window=Window)
    {
        var rows = new List<Observation>();
        var hashes = new Dictionary<Guid, byte[]>();
        var rounds = new HashSet<Guid>();
        var excluded = new HashSet<Guid>();
        bool incomplete = files.Length == 0;
        int remaining = history ? 6*MaxBytes : MaxBytes;
        int limit=history ? 48*ObservationParameters.FeedRows : ObservationParameters.FeedRows;
        foreach (var group in files.GroupBy(f => f.Day))
        {
            // A day may have both a late append and an archived copy.
            foreach (var file in group)
            {
                if (remaining <= 0) { incomplete = true; break; }
                if(history && file.Archive && file.Length>remaining){incomplete=true;continue;}
                byte[] bytes;
                bool trimmed;
                try { bytes = ReadTail(file, remaining, out trimmed); }
                catch(Exception ex) when(history && ex is IOException or InvalidDataException)
                { incomplete=true; continue; }
                remaining -= file.Archive ? Math.Max(bytes.Length, (int)file.Length) : bytes.Length;
                ReadOnlySpan<byte> tail = bytes;
                if (trimmed)
                {
                    int cut = tail.IndexOf((byte)'\n');
                    tail = cut < 0 ? [] : tail[(cut+1)..];
                }
                int last = tail.LastIndexOf((byte)'\n');
                if (last != tail.Length-1) incomplete = true;
                // Skip an unterminated tail even if it happens to be valid JSON.
                var local = new HashSet<Guid>();
                while (last >= 0)
                {
                    int start = tail[..last].LastIndexOf((byte)'\n')+1;
                    var line = tail[start..last];
                    last = start-1;
                    if (line.EndsWith("\r"u8)) line = line[..^1];
                    if (line.StartsWith("\uFEFF"u8)) line = line[3..];
                    if (line.Length is 0 or > ObservationParameters.RecordBytes) { incomplete = true; continue; }
                    Observation? row;
                    try { row = JsonSerializer.Deserialize<Observation>(line, Options); }
                    catch (JsonException) { incomplete = true; continue; }
                    if (row is not { Schema: 1, Profile: not null } || row.Id == Guid.Empty ||
                        DateOnly.FromDateTime(row.At.UtcDateTime) != file.Day ||
                        !Enum.IsDefined(row.Kind) || !Enum.IsDefined(row.State) ||
                        row.DurationMs is double ms && (ms < 0 || !double.IsFinite(ms)) ||
                        row.Metrics?.Values.Any(v => !double.IsFinite(v)) == true ||
                        string.IsNullOrWhiteSpace(row.Source) || string.IsNullOrWhiteSpace(row.Code))
                    { incomplete = true; continue; }
                    if (PrecisionSeries.Synthetic(row))
                    {
                        excluded.Add(row.Round);
                        if (excluded.Count > limit) return new([], true, true);
                        rounds.Remove(row.Round);
                        local.Remove(row.Round);
                        continue;
                    }
                    if (excluded.Contains(row.Round) ||
                        row.Kind != ObservationKind.Measurement && !PrecisionSeries.IncompleteMarker(row)) continue;
                    if (row.Round == Guid.Empty) { incomplete = true; continue; }
                    if (local.Add(row.Round) && !history && local.Count > window) break;
                    byte[] digest = SHA256.HashData(line);
                    if (!hashes.TryAdd(row.Id, digest))
                    {
                        if (hashes[row.Id].AsSpan().SequenceEqual(digest)) continue;
                        // Keep both versions for the projection to quarantine the
                        // affected samples without joining the curve across a gap.
                        incomplete = true;
                    }
                    if (rows.Count >= limit) return new([], true, true);
                    rows.Add(row);
                    rounds.Add(row.Round);
                }
                if (trimmed && (history || local.Count <= window)) incomplete = true;
            }
            if (!history && rounds.Count >= window || remaining <= 0) { if(history)incomplete=true;break; }
        }
        rows.RemoveAll(r => excluded.Contains(r.Round));
        return new(rows.OrderBy(r => r.At).ThenBy(r => r.AvailableAt).ToArray(), incomplete, true);
    }

    private static byte[] ReadTail(Stamp stamp, int limit, out bool trimmed)
    {
        if ((File.GetAttributes(stamp.File) & Unsafe) != 0) throw new InvalidDataException();
        var share = stamp.Archive ? FileShare.Read : FileShare.ReadWrite;
        using var file = File.Open(stamp.File, FileMode.Open, FileAccess.Read, share | FileShare.Delete);
        if (file.Length != stamp.Length) throw new IOException();
        trimmed = !stamp.Archive && stamp.Length > limit;
        if (!stamp.Archive)
        {
            // Read only the observed prefix. A concurrent append belongs to the next poll.
            var bytes = new byte[(int)Math.Min(stamp.Length, limit)];
            file.Position = stamp.Length - bytes.Length;
            file.ReadExactly(bytes);
            return bytes;
        }
        if (stamp.Length < 18 || stamp.Length > limit) throw new InvalidDataException();
        Span<byte> size = stackalloc byte[4];
        file.Position = stamp.Length-4;
        file.ReadExactly(size);
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(size);
        if (length > limit) throw new InvalidDataException();
        file.Position = 0;
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        var data = new byte[(int)length];
        gzip.ReadExactly(data);
        if (gzip.ReadByte() != -1) throw new InvalidDataException();
        return data;
    }
}
