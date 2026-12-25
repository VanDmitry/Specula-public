using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit.Abstractions;

namespace Specula.Tests;

public sealed class CollectorPublicationTests(ITestOutputHelper output) : IDisposable
{
    private readonly RuntimeState _home = new(Directory.CreateTempSubdirectory("specula-round-").FullName);
    private readonly Settings _settings = new() { Network = "fixture", ControlIntervalSeconds = 180 };
    private string Head => Path.Combine(_home.JournalPath, "state", "collector.json");
    private Journal Log => new(_home.JournalPath, _settings.DailyLogBytes);
    public void Dispose() => Directory.Delete(_home.Root, true);

    private Guid Accept()
    {
        Guid node = _home.Initialize();
        _home.Decide(node, "accepted");
        return node;
    }

    private sealed class Sample(string id = Channel.Network) : IProbe
    {
        public string Id => id;
        public Task<ProbeResult> MeasureAsync(Guid round, CancellationToken token) =>
            Task.FromResult(new ProbeResult(ProbeState.Healthy, "synthetic"));
    }

    private class ObservedClock : TimeProvider
    {
        public readonly TaskCompletionSource<TimeSpan> Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (period == Timeout.InfiniteTimeSpan) Waiting.TrySetResult(dueTime);
            return TimeProvider.System.CreateTimer(callback, state, dueTime, period);
        }
    }

    // Open only the published head. No fallback to a previous generation, collector event or in-memory state.
    private (CollectorState State, DateTimeOffset Stamp) Read(string suffix = "")
    {
        using var file = File.Open(Head + suffix, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var json = JsonDocument.Parse(file);
        var root = json.RootElement;
        Assert.Equal(1, root.GetProperty("schema").GetInt32());
        var payload = root.GetProperty("value");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload.GetRawText()));
        Assert.Equal(Convert.ToHexString(hash), root.GetProperty("sha256").GetString());
        return (payload.Deserialize<CollectorState>(Json.Options)!, root.GetProperty("savedAtUtc").GetDateTimeOffset());
    }

    private Observation[] Rows() => Directory.EnumerateFiles(_home.JournalPath, "*.jsonl").Order()
        .SelectMany(File.ReadLines).Select(line => JsonSerializer.Deserialize<Observation>(line, Json.Options)!)
        .Where(row => row.Kind == ObservationKind.Measurement).ToArray();

    private static void AssertTail(CollectorState state, Guid node, Observation row)
    {
        Assert.Equal(node, state.NodeId);
        Assert.NotEqual(Guid.Empty, state.CollectionSessionId);
        Assert.Equal(node.ToString(), row.Evidence!["nodeId"]);
        Assert.Equal(state.CollectionSessionId.ToString(), row.Evidence["collectionSessionId"]);
        Assert.Equal(row.Id, state.LastId);
        Assert.NotNull(row.CompletedAt);
        Assert.Equal(row.CompletedAt, state.LastCompletedUtc);
    }

    private static async Task Stop(CancellationTokenSource stop, Task running)
    {
        await stop.CancelAsync();
        try { await running.WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (OperationCanceledException) when (running.IsCanceled) { }
    }

    [Fact]
    public async Task RoundVisibleBeforeWaitAndBeforeFirstMinute()
    {
        var node = Accept();
        var experiment = Guid.NewGuid();
        var clock = new ObservedClock();
        var collector = new Collector(_settings, Log, [new Sample()], clock, _home);
        using var stop = new CancellationTokenSource();
        var running = collector.RunAsync(false, experiment, stop.Token);
        try
        {
            var wait = await clock.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var first = Read().State;
            var row = Assert.Single(Rows());
            var completed = row.CompletedAt!.Value;
            bool ready = first.LastId == row.Id && first.NextControlUtc.HasValue &&
                first.AnalysisWindow == null;
            output.WriteLine($"At wait: tail={first.LastId == row.Id}, schedule={first.NextControlUtc.HasValue}, " +
                $"window={first.AnalysisWindow?.Length}, wait={wait.TotalSeconds:F4}s");

            // On a regression observe the real timer once, without cancelling into the final save.
            var elapsed = Stopwatch.StartNew();
            var head = Read();
            while (head.State.LastId != row.Id && elapsed.Elapsed < TimeSpan.FromSeconds(65))
            {
                await Task.Delay(elapsed.Elapsed.TotalSeconds < 58 ? 100 : 2);
                head = Read();
            }
            var seen = DateTimeOffset.UtcNow;
            var modified = new DateTimeOffset(File.GetLastWriteTimeUtc(Head));
            output.WriteLine($"Seconds after CompletedAt: SavedAtUtc={(head.Stamp - completed).TotalSeconds:F7}, " +
                $"mtime={(modified - completed).TotalSeconds:F7}, read={(seen - completed).TotalSeconds:F7}");
            Assert.False(running.IsCompleted);
            AssertTail(head.State, node, row);
            Assert.Null(head.State.AnalysisWindow);
            Assert.Equal(ObservationParameters.For(_settings), head.State.Parameters);
            Assert.Equal(experiment, head.State.ExperimentId);
            Assert.Equal(DateOnly.FromDateTime(row.At.UtcDateTime), head.State.BudgetDay);
            Assert.Equal(0, head.State.DailyFresh);
            Assert.False(head.State.BudgetExhausted);
            Assert.Equal(DateTimeOffset.MinValue, head.State.NextFreshUtc);
            Assert.True(head.State.NextControlUtc >= completed.AddSeconds(180));
            Assert.InRange(wait.TotalSeconds, 175, 180);
            Assert.True(ready, "Completed round was absent when the collector entered its scheduled wait.");
            Assert.True(seen >= completed && seen - completed < TimeSpan.FromSeconds(60));
        }
        finally { await Stop(stop, running); }
    }

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private sealed class SlowSample : IProbe
    {
        public string Id => Channel.Server;
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<ProbeResult> MeasureAsync(Guid round, CancellationToken token)
        {
            Started.SetResult();
            await Release.Task.WaitAsync(token);
            return new(ProbeState.Healthy, "synthetic");
        }
    }

    private sealed class ManualClock : ObservedClock
    {
        private Action? _tick;
        public readonly TaskCompletionSource Publishing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly DateTimeOffset _origin = DateTimeOffset.UtcNow;
        public long ElapsedTicks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override DateTimeOffset GetUtcNow() => _origin.AddTicks(Interlocked.Read(ref ElapsedTicks));

        public override long GetTimestamp()
        {
            var timestamp = Interlocked.Read(ref ElapsedTicks);
            Publishing.TrySetResult();
            return timestamp;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (period == Timeout.InfiniteTimeSpan) return base.CreateTimer(callback, state, dueTime, period);
            Assert.Equal(TimeSpan.FromSeconds(60), dueTime);
            Assert.Equal(dueTime, period);
            _tick = () => callback(state);
            return TimeProvider.System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        public void Tick() => _tick!();
    }

    [Fact]
    public async Task TickOverlapsRoundWithoutConcurrentWriteOrStaleHead()
    {
        var node = Accept();
        var clock = new ManualClock();
        var slow = new SlowSample();
        var savingPartial = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseWriter = new ManualResetEventSlim();
        int writers = 0, collisions = 0, saves = 0;
        var collector = new Collector(_settings with { Parallelism = 1 }, Log, [new Sample(), slow], clock, _home)
        {
            WriteCheckpoint = (path, state) =>
            {
                if (Interlocked.Increment(ref writers) != 1) Interlocked.Increment(ref collisions);
                try
                {
                    if (state.LastId != null && state.NextControlUtc == null)
                    {
                        savingPartial.TrySetResult();
                        if (!releaseWriter.Wait(Limit)) throw new TimeoutException("Timed out in periodic writer.");
                    }
                    Checkpoint.Save(path, state);
                    Interlocked.Increment(ref saves);
                }
                finally { Interlocked.Decrement(ref writers); }
            }
        };
        using var stop = new CancellationTokenSource();
        var running = collector.RunAsync(false, null, stop.Token);
        try
        {
            await slow.Started.Task.WaitAsync(Limit); // first row committed, second still pending
            var tick = Task.Run(clock.Tick);
            await savingPartial.Task.WaitAsync(Limit);
            slow.Release.SetResult();
            await clock.Publishing.Task.WaitAsync(Limit); // full round has reached its publication path
            Interlocked.Exchange(ref clock.ElapsedTicks, TimeSpan.FromSeconds(7).Ticks);
            await Task.Delay(100);
            Assert.False(clock.Waiting.Task.IsCompleted);
            Assert.Equal(1, Volatile.Read(ref writers));
            Assert.Null(Read().State.LastId);
            releaseWriter.Set();
            await tick.WaitAsync(Limit);
            Assert.Equal(TimeSpan.FromSeconds(173), await clock.Waiting.Task.WaitAsync(Limit));
            clock.Tick(); // unchanged, no further rotation
            var rows = Rows();
            Assert.Equal(2, rows.Length);
            var current = Read().State;
            var partial = Read(".1").State;
            AssertTail(current, node, rows[1]);
            AssertTail(partial, node, rows[0]);
            Assert.NotNull(partial.RoundStartedUtc);
            Assert.Null(partial.RoundCompletedUtc);
            Assert.Null(current.RoundStartedUtc);
            Assert.NotNull(current.RoundCompletedUtc);
            Assert.Equal(current.LastId, Checkpoint.Head<CollectorState>(Head)?.LastId);
            Assert.Null(partial.NextControlUtc);
            Assert.NotNull(current.NextControlUtc);
            Assert.Null(current.AnalysisWindow);
            Assert.Null(Read(".2").State.LastId);
        }
        finally
        {
            releaseWriter.Set();
            await Stop(stop, running);
        }
        Assert.Equal(0, collisions);
        Assert.Equal(4, saves);
        Assert.Null(Read(".3").State.RoundStartedUtc);
        Assert.False(File.Exists(Head + ".4"));
        AssertTail(Read().State, node, Rows()[1]);
        output.WriteLine($"Initial, round start, periodic and round completion saves={saves}, concurrent entries={collisions}, delay after 7s=173s");
    }

    [Fact]
    public async Task CancellationDuringRoundSavesCommittedTailAndReentryKeepsIt()
    {
        var node = Accept();
        var slow = new SlowSample();
        var collector = new Collector(_settings with { Parallelism = 1 }, Log, [new Sample(), slow], runtime: _home);
        using var stop = new CancellationTokenSource();
        var running = collector.RunAsync(false, null, stop.Token);
        try { await slow.Started.Task.WaitAsync(Limit); }
        finally { await Stop(stop, running); }
        var interrupted = Read().State;
        AssertTail(interrupted, node, Assert.Single(Rows()));
        Assert.Null(interrupted.NextControlUtc);
        Assert.Null(Read(".1").State.LastId);
        Assert.NotNull(Read(".1").State.RoundStartedUtc);
        Assert.Null(Read(".2").State.RoundStartedUtc);
        Assert.False(File.Exists(Head + ".3"));

        _home.SetMode("paused");
        _home.SetMode("running");
        var next = new Collector(_settings, Log, [new Sample()], runtime: _home);
        await next.RunAsync(true, null, CancellationToken.None);
        var resumed = Read().State;
        var rows = Rows();
        Assert.Equal(2, rows.Length);
        AssertTail(resumed, node, rows[1]);
        Assert.NotEqual(interrupted.CollectionSessionId, resumed.CollectionSessionId);
        Assert.NotNull(resumed.NextControlUtc);
        Assert.Null(resumed.AnalysisWindow);
        Assert.Null(Read(".1").State.LastId); // round start, no extra save in finally
        Assert.Null(Read(".2").State.RoundStartedUtc);
        Assert.Equal(interrupted.LastId, Read(".3").State.LastId);
        Assert.Equal(resumed.LastId, Checkpoint.Load<CollectorState>(Head)!.LastId);
    }

    private sealed class BoundaryClock(int jumpSeconds = 0) : TimeProvider
    {
        private readonly DateTimeOffset _origin = DateTimeOffset.UtcNow;
        private long _ticks;
        private int _offset;
        public readonly List<TimeSpan> Delays = [];
        public readonly TaskCompletionSource Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow() => _origin.AddTicks(GetTimestamp()).AddSeconds(Volatile.Read(ref _offset));
        public void Advance(long ticks) => Interlocked.Add(ref _ticks, ticks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (period == Timeout.InfiniteTimeSpan)
            {
                Delays.Add(dueTime);
                // Simulate an early wake on the first delay. Permit one short corrective wait.
                if (Delays.Count == 1 || Delays.Count == 2 && dueTime <= TimeSpan.FromMilliseconds(2))
                {
                    long earlyTicks = jumpSeconds == 0 ? 5000 : TimeSpan.TicksPerMillisecond;
                    Advance(dueTime.Ticks - (Delays.Count == 1 ? earlyTicks : 0));
                    Volatile.Write(ref _offset, jumpSeconds);
                    return TimeProvider.System.CreateTimer(callback, state, TimeSpan.FromMilliseconds(1), period);
                }
                Waiting.TrySetResult();
            }
            return TimeProvider.System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    [Fact]
    public async Task FractionalSaveAndEarlyWakeNeverShortenControlInterval()
    {
        Accept();
        var clock = new BoundaryClock();
        var collector = new Collector(_settings, Log, [new Sample()], clock, _home)
        {
            WriteCheckpoint = (path, state) =>
            {
                Checkpoint.Save(path, state);
                if (state.NextControlUtc.HasValue) clock.Advance(70_002_500); // 7.00025 seconds
            }
        };
        using var stop = new CancellationTokenSource();
        var running = collector.RunAsync(false, null, stop.Token);
        try
        {
            await clock.Waiting.Task.WaitAsync(Limit);
            var rows = Rows();
            Assert.Equal(2, rows.Length);
            Assert.NotNull(Read(".1").State.RoundStartedUtc);
            var first = Read(".2").State;
            var gap = rows[1].At - rows[0].CompletedAt!.Value;
            output.WriteLine($"First delay={clock.Delays[0].TotalMilliseconds}ms, gap={gap.TotalSeconds:F7}s");
            Assert.Equal(TimeSpan.FromSeconds(173), clock.Delays[0]);
            Assert.Equal(TimeSpan.FromMilliseconds(1), clock.Delays[1]);
            Assert.Equal(rows[0].CompletedAt!.Value.AddSeconds(180), first.NextControlUtc);
            Assert.True(rows[1].At >= first.NextControlUtc);
            Assert.True(gap >= TimeSpan.FromSeconds(180));
        }
        finally { await Stop(stop, running); }
    }

    [Theory]
    [InlineData(-600)]
    [InlineData(600)]
    public async Task WallClockJumpDoesNotChangeTheMonotonicInterval(int jumpSeconds)
    {
        Accept();
        var clock = new BoundaryClock(jumpSeconds);
        var collector = new Collector(_settings, Log, [new Sample()], clock, _home);
        var times = new List<long>();
        collector.Recorded += row =>
        {
            if (row.Kind == ObservationKind.Measurement) times.Add(clock.GetTimestamp());
        };
        using var stop = new CancellationTokenSource();
        var running = collector.RunAsync(false, null, stop.Token);
        try
        {
            await clock.Waiting.Task.WaitAsync(Limit);
            output.WriteLine($"UTC change={jumpSeconds}s, second delay={clock.Delays[1].TotalMilliseconds}ms, " +
                $"measurement count={times.Count}, elapsed={clock.GetElapsedTime(times[0]).TotalSeconds:F7}s");
            Assert.Equal(TimeSpan.FromSeconds(180), clock.Delays[0]);
            Assert.Equal(TimeSpan.FromMilliseconds(1), clock.Delays[1]);
            Assert.Equal(2, times.Count);
            Assert.Equal(TimeSpan.FromSeconds(180), clock.GetElapsedTime(times[0], times[1]));
            Assert.NotNull(Read(".1").State.RoundStartedUtc);
            var first = Read(".2").State;
            var second = Read().State;
            Assert.Equal(first.LastCompletedUtc!.Value.AddSeconds(180), first.NextControlUtc);
            Assert.Equal(first.NextControlUtc!.Value.AddSeconds(jumpSeconds), second.LastCompletedUtc);
            Assert.Equal(TimeSpan.FromSeconds(180), clock.Delays[2]);
        }
        finally { await Stop(stop, running); }
    }
}
