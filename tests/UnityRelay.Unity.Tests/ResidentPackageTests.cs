using System.Text.Json.Nodes;

namespace UnityRelay.Unity.Tests;

/// <summary>Exercises resident cache operations without a Unity process or network calls.</summary>
public sealed class ResidentPackageTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private readonly string _project;
    private readonly CoplayPackageCache _cache;
    private readonly ResidentPackage _package;
    private string Manifest => UnityManifestManager.GetManifestPath(_project);

    public ResidentPackageTests()
    {
        _project = _root.CreateSubdirectory("Game").FullName;
        _cache = new CoplayPackageCache(Path.Combine(_root.FullName, "cache"), _root.FullName);
        _package = new ResidentPackage(_cache);
        Directory.CreateDirectory(Path.Combine(_project, "Packages"));
        File.WriteAllText(Manifest, """{"dependencies":{"other":"1.0"},"user":{"keep":true}}""");
        var source = _cache.BundledPackagePath;
        Directory.CreateDirectory(Path.Combine(source, "Editor", "Helpers"));
        File.WriteAllText(Path.Combine(source, "package.json"),
            """{"name":"com.coplaydev.unity-mcp","version":"10.3.0"}""");
        File.WriteAllText(Path.Combine(source, "Editor", "Helpers", "McpLogRecord.cs"), "");
    }

    [Fact]
    public async Task InstallAndUninstallPreserveUserPackagesAndLock()
    {
        var lockFile = UnityManifestManager.GetLockPath(_project);
        await File.WriteAllTextAsync(lockFile, "untouched");
        Assert.Equal("absent", (await _package.InspectAsync(_project)).State);
        await _package.ApplyAsync(_project, "install");
        Assert.Equal("current", (await _package.InspectAsync(_project)).State);
        File.SetLastWriteTimeUtc(Manifest, DateTime.UnixEpoch);
        foreach (var action in new[] { "install", "update", "repair", "status" })
            Assert.Equal("current", (await _package.ApplyAsync(_project, action)).State);
        Assert.Equal(DateTime.UnixEpoch, File.GetLastWriteTimeUtc(Manifest));
        Assert.Equal("absent", (await _package.ApplyAsync(_project, "uninstall")).State);
        var doc = JsonNode.Parse(await File.ReadAllTextAsync(Manifest))!;
        Assert.True(doc["user"]!["keep"]!.GetValue<bool>());
        Assert.Equal("1.0", doc["dependencies"]!["other"]!.GetValue<string>());
        Assert.Single(doc["dependencies"]!.AsObject());
        Assert.Equal("untouched", await File.ReadAllTextAsync(lockFile));
        Assert.True(Directory.Exists(_cache.ResidentPath));
    }

    [Fact]
    public async Task RepairRebuildsMissingCacheAndPreservesDamagedSharedCache()
    {
        await _package.ApplyAsync(_project, "install");
        Directory.Move(_cache.ResidentPath, Path.Combine(_root.FullName, "old"));
        Assert.Equal("broken", (await _package.InspectAsync(_project)).State);
        await _package.ApplyAsync(_project, "repair");
        Assert.Equal("current", (await _package.InspectAsync(_project)).State);
        var file = Path.Combine(_cache.ResidentPath, "Editor", "Helpers", "McpLogRecord.cs");
        await File.WriteAllTextAsync(file, "changed");
        Assert.Equal("broken", (await _package.InspectAsync(_project)).State);
        await _package.ApplyAsync(_project, "repair");
        Assert.Equal("current", (await _package.InspectAsync(_project)).State);
        Assert.Equal("changed", await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task UpdateMigratesOnlyAnIdentifiableOlderRelayBuild()
    {
        var earlier = Path.Combine(Path.GetDirectoryName(_cache.ResidentPath)!, "10.2.0-activity-0123456789AB");
        Directory.CreateDirectory(Path.Combine(earlier, "Editor", "HubIntegration"));
        await UnityManifestManager.InjectDependenciesAsync(_project, earlier);
        Assert.Equal("external", (await _package.InspectAsync(_project)).State);
        await File.WriteAllTextAsync(Path.Combine(earlier, "Editor", "HubIntegration", "HubAutoConnect.cs"),
            "namespace MCPForUnity.Editor.HubIntegration {}");
        Assert.Equal("outdated", (await _package.InspectAsync(_project)).State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _package.ApplyAsync(_project, "install"));
        await _package.ApplyAsync(_project, "update");
        Assert.Equal("current", (await _package.InspectAsync(_project)).State);
    }

    [Theory]
    [InlineData("registry")]
    [InlineData("embedded")]
    [InlineData("foreign")]
    [InlineData("legacy")]
    public async Task NeverTouchUnmanagedOrConflictingDependencies(string kind)
    {
        if (kind == "registry")
            await File.WriteAllTextAsync(Manifest, """{"dependencies":{"com.coplaydev.unity-mcp":"10.3.0"}}""");
        if (kind == "embedded")
            Directory.CreateDirectory(Path.Combine(_project, "Packages", CoplayPackageCache.PackageName));
        if (kind == "foreign")
            await UnityManifestManager.InjectDependenciesAsync(_project,
                Path.Combine(_root.FullName, Path.GetFileName(_cache.ResidentPath)));
        if (kind == "legacy")
            await UnityManifestManager.BackupAsync(_project);
        var original = await File.ReadAllTextAsync(Manifest);
        foreach (var action in new[] { "install", "repair", "update", "uninstall" })
            await Assert.ThrowsAsync<InvalidOperationException>(() => _package.ApplyAsync(_project, action));
        Assert.Equal(original, await File.ReadAllTextAsync(Manifest));
    }

    [Fact]
    public void AutoConnectAndInstallAreIndependentAndPersisted()
    {
        var dir = Path.Combine(_root.FullName, "preferences");
        ConnectionPreferences prefs = new(dir);
        Assert.True(prefs.ShouldConnect(new("current", null)));
        Assert.False(prefs.ShouldConnect(new("absent", null)));
        prefs.Set(install: true, enabled: true);
        prefs = new(dir);
        Assert.True(prefs.ShouldConnect(new("absent", null)));
        Assert.False(prefs.ShouldConnect(new("external", null)));
        Assert.False(prefs.ShouldConnect(new("outdated", null)));
        prefs.Set(install: false, enabled: false);
        prefs = new(dir);
        Assert.True(prefs.AutoInstall);
        Assert.False(prefs.ShouldConnect(new("current", null)));
        Assert.False(prefs.ShouldConnect(new("absent", null)));
    }

    public void Dispose()
    {
        _cache.Dispose();
        _root.Delete(true);
    }
}
