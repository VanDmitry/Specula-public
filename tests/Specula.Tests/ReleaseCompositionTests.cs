namespace Specula.Tests;

public sealed class ReleaseCompositionTests
{
    [Fact]
    public void RuntimeContainsOnlyLocalProbeImplementations()
    {
        var types = typeof(Collector).Assembly.GetTypes();
        Assert.DoesNotContain(types, t => t.Namespace?.StartsWith("Specula.Multinode", StringComparison.Ordinal) == true ||
            t.Name is "Research" or "DiagnosticTracker" or "HistoryTools" or "Simulation" or
                "CaptureBinding" or "PhaseState");
        Assert.Contains(typeof(AwgAgent), types);
        Assert.Contains(typeof(XrayAgent), types);
        Assert.False(typeof(AwgAgent).IsPublic);
        Assert.False(typeof(XrayAgent).IsPublic);
        Assert.Equal(new[] { "HttpsProbe", "SshProbe", "UnconfiguredProbe", "WindowsProbe" },
            types.Where(t => t.IsClass && typeof(IProbe).IsAssignableFrom(t)).Select(t => t.Name).Order());
        var probes = RuntimePaths.CreateProbes(new Settings());
        Assert.Equal(new[] { "windows", "direct", "working", "server", "awg-new", "xray-new" },
            probes.Select(p => p.Id));
        Assert.Equal(Channel.Network, Assert.Single(probes, p => p.Available).Id);
        Assert.Throws<InvalidDataException>(() => RuntimePaths.CreateProbes(new Settings
        {
            Direct = new(new Uri("https://example.invalid"), "192.0.2.1")
        }));
    }
}
