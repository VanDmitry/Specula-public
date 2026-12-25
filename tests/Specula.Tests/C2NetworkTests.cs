using System.Net;

namespace Specula.Tests;

public sealed class C2NetworkTests
{
    [Theory]
    [InlineData(Channel.Awg, "udp_attempt", "handshake_timeout", 788)]
    [InlineData(Channel.Xray, "tcp_attempt", "tcp_failed", 0)]
    public void SeparateProbeFailureSourceAndSkip(string channel, string stage, string code, int sent)
    {
        AgentRequest request = new(1, Guid.NewGuid(), channel, "192.0.2.10", 17, "198.51.100.4", 443, "198.51.100.4");
        AgentReply reply = new(1, request.Nonce, channel, "1", "failed", code, request.SourceAddress, 17,
            request.Destination, 443, true, true, true, null, null, sent, 0, 1, stage);
        ProbeResult Read(AgentReply r) => AgentProbe.Interpret(request, r);

        Assert.Equal(ProbeState.Failed, Read(reply).State);
        Assert.Equal("17", Read(reply).Evidence!["interface_index"]);
        Assert.Equal(ProbeState.Unavailable, Read(reply with { Attempts = 0 }).State);
        Assert.Equal(ProbeState.Unavailable, Read(reply with { InterfaceIndex = 14 }).State);
        Assert.Equal(ProbeState.Unavailable, Read(reply with { Stage = "https_verified" }).State);
        if (channel == Channel.Awg)
            Assert.Equal(ProbeState.Unavailable, Read(reply with { SentBytes = 0 }).State);
        var busy = reply with { Status = "skipped", Code = "agent_busy", Attempts = 0, SentBytes = 0, Stage = null };
        Assert.Equal(ProbeState.Skipped, Read(busy).State);
        Assert.Equal(ProbeState.Unavailable, Read(busy with { SentBytes = 1 }).State);

        var ok = reply with { Status = "ok", Code = null, SentBytes = 12, ReceivedBytes = 43,
            ObservedAddress = request.ExpectedAddress, HttpsMs = 20 };
        Assert.Equal(ProbeState.Unavailable, Read(ok).State);
        ok = ok with { Stage = "https_verified", HttpStatus = 200 };
        Assert.Equal(ProbeState.Healthy, Read(ok).State);
        Assert.Equal(ProbeState.Unavailable,Read(ok with { HttpStatus=302 }).State);
        Assert.Equal(ProbeState.Unavailable,Read(ok with { HttpStatus=null }).State);
        Assert.Equal(ProbeState.Unavailable,Read(ok with { Stage=null }).State);
        Assert.Equal(ProbeState.Unavailable,Read(reply with { Stage=null }).State);
        Assert.Equal(ProbeState.Unavailable,Read(reply with { Code="agent_probe_failed" }).State);
        Assert.False(Read(reply with { HttpsMs=100 }).Metrics!.ContainsKey("https_ms"));
        Assert.Equal(ProbeState.Unavailable, Read(ok with { HttpsMs = double.NaN }).State);
        Assert.Equal(ProbeState.Unavailable, Read(ok with { ReceivedBytes = 0 }).State);
        Assert.Equal("unexpected_egress", Read(ok with { ObservedAddress = "203.0.113.1" }).Code);
    }

    // Offline reference for C5. This fixture has no sender and cannot grant a production permit.
    private sealed record Flow(string Name, IPAddress Remote, int Port, int Pid, Guid Socket,
        long NetworkEpoch, int PhysicalIndex, int RouteIndex, int LocalIndex, Guid Nonce);
    private sealed record Proof(Flow Challenge, Flow Current, IPAddress[] Dns, IPAddress? Physical,
        IPAddress? Vpn, IPAddress? Peer, Guid ReturnedNonce, bool TrustedTls, bool ExeVerified,
        bool NoProxyOrRedirect, bool PeerFromSocket, bool ReferencesVerified, bool GuardActive,
        TimeSpan Age, TimeSpan Lifetime);

    private sealed class OneShot
    {
        private int consumed;

        public bool Consistent(Proof p)
        {
            var f = p.Challenge;
            return Interlocked.Exchange(ref consumed, 1) == 0 &&
                f.Name is "vpn.example" or "backup.example" && f.Port == 443 &&
                f.Pid > 0 && f.Socket != Guid.Empty && f.NetworkEpoch > 0 && f == p.Current &&
                p.Dns.Contains(f.Remote) && f.Remote.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                f.PhysicalIndex > 0 && f.RouteIndex == f.PhysicalIndex && f.LocalIndex == f.PhysicalIndex &&
                f.Nonce != Guid.Empty && f.Nonce == p.ReturnedNonce && p.TrustedTls && p.ExeVerified &&
                p.NoProxyOrRedirect && p.PeerFromSocket && p.ReferencesVerified && p.GuardActive &&
                p.Physical is not null && p.Vpn is not null && p.Peer is not null &&
                p.Peer.Equals(p.Physical) && !p.Peer.Equals(p.Vpn) &&
                p.Age >= TimeSpan.Zero && p.Age < p.Lifetime && p.Lifetime <= TimeSpan.FromSeconds(10);
        }
    }

    [Theory]
    [InlineData("vpn.example")]
    [InlineData("backup.example")]
    public void DirectRouteRequiresSameFlowFreshIndependentEvidenceAndContinuousGuard(string name)
    {
        var f = new Flow(name, IPAddress.Parse("192.0.2.50"), 443, 1, Guid.NewGuid(), 1, 17, 17, 17, Guid.NewGuid());
        var physical = IPAddress.Parse("203.0.113.15");
        var p = new Proof(f, f, [f.Remote], physical, IPAddress.Parse("198.51.100.25"), physical,
            f.Nonce, true, true, true, true, true, true, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10));
        var once = new OneShot();
        Assert.True(once.Consistent(p));
        Assert.False(once.Consistent(p));
        void Reject(Proof invalid) => Assert.False(new OneShot().Consistent(invalid));
        foreach (var changed in new[] { f with { NetworkEpoch = 2 }, f with { Pid = 2 },
            f with { Socket = Guid.NewGuid() }, f with { Remote = IPAddress.Parse("192.0.2.51") },
            f with { Name = name == "vpn.example" ? "backup.example" : "vpn.example" } })
            Reject(p with { Current = changed });
        foreach (var invalid in new[] { f with { Name = name + ".example.org" }, f with { Port = 8443 },
            f with { LocalIndex = 32 }, f with { RouteIndex = 32 }, f with { PhysicalIndex = 0 } })
            Reject(p with { Challenge = invalid, Current = invalid });
        Reject(p with { Dns = [] });
        Reject(p with { Peer = p.Vpn });
        Reject(p with { Peer = IPAddress.Parse("203.0.113.99") });
        Reject(p with { Physical = null });
        Reject(p with { Vpn = null });
        Reject(p with { Vpn = physical });
        Reject(p with { ReturnedNonce = Guid.NewGuid() });
        Reject(p with { Age = p.Lifetime });
        Reject(p with { Age = TimeSpan.FromSeconds(-1) });
        Reject(p with { TrustedTls = false });
        Reject(p with { NoProxyOrRedirect = false });
        Reject(p with { ExeVerified = false });
        Reject(p with { ReferencesVerified = false });
        Reject(p with { PeerFromSocket = false });
        Reject(p with { GuardActive = false });
    }
}
