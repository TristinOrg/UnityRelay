using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace UnityRelay.Unity;

/// <summary>Describes the manifest reference without exposing unrelated dependency data.</summary>
public sealed record PackageStatus(string State, string? Version, string? Next = null)
{
    public string Pinned => CoplayPackageCache.PackageVersion;
    internal string? Reference { get; init; }
}

/// <summary>Manages only the pinned Relay integration in its private cache.</summary>
public sealed class ResidentPackage(CoplayPackageCache cache)
{
    private const string Name = CoplayPackageCache.PackageName;
    private const string Pinned = CoplayPackageCache.PackageVersion;

    public async Task<PackageStatus> InspectAsync(string project, CancellationToken token = default)
    {
        if (UnityManifestManager.HasBackup(project))
            return new("legacy", null, "Resolve the pending package backup.");
        if (Directory.Exists(Path.Combine(project, "Packages", Name)))
            return new("external", null);

        var path = UnityManifestManager.GetManifestPath(project);
        var text = await File.ReadAllTextAsync(path, token);
        if (JsonNode.Parse(text)?["dependencies"] is not JsonObject deps)
            throw new InvalidDataException("Missing package dependencies.");
        if (!deps.TryGetPropertyValue(Name, out var entry))
            return new("absent", null, "package install");
        if (entry is not JsonValue value || !value.TryGetValue<string>(out var reference)
            || !reference.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            return new("external", null);

        var package = Path.GetFullPath(reference[5..], Path.GetDirectoryName(path)!);
        var cacheDir = Path.GetDirectoryName(Path.GetFullPath(cache.ResidentPath));
        if (!string.Equals(Path.GetDirectoryName(package), cacheDir, StringComparison.OrdinalIgnoreCase))
            return new("external", null);

        var folder = Path.GetFileName(package);
        var match = Regex.Match(folder, @"^(\d+\.\d+\.\d+)-activity-[0-9A-Fa-f]{12}(?:-repair-[0-9A-Fa-f]{32})?$");
        if (!match.Success) return new("external", null);

        var version = match.Groups[1].Value;
        var current = Path.GetFileName(cache.ResidentPath);
        if (!folder.Equals(current, StringComparison.OrdinalIgnoreCase)
            && !folder.StartsWith(current + "-repair-", StringComparison.OrdinalIgnoreCase))
        {
            // An arbitrary local package, registry install or lookalike path is never an upgrade target.
            var bridge = Path.Combine(package, CoplayPackageCache.IntegrationRelativePath);
            if (!File.Exists(bridge) ||
                !(await File.ReadAllTextAsync(bridge, token)).Contains("MCPForUnity.Editor.HubIntegration"))
                return new("external", null);
            return new PackageStatus("outdated", version, "package update") { Reference = reference };
        }

        if (!await CoplayPackageCache.IsResidentValidAsync(package, token))
            return new PackageStatus("broken", version, "package repair") { Reference = reference };
        return new PackageStatus("current", version) { Reference = reference };
    }

    public async Task<PackageStatus> ApplyAsync(string project, string action, CancellationToken token = default,
        IProgress<(int percent, string message)>? progress = null)
    {
        var status = await InspectAsync(project, token);
        if (action == "status") return status;
        if (status.State is "legacy" or "external")
            throw new InvalidOperationException(status.Next ?? "Coplay is managed outside UnityRelay.");
        switch (action)
        {
            case "uninstall":
                if (status.State == "absent") return status;
                await UnityManifestManager.ReplaceResidentAsync(project, status.Reference, null, token);
                return new("absent", null, "package install");
            case "install" when status.State == "absent":
            case "repair" when status.State == "broken":
            case "update" when status.State == "outdated":
                break;
            case "install" or "repair" or "update":
                if (status.State == "current") return status;
                throw new InvalidOperationException($"Coplay package is {status.State}. Run {status.Next}.");
            default:
                throw new ArgumentException("Unknown package action.");
        }

        var package = await cache.PrepareAsync(progress, token);
        progress?.Report((60, "Installing persistent Coplay package ..."));
        await UnityManifestManager.ReplaceResidentAsync(project, status.Reference, package, token);
        return new("current", Pinned);
    }
}
