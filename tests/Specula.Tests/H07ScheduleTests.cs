namespace Specula.Tests;

public sealed class H07ScheduleTests
{
    private static Observation Sample(int slot, ProbeState state, string code, string source = Channel.Awg) =>
        Observation.Create(Guid.NewGuid(), DateTimeOffset.UnixEpoch.AddMinutes(3 * slot),
            ObservationKind.Measurement, source, "2", new ProfileKey("lab", "fixture", "v1"), state, code);

    private static Observation Plan(int slot, string source = Channel.Awg) =>
        Sample(slot, ProbeState.Skipped, "fresh_not_due", source);

    private static Observation Fail(int slot, string source = Channel.Awg) =>
        Sample(slot, ProbeState.Failed, source == Channel.Awg ? "handshake_timeout" : "tcp_failed", source);

    [Theory]
    [InlineData(Channel.Awg)]
    [InlineData(Channel.Xray)]
    public void ReplayCountsActualAttemptsAcrossControlOnlyRounds(string channel)
    {
        var third = Fail(4, channel);
        var recovery = Sample(8, ProbeState.Healthy, "https_verified", channel);
        var result = Research.Replay(new[] {
            Fail(0, channel), Plan(1, channel), Fail(2, channel), Plan(3, channel),
            third, Plan(5, channel), Fail(6, channel), Plan(7, channel), recovery
        });
        var incident = Assert.Single(result.Incidents);
        Assert.Equal(third.At, incident.SustainedFailure);
        Assert.Equal(recovery.At, incident.Recovered);
    }

    [Theory]
    [InlineData(ProbeState.Skipped, "peer_busy")]
    [InlineData(ProbeState.Skipped, "unconfigured")]
    [InlineData(ProbeState.Unavailable, "agent_inconclusive")]
    [InlineData(ProbeState.Unavailable, "fresh_not_due")]
    public void MissingEvidenceInterruptsStreakWithoutRecovery(ProbeState state, string code)
    {
        var tracker = Research.Replay(new[] { Fail(0), Fail(1), Sample(2, state, code), Fail(3), Fail(4) });
        var incident = Assert.Single(tracker.Incidents);
        Assert.Null(incident.SustainedFailure);
        Assert.Null(incident.Recovered);
        var third = Fail(5);
        Assert.Equal("sustained_failure", Assert.Single(tracker.Accept(third)).Code);
        Assert.Equal(third.At, Assert.Single(tracker.Incidents).SustainedFailure);
    }

    [Fact]
    public void PlanDoesNotCreateAnIncidentAndOtherChannelsCannotAdvanceIt()
    {
        var tracker = new DiagnosticTracker();
        Assert.Empty(tracker.Accept(Plan(0)));
        Assert.Empty(tracker.Incidents);
        tracker.Accept(Fail(1));
        tracker.Accept(Fail(1, Channel.Xray));
        Assert.Empty(tracker.Accept(Plan(2)));
        tracker.Accept(Fail(3));
        Assert.All(tracker.Incidents, i => Assert.Null(i.SustainedFailure));
        Assert.Equal("sustained_failure", Assert.Single(tracker.Accept(Fail(5))).Code);
        Assert.Empty(tracker.Accept(Fail(7)));
    }

    [Fact]
    public void ARealSuccessClosesTheFirstEpisode()
    {
        var tracker = Research.Replay(new[] {
            Fail(0), Plan(1), Fail(2), Plan(3), Sample(4, ProbeState.Healthy, "https_verified"),
            Plan(5), Fail(6)
        });
        Assert.Collection(tracker.Incidents,
            first => { Assert.NotNull(first.Recovered); Assert.Null(first.SustainedFailure); },
            second => { Assert.Null(second.Recovered); Assert.Null(second.SustainedFailure); });
    }
}
