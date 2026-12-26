using System.Text.Json.Nodes;

namespace UnityRelay.Core.Mcp;

/// <summary>Small process-local receipts. Never retain full arguments or response bodies.</summary>
public sealed class RequestJournal
{
    private const int Limit = 256;
    private readonly object _sync = new();
    private readonly List<Receipt> _history = [];

    public sealed record Receipt(string RequestId, string? Instance, string Tool, string? Action, string? Target,
        string Source, string Status, DateTimeOffset Started, long? DurationMs = null, string? Error = null);

    public string Begin(string? instance, string tool, string? action = null, string? target = null,
        string? id = null, string source = "cli")
    {
        id ??= Guid.NewGuid().ToString("N")[..16];
        if (id.Length is < 1 or > 64 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new ArgumentException("Request ID must be 1-64 letters, digits, hyphens or underscores.");
        lock (_sync)
        {
            if (_history.Any(r => r.RequestId == id))
                throw new InvalidOperationException($"Duplicate request. Check request {id} before proceeding.");
            if (_history.Count >= Limit)
            {
                // Prefer losing a confirmed result to losing the only trace of an uncertain write.
                var oldest = _history.FindLastIndex(r => r.DurationMs != null && r.Status != "Unknown");
                if (oldest < 0) oldest = _history.FindLastIndex(r => r.DurationMs != null);
                if (oldest < 0) throw new InvalidOperationException("Too many in-flight requests.");
                _history.RemoveAt(oldest);
            }
            _history.Insert(0, new(id, Clip(instance), Clip(tool)!, Clip(action), Clip(target), source,
                "Pending", DateTimeOffset.UtcNow));
        }
        return id;
    }

    public Receipt? Find(string id)
    {
        lock (_sync) return _history.FirstOrDefault(r => r.RequestId == id);
    }

    public Receipt[] Recent(int count)
    {
        lock (_sync) return _history.Take(count).ToArray();
    }

    public void MarkSent(string id)
    {
        lock (_sync)
        {
            var i = _history.FindIndex(r => r.RequestId == id && r.Status == "Pending");
            if (i >= 0) _history[i] = _history[i] with { Status = "Running" };
        }
    }

    // Coplay may return success:false after a command was sent but its result was lost.
    public static string FailureState(string? error)
    {
        if (error == null) return "Failed";
        foreach (var reason in new[] { "disconnected", "connection lost", "awaiting command_result",
            "timed out", "timeout", "connection closed", "connection reset", "broken pipe" })
            if (error.Contains(reason, StringComparison.OrdinalIgnoreCase)) return "Unknown";
        return "Failed";
    }

    // Coplay may send an explanation followed by the actual transport error.
    // Inspect only diagnostic fields and text, never the asset data or media.
    public static string ToolFailure(JsonNode result)
    {
        var body = result["structuredContent"] as JsonObject;
        var first = body?["error"]?.ToString();
        if (first != null && FailureState(first) == "Unknown") return first;
        var message = body?["message"]?.ToString();
        if (message != null && FailureState(message) == "Unknown") return message;
        first ??= message;
        if (result["content"] is JsonArray parts)
            foreach (var block in parts.OfType<JsonObject>())
            {
                if (block["type"]?.ToString() != "text" || block["text"]?.ToString() is not { Length: > 0 } text) continue;
                if (FailureState(text) == "Unknown") return text;
                first ??= text;
            }
        return first ?? "Coplay tool failed.";
    }

    public Receipt? Finish(string id, string state, string? error = null)
    {
        lock (_sync)
        {
            var i = _history.FindIndex(r => r.RequestId == id && r.DurationMs == null);
            if (i < 0) return null;
            var request = _history[i];
            return _history[i] = request with
            {
                Status = state, Error = Clip(error),
                DurationMs = Math.Max(0, (long)(DateTimeOffset.UtcNow - request.Started).TotalMilliseconds)
            };
        }
    }

    private static string? Clip(string? text) => text is { Length: > 240 } ? text[..240] + "…" : text;
}
