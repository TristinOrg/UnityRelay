using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityRelay.Core.Models;

namespace UnityRelay.UI.ViewModels;

public partial class MainViewModel
{
    private readonly Dictionary<EditorInstance, Task> _packageOperations = [];
    private readonly HashSet<EditorInstance> _registered = [];

    private bool IsChanging(EditorInstance editor) =>
        _sessions.IsBusy(editor) || _packageOperations.ContainsKey(editor);

    private async Task<object> PackageAsync(EditorInstance editor, string action)
    {
        if (IsChanging(editor))
            throw new InvalidOperationException("Another package or connection operation is in progress.");
        if (action == "status")
            return new { project = editor.ProjectName, pid = editor.ProcessId,
                package = await _resident.InspectAsync(editor.ProjectPath, _cts.Token) };
        if (_sessions.IsRequested(editor) || _registered.Contains(editor) ||
            editor.State is not (EditorState.Available or EditorState.Error))
            throw new InvalidOperationException($"Disconnect {editor.ProjectName} before changing Coplay.");

        var operation = _resident.ApplyAsync(editor.ProjectPath, action, _cts.Token);
        _packageOperations.Add(editor, operation);
        RefreshCommands();
        try
        {
            var package = await operation;
            if (action == "uninstall") _paused.Add(editor);
            editor.State = EditorState.Available;
            editor.ErrorMessage = null;
            return new { project = editor.ProjectName, pid = editor.ProcessId, package };
        }
        finally
        {
            _packageOperations.Remove(editor);
            RefreshCommands();
        }
    }
}
