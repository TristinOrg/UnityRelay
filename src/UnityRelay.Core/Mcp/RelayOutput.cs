using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace UnityRelay.Core.Mcp;

/// <summary>Formats CLI results without changing the MCP response or the shared activity history.</summary>
public static class RelayOutput
{
    // Console JSON, never embedded in HTML. Keep non-ASCII text readable and inexpensive.
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Validate formatting flags before dispatching any side-effecting command.</summary>
    public static void Validate(bool raw, string? fields, int? maxChars)
    {
        if (raw && (fields != null || maxChars != null))
            throw new ArgumentException("--raw cannot be combined with --fields or --max-chars.");
        if (maxChars is < 128)
            throw new ArgumentException("--max-chars must be at least 128.");
        if (fields != null)
            _ = Selection(fields);
    }

    public static bool Failed(JsonNode result)
    {
        if (result is not JsonObject response) return false;
        if (response["isError"]?.GetValueKind() == JsonValueKind.True) return true;
        var payload = response["structuredContent"] ?? (response["content"] is JsonArray { Count: 1 } items
            ? Decode(items[0]) : null);
        return payload is JsonObject body && (body["success"]?.GetValueKind() == JsonValueKind.False
            || string.Equals(body["status"]?.ToString(), "error", StringComparison.OrdinalIgnoreCase));
    }

    public static string Render(JsonNode envelope, bool raw = false, string? fields = null, int? maxChars = null)
    {
        Validate(raw, fields, maxChars);
        if (raw) return envelope.ToJsonString(Json);

        var output = envelope.DeepClone().AsObject();
        if (output["data"] is JsonObject wrapper && wrapper["result"] is JsonObject result &&
            (result.ContainsKey("structuredContent") || result.ContainsKey("content") || result.ContainsKey("tools")))
        {
            wrapper.Remove("result");
            foreach (var (key, value) in wrapper)
                if (value != null && !output.ContainsKey(key)) output[key] = value.DeepClone();
            if (Failed(result)) output["ok"] = false;
            output["data"] = Unwrap(result, output);
            if (fields != null && output["ok"]?.GetValueKind() == JsonValueKind.True && output["data"] != null)
                output.Remove("message");
        }
        else if (output["ok"]?.GetValueKind() == JsonValueKind.False &&
                 output["data"] is JsonObject failure && failure["requestId"] != null)
        {
            // A transport failure has no MCP result. Keep receipt fields in the same place as a normal call.
            foreach (var (key, value) in failure)
                if (value != null && !output.ContainsKey(key)) output[key] = value.DeepClone();
            output.Remove("data");
        }
        else if (fields == null)
        {
            Summarize(output["data"]);
        }

        // Omit media before projection, while the type discriminator is still present.
        CompactTree(output);
        // Never project away failure diagnostics, including partial outcomes of a batch.
        if (fields != null && output["ok"]?.GetValueKind() == JsonValueKind.True)
            Project(output["data"], Selection(fields));
        var text = output.ToJsonString(Json);
        return maxChars is int limit && text.Length > limit ? Truncate(output, limit) : text;
    }

    // Only shrink Relay's own lists and reports. Never strip paths from tool payloads.
    private static void Summarize(JsonNode? row)
    {
        if (row is JsonArray rows)
            foreach (var item in rows) Summarize(item);
        if (row is not JsonObject record) return;
        if (record["editors"] is JsonArray editors && record.ContainsKey("service"))
            foreach (var editor in editors) BriefEditor(editor);
        if (record["reports"] is JsonArray reports)
            foreach (var report in reports) Summarize(report);
        if (record["ready"]?.GetValueKind() == JsonValueKind.True && record["editor"] != null)
        {
            BriefEditor(record["editor"]);
            record.Remove("advice");
        }
        if (record["entries"] is not JsonArray entries || !record.ContainsKey("listening")) return;
        BriefEditor(record["editor"]);
        for (var i = 0; i < entries.Count; i++)
            if (entries[i] is JsonObject item && item["summary"] is JsonValue summary &&
                item["failed"]?.GetValueKind() != JsonValueKind.True)
                entries[i] = summary.DeepClone();
    }

    private static void BriefEditor(JsonNode? editor)
    {
        if (editor is not JsonObject item || item["pid"] == null || item["project"] == null) return;
        item.Remove("path");
        item.Remove("version");
    }

    private static JsonNode? Decode(JsonNode? item)
    {
        if (item is not JsonObject part || part["type"]?.ToString() != "text" ||
            part["text"] is not JsonValue text || !text.TryGetValue<string>(out var value)) return item;
        if (value.TrimStart() is ['{' or '[', ..])
        {
            try { return JsonNode.Parse(value); }
            catch (JsonException) { /* Plain text starting with a bracket. */ }
        }
        return text;
    }

    private static JsonNode? Unwrap(JsonObject result, JsonObject output)
    {
        if (result["tools"] is JsonArray tools)
        {
            for (var i = 0; i < tools.Count; i++)
                if (tools[i] is JsonObject tool && tool["name"] is JsonValue name) tools[i] = name.DeepClone();
            return result;
        }

        // Coplay commonly sends the same response as both structuredContent and serialized text.
        var payload = result["structuredContent"];
        if (result["content"] is JsonArray content)
        {
            var extra = new JsonArray();
            foreach (var item in content)
            {
                var decoded = Decode(item);
                if (payload == null && content.Count == 1) payload = decoded;
                else if (!JsonNode.DeepEquals(decoded, payload)) extra.Add(decoded?.DeepClone());
            }
            if (payload == null) return extra;
            if (extra.Count > 0) output["content"] = extra;
        }

        if (payload is not JsonObject body || !body.ContainsKey("success"))
            return payload?.DeepClone();
        if (body["success"]?.GetValueKind() == JsonValueKind.False && body["error"] != null)
            output["error"] = body["error"]!.DeepClone();
        foreach (var (key, value) in body)
            if (value != null && key is not ("success" or "data") && output[key] == null)
                output[key] = value.DeepClone();
        return body["data"]?.DeepClone();
    }

    private static void CompactTree(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            // Inline image/audio and embedded resources can dwarf all other tool fields.
            if (obj["type"] is JsonValue type && type.ToString() is "image" or "audio") OmitBinary(obj, "data");
            if (obj.ContainsKey("uri") || obj.ContainsKey("mimeType")) OmitBinary(obj, "blob");
            List<string>? omitted = null;
            foreach (var (key, child) in obj)
            {
                if (child == null) (omitted ??= []).Add(key);
                // JSON Schema defaults, enum values and nullability are part of the tool contract.
                else if (key != "schema") CompactTree(child);
            }
            if (omitted != null)
                foreach (var key in omitted) obj.Remove(key);
        }
        else if (node is JsonArray items)
            foreach (var child in items) CompactTree(child);
    }

    private static void OmitBinary(JsonObject part, string key)
    {
        if (part[key] is JsonValue value && value.TryGetValue<string>(out var text))
            part[key] = new JsonObject { ["omitted"] = true, ["base64Chars"] = text.Length };
    }

    // A whole property wins over a narrower path, regardless of the order of arguments.
    private static JsonObject Selection(string fields)
    {
        var root = new JsonObject();
        foreach (var path in fields.Split(',', StringSplitOptions.TrimEntries))
        {
            var parts = path.Split('.');
            JsonObject? cursor = root;
            for (var i = 0; i < parts.Length; i++)
            {
                var key = parts[i].EndsWith("[]", StringComparison.Ordinal) ? parts[i][..^2] : parts[i];
                if (key.Length == 0 || key.Any(char.IsWhiteSpace) || key.Contains('[') || key.Contains(']'))
                    throw new ArgumentException("Use comma-separated --fields paths such as project,editors.state.");
                if (cursor == null) continue;
                if (i == parts.Length - 1) cursor[key] = true;
                else cursor = (cursor[key] ??= new JsonObject()) as JsonObject;
            }
        }
        return root;
    }

    private static void Project(JsonNode? node, JsonObject fields)
    {
        if (node is JsonArray items)
        {
            foreach (var item in items) Project(item, fields);
            return;
        }
        if (node is not JsonObject obj) return;
        foreach (var key in obj.Select(pair => pair.Key).ToArray())
        {
            if (fields[key] is JsonObject nested) Project(obj[key], nested);
            else if (!fields.ContainsKey(key) && key is not ("project" or "instance" or "pid" or "requestId"
                      or "id" or "status" or "error" or "errors" or "issue" or "success"))
                obj.Remove(key);
        }
    }

    // Bound the serialized line, including quotes and JSON escapes. Never slice the JSON itself.
    private static string Truncate(JsonObject output, int limit)
    {
        var small = new JsonObject { ["ok"] = output["ok"]?.DeepClone(), ["truncated"] = true };
        var data = output["data"] as JsonObject;
        foreach (var key in new[] { "requestId", "status", "instance", "project", "pid", "error" })
        {
            if ((output[key] ?? data?[key]) is not JsonValue value) continue;
            small[key] = value.DeepClone();
            if (small.ToJsonString(Json).Length > limit) small.Remove(key);
        }
        var source = output["error"] != null && small["error"] == null ? output["error"] : output["data"];
        var preview = source is JsonValue scalar ? scalar.ToString() : source?.ToJsonString(Json);
        var best = small.ToJsonString(Json);
        if (string.IsNullOrEmpty(preview)) return best;
        var low = 1;
        var high = Math.Min(preview.Length, limit);
        while (low <= high)
        {
            var mid = low + (high - low) / 2;
            var count = char.IsHighSurrogate(preview[mid - 1]) ? mid - 1 : mid;
            small["preview"] = preview[..count];
            var candidate = small.ToJsonString(Json);
            if (candidate.Length <= limit)
            {
                best = candidate;
                low = mid + 1;
            }
            else high = mid - 1;
        }
        return best;
    }
}
