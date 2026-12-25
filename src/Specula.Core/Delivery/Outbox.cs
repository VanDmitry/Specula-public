using System.IO.Compression;
using System.Text.Json;

namespace Specula.Delivery;

public sealed record Upload(Guid Node, string Part, string Sha256, byte[] Body);
internal sealed partial class Outbox(RuntimeState home, Guid node, DateTimeOffset consentUtc)
{
    private readonly string _root = Path.Combine(home.Root, "exchange", "field", node.ToString("N"),
        consentUtc.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture));
    private string Pending(string part) => Path.Combine(_root, part + ".gz");
    private string SealFile(string part) => Path.Combine(_root, part + ".sha256");
    private string Receipt(string part) => Path.Combine(_root, part + ".ack");
    private static void Regular(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
    }

    private static void WriteNew(string path, byte[] bytes)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes);
                file.Flush(true);
            }
            File.Move(temporary, path);
        }
        finally { File.Delete(temporary); }
    }

    private void Stage(string segment, int part, MemoryStream raw)
    {
        string id = FieldArchive.PartId(node, segment, part);
        using var buffer = new MemoryStream();
        using (var writer = new GZipStream(buffer, CompressionLevel.Fastest, true))
            writer.Write(raw.GetBuffer(), 0, (int)raw.Length);
        byte[] bytes = buffer.ToArray();
        string sha = FieldArchive.Digest(bytes);
        if (File.Exists(Receipt(id)))
        {
            VerifyReceipt(id,sha);
            return;
        }
        if (File.Exists(SealFile(id)))
        {
            if (ReadHash(id) != sha) throw new InvalidDataException("Содержимое сегмента изменилось.");
        }
        else WriteNew(SealFile(id),System.Text.Encoding.ASCII.GetBytes(sha));
        if (File.Exists(Pending(id)))
        {
            if (Read(id).Sha256 != sha) throw new InvalidDataException("Конфликт локальной очереди.");
            return;
        }
        if (new DriveInfo(Path.GetPathRoot(_root)!).AvailableFreeSpace < Journal.WriteReserve + bytes.Length)
            throw new IOException("Недостаточно места для очереди.");
        WriteNew(Pending(id), bytes);
    }

    // Only closed local segments. A corrupt or private record blocks that segment, never the writer.
    internal void Enqueue(string segment, CancellationToken token)
    {
        if (segment != Path.GetFileName(segment) || !Journal.TrySegment(segment, out var day, out _, out bool archive)
            || !archive || day < DateOnly.FromDateTime(consentUtc.UtcDateTime)) throw new InvalidDataException();
        CheckFolders(create:true);
        string file = Path.Combine(home.JournalPath, segment);
        Regular(home.JournalPath);
        Regular(file);
        var stamp = new FileInfo(file);
        string done = Path.Combine(_root,segment+".staged");
        var fingerprint = FormattableString.Invariant($"{stamp.Length}/{stamp.LastWriteTimeUtc.Ticks}");
        if (File.Exists(done))
        {
            Regular(done);
            if (File.ReadAllText(done)!=fingerprint) throw new InvalidDataException("Закрытый архив изменён.");
            return;
        }
        using var source = File.OpenRead(file);
        using var zip = new GZipStream(source, CompressionMode.Decompress);
        using var raw = new MemoryStream();
        int part = 0, length = 0, excluded = 0;
        // A node may join midway through a local observation day. Keep original
        // bytes on disk. No pre-enrolment record may enter the transport copy.
        string Key() => excluded==0 ? segment : FormattableString.Invariant($"{segment}/{consentUtc.UtcTicks}");
        var line = new byte[ObservationParameters.RecordBytes];
        var block = new byte[65536];
        int n;
        while ((n = zip.Read(block)) != 0)
        {
            token.ThrowIfCancellationRequested();
            for (int i=0; i<n; i++)
            {
                if (block[i] != '\n')
                {
                    if (length == line.Length) throw new InvalidDataException();
                    line[length++] = block[i];
                    continue;
                }
                if (day == DateOnly.FromDateTime(consentUtc.UtcDateTime))
                {
                    using var item = JsonDocument.Parse(line.AsMemory(0,length));
                    if (!item.RootElement.TryGetProperty("at",out var at) || at.ValueKind!=JsonValueKind.String ||
                        !at.TryGetDateTimeOffset(out var instant) || instant.Offset!=TimeSpan.Zero ||
                        DateOnly.FromDateTime(instant.UtcDateTime)!=day) throw new InvalidDataException();
                    if (instant < consentUtc)
                    {
                        excluded++;
                        length=0;
                        continue;
                    }
                }
                var row = FieldArchive.Validate(line.AsSpan(0,length),node);
                if (row.At < consentUtc || DateOnly.FromDateTime(row.At.UtcDateTime) != day)
                    throw new InvalidDataException();
                if (raw.Length + length + 1 > FieldArchive.MaxPlain)
                {
                    Stage(Key(),part++,raw);
                    raw.SetLength(0);
                }
                raw.Write(line,0,length);
                raw.WriteByte((byte)'\n');
                length = 0;
            }
        }
        if (length != 0 || raw.Length == 0 && excluded==0) throw new InvalidDataException();
        if (raw.Length>0) Stage(Key(),part,raw);
        if (excluded!=0)
            Checkpoint.Replace(done+".local",JsonSerializer.SerializeToUtf8Bytes(new { excluded },Json.Options));
        WriteNew(done,System.Text.Encoding.ASCII.GetBytes(fingerprint));
    }

    internal IEnumerable<string> Parts()
    {
        var index=Scan(default,true);
        if(index.Held!=0) throw new InvalidDataException("Нужна проверка очереди.");
        return index.Pending;
    }

    internal FileStream OpenBody(string id)
    {
        if (id.Length != 64 || !id.All(char.IsAsciiHexDigit)) throw new InvalidDataException();
        var file = Pending(id);
        Regular(_root);
        Regular(file);
        // Inspection must not block removal of an acknowledged transport copy.
        return File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
    }

    internal Upload Read(string id)
    {
        using var stream = OpenBody(id);
        if (stream.Length is < 18 or > FieldArchive.MaxWire) throw new InvalidDataException();
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        string hash=FieldArchive.Digest(bytes);
        if (hash!=ReadHash(id)) throw new InvalidDataException("Повреждение пакета очереди.");
        FieldArchive.Verify(bytes, node);
        return new(node, id, hash, bytes);
    }

    internal void Acknowledge(Upload part, StorageReceipt ack)
    {
        if (part.Node != node || ack != new StorageReceipt(node,part.Part,part.Sha256) ||
            Read(part.Part).Sha256 != part.Sha256) throw new InvalidDataException("Квитанция не соответствует пакету.");
        WriteNew(Receipt(part.Part), JsonSerializer.SerializeToUtf8Bytes(ack,Json.Options));
        // The journal archive is never deleted. This file is the redundant transport copy.
        File.Delete(Pending(part.Part));
    }
}
