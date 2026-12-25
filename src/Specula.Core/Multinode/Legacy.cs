using System.Buffers.Binary;
using System.IO.Compression;

namespace Specula.Multinode;

// Unattributed legacy rows are scoped by the payload hash and never enter a node's baseline.
public sealed record LegacySet(string FileSha256, string PayloadSha256, DataClass DeclaredClass,
    int Count, int UnknownCompletion, Guid[] RecordIds);

public static class Legacy
{
    internal static (string FileHash, byte[] Payload) Read(string path)
    {
        byte[] source = Packet.Read(path, Packet.Limit);
        string digest = Contract.Hash(source);
        if (!path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)) return (digest, source);
        using var gzip = new GZipStream(new MemoryStream(source), CompressionMode.Decompress);
        using var output = new MemoryStream();
        byte[] buffer = new byte[65536];
        int n;
        while ((n = gzip.Read(buffer)) > 0)
        {
            Contract.Require(output.Length + n <= Packet.Limit, "Превышен размер распакованного журнала.");
            output.Write(buffer, 0, n);
        }
        Contract.Require(source.Length >= 18 && BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan(^4)) == output.Length,
            "Незавершённый или составной GZip.");
        return (digest, output.ToArray());
    }

    public static LegacySet Inspect(string path, DataClass declaredClass)
    {
        Contract.Require(Enum.IsDefined(declaredClass), "Укажите класс данных.");
        var (digest, payload) = Read(path);
        var rows = Packet.Validate(payload, declaredClass, DateTimeOffset.MaxValue);
        return new(digest, Contract.Hash(payload), declaredClass, rows.Count,
            rows.Count(x => x.Row is { Kind: ObservationKind.Measurement, CompletedAt: null }),
            rows.Select(x => x.Row.Id).ToArray());
    }
}
