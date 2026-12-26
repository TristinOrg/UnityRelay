using System.Text.Json;
using System.Text.Json.Nodes;

namespace UnityRelay.Core.Mcp;

/// <summary>Dispatcher-owned, opt-in storage for inspecting a CLI result without resending a tool.</summary>
public sealed class TemporaryResults
{
    private const int Capacity = 8;
    private const int MaxBytes = 1024 * 1024;
    private const int LifetimeMs = 120_000;
    private sealed record Entry(RequestJournal.Receipt Receipt, byte[] Payload, long Expires);
    private readonly List<Entry> _entries = [];

    public bool Keep(RequestJournal.Receipt? receipt, JsonNode result, long now)
    {
        if (receipt is not { Source: "cli", Status: "Succeeded" }) return false;
        byte[] bytes;
        try { bytes = JsonSerializer.SerializeToUtf8Bytes(result); }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            // Optional retention cannot invalidate a confirmed result.
            return false;
        }
        if (bytes.Length > MaxBytes) return false;
        Prune(now);
        if (_entries.Count == Capacity) _entries.RemoveAt(0);
        _entries.Add(new(receipt, bytes, now + LifetimeMs));
        return true;
    }

    public JsonNode? Read(RequestJournal.Receipt? receipt, long now)
    {
        Prune(now);
        // A recycled request ID must never expose the previous call's result.
        var entry = _entries.Find(item => ReferenceEquals(item.Receipt, receipt));
        return entry == null ? null : JsonNode.Parse(entry.Payload);
    }

    public void Prune(long now) => _entries.RemoveAll(e => e.Expires <= now);
}
