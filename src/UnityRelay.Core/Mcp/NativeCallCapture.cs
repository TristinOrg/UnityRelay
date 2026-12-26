using System.Buffers;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace UnityRelay.Core.Mcp;

/// <summary>Associates successful Coplay selections with a bounded set of live HTTP sessions.</summary>
internal sealed class McpSessionTargets
{
    private readonly Dictionary<string, string> _known = new();

    public string? Get(string? session)
    {
        lock (_known) return session == null ? null : _known.GetValueOrDefault(session);
    }

    public void Select(string? session, string? instance)
    {
        if (session is not { Length: > 0 and <= 256 } || instance is not { Length: > 0 and <= 240 }) return;
        lock (_known)
        {
            if (_known.Count >= 128) _known.Remove(_known.Keys.First());
            _known[session] = instance;
        }
    }

    public void Remove(string? session)
    {
        if (session != null) lock (_known) _known.Remove(session);
    }
}

/// <summary>Observes a single proxied tools/call without persisting request or response bodies.</summary>
internal sealed class NativeCallCapture(RequestJournal journal, McpSessionTargets targets, string? session)
{
    internal const int MaxBytes = 128 * 1024;
    private JsonNode? _rpcId;
    private string? _selection;
    private bool _finished;

    public string? RequestId { get; private set; }

    public HttpContent ObserveRequest(HttpListenerRequest request) => new ObservedContent(this, request);

    public Task ForwardResponseAsync(Stream from, Stream to, bool sse, CancellationToken token)
        => ForwardAsync(from, to, request: false, sse, token);

    public void Complete()
    {
        if (!_finished && RequestId != null) journal.Finish(RequestId, "Unknown");
    }

    // Copy first. A full journal, unsupported messages and malformed JSON must never block forwarding.
    private async Task ForwardAsync(Stream from, Stream to, bool request, bool sse, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16384);
        using var captured = new MemoryStream();
        var tracking = true;
        var start = 0;
        try
        {
            while (true)
            {
                var length = await from.ReadAsync(buffer.AsMemory(), token);
                if (length == 0) break;
                await to.WriteAsync(buffer.AsMemory(0, length), token);
                if (!tracking) continue;
                if (captured.Length + length > MaxBytes)
                {
                    tracking = false;
                    continue;
                }
                captured.Write(buffer, 0, length);
                if (sse)
                {
                    start = InspectFrames(captured, start);
                    if (_finished) tracking = false;
                }
            }

            if (tracking && !sse) Inspect(captured.GetBuffer().AsSpan(0, (int)captured.Length), request);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private int InspectFrames(MemoryStream stream, int start)
    {
        var bytes = stream.GetBuffer().AsSpan(0, (int)stream.Length);
        while (!_finished && start < bytes.Length)
        {
            var lf = bytes[start..].IndexOf("\n\n"u8);
            var crlf = bytes[start..].IndexOf("\r\n\r\n"u8);
            var windows = crlf >= 0 && (lf < 0 || crlf < lf);
            var end = windows ? crlf : lf;
            if (end < 0) break;

            var frame = Encoding.UTF8.GetString(bytes.Slice(start, end));
            var lines = frame.Split('\n').Where(line => line.StartsWith("data:", StringComparison.Ordinal));
            var text = string.Join('\n', lines.Select(line => line[5..].Trim()));
            if (text.Length > 0) Inspect(Encoding.UTF8.GetBytes(text), false);
            start += end + (windows ? 4 : 2);
        }
        return start;
    }

    private void Inspect(ReadOnlySpan<byte> bytes, bool request)
    {
        try
        {
            if (JsonNode.Parse(bytes) is not JsonObject envelope || envelope["id"] is not JsonValue rpcId) return;
            if (request)
            {
                if (Text(envelope["method"]) != "tools/call" || envelope["params"] is not JsonObject parameters ||
                    Text(parameters["name"]) is not { } tool) return;
                var args = parameters["arguments"] as JsonObject;
                _selection = tool == "set_active_instance" ? Text(args?["instance"]) : null;
                var instance = _selection ?? Text(args?["unity_instance"]) ?? targets.Get(session);
                var path = Text(args?["prefab_path"] ?? args?["prefabPath"] ?? args?["path"]);
                if (path?.StartsWith("Assets/", StringComparison.Ordinal) != true) path = null;
                _rpcId = rpcId.DeepClone();
                var action = Text(args?["action"]);
                if (action != null && !action.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
                    action = null;
                RequestId = journal.Begin(instance, tool, action, path, source: "mcp");
                journal.MarkSent(RequestId);
                return;
            }

            if (RequestId == null || !JsonNode.DeepEquals(_rpcId, rpcId)) return;
            var failed = envelope["error"] != null;
            if (envelope["result"] is JsonObject result)
                failed |= RelayOutput.Failed(result);
            else if (!failed) return;
            if (!failed && _selection != null)
                targets.Select(session, Text(envelope["result"]?["structuredContent"]?["data"]?["instance"]) ?? _selection);
            var outcome = failed
                ? RequestJournal.FailureState(envelope["error"]?.ToString() ?? envelope["result"]?.ToString())
                : "Succeeded";
            journal.Finish(RequestId, outcome);
            _finished = true;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or ArgumentException or FormatException)
        {
            // Unsupported or ambiguous responses leave the outcome unknown.
        }
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>Preserves the original body length and the transport's cancellation token.</summary>
    private sealed class ObservedContent(NativeCallCapture capture, HttpListenerRequest request) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = request.ContentLength64;
            return length >= 0;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
            => capture.ForwardAsync(request.InputStream, stream, request: true, sse: false, token);
    }
}
