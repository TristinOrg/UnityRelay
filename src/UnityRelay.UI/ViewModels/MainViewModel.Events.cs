using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using UnityRelay.Core.Models;
using UnityRelay.Unity;

namespace UnityRelay.UI.ViewModels;

public partial class MainViewModel
{
    private readonly RelayEventStream _eventStream = new();

    partial void PublishChanges() => _eventStream.Update(EditorInstances, _activityLogs);

    private void PublishReadiness(EditorInstance editor, bool ready) =>
        _eventStream.ObserveReadiness(editor, ready);

    internal async Task<HubResult> EventsAsync(string command, string? target, CancellationToken token)
    {
        var query = JsonSerializer.Deserialize<EventQuery>(target ?? "", RelayWatch.Json)
                    ?? throw new ArgumentException("Missing activity or watch options.");
        await _startup.WaitAsync(token);
        if (!query.Poll)
        {
            // The monitor owns discovery. Watch clients never initiate a new Unity scan.
            while (IsScanning) await Task.Delay(50, token);
        }

        if (command == "activity-query")
        {
            object Page(EditorInstance editor)
            {
                var log = _activityLogs.GetValueOrDefault(editor);
                return new
                {
                    editor = Describe(editor),
                    listening = log != null,
                    total = log?.TotalReceived ?? 0,
                    entries = log?.Query(query.Since ?? 0, query.Last, query.Changes, query.Errors) ?? []
                };
            }
            return new HubResult(true, query.Target == "--all"
                ? EditorInstances.Select(Page).ToArray()
                : Page(EditorTarget.Resolve(EditorInstances, query.Target)));
        }

        // Pin names, PIDs and subdirectories to the complete project path on the first page.
        // A closed editor can then be reopened at the same path without losing its watcher.
        var path = query.Target == "--all" ? null : query.Poll
            ? query.Target : EditorTarget.Resolve(EditorInstances, query.Target).ProjectPath;
        var events = new List<object>();
        if (query.Since is not long since || since > _eventStream.Cursor)
        {
            var editors = EditorInstances
                .Where(e => path == null || e.ProjectPath.Equals(path, StringComparison.OrdinalIgnoreCase))
                .Select(e => new { project = e.ProjectName, pid = e.ProcessId, state = e.State.ToString() });
            events.Add(new
            {
                id = _eventStream.Cursor,
                @event = query.Since == null ? "snapshot" : "reset",
                editors
            });
        }
        else
        {
            // Always read the bounded history before waiting, including changes received
            // between consecutive pipe requests. No timer or Unity RPC per watcher.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            while (true)
            {
                if (since < _eventStream.EvictedThrough)
                    events.Add(new { id = _eventStream.EvictedThrough, @event = "gap" });
                events.AddRange(_eventStream.Read(since, path));
                if (events.Count != 0 || !query.Poll) break;
                since = _eventStream.Cursor;
                try { await _eventStream.Changed.WaitAsync(timeout.Token); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    // Include anything that arrived while this continuation was being scheduled.
                    events.AddRange(_eventStream.Read(since, path));
                    break;
                }
            }
        }
        return new HubResult(true, JsonSerializer.SerializeToElement(new
        {
            target = path ?? "--all", cursor = _eventStream.Cursor, events
        }, RelayWatch.Json));
    }
}
