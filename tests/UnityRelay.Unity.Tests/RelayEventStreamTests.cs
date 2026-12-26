using System.IO.Pipes;
using System.Text;
using UnityRelay.Core.Models;

namespace UnityRelay.Unity.Tests;

/// <summary>Exercises the relay's in-memory watch cursor without launching Unity.</summary>
public sealed class RelayEventStreamTests
{
    private static EditorInstance Editor(int id) => new()
    {
        ProjectName = "Game",
        ProcessId = id,
        ProjectPath = Path.GetFullPath($"Root{id}/Game"),
        Version = "test",
        State = EditorState.Connected
    };

    [Fact]
    public void WatchIsPathScopedAndPublishesOnlyTransitions()
    {
        var stream = new RelayEventStream();
        Dictionary<EditorInstance, CoplayActivityLog> logs = [];
        var a = Editor(1);
        var b = Editor(2);
        stream.Update([a, b], logs);
        var cursor = stream.Cursor;
        var first = stream.Changed;
        var second = stream.Changed;
        stream.Update([a, b], logs);
        Assert.False(first.IsCompleted);
        stream.ObserveReadiness(a, true);
        Assert.True(first.IsCompletedSuccessfully);
        Assert.True(second.IsCompletedSuccessfully);
        stream.ObserveReadiness(a, true);
        stream.ObserveReadiness(b, false);
        a.State = EditorState.WaitingForCoplay;
        stream.Update([a, b], logs);
        stream.Update([b], logs);
        stream.Update([b, Editor(1)], logs);
        Assert.Equal(["readiness", "state", "closed", "opened"],
            stream.Read(cursor, a.ProjectPath).Select(e => e.Event).ToArray());
        Assert.Equal(2, Assert.Single(stream.Read(cursor, b.ProjectPath)).Pid);
        Assert.Empty(stream.Read(stream.Cursor, null));
    }

    [Fact]
    public void OldCursorsCanDetectEvictionAndResumeInOrder()
    {
        var stream = new RelayEventStream();
        var editor = Editor(1);
        stream.Update([editor], new Dictionary<EditorInstance, CoplayActivityLog>());
        for (var i = 0; i < 100; i++) stream.ObserveReadiness(editor, i % 2 == 0);
        Assert.Equal(41, stream.EvictedThrough);
        Assert.Equal(60, stream.Read(0, null).Length);
        Assert.Equal([99L, 100L, 101L], stream.Read(98, null).Select(e => e.Id).ToArray());
    }

    [Fact]
    public void WatchScopeIgnoresOtherEditorsAndDetectsAnOverlappingRestart()
    {
        var stream = new RelayEventStream();
        var quiet = Editor(1);
        var busy = Editor(2);
        stream.Update([quiet, busy], new Dictionary<EditorInstance, CoplayActivityLog>());
        var since = stream.Cursor;
        for (var i = 0; i < 100; i++) stream.ObserveReadiness(busy, i % 2 == 0);
        Assert.True(stream.GapThrough(null) > since);
        Assert.True(stream.GapThrough(busy.ProjectPath) > since);
        Assert.True(stream.GapThrough(quiet.ProjectPath) <= since);
        Assert.Empty(stream.Read(since, quiet.ProjectPath));
        Assert.False(stream.HasReset(since, stream.Epoch));
        Assert.False(stream.HasReset(since, null));
        Assert.True(stream.HasReset(since, new RelayEventStream().Epoch));
        Assert.True(stream.HasReset(stream.Cursor + 1, null));
    }

    [Fact]
    public async Task BurstIsReplayedOnceAndActivityLimitsApplyAfterFiltering()
    {
        if (!OperatingSystem.IsWindows()) return;
        var editor = Editor(Environment.ProcessId + 3000000);
        var stream = new RelayEventStream();
        using var log = new CoplayActivityLog(editor.ProcessId);
        Dictionary<EditorInstance, CoplayActivityLog> logs = new() { [editor] = log };
        stream.Update([editor], logs);
        var start = stream.Cursor;
        using var received = new SemaphoreSlim(0);
        void Notify() => received.Release();
        log.Changed += Notify;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        foreach (var command in new[]
        {
            """{"tool":"manage_scene","action":"save","status":"SUCCESS"}""",
            """{"tool":"manage_scene","action":"get_active","status":"ERROR"}""",
            """{"tool":"manage_scene","action":"get_active","status":"SUCCESS"}"""
        })
        {
            using (var pipe = new NamedPipeClientStream(".", $"Tristin.UnityMCPHub.{editor.ProcessId}",
                PipeDirection.Out, PipeOptions.Asynchronous))
            {
                await pipe.ConnectAsync(timeout.Token);
                await pipe.WriteAsync(Encoding.UTF8.GetBytes(command), timeout.Token);
            }
            await received.WaitAsync(timeout.Token);
        }

        stream.Update([editor], logs);
        stream.Update([editor], logs);
        Assert.Equal(log.Entries.Reverse().Select(entry => entry.Summary),
            stream.Read(start, editor.ProjectPath).Select(item => item.Summary));
        Assert.Equal(1, Assert.Single(log.Query(0, 1, true, false)).Sequence);
        Assert.Equal(2, Assert.Single(log.Query(1, 1, false, true)).Sequence);
        Assert.Equal(3, Assert.Single(log.Query(2, 1, false, false)).Sequence);
        Assert.Empty(log.Query(2, 1, false, true));
        Assert.Throws<ArgumentException>(() => log.Query(0, 61, false, false));
        stream.Update([], logs);
        var afterClose = stream.Read(start, null);
        Assert.Equal(["gap", "closed"], afterClose.Select(item => item.Event).ToArray());
        Assert.All(afterClose, item => Assert.Null(item.Summary));
        Assert.Equal("closed", Assert.Single(stream.Read(afterClose[0].Id, null)).Event);
    }
}
