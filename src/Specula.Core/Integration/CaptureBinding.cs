namespace Specula.Multinode;

// D0.1 checks the exact bytes that C4 has already parsed, before signing or indexing.
// A self-contained C4 demo has synthetic rows without a C1 runtime.
internal static class CaptureBinding
{
    internal static void Verify(Capture capture, List<SourceLine> lines, bool requireRuntime)
    {
        static bool Tagged(SourceLine line) => line.Row.Evidence is { } e &&
            e.Keys.Any(k => k.Equals("nodeId", StringComparison.OrdinalIgnoreCase) ||
                            k.Equals("collectionSessionId", StringComparison.OrdinalIgnoreCase));
        if (!lines.Any(Tagged) && (!requireRuntime || capture.DataClass == DataClass.Synthetic)) return;
        foreach (var line in lines)
        {
            var evidence = line.Row.Evidence;
            if (evidence is null || !Matches("nodeId", capture.NodeId) ||
                !Matches("collectionSessionId", capture.CollectionSessionId))
                throw new InvalidDataException($"Строка {line.Number}. Нужен один подтверждённый узел и сеанс. Для старого файла используйте legacy.");

            bool Matches(string name, Guid expected) =>
                evidence!.Keys.Count(k => k.Equals(name, StringComparison.OrdinalIgnoreCase)) == 1 &&
                evidence.TryGetValue(name, out var value) && Guid.TryParseExact(value, "D", out var id) && id == expected;
        }
    }
}
