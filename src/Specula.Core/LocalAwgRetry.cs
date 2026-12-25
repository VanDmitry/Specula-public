using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Specula;

// A local supplement. Binding is to the exact UTF-8 bytes Journal.AppendAsync
// serialized, before any enrichment. Never add a key to Observation or its archive.
internal static class LocalAwgRetry
{
    internal sealed record Stamp(DateTimeOffset AvailableAt, byte[] Proof);
    private const int FileLimit = 4 * 1024 * 1024;
    private static string PathFor(string directory, Observation row) =>
        Path.Combine(directory, FormattableString.Invariant($"awg-retry-{row.At.UtcDateTime:yyyy-MM-dd}.log"));
    private static string Digest(Observation row) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(row, Json.Options)));
    private static bool Eligible(Observation row) => row is
        { Source: Channel.Awg, Kind: ObservationKind.Measurement, Version: "2", CompletedAt: not null,
          State: not ProbeState.Skipped } && row.Id != Guid.Empty;

    // Structural framing only. The analyst checks which events prove outcomes.
    internal static byte[]? Decode(string? text)
    {
        if (text is not { Length: > 0 and <= 136 }) return null;
        Span<byte> data = stackalloc byte[102];
        if (!Convert.TryFromBase64String(text, data, out int n) || n < 2 || (n - 2) % 5 != 0 ||
            data[0] != 1 || data[1] > 1 || Convert.ToBase64String(data[..n]) != text) return null;
        uint previous = 0;
        bool handshake = false;
        int code = 0;
        for (int i = 2; i < n; i += 5)
        {
            code = data[i];
            uint us = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i + 1, 4));
            if (code is < 1 or > 16 || us < previous || us > 120_000_000 ||
                handshake && code < 12 || code == 16 && i + 5 != n) return null;
            if (code == 7) handshake = true;
            previous = us;
        }
        if (data[1] == 1 && code != 16) return null;
        return data[..n].ToArray();
    }

    internal static void Append(Journal journal, Observation row, string proof, TimeProvider clock)
    {
        if (!Eligible(row) || Decode(proof) == null) return;
        try
        {
            var path = PathFor(journal.DirectoryPath, row);
            if (journal.FreeBytes(journal.DirectoryPath) < Journal.WriteReserve + 256 ||
                File.Exists(path) && (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
                return;
            var digest = Digest(row);
            using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            if (file.Length > FileLimit - 256) return;
            bool torn = false;
            if (file.Length > 0)
            {
                file.Position = file.Length - 1;
                torn = file.ReadByte() != 10;
            }
            var available = clock.GetUtcNow();
            if (available < row.CompletedAt) return;
            // Delimit an unterminated tail with an invalid marker: never certify a torn line.
            string prefix = torn ? "!\n" : "";
            string line = FormattableString.Invariant($"{prefix}1|{digest}|{available.UtcTicks}|{proof}\n");
            file.Write(Encoding.ASCII.GetBytes(line));
            file.Flush(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
            or System.Security.SecurityException or CryptographicException)
        { /* Optional local detail must not change the already committed measurement. */ }
    }

    internal static Dictionary<Guid, Stamp> Read(string directory, Observation[] rows, DateTimeOffset? asOf = null)
    {
        var result = new Dictionary<Guid, Stamp>();
        var candidates = rows.Where(Eligible).GroupBy(row => row.Id).Where(g => g.Count() == 1).Select(g => g.Single());
        foreach (var day in candidates.GroupBy(row => row.At.UtcDateTime.Date))
        {
            try
            {
                string path = PathFor(directory, day.First());
                if (!File.Exists(path) || (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
                    continue;
                using var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (input.Length > FileLimit) continue;
                var bytes = new byte[(int)input.Length];
                input.ReadExactly(bytes);
                var index = day.ToDictionary(Digest);
                var conflicts = new HashSet<Guid>();
                var rest = bytes.AsSpan();
                while (rest.IndexOf((byte)10) is int length && length >= 0)
                {
                    var line = rest[..length];
                    rest = rest[(length + 1)..];
                    if (length is 0 or > 223) continue;
                    var parts = Encoding.ASCII.GetString(line).Split('|');
                    if (parts.Length != 4 || parts[0] != "1" || !index.TryGetValue(parts[1], out var row) ||
                        conflicts.Contains(row.Id) || !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out long ticks) ||
                        ticks.ToString(CultureInfo.InvariantCulture) != parts[2] || ticks < row.CompletedAt!.Value.UtcTicks ||
                        ticks > (asOf ?? DateTimeOffset.MaxValue).UtcTicks || Decode(parts[3]) is not { } proof) continue;
                    var stamp = new Stamp(new DateTimeOffset(ticks, TimeSpan.Zero), proof);
                    if (result.TryGetValue(row.Id, out var previous))
                    {
                        if (!previous.Proof.AsSpan().SequenceEqual(proof))
                        {
                            result.Remove(row.Id);
                            conflicts.Add(row.Id);
                            continue;
                        }
                        if (previous.AvailableAt <= stamp.AvailableAt) continue;
                    }
                    result[row.Id] = stamp;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                or System.Security.SecurityException or CryptographicException) { }
        }
        return result;
    }
}
