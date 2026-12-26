using System.Diagnostics;
using System.Management;
using System.Text.RegularExpressions;
using UnityRelay.Core.Models;

namespace UnityRelay.Unity;

/// <summary>
/// Detects running Unity Editor processes by scanning process list
/// and parsing command-line arguments (-projectPath) via WMI.
/// </summary>
public sealed class UnityProcessDetector
{
    // Cache immutable launch metadata only. Connection state is owned by the UI.
    private readonly Dictionary<int, (long? Start, string? Path, string Version)> _metadata = [];

    public Task<IReadOnlyList<EditorInstance>> DetectAsync(CancellationToken cancellationToken = default)
    {
        lock (_metadata) return Task.FromResult(Detect(cancellationToken));
    }

    private IReadOnlyList<EditorInstance> Detect(CancellationToken cancellationToken)
    {
        List<EditorInstance> result     = new();
        var                  processes = Process.GetProcessesByName("Unity");
        var                  seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var pids = processes.Select(p => p.Id).ToHashSet();
            foreach (var stale in _metadata.Keys.Where(id => !pids.Contains(id)).ToArray())
                _metadata.Remove(stale);
            foreach (var process in processes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    long? start;
                    try { start = process.StartTime.ToUniversalTime().Ticks; }
                    catch (System.ComponentModel.Win32Exception) { start = null; }
                    var instance = Inspect(process.Id, start, () => GetCommandLine(process.Id), () => VersionOf(process));
                    if (instance != null && seenPaths.Add(instance.ProjectPath))
                        result.Add(instance);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
                    or IOException or ArgumentException or UnauthorizedAccessException)
                {
                    // The process may have exited during inspection.
                }
            }
            return result;
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    public async Task StartWatchAsync(
        int                                                 intervalMs,
        Func<IReadOnlyList<EditorInstance>, Task>           onChanged,
        CancellationToken                                   cancellationToken = default)
    {
        HashSet<int> previousSet = new();

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var instances  = await DetectAsync(cancellationToken);
                var currentSet = new HashSet<int>(instances.Select(i => i.ProcessId));

                if (!currentSet.SetEquals(previousSet))
                {
                    previousSet = currentSet;
                    await onChanged(instances);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Ignore transient detection errors
            }

            try
            {
                await Task.Delay(intervalMs, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
        }
    }

    private static string VersionOf(Process process)
    {
        try
        {
            var exePath = process.MainModule?.FileName;
            if (!string.IsNullOrEmpty(exePath))
            {
                var fileVersion = FileVersionInfo.GetVersionInfo(exePath);
                return fileVersion.ProductVersion ?? fileVersion.FileVersion ?? "Unknown";
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException) { }
        return "Unknown";
    }

    internal EditorInstance? Inspect(int pid, long? started, Func<string?> readCommandLine, Func<string> readVersion)
    {
        if (!_metadata.TryGetValue(pid, out var item) || started == null || item.Start != started)
        {
            _metadata.Remove(pid);
            var commandLine = readCommandLine();
            // A failed WMI lookup may recover on the very next scan.
            if (string.IsNullOrEmpty(commandLine)) return null;
            var worker = Regex.IsMatch(commandLine,
                @"(?:^|\s)-(?:batchmode(?:\s|$)|name\s+[""']?(?:AssetImportWorker|ShaderCompiler))",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            var path = worker ? null : ExtractProjectPathArgument(commandLine);
            item = (started, path, path == null ? "Unknown" : readVersion());
            if (started != null) _metadata[pid] = item;
        }

        var projectPath = item.Path;
        if (projectPath == null || !Directory.Exists(projectPath))
            return null;

        // Normalize path separators
        projectPath = projectPath.Replace('/', '\\');

        var projectName = new DirectoryInfo(projectPath).Name;

        return new EditorInstance
        {
            ProcessId      = pid,
            StartTimeUtcTicks = started,
            ProjectName    = projectName,
            ProjectPath    = projectPath,
            Version        = item.Version,
            State          = EditorState.Available
        };
    }

    /// <summary>
    /// Query WMI for a process command line using System.Management (not wmic.exe).
    /// </summary>
    private static string? GetCommandLine(int pid)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            using ManagementObjectSearcher searcher = new(
                $"SELECT CommandLine FROM Win32_Process WHERE ProcessId = {pid}");

            using var collection = searcher.Get();
            foreach (var obj in collection)
            {
                var cmd = obj["CommandLine"]?.ToString();
                if (!string.IsNullOrEmpty(cmd))
                    return cmd;
            }
        }
        catch
        {
            // WMI query failed
        }

        return null;
    }

    /// <summary>
    /// Extract -projectPath value from a Unity command line.
    /// Handles: -projectPath "path", -projectpath path, -projectPath path
    /// </summary>
    private static string? ExtractProjectPathArgument(string commandLine)
    {
        var match = Regex.Match(
            commandLine,
            "(?:^|\\s)-projectPath\\s+(?:\\\"(?<quoted>[^\\\"]+)\\\"|'(?<quoted>[^']+)'|(?<plain>\\S+))",
            RegexOptions.IgnoreCase);

        if (!match.Success)
            return null;

        return match.Groups["quoted"].Success
            ? match.Groups["quoted"].Value
            : match.Groups["plain"].Value;
    }
}
