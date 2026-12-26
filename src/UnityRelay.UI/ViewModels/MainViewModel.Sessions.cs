using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using UnityRelay.Core.Mcp;
using UnityRelay.Core.Models;

namespace UnityRelay.UI.ViewModels;

public partial class MainViewModel
{
    // Only an explicit client scope can reuse an idle session. A checked-out
    // session is removed, so even simultaneous calls from that scope cannot share it.
    private readonly Dictionary<(EditorInstance Editor, string Scope), Idle> _idle = [];
    private sealed record Idle(RelaySession Session, string Registration, long Expires);
    private readonly Dictionary<EditorInstance, string> _registrations = [];

    private RelaySession? Borrow(EditorInstance editor, string? scope)
    {
        if (scope == null || !_idle.Remove((editor, scope), out var idle)) return null;
        if (idle.Expires > Environment.TickCount64 &&
            _registrations.GetValueOrDefault(editor) == idle.Registration) return idle.Session;
        _ = idle.Session.DisposeAsync();
        return null;
    }

    private void ReturnSession(EditorInstance editor, string? scope, string? registration, RelaySession session)
    {
        if (scope == null || registration == null || _registrations.GetValueOrDefault(editor) != registration ||
            _shutdownStarted != 0 || editor.State != EditorState.Connected ||
            !EditorInstances.Contains(editor) || _idle.Count >= 16 ||
            !_idle.TryAdd((editor, scope), new Idle(session, registration, Environment.TickCount64 + 60000)))
            _ = session.DisposeAsync();
    }

    private void PruneSessions()
    {
        foreach (var (key, idle) in _idle.ToArray())
        {
            if (idle.Expires > Environment.TickCount64 && _registrations.GetValueOrDefault(key.Editor) == idle.Registration &&
                EditorInstances.Contains(key.Editor) &&
                key.Editor.State == EditorState.Connected) continue;
            _idle.Remove(key);
            _ = idle.Session.DisposeAsync();
        }
    }

    private Task CloseSessionsAsync()
    {
        var sessions = _idle.Values.ToArray();
        _idle.Clear();
        return Task.WhenAll(sessions.Select(item => item.Session.DisposeAsync().AsTask()));
    }
}
