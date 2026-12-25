using UnityRelay.Core.Mcp;
using UnityRelay.Core.Models;

namespace UnityRelay.Unity;

/// <summary>Serializes package operations per project on the caller's UI context.</summary>
public sealed class EditorSessions(UnityPackageConnector connector)
{
    private readonly Dictionary<string, Task> _operations = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _conflicts = new(StringComparer.OrdinalIgnoreCase);

    public event Action? Changed;

    public bool IsBusy(EditorInstance editor) => _operations.ContainsKey(editor.ProjectPath);

    public Task DrainAsync() => Task.WhenAll(_operations.Values.ToArray());

    public Task<IReadOnlyList<string>> RecoverAsync(CancellationToken token = default)
        => connector.RecoverPendingAsync(token, (path, error) => _conflicts[path] = error);

    public bool IsRequested(EditorInstance editor) => connector.IsRequested(editor);
    public void Release(EditorInstance editor) => connector.Release(editor);
    public void ReleaseAll() => connector.ReleaseAll();

    public async Task ChangeAsync(EditorInstance target, bool connect, CancellationToken token)
    {
        if (_operations.ContainsKey(target.ProjectPath))
            return;

        target.State = connect ? EditorState.Connecting : EditorState.Disconnecting;
        target.ErrorMessage = null;
        var progress = new Progress<(int percent, string message)>(update =>
        {
            if (target.State == EditorState.Connecting)
                target.Progress = update.message;
        });
        if (!connect)
        {
            connector.Release(target);
            Changed?.Invoke();
            return;
        }
        var operation = connector.ConnectAsync(target, progress, token);
        _operations.Add(target.ProjectPath, operation);
        Changed?.Invoke();
        try
        {
            if (!await operation)
            {
                target.State = EditorState.Error;
                return;
            }
            _conflicts.Remove(target.ProjectPath);
            target.State = EditorState.WaitingForCoplay;
        }
        finally
        {
            _operations.Remove(target.ProjectPath);
            target.Progress = null;
            Changed?.Invoke();
        }
    }

    public void Update(IReadOnlyCollection<EditorInstance> editors, IReadOnlyList<CoplayUnityInstance> connected)
    {
        foreach (var editor in editors)
        {
            if (_operations.ContainsKey(editor.ProjectPath) || editor.State == EditorState.Error)
                continue;
            if (_conflicts.TryGetValue(editor.ProjectPath, out var error))
            {
                editor.State = EditorState.Error;
                editor.ErrorMessage = error;
                continue;
            }
            var registered = connected.Any(instance => instance.Matches(editor, editors));
            if (!connector.IsRequested(editor))
            {
                if (editor.State != EditorState.Disconnecting || !registered)
                    editor.State = EditorState.Available;
                continue;
            }
            editor.State = registered && connector.IsAcknowledged(editor)
                ? EditorState.Connected
                : EditorState.WaitingForCoplay;
        }
    }
}
