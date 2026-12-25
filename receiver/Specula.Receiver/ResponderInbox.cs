using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver;

// Source identity is resolved from the centre's private registry, never from a report.
public sealed record ResponderGrant(SshSource Source,string Verifier);
public sealed class ResponderInbox : IDisposable
{
    readonly Dictionary<string,(ResponderGrant Grant,SshReports Store)> sources=new();
    public static ResponderInbox? Open(string accessDirectory,string data)
    {
        string path=Path.Combine(accessDirectory,"responders.json");
        if (!File.Exists(path)) return null;
        var file=new FileInfo(path);
        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length is <1 or >8192)
            throw new InvalidDataException();
        var grants=Wire.Decode<ResponderGrant[]>(File.ReadAllBytes(path));
        return new ResponderInbox(data,grants);
    }

    public ResponderInbox(string data,ResponderGrant[] grants)
    {
        if (grants.Length is <1 or >2 || grants.Any(g=>g?.Source==null || g.Verifier is not {Length:64} ||
            !g.Verifier.All(char.IsAsciiHexDigit)) || grants.Select(g=>g.Source.Id).Distinct().Count()!=grants.Length ||
            grants.Select(g=>g.Source.Role).Distinct().Count()!=grants.Length ||
            grants.Select(g=>g.Source.Endpoint).Distinct().Count()!=grants.Length ||
            grants.Select(g=>g.Verifier).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=grants.Length ||
            !Path.IsPathFullyQualified(data) || Directory.CreateDirectory(data).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException();
        try
        {
            foreach(var grant in grants)
                sources.Add(grant.Source.Role,(grant,new SshReports(data,grant.Source)));
        }
        catch { Dispose(); throw; }
    }

    public SshSource? Authenticate(string header)
    {
        if (header.Length!=71 ||
            !header.StartsWith("Bearer ",StringComparison.Ordinal) || !header[7..].All(char.IsAsciiHexDigit))
            return null;
        var hash=SHA256.HashData(Encoding.ASCII.GetBytes(header[7..]));
        SshSource? matched=null;
        foreach (var bound in sources.Values)
            if (CryptographicOperations.FixedTimeEquals(hash,Convert.FromHexString(bound.Grant.Verifier)))
                matched=bound.Grant.Source;
        return matched;
    }

    public SshAck? Receive(SshSource source,byte[] body)
    {
        if (!sources.TryGetValue(source.Role,out var bound) || source!=bound.Grant.Source)
            throw new UnauthorizedAccessException();
        if (body.Length is 0 or >16384) throw new InvalidDataException();
        var report=Wire.Decode<SshReport>(body);
        if (!body.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(report,Wire.Options)))
            throw new InvalidDataException();
        return bound.Store.Accept(source,report);
    }

    public void Dispose()
    {
        foreach(var entry in sources.Values) entry.Store.Dispose();
    }
}
