using System.Text.Json.Nodes;
using UnityRelay.Core.Mcp;

namespace UnityRelay.Unity.Tests;

public class RelayOutputTests
{
    private static JsonObject Envelope(JsonNode data) => new() { ["ok"] = true, ["data"] = data, ["error"] = null };

    private static JsonObject Call(JsonObject result) => Envelope(new JsonObject
    {
        ["instance"] = "Game@abc",
        ["requestId"] = "42",
        ["result"] = result
    });

    private static JsonObject Text(string content) => new() { ["type"] = "text", ["text"] = content };

    [Fact]
    public void CompactCallRemovesDuplicateContentAndKeepsAdditionalTextAndIdentity()
    {
        var payload = JsonNode.Parse("""{"success":true,"data":{"name":"玩家","empty":null,"active":false}}""")!;
        var call = Call(new JsonObject
        {
            ["structuredContent"] = payload,
            ["content"] = new JsonArray(Text(payload.ToJsonString()), Text("Non-duplicate note.")),
            ["isError"] = false
        });
        var before = call.DeepClone();
        var line = RelayOutput.Render(call);
        var compact = JsonNode.Parse(line)!;
        Assert.Contains("玩家", line);
        Assert.Equal("Game@abc", compact["instance"]!.GetValue<string>());
        Assert.Equal("42", compact["requestId"]!.GetValue<string>());
        Assert.Equal("Non-duplicate note.", Assert.Single(compact["content"]!.AsArray())!.GetValue<string>());
        Assert.False(compact["data"]!["active"]!.GetValue<bool>());
        Assert.DoesNotContain("empty", line);
        Assert.DoesNotContain("structuredContent", line);
        Assert.True(JsonNode.DeepEquals(before, call));
        Assert.True(JsonNode.DeepEquals(before, JsonNode.Parse(RelayOutput.Render(call, raw: true))));
    }

    [Theory]
    [InlineData("error", true)]
    [InlineData("success", false)]
    public void TextOnlyToolResultsRecognizeErrors(string status, bool failed)
    {
        var tool = new JsonObject { ["content"] = new JsonArray(Text($"{{\"status\":\"{status}\"}}")) };
        Assert.Equal(failed, RelayOutput.Failed(tool));
        var output = JsonNode.Parse(RelayOutput.Render(Call(tool)))!;
        Assert.Equal(!failed, output["ok"]!.GetValue<bool>());
        Assert.Equal(status, output["data"]!["status"]!.GetValue<string>());
    }

    [Fact]
    public void FailurePreservesDiagnosticsEvenWhenFieldsAreSelected()
    {
        var tool = JsonNode.Parse("""
            {"structuredContent":{"success":false,"error":"Object missing","hint":"Check the path","data":{"requested":"A"}}}
            """)!.AsObject();
        var call = Call(tool);
        call["ok"] = false;
        call["error"] = "Coplay tool failed.";
        call["data"]!["status"] = "Failed";
        var result = JsonNode.Parse(RelayOutput.Render(call, fields: "name"))!;
        Assert.True(RelayOutput.Failed(tool));
        Assert.False(result["ok"]!.GetValue<bool>());
        Assert.Equal("Failed", result["status"]!.GetValue<string>());
        Assert.Equal("Object missing", result["error"]!.GetValue<string>());
        Assert.Equal("Check the path", result["hint"]!.GetValue<string>());
        Assert.Equal("A", result["data"]!["requested"]!.GetValue<string>());
    }

    [Fact]
    public void MissingToolResultPreservesTheTopLevelReceiptEvenWithProjection()
    {
        var response = JsonNode.Parse("""
            {"ok":false,"data":{"instance":"Game@abc","requestId":"k","status":"Unknown","sent":true},"error":"timeout"}
            """)!;
        var result = JsonNode.Parse(RelayOutput.Render(response, fields: "name"))!;
        Assert.Equal("k", result["requestId"]!.GetValue<string>());
        Assert.Equal("Unknown", result["status"]!.GetValue<string>());
        Assert.True(result["sent"]!.GetValue<bool>());
        Assert.Equal("Game@abc", result["instance"]!.GetValue<string>());
        Assert.Equal("timeout", result["error"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(response, JsonNode.Parse(RelayOutput.Render(response, raw: true))));
    }

    [Fact]
    public void SchemaInspectionPreservesNullDefaults()
    {
        var schema = JsonNode.Parse("""{"instance":"Game@abc","schema":{"properties":{"name":{"default":null}}}}""")!;
        var output = JsonNode.Parse(RelayOutput.Render(Envelope(schema)))!;
        Assert.True(JsonNode.DeepEquals(schema, output["data"]));
    }

    [Fact]
    public void CompactDirectoryKeepsIdentitiesAndLetsCallersSelectPaths()
    {
        var list = Envelope(JsonNode.Parse("""
            {"service":"ok","editors":[{"pid":10,"project":"Demo","path":"D:/Games/Demo","version":"2022","state":"Connected"}]}
            """)!);
        var text = RelayOutput.Render(list);
        Assert.DoesNotContain("D:/Games/Demo", text);
        Assert.Contains("Demo", text);
        Assert.Contains("Connected", text);
        Assert.Contains("D:/Games/Demo", RelayOutput.Render(list, fields: "editors.path"));
        Assert.Contains("D:/Games/Demo", RelayOutput.Render(list, raw: true));
    }

    [Fact]
    public void ToolsKeepNamesAndPaginationWithoutRepeatingSchemas()
    {
        var tools = JsonNode.Parse("""{"tools":[{"name":"scene","inputSchema":{"type":"object"}}],"nextCursor":"next"}""")!;
        var result = JsonNode.Parse(RelayOutput.Render(Call(tools.AsObject())))!;
        Assert.Equal("scene", result["data"]!["tools"]![0]!.GetValue<string>());
        Assert.Equal("next", result["data"]!["nextCursor"]!.GetValue<string>());
    }

    [Fact]
    public void BinaryPartsAreReplacedWithSizeMarkersOnlyInCompactMode()
    {
        var call = Call(JsonNode.Parse("""
            {"content":[{"type":"image","mimeType":"image/png","data":"AAAA"},
                {"type":"audio","mimeType":"audio/wav","data":"BBBB"},
                {"type":"resource","resource":{"uri":"sample.bin","blob":"CCCC"}}]}
            """)!.AsObject());
        var result = JsonNode.Parse(RelayOutput.Render(call))!["data"]!;
        Assert.True(result[0]!["data"]!["omitted"]!.GetValue<bool>());
        Assert.Equal(4, result[1]!["data"]!["base64Chars"]!.GetValue<int>());
        Assert.Equal(4, result[2]!["resource"]!["blob"]!["base64Chars"]!.GetValue<int>());
        Assert.Contains("CCCC", RelayOutput.Render(call, raw: true));
    }

    [Fact]
    public void SelectedFieldsSuppressSuccessMessagesAndRetainTheRoutingIdentity()
    {
        var call = Call(JsonNode.Parse("""
            {"structuredContent":{"success":true,"message":"ok","data":{"name":"Gate","path":"Assets/Gate.prefab"}}}
            """)!.AsObject());
        var result = JsonNode.Parse(RelayOutput.Render(call, fields: "name"))!;
        Assert.Null(result["message"]);
        Assert.Null(result["data"]!["path"]);
        Assert.Equal("Gate", result["data"]!["name"]!.GetValue<string>());
        Assert.Equal("42", result["requestId"]!.GetValue<string>());
        Assert.Equal("Game@abc", result["instance"]!.GetValue<string>());
    }

    [Fact]
    public void ProjectionPreservesFalseZeroAndArrayPositions()
    {
        var rows = JsonNode.Parse("""
            {"editors":[{"project":"A","pid":1,"hidden":"skip","scene":{"count":0,"saved":false,"big":"skip"}},null],"hidden":"skip"}
            """)!;
        var text = RelayOutput.Render(Envelope(rows), fields: "editors[].scene.count, editors.scene.saved");
        Assert.DoesNotContain("skip", text);
        var editors = JsonNode.Parse(text)!["data"]!["editors"]!;
        Assert.Equal(2, editors.AsArray().Count);
        Assert.Null(editors[1]);
        Assert.Equal("A", editors[0]!["project"]!.GetValue<string>());
        Assert.Equal(1, editors[0]!["pid"]!.GetValue<int>());
        Assert.Equal(0, editors[0]!["scene"]!["count"]!.GetValue<int>());
        Assert.False(editors[0]!["scene"]!["saved"]!.GetValue<bool>());
    }

    [Fact]
    public void ActivityDefaultsToSummariesButSupportsDetailProjection()
    {
        var data = Envelope(JsonNode.Parse("""
            [{"listening":true,"entries":[{"summary":"#1 Read scene","details":"verbose","failed":false}]}]
            """)!);
        var compact = JsonNode.Parse(RelayOutput.Render(data))!;
        Assert.Equal("#1 Read scene", compact["data"]![0]!["entries"]![0]!.GetValue<string>());
        var selected = JsonNode.Parse(RelayOutput.Render(data, fields: "entries.details"))!;
        Assert.Equal("verbose", selected["data"]![0]!["entries"]![0]!["details"]!.GetValue<string>());
    }

    [Fact]
    public void TruncationIsExplicitAndNeverProducesInvalidJson()
    {
        var call = Call(new JsonObject { ["content"] = new JsonArray(Text(string.Concat(Enumerable.Repeat("Hi 🌍\"\n", 2048)))) });
        foreach (var limit in new[] { 128, 129, 177, 240, 512 })
        {
            var line = RelayOutput.Render(call, maxChars: limit);
            Assert.True(line.Length <= limit);
            var result = JsonNode.Parse(line)!;
            Assert.True(result["truncated"]!.GetValue<bool>());
            Assert.Equal("42", result["requestId"]!.GetValue<string>());
            Assert.Equal("Game@abc", result["instance"]!.GetValue<string>());
        }
    }

    [Theory]
    [InlineData(true, "name", null)]
    [InlineData(true, null, 200)]
    [InlineData(false, null, 127)]
    [InlineData(false, "scene..name", null)]
    [InlineData(false, "project,", null)]
    [InlineData(false, "a[1]", null)]
    public void ValidateRejectsBadOptionsBeforeDispatch(bool raw, string? fields, int? limit)
    {
        Assert.Throws<ArgumentException>(() => RelayOutput.Validate(raw, fields, limit));
    }
}
