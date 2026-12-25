using UnityRelay.Core.Mcp;
using UnityRelay.Core.Models;

namespace UnityRelay.Unity.Tests;

/// <summary>Exercises Relay request lifetimes independently of a running editor.</summary>
public sealed class ResidentConnectionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();

    [Fact]
    public async Task ReconnectAndShutdownPreservePackagesAndRequireAcknowledgement()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = _root.CreateSubdirectory("Project").FullName;
        Directory.CreateDirectory(Path.Combine(path, "Packages"));
        var manifest = UnityManifestManager.GetManifestPath(path);
        var lockFile = UnityManifestManager.GetLockPath(path);
        await File.WriteAllTextAsync(manifest, """{"dependencies":{"other":"1.0"}}""");
        await File.WriteAllTextAsync(lockFile, "original");
        using var cache = new CoplayPackageCache(_root.FullName, _root.FullName);
        var source = cache.BundledPackagePath;
        Directory.CreateDirectory(Path.Combine(source, "Editor", "Helpers"));
        await File.WriteAllTextAsync(Path.Combine(source, "package.json"),
            """{"name":"com.coplaydev.unity-mcp","version":"10.3.0"}""");
        await File.WriteAllTextAsync(Path.Combine(source, "Editor", "Helpers", "McpLogRecord.cs"), "");
        var journal = new InjectionRecoveryStore(Path.Combine(_root.FullName, "pending.json"));
        var sessions = new EditorSessions(new UnityPackageConnector(cache, journal));
        var editor = new EditorInstance { ProjectName = "Project", ProjectPath = path,
            ProcessId = Environment.ProcessId, Version = "test" };
        CoplayUnityInstance[] online = [new() { Project = "Project" }];
        var name = $@"Local\UnityRelay.Connect.{editor.ProcessId}";
        try
        {
            await sessions.ChangeAsync(editor, true, default);
            Assert.True(await UnityManifestManager.UsesPackageAsync(path, cache.ResidentPath, default));
            Assert.False(UnityManifestManager.HasBackup(path));
            Assert.Empty(await journal.ListAsync());
            var installed = await File.ReadAllTextAsync(manifest);
            File.SetLastWriteTimeUtc(manifest, DateTime.UnixEpoch);
            File.SetLastWriteTimeUtc(lockFile, DateTime.UnixEpoch);
            sessions.Update([editor], online);
            Assert.Equal(EditorState.WaitingForCoplay, editor.State);
            using (var request = EventWaitHandle.OpenExisting(name)) request.Set();
            sessions.Update([editor], online);
            Assert.Equal(EditorState.Connected, editor.State);
            await sessions.ChangeAsync(editor, false, default);
            Assert.False(EventWaitHandle.TryOpenExisting(name, out _));
            sessions.Update([editor], online);
            Assert.Equal(EditorState.Disconnecting, editor.State);
            sessions.Update([editor], []);
            Assert.Equal(EditorState.Available, editor.State);
            await sessions.ChangeAsync(editor, true, default);
            Assert.True(sessions.IsRequested(editor));
            sessions.ReleaseAll();
            Assert.False(EventWaitHandle.TryOpenExisting(name, out _));
            Assert.Equal(installed, await File.ReadAllTextAsync(manifest));
            Assert.Equal("original", await File.ReadAllTextAsync(lockFile));
            Assert.Equal(DateTime.UnixEpoch, File.GetLastWriteTimeUtc(manifest));
            Assert.Equal(DateTime.UnixEpoch, File.GetLastWriteTimeUtc(lockFile));
        }
        finally { sessions.ReleaseAll(); }
    }

    [Fact]
    public async Task InstallDoesNotReplaceExistingCoplay()
    {
        _root.CreateSubdirectory("Packages");
        var manifest = UnityManifestManager.GetManifestPath(_root.FullName);
        const string original = """{"dependencies":{"com.coplaydev.unity-mcp":"file:custom"}}""";
        await File.WriteAllTextAsync(manifest, original);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            UnityManifestManager.InjectDependenciesAsync(_root.FullName, _root.FullName, requireAbsent: true));
        Assert.Equal(original, await File.ReadAllTextAsync(manifest));
    }

    public void Dispose() => _root.Delete(true);
}
