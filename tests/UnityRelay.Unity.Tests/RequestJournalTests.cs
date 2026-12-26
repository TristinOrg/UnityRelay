using UnityRelay.Core.Mcp;

namespace UnityRelay.Unity.Tests;

public class RequestJournalTests
{
    [Theory]
    [InlineData("Unity plugin session disconnected while awaiting command_result", "Unknown")]
    [InlineData("Timed out waiting for response", "Unknown")]
    [InlineData("Prefab not found", "Failed")]
    public void LostToolResultsAreNotConfirmedFailures(string error, string expected) =>
        Assert.Equal(expected, RequestJournal.FailureState(error));

    [Fact]
    public void LaterErrorTextCanOverrideAnIntroductoryMessage()
    {
        var result = System.Text.Json.Nodes.JsonNode.Parse("""
            {"isError":true,"structuredContent":{"success":false,"error":"Tool failed"},
             "content":[{"type":"text","text":"Opening scene"},{"type":"text","text":"Connection lost"}]}
            """)!;
        Assert.Equal("Connection lost", RequestJournal.ToolFailure(result));
    }

    [Fact]
    public void NormalFailureIgnoresMediaAndUnrelatedData()
    {
        var result = System.Text.Json.Nodes.JsonNode.Parse("""
            {"isError":true,"structuredContent":{"success":false,"message":"Not found","data":{"timeout":60}},
             "content":[{"type":"image","data":"disconnected"}]}
            """)!;
        Assert.Equal("Not found", RequestJournal.ToolFailure(result));
    }

    [Fact]
    public void TrackingDoesNotReplayOrLoseAnInFlightCall()
    {
        var journal = new RequestJournal();
        var id = journal.Begin("A@123", "manage_scene", "save", id: "write-1");
        Assert.Equal("Pending", journal.Find(id)?.Status);
        journal.MarkSent(id);
        Assert.Throws<InvalidOperationException>(() => journal.Begin("A@123", "manage_scene", id: id));
        Parallel.For(0, 300, _ => journal.Finish(journal.Begin(null, "query"), "Succeeded"));
        Assert.Equal(256, journal.Recent(1000).Length);
        Assert.Equal("Running", journal.Find(id)?.Status);
        journal.Finish(id, "Unknown", "connection lost");
        journal.Finish(id, "Succeeded");
        Assert.Equal("Unknown", journal.Find(id)?.Status);
        Assert.NotNull(journal.Find(id)?.DurationMs);
    }

    [Theory]
    [InlineData("Succeeded", true)]
    [InlineData("Unknown", false)]
    public void UncertainResultsOutlastConfirmedCallsWithinBoundedHistory(string subsequent, bool retained)
    {
        var journal = new RequestJournal();
        var id = journal.Begin("A", "save", id: "uncertain");
        journal.MarkSent(id);
        journal.Finish(id, "Unknown");
        for (var i = 0; i < 300; i++) journal.Finish(journal.Begin(null, "query"), subsequent);
        Assert.Equal(256, journal.Recent(1000).Length);
        Assert.Equal(retained, journal.Find(id) != null);
        if (retained) Assert.Throws<InvalidOperationException>(() => journal.Begin("A", "save", id: id));
    }

    [Theory]
    [InlineData("")]
    [InlineData("two words")]
    [InlineData("file/path")]
    public void RejectsInvalidKeys(string id) =>
        Assert.Throws<ArgumentException>(() => new RequestJournal().Begin("A", "query", id: id));
}
