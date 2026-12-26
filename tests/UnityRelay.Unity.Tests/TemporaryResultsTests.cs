using System.Text.Json.Nodes;
using UnityRelay.Core.Mcp;

namespace UnityRelay.Unity.Tests;

public class TemporaryResultsTests
{
    private static RequestJournal.Receipt Receipt(string id) =>
        new(id, "A", "tool", null, null, "cli", "Succeeded", DateTimeOffset.UtcNow);

    [Fact]
    public void StoredSnapshotExpiresAndCannotBeReadByReusingAnId()
    {
        var cache = new TemporaryResults();
        var journal = new RequestJournal();
        var id = journal.Begin("A", "tool");
        var receipt = journal.Finish(id, "Succeeded")!;
        var payload = new JsonObject { ["name"] = "original" };
        Assert.True(cache.Keep(receipt, payload, 100));
        payload["name"] = "changed";
        Assert.Null(cache.Read(receipt with { Instance = "B" }, 200));
        Assert.Null(cache.Read(receipt with { }, 200));
        Assert.Equal("original", cache.Read(journal.Find(id), 120099)!["name"]!.ToString());
        Assert.Null(cache.Read(receipt, 120100));
    }

    [Fact]
    public void CacheBoundsBytesAndCountAndRejectsUncertainResults()
    {
        var cache = new TemporaryResults();
        var first = Receipt("first");
        var payload = new JsonObject();
        Assert.False(cache.Keep(first with { Source = "mcp" }, payload, 0));
        Assert.False(cache.Keep(first with { Status = "Unknown" }, payload, 0));
        Assert.False(cache.Keep(first, new JsonObject { ["body"] = new string('x', 1024 * 1024) }, 0));
        Assert.True(cache.Keep(first, payload, 0));
        for (var i = 0; i < 7; ++i) Assert.True(cache.Keep(Receipt(i.ToString()), payload, i));
        Assert.NotNull(cache.Read(first, 8));
        Assert.True(cache.Keep(Receipt("last"), payload, 9));
        Assert.Null(cache.Read(first, 10));
    }
}
