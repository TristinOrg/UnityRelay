using System.IO.Pipes;
using System.Text;

namespace UnityRelay.Unity.Tests;

public sealed class CoplayActivityLogTests
{
    [Theory]
    [InlineData(null, 100, null, null)]
    [InlineData(0L, 60, null, null)]
    [InlineData(0L, 61, 1L, null)]
    [InlineData(38L, 100, 40L, null)]
    [InlineData(40L, 100, null, null)]
    [InlineData(100L, 100, null, null)]
    [InlineData(100L, 0, null, true)]
    public void IncrementalHistoryReportsOnlyMissingOrInvalidCursors(long? since, long total, long? gap, bool? reset)
    {
        Assert.Equal((gap, reset), CoplayActivityLog.CheckCursor(since, total));
    }

    [Fact]
    public async Task ActivityIsIsolatedAndExpiresWhenListenerIsDisposed()
    {
        var id = Environment.ProcessId;
        using var other = new CoplayActivityLog(id + 1000000);
        using (var log = new CoplayActivityLog(id))
        {
            var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            log.Changed += () => received.TrySetResult();
            await using (var client = new NamedPipeClientStream(".", $"Tristin.UnityMCPHub.{id}", PipeDirection.Out))
            {
                await client.ConnectAsync(2000);
                const string edit = """{"tool":"manage_prefabs","action":"modify_contents","params":{"prefabPath":"Assets/Demo.prefab"}}""";
                await client.WriteAsync(Encoding.UTF8.GetBytes(edit));
            }
            await received.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var entry = Assert.Single(log.Entries);
            Assert.True(entry.IsChange);
            Assert.Contains("Assets/Demo.prefab", entry.Summary);
            Assert.Empty(other.Entries);
        }
        using var next = new CoplayActivityLog(id);
        Assert.Empty(next.Entries);
    }

    [Fact]
    public async Task IdenticalCallsContinueToUpdateAfterHistoryFills()
    {
        if (!OperatingSystem.IsWindows()) return;
        var pid = Environment.ProcessId;
        using var log = new CoplayActivityLog(pid);
        using var received = new SemaphoreSlim(0);
        void OnChanged() => received.Release();
        log.Changed += OnChanged;
        var bytes = Encoding.UTF8.GetBytes("""
            {"ts":"2026-12-25T08:00:00.123Z","tool":"manage_scene","action":"get_active","status":"SUCCESS"}
            """);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        for (var i = 0; i < 61; i++)
        {
            using (var client = new NamedPipeClientStream(".", $"Tristin.UnityMCPHub.{pid}", PipeDirection.Out, PipeOptions.Asynchronous))
            {
                await client.ConnectAsync(timeout.Token);
                await client.WriteAsync(bytes, timeout.Token);
            }
            await received.WaitAsync(timeout.Token);
        }
        Assert.Equal(61, log.TotalReceived);
        Assert.Equal(60, log.Entries.Count);
        Assert.Equal(60, log.Entries.Distinct().Count());
        Assert.StartsWith("#61 ", log.Entries[0].Summary);
        Assert.Contains(".123] Read active scene", log.Entries[0].Summary);
        Assert.StartsWith("#2 ", log.Entries[^1].Summary);
    }
}
