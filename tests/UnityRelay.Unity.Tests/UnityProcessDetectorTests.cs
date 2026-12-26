using System.Reflection;

namespace UnityRelay.Unity.Tests;

public class UnityProcessDetectorTests
{
    [Fact]
    public void StableProcessCachesOnlyMetadataAndRechecksReusedPid()
    {
        var detector = new UnityProcessDetector();
        var command = $"Unity.exe -projectPath \"{Environment.CurrentDirectory}\"";
        var first = detector.Inspect(42, 10, () => command, () => "A")!;
        first.State = Core.Models.EditorState.Connected;
        var next = detector.Inspect(42, 10, () => throw new Exception(), () => throw new Exception())!;
        Assert.Equal("A", next.Version);
        Assert.Equal(Core.Models.EditorState.Available, next.State);
        Assert.Equal("B", detector.Inspect(42, 11, () => command, () => "B")!.Version);
        Assert.Equal("C", detector.Inspect(42, null, () => command, () => "C")!.Version);
    }

    [Fact]
    public void RetryTransientFailuresAndSkipWorkersWithoutReadingTheirExe()
    {
        var detector = new UnityProcessDetector();
        var command = $"Unity.exe -projectPath \"{Environment.CurrentDirectory}\"";
        Assert.Null(detector.Inspect(42, 10, () => null, () => throw new Exception()));
        Assert.NotNull(detector.Inspect(42, 10, () => command, () => "A"));
        Assert.Null(detector.Inspect(43, 11, () => command + " -name AssetImportWorker0", () => throw new Exception()));
        Assert.Null(detector.Inspect(43, 11, () => throw new Exception(), () => throw new Exception()));
        Assert.Null(detector.Inspect(43, 12, () => command + " -batchMode", () => throw new Exception()));
    }

    [Theory]
    [InlineData("Unity.exe -projectPath \"C:\\Unity Projects\\My Game\" -logFile -", "C:\\Unity Projects\\My Game")]
    [InlineData("Unity.exe -projectPath C:\\Projects\\Game -logFile -", "C:\\Projects\\Game")]
    [InlineData("Unity.exe -projectPath 'C:\\Unity Projects\\My Game'", "C:\\Unity Projects\\My Game")]
    public void ExtractProjectPath_preserves_quoted_spaces(string commandLine, string expected)
    {
        var method = typeof(UnityProcessDetector).GetMethod("ExtractProjectPathArgument", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        Assert.Equal(expected, method.Invoke(null, [commandLine]));
    }
}
