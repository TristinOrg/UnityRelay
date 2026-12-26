using System.Text.Json.Nodes;
using UnityRelay.Core.Mcp;

namespace UnityRelay.Unity.Tests;

public class ToolDirectoryTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SearchFiltersByNameAndPreservesPageMetadata(bool namesOnly)
    {
        var page = JsonNode.Parse("""
            {"tools":[{"name":"scene","title":"Prefab"},{"name":"manage_prefabs","title":"Manage"}],"nextCursor":"more"}
            """)!;
        ToolDirectory.Filter(page, "PREFAB", namesOnly);
        var match = Assert.Single(page["tools"]!.AsArray())!;
        Assert.Equal("manage_prefabs", (namesOnly ? match : match["name"])!.ToString());
        if (!namesOnly) Assert.Equal("Manage", match["title"]!.ToString());
        Assert.Equal("more", page["nextCursor"]!.ToString());
    }

    [Fact]
    public void ParameterIndexKeepsRequiredFieldsEnumsTypesDefaultsAndSafetyHints()
    {
        var tool = JsonNode.Parse("""
            {"name":"manage","description":"Long example","annotations":{"destructiveHint":true},
              "inputSchema":{"required":["action"],"properties":{
                "action":{"type":"string","enum":["read","write"]},
                "name":{"anyOf":[{"type":"string"},{"type":"null"}],"default":null},
                "items":{"type":"array","items":{"type":"object"}},
                "enabled":{"type":"boolean","default":false}}}}
            """)!;
        var original = tool.ToJsonString();
        var view = ToolDirectory.Parameters(tool);
        Assert.Equal("action", view["required"]![0]!.ToString());
        Assert.Equal("write", view["params"]!["action"]!["enum"]![1]!.ToString());
        Assert.Equal("string|null", view["params"]!["name"]!.ToString());
        Assert.Equal("array<object>", view["params"]!["items"]!.ToString());
        Assert.False(view["params"]!["enabled"]!["default"]!.GetValue<bool>());
        Assert.True(view["destructiveHint"]!.GetValue<bool>());
        Assert.DoesNotContain("Long example", view.ToJsonString());
        Assert.Equal(original, tool.ToJsonString());
    }
}
