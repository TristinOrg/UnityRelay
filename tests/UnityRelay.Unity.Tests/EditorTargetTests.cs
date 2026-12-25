using UnityRelay.Core.Models;

namespace UnityRelay.Unity.Tests;

public class EditorTargetTests
{
    private static EditorInstance Editor(int pid, string path) =>
        new() { ProcessId = pid, ProjectName = "Game", ProjectPath = path, Version = "test" };

    [Fact]
    public async Task DiscoveryProtectsExistingAndMalformedDependencies()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var packages = root.CreateSubdirectory("Packages");
            var manifest = UnityManifestManager.GetManifestPath(root.FullName);
            Task<bool> Check() => UnityManifestManager.HasProjectCoplayAsync(root.FullName, default);
            await File.WriteAllTextAsync(manifest, "{}");
            await Assert.ThrowsAsync<InvalidDataException>(Check);
            await File.WriteAllTextAsync(manifest, """{"dependencies":{"com.coplaydev.unity-mcp":"file:custom"}}""");
            Assert.True(await Check());
            await File.WriteAllTextAsync(manifest, """{"dependencies":{}}""");
            Assert.False(await Check());
            packages.CreateSubdirectory(UnityManifestManager.CoplayPackageName);
            Assert.True(await Check());
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void ResolvesNearestRootAndRejectsPrefixAndAmbiguousNames()
    {
        var root = Path.GetFullPath("Game");
        var child = Path.Combine(root, "Nested");
        EditorInstance[] editors = [Editor(1, root), Editor(2, child)];
        Assert.Equal(2, EditorTarget.Resolve(editors, Path.Combine(child, "Assets")).ProcessId);
        Assert.Equal(1, EditorTarget.Resolve(editors, "1").ProcessId);
        Assert.Throws<InvalidOperationException>(() => EditorTarget.Resolve(editors, "game"));
        Assert.Throws<InvalidOperationException>(() => EditorTarget.Resolve(editors, root + "Copy"));
    }
}
