using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Specula.Multinode;

namespace Specula.Tests;

public sealed class D01RuntimeTests : IDisposable
{
    private readonly RuntimeState _home = new(Directory.CreateTempSubdirectory("d01-runtime-").FullName);
    private readonly Settings _profile;
    private readonly Guid _node;
    public void Dispose() => Directory.Delete(_home.Root, true);

    public D01RuntimeTests()
    {
        _node = _home.Initialize();
        _home.Decide(_node, "accepted");
        _home.EnsureProfile();
        _profile = new Settings { DnsName = "observer.invalid",
            Ssh = new("192.0.2.1", "demo", Path.Combine(_home.Root, "known_hosts")) };
    }

    private void Allow()
    {
        LocalObservation.SaveChoice(_home, _profile, true);
        RuntimeState.SaveConfig(_home.Config, _profile);
        LocalObservation.Authorize(_home, _profile);
    }

    [Fact]
    public void PassiveAndExistingSshHaveNoImplicitDns()
    {
        var ssh = _profile with { DnsName = null };
        LocalObservation.Authorize(_home, ssh);
        Assert.NotEqual(ssh.Profile, _profile.Profile);
        Assert.Equal(new[] { Channel.Network, Channel.Server },
            RuntimePaths.CreateProbes(ssh).Where(p => p.Available).Select(p => p.Id));
        Assert.Equal(Channel.Network, RuntimePaths.CreateProbes(_profile, true).Single(p => p.Available).Id);
        RuntimeState.SaveConfig(_home.Config, _profile);
        Assert.Throws<InvalidDataException>(() => LocalObservation.Authorize(_home, _profile));
        Assert.False(_home.CanTransmit);
    }

    [Theory]
    [InlineData("dns")]
    [InlineData("ssh")]
    [InlineData("faster")]
    [InlineData("interval")]
    [InlineData("withdraw")]
    [InlineData("damaged")]
    [InlineData("decision")]
    [InlineData("other-node")]
    [InlineData("config")]
    public void DnsChoiceIsScopedAndNotRecoverable(string change)
    {
        Allow();
        var profile = change switch {
            "dns" => _profile with { DnsName = "different.invalid" },
            "ssh" => _profile with { Ssh = _profile.Ssh! with { Port = 2200 } },
            "faster" => _profile with { Mode = MonitorMode.Incident },
            "interval" => _profile with { ControlIntervalSeconds = 360 },
            _ => _profile
        };
        RuntimeState.SaveConfig(_home.Config, profile);
        var path = _home.PathFor("dns-choice");
        File.Copy(path, path + ".1");
        if (change == "config") File.Delete(_home.Config);
        if (change == "damaged") File.WriteAllText(path, "{");
        if (change == "withdraw") _home.Decide(_node, "withdrawn");
        if (change == "decision") LocalObservation.SaveChoice(_home, _profile, false);
        if (change == "other-node") Checkpoint.Save(_home.PathFor("node"), new Node(Guid.NewGuid()));
        Assert.Throws<InvalidDataException>(() => LocalObservation.Authorize(_home, profile));
    }

    [Fact]
    public void HttpsChecksRequireTargetsAndNeverEnableAgents()
    {
        var web = new HttpsTarget(new("https://test.invalid"), "192.0.2.1");
        var direct = web with { ConnectAddress = "192.0.2.2", SourceAddress = "192.0.2.3", InterfaceIndex = 1 };
        var agent = new AgentTarget(Path.Combine(_home.Root, "none.exe"), Path.Combine(_home.Root, "none.json"),
            "192.0.2.1", "192.0.2.3", 1, "192.0.2.2", 443);
        var settings = new Settings { Direct = direct, Working = web };
        var active = RuntimePaths.CreateProbes(settings);
        Assert.Equal(new[]{Channel.Network, Channel.Internet, Channel.Working}, active.Where(x => x.Available).Select(x => x.Id));
        Assert.Single(RuntimePaths.CreateProbes(settings, true), x => x.Available);
        Assert.False(RuntimeState.Permitted(new Decision(1, _node, "c1-local-1", "accepted", DateTimeOffset.UtcNow),
            _node, DateTimeOffset.UtcNow));
        foreach (var s in new[] { new Settings { Working = direct },
            new Settings { AmneziaWg = agent }, new Settings { Xray = agent } })
            Assert.Throws<InvalidDataException>(() => LocalObservation.Authorize(_home, s));
    }

    private sealed class FakeSsh : IProbe
    {
        public string Id => Channel.Server;
        public Task<ProbeResult> MeasureAsync(Guid round, CancellationToken token) =>
            Task.FromResult(new ProbeResult(ProbeState.Unavailable, "ssh_unavailable"));
    }

    [Theory]
    [InlineData("answered")]
    [InlineData("resolver_error")]
    [InlineData("cancelled")]
    public async Task OneDnsAndOneSshInSameRound(string outcome)
    {
        Allow();
        int calls = 0;
        Task<IPAddress[]> Resolve(string name, CancellationToken cancel)
        {
            calls++;
            Assert.Equal(_profile.DnsName, name);
            if (outcome == "resolver_error") throw new SocketException();
            if (outcome == "cancelled") return Task.Delay(Timeout.Infinite, cancel)
                .ContinueWith<IPAddress[]>(_ => throw new OperationCanceledException(cancel), TaskScheduler.Default);
            return Task.FromResult(new[] { IPAddress.Loopback });
        }
        var config = _profile with { TimeoutSeconds = 2 };
        LocalObservation.SaveChoice(_home, config, true);
        RuntimeState.SaveConfig(_home.Config, config);
        var windows = new WindowsProbe(config.DnsName, (name, token) =>
            LocalObservation.ResolveAsync(_home, config, name, token, Resolve));
        var journal = new Journal(_home.JournalPath, config.DailyLogBytes);
        var collector = new Collector(config, journal, [windows, new FakeSsh()], runtime: _home);
        await collector.RunAsync(true, null, default);
        var rows = (await HistoryTools.LoadAsync(journal, DateTimeOffset.UtcNow.AddMinutes(-2),
            DateTimeOffset.UtcNow.AddMinutes(1))).Where(x => x.Kind == ObservationKind.Measurement).ToArray();
        Assert.Equal(2, rows.Length);
        Assert.Single(rows.Select(r => r.Round).Distinct());
        Assert.Equal("ssh_unavailable", rows.Single(r => r.Source == Channel.Server).Code);
        Assert.Equal(outcome, rows.Single(r => r.Source == Channel.Network).Evidence!["dns_status"]);
        Assert.Equal("blocked", (await windows.MeasureAsync(Guid.NewGuid(), default)).Evidence!["dns_status"]);
        Assert.Equal(1, calls);
        Assert.All(rows, r => Assert.Equal(_node.ToString(), r.Evidence!["nodeId"]));
        var session = Guid.Parse(rows[0].Evidence!["collectionSessionId"]);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Capture cap = new(_node, "isp", "lan", DataClass.Synthetic, session, "test", 50, 180, 300);
        var package = Path.Combine(_home.Root, "capture");
        Packages.Seal(Directory.GetFiles(_home.JournalPath, "*.jsonl").Single(), package, cap, key,
            DateTimeOffset.UtcNow, requireRuntime: true);
        var archive = new Archive(Path.Combine(_home.Root, "local"),
            [new(_node, "NodeA", "isp", "lan", cap.DataClass, Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()))],
            requireRuntime: true);
        Assert.True(archive.Import(package).Added >= 2);
        Assert.Equal(0, archive.Import(package).Added);
        Assert.Equal(2, archive.Load().Entries.Count(e => e.Row.Kind == ObservationKind.Measurement));
    }

    [Fact]
    public async Task WithdrawalCancelsPendingResolver()
    {
        Allow();
        Task? resolver = null;
        CancellationToken received = default;
        var pending = LocalObservation.ResolveAsync(_home, _profile, _profile.DnsName!, default,
            async (_, token) => {
                // Observe the wait itself. Its continuation can dispose a separate
                // registration before cancellation reaches that callback.
                received = token;
                resolver = Task.Delay(Timeout.Infinite, token);
                await resolver;
                return [];
            });
        Assert.NotNull(resolver);
        Assert.False(resolver.IsCompleted);
        LocalObservation.SaveChoice(_home, _profile, false);
        await Assert.ThrowsAsync<InvalidDataException>(() => pending.WaitAsync(TimeSpan.FromSeconds(4)));
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => resolver.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(received.IsCancellationRequested);
        Assert.Equal(received, error.CancellationToken);
        Assert.True(resolver.IsCanceled);
    }
}
