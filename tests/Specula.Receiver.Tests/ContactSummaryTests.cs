using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed class ContactSummaryTests
{
    readonly Guid node=Guid.NewGuid();
    readonly DateTimeOffset start=new(2026,12,17,20,59,59,TimeSpan.Zero);

    [Fact]
    public void DelayedReceiptDoesNotAcknowledgeASecondAttemptOrAnArchive()
    {
        var a=new BeatStamp(Guid.NewGuid(),start.AddSeconds(1));
        var b=new BeatStamp(Guid.NewGuid(),start.AddSeconds(301));
        var current=new ContactState(node,start).Confirm(new(node,a.Beat,a.SentUtc),a.Beat,a.SentUtc,b.SentUtc);
        var result=ContactSummary.Describe(current,new(node,[a,b]),b.SentUtc);
        Assert.Equal(1,result.RecentWithoutConfirmation);
        Assert.Equal(b.SentUtc,result.AttemptUtc);
        Assert.Equal(a.SentUtc,result.ConfirmedUtc);
        Assert.False(result.Stale);
        Assert.Contains("18.12.2026 00:00:00",result.Display());
        Assert.DoesNotContain(node.ToString(),result.Display());
        Assert.DoesNotContain(a.Beat.ToString(),result.Display());
        Assert.Contains("отдельно",result.Display());
        var next=current.Confirm(new(node,b.Beat,b.SentUtc),b.Beat,b.SentUtc,b.SentUtc);
        Assert.Equal(0,ContactSummary.Describe(next,new(node,[a,b]),b.SentUtc).RecentWithoutConfirmation);
        Assert.True(ContactSummary.Describe(next,new(node,[a,b]),b.SentUtc.AddMinutes(11)).Stale);
    }

    [Fact]
    public void MissingHistoryAndWindowTruncationAreDistinct()
    {
        var state=new ContactState(node,start);
        var empty=ContactSummary.Describe(state,new(node,[]),start);
        Assert.Null(empty.AttemptUtc);
        Assert.Null(empty.ConfirmedUtc);
        var rows=Enumerable.Range(1,288).Select(i=>new BeatStamp(Guid.NewGuid(),start.AddMinutes(i*5))).ToArray();
        var full=ContactSummary.Describe(state,new(node,rows),rows[^1].SentUtc);
        Assert.True(full.Stale);
        Assert.True(full.WindowLimited);
        Assert.Contains("не менее 288",full.Display());
    }

    [Fact]
    public void InvalidOrMixedSnapshotsCannotShowSuccess()
    {
        var stamp=new BeatStamp(Guid.NewGuid(),start.AddSeconds(1));
        var state=new ContactState(node,start).Confirm(new(node,stamp.Beat,stamp.SentUtc),stamp.Beat,
            stamp.SentUtc,stamp.SentUtc);
        foreach (var bad in new Flight[]{new(node,[]),new(Guid.NewGuid(),[stamp]),new(node,[stamp,stamp]),
            new(node,[stamp with {Beat=Guid.NewGuid()}]),new(node,[stamp with {SentUtc=start}])})
            Assert.Throws<InvalidDataException>(()=>ContactSummary.Describe(state,bad,stamp.SentUtc));
    }
}
