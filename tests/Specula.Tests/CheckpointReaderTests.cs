namespace Specula.Tests;

public sealed class CheckpointReaderTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("checkpoint-reader-").FullName;
    string FileName => Path.Combine(root, "checkpoint.json");
    public void Dispose() => Directory.Delete(root, true);
    public sealed record Frame(int Number);

    [Fact]
    public void FirstPublicationCreatesOnlyHead()
    {
        Checkpoint.Save(FileName, new Frame(1));
        Assert.Equal(new Frame(1), Checkpoint.StrictHead<Frame>(FileName));
        Assert.Single(Directory.GetFiles(root));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ReplacementPreservesCooperatingReader(int generation)
    {
        if (!OperatingSystem.IsWindows()) return;
        for (int i = 1; i <= 4; i++) Checkpoint.Save(FileName, new Frame(i));
        var path = generation == 0 ? FileName : FileName + "." + generation;
        var old = File.ReadAllBytes(path);
        var next = Path.Combine(root, "future.json");
        Checkpoint.Save(next, new Frame(5));
        var bytesToPublish = File.ReadAllBytes(next);
        var key = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(path).Replace('/', '\\').ToUpperInvariant()));
        using var guard = new Mutex(false, "Specula.Checkpoint." + Convert.ToHexString(key),
            new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false });
        Assert.True(guard.WaitOne(TimeSpan.FromSeconds(5)));
        Task write; bool premature;
        try
        {
            using var reader = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            write = Task.Factory.StartNew(() => Checkpoint.Replace(path, bytesToPublish),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.True(SpinWait.SpinUntil(() => write.IsCompleted ||
                Directory.EnumerateFiles(root, Path.GetFileName(path) + ".*.tmp")
                    .Any(p => p.Length == path.Length + 37), TimeSpan.FromSeconds(4)));
            var bytes = new byte[reader.Length];
            reader.ReadExactly(bytes);
            Assert.Equal(old, bytes);
            premature = SpinWait.SpinUntil(() => write.IsCompleted, TimeSpan.FromMilliseconds(500));
        }
        finally { guard.ReleaseMutex(); }
        await write.WaitAsync(TimeSpan.FromSeconds(8)); Assert.False(premature);
        Assert.Equal(new Frame(5), Checkpoint.StrictHead<Frame>(path));

        Assert.Empty(Directory.GetFiles(root, "*.tmp"));
    }

    [Fact]
    public void ExclusiveOwnerStillPreventsReplacementOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;
        Checkpoint.Replace(FileName, [1]);
        using (var held = File.Open(FileName, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var error = Record.Exception(() => Checkpoint.Replace(FileName, [2]));
            Assert.True(error is IOException or UnauthorizedAccessException);
        }
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(FileName));
        Assert.Empty(Directory.GetFiles(root, "*.tmp"));
    }

    [Fact]
    public async Task ParallelReadersSeeCompleteMonotoneSnapshots()
    {
        Checkpoint.Save(FileName, new Frame(0));
        using var ready = new CountdownEvent(2);
        using var end = new CancellationTokenSource();
        var readers = Enumerable.Range(0, 2).Select(_ => Task.Factory.StartNew(() =>
        {
            int last = 0;
            ready.Signal();
            while (!end.IsCancellationRequested)
            {
                var value = Checkpoint.StrictHead<Frame>(FileName);
                Assert.NotNull(value);
                Assert.InRange(value.Number, last, 32);
                last = value.Number;
                Thread.Yield();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        try
        {
            Assert.True(ready.Wait(TimeSpan.FromSeconds(10)));
            for (int i = 1; i <= 32; i++) Checkpoint.Save(FileName, new Frame(i));
        }
        finally
        {
            end.Cancel();
            await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(15));
        }
        Assert.Equal(new Frame(32), Checkpoint.StrictHead<Frame>(FileName));
    }
}


