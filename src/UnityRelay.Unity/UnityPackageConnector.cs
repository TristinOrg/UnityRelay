using UnityRelay.Core.Models;

namespace UnityRelay.Unity;

/// <summary>
/// Installs Coplay once and requests communication through an editor-specific Windows event.
/// </summary>
public sealed class UnityPackageConnector
{
    private readonly CoplayPackageCache     _packageCache;
    private readonly InjectionRecoveryStore _recoveryStore;

    private readonly Dictionary<EditorInstance, EventWaitHandle> _requests = [];

    public bool IsRequested(EditorInstance editor) => _requests.ContainsKey(editor);
    public bool IsAcknowledged(EditorInstance editor) =>
        _requests.TryGetValue(editor, out var request) && request.WaitOne(0);

    public void Release(EditorInstance editor)
    {
        if (_requests.Remove(editor, out var request))
            request.Dispose();
    }

    public void ReleaseAll()
    {
        foreach (var request in _requests.Values) request.Dispose();
        _requests.Clear();
    }

    public UnityPackageConnector(CoplayPackageCache packageCache, InjectionRecoveryStore recoveryStore)
    {
        _packageCache  = packageCache;
        _recoveryStore = recoveryStore;
    }

    public async Task<bool> ConnectAsync(
        EditorInstance                              instance,
        IProgress<(int percent, string message)>?  progress   = null,
        CancellationToken                           ct         = default)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("Relay transport requires Windows.");
            var path = instance.ProjectPath;
            if (UnityManifestManager.HasBackup(path))
                throw new InvalidOperationException("Resolve the legacy package backup before installing Coplay.");
            var installed = await UnityManifestManager.UsesPackageAsync(path, _packageCache.ResidentPath, ct);
            if (!installed && await UnityManifestManager.HasProjectCoplayAsync(path, ct))
                throw new InvalidOperationException("Existing Coplay installation is not managed by UnityRelay.");

            if (!installed || !File.Exists(Path.Combine(_packageCache.ResidentPath, "package.json")))
            {
                var package = await _packageCache.PrepareAsync(progress, ct);
                if (!installed)
                {
                    progress?.Report((60, "Installing persistent Coplay package ..."));
                    await UnityManifestManager.InjectDependenciesAsync(path, package, ct, requireAbsent: true);
                }
            }
            ct.ThrowIfCancellationRequested();
            if (!IsRequested(instance))
                _requests.Add(instance, new EventWaitHandle(false, EventResetMode.ManualReset,
                    $@"Local\UnityRelay.Connect.{instance.ProcessId}"));
            progress?.Report((100, "Waiting for Coplay transport ..."));
            return true;
        }
        catch (Exception ex)
        {
            instance.ErrorMessage = $"Connect failed: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Restores temporary injections from versions predating persistent installs.
    /// </summary>
    public async Task<IReadOnlyList<string>> RecoverPendingAsync(
        CancellationToken ct = default, Action<string, string>? onConflict = null)
    {
        List<string> restored = [];
        foreach (var projectPath in await _recoveryStore.ListAsync(ct))
        {
            try
            {
                if (!UnityManifestManager.HasBackup(projectPath))
                {
                    await _recoveryStore.CompleteAsync(projectPath, ct);
                    continue;
                }

                if (await UnityManifestManager.RestoreAsync(projectPath, ct))
                {
                    await _recoveryStore.CompleteAsync(projectPath, ct);
                    restored.Add(projectPath);
                }
            }
            catch (Exception ex) when (onConflict != null && ex is not OperationCanceledException)
            {
                onConflict(projectPath, ex.Message);
            }
        }
        return restored;
    }
}
