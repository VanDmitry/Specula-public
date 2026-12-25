using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Specula;
using Specula.Multinode;

Console.OutputEncoding = Encoding.UTF8;
var output = new JsonSerializerOptions(Json.Options) { WriteIndented = true };
void Print(object value) => Console.WriteLine(JsonSerializer.Serialize(value, output));
T Read<T>(string file) => Contract.Parse<T>(File.ReadAllBytes(file));
Archive Store() => new(args[1], Read<Participant[]>(args[2]), requireRuntime: true);

Timeline View()
{
    var kind = Contract.Parse<DataClass>(JsonSerializer.SerializeToUtf8Bytes(args[3]));
    var perspective = Contract.Parse<Perspective>(JsonSerializer.SerializeToUtf8Bytes(args[4]));
    var until = Contract.Parse<DateTimeOffset>(JsonSerializer.SerializeToUtf8Bytes(args[5]));
    return Replay.At(Store().Load(), kind, until, perspective);
}

try
{
    switch (args)
    {
        case ["demo", var path]:
            Print(Demo.Create(path));
            break;
        case ["legacy", var journal, var classification]:
            var dataClass = Contract.Parse<DataClass>(JsonSerializer.SerializeToUtf8Bytes(classification));
            Print(Legacy.Inspect(journal, dataClass));
            break;
        case ["seal", var input, var context, var privateKey, var destination]:
            using (var signer = ECDsa.Create())
            {
                signer.ImportFromPem(File.ReadAllText(privateKey));
                Print(Packages.Seal(input, destination, Read<Capture>(context), signer, DateTimeOffset.UtcNow, requireRuntime: true));
            }
            break;
        case ["import", _, _, var package]:
            Print(Store().Import(package));
            break;
        case ["verify", _, _]:
            var snapshot = Store().Load();
            Print(new { Count = snapshot.Entries.Count, snapshot.Receipts });
            break;
        case ["replay", _, _, _, _, _]:
            Print(View());
            break;
        case ["summary", _, _, _, _, _]:
            var view = View();
            Print(view.Series.Select((s, index) => new
            {
                index, s.Points[0].Entry.Receipt.Alias, s.Key, s.Statistics, s.Gaps, s.Stale, s.LastResultAt,
                s.Incidents, s.SimulatedSignals, view.Algorithm, view.AsOf, view.Perspective
            }));
            break;
        case ["compare", _, _, _, _, _, var left, var right, var ms]:
            var series = View().Series;
            int Index(string s) => int.Parse(s, NumberStyles.None, CultureInfo.InvariantCulture);
            Print(Compare.Channels(series[Index(left)], series[Index(right)], Index(ms)));
            break;
        case ["evaluate", _, _, _, _, _, var plan]:
            Print(Validation.Evaluate(View(), Read<Study>(plan)));
            break;
        default:
            Console.Error.WriteLine("""
                Specula.C4 demo NEW_DIR
                Specula.C4 legacy JOURNAL.jsonl[.gz] CLASS
                Specula.C4 seal JOURNAL.jsonl CAPTURE.json SIGNER.pem NEW_DIR
                Specula.C4 import STORE TRUST.json PACKAGE_DIR
                Specula.C4 verify STORE TRUST.json
                Specula.C4 replay|summary STORE TRUST.json CLASS VIEW UNTIL_UTC
                Specula.C4 compare STORE TRUST.json CLASS VIEW UNTIL_UTC LEFT_INDEX RIGHT_INDEX TOLERANCE_MS
                Specula.C4 evaluate STORE TRUST.json CLASS VIEW UNTIL_UTC STUDY.json
                CLASS = synthetic|experimental|field   VIEW = source|receiver
                """);
            return args is [] or ["--help"] ? 0 : 2;
    }
    return 0;
}
catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or JsonException
    or CryptographicException or UnauthorizedAccessException or FormatException or OverflowException or IndexOutOfRangeException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
