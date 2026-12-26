using UnityRelay.Core.Models;

namespace UnityRelay.Unity;

/// <summary>One watch update. Its id is global to this Relay process, unlike activity sequence numbers.</summary>
public sealed record RelayEvent(long Id, string Event, string Project, int Pid,
    string? State = null, string? Summary = null, bool? Ready = null);

/// <summary>A bounded, dispatcher-owned feed shared by all watchers without polling the editors.</summary>
public sealed class RelayEventStream
{
    private sealed class TrackedEditor(EditorState state)
    {
        public EditorState State = state;
        public long Sequence;
        public bool? Ready;
    }

    private readonly Dictionary<EditorInstance, TrackedEditor> _tracked = [];
    private readonly List<(string Path, RelayEvent Event)> _events = [];
    private TaskCompletionSource? _notification;

    public long Cursor { get; private set; }
    public long EvictedThrough { get; private set; }
    public Task Changed => (_notification ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    public void Update(IReadOnlyCollection<EditorInstance> editors,
        IReadOnlyDictionary<EditorInstance, CoplayActivityLog> logs)
    {
        foreach (var previous in _tracked.Keys.Where(e => !editors.Contains(e)).ToArray())
        {
            _tracked.Remove(previous);
            // Drop operation summaries on editor exit, just like the Activity panel.
            _events.RemoveAll(item => item.Event.Pid == previous.ProcessId && item.Event.Summary != null);
            Append(previous, "closed");
        }

        foreach (var editor in editors)
        {
            if (!_tracked.TryGetValue(editor, out var current))
            {
                _tracked.Add(editor, current = new(editor.State));
                Append(editor, "opened", state: editor.State.ToString());
            }
            else if (current.State != editor.State)
            {
                current.State = editor.State;
                current.Ready = null;
                Append(editor, "state", state: editor.State.ToString());
            }

            if (!logs.TryGetValue(editor, out var log) || log.TotalReceived == current.Sequence)
                continue;
            // Entries are newest first. Replay any unseen burst in receipt order.
            var unseen = (int)Math.Min(log.Entries.Count, log.TotalReceived - current.Sequence);
            for (var i = unseen - 1; i >= 0; i--)
                Append(editor, "activity", summary: log.Entries[i].Summary);
            current.Sequence = log.TotalReceived;
        }
    }

    public void ObserveReadiness(EditorInstance editor, bool ready)
    {
        if (!_tracked.TryGetValue(editor, out var current) || current.Ready == ready)
            return;
        current.Ready = ready;
        Append(editor, "readiness", ready: ready);
    }

    public RelayEvent[] Read(long since, string? path) =>
        _events.Where(item => item.Event.Id > since &&
            (path == null || string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase)))
            .Select(item => item.Event).ToArray();

    private void Append(EditorInstance editor, string kind, string? state = null,
        string? summary = null, bool? ready = null)
    {
        _events.Add((editor.ProjectPath, new RelayEvent(++Cursor, kind, editor.ProjectName,
            editor.ProcessId, state, summary, ready)));
        if (_events.Count > CoplayActivityLog.Capacity)
        {
            EvictedThrough = _events[0].Event.Id;
            _events.RemoveAt(0);
        }
        _notification?.TrySetResult();
        _notification = null;
    }
}
