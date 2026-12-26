using System.Text.Json.Nodes;

namespace UnityRelay.Core.Mcp;

/// <summary>Project a freshly retrieved tools/list page before crossing the local control pipe.</summary>
public static class ToolDirectory
{
    public static void Filter(JsonNode page, string? search, bool namesOnly)
    {
        if (page["tools"] is not JsonArray tools) throw new InvalidDataException("Missing MCP tool list.");
        for (var i = tools.Count - 1; i >= 0; --i)
        {
            var name = tools[i]?["name"]?.GetValue<string>() ?? throw new InvalidDataException("Missing MCP tool name.");
            if (search != null && !name.Contains(search, StringComparison.OrdinalIgnoreCase))
                tools.RemoveAt(i);
            else if (namesOnly)
                tools[i] = name;
        }
    }

    /// <summary>Argument index only. The full schema remains authoritative for constraints and examples.</summary>
    public static JsonObject Parameters(JsonNode tool)
    {
        if (tool["inputSchema"] is not JsonObject input || input["properties"] is not JsonObject properties)
            throw new InvalidDataException("No parameter listing. Inspect the full tool with --schema.");
        var args = new JsonObject();
        foreach (var (key, value) in properties)
        {
            var type = Kind(value);
            if (value is JsonObject prop && (prop["enum"] != null || prop["default"] != null || prop.ContainsKey("const")))
            {
                var details = new JsonObject { ["type"] = type };
                foreach (var hint in new[] { "enum", "default", "const" })
                    if (prop[hint] != null) details[hint] = prop[hint]!.DeepClone();
                args[key] = details;
            }
            else args[key] = type;
        }
        var result = new JsonObject
        {
            ["name"] = tool["name"]?.DeepClone(),
            ["required"] = input["required"]?.DeepClone() ?? new JsonArray(),
            ["params"] = args
        };
        foreach (var hint in new[] { "readOnlyHint", "destructiveHint" })
            if (tool["annotations"]?[hint] is JsonValue flag) result[hint] = flag.DeepClone();
        return result;
    }

    private static string Kind(JsonNode? value)
    {
        if (value is not JsonObject item) return "any";
        if ((item["anyOf"] ?? item["oneOf"]) is JsonArray options)
            return string.Join('|', options.Select(Kind).Distinct());
        if (item["type"] is JsonArray types)
            return string.Join('|', types.Select(t => t?.ToString()));
        var type = item["type"]?.ToString() ?? item["$ref"]?.ToString() ?? "any";
        return type == "array" && item["items"] != null ? $"array<{Kind(item["items"])}>" : type;
    }
}
