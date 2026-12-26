using System.Buffers;
using System.Net;
using System.Text.Json.Nodes;

namespace UnityRelay.Core.Mcp;

/// <summary>Associates successful Coplay selections with a bounded set of live HTTP sessions.</summary>
internal sealed class McpSessionTargets
{
    internal sealed class Selection
    {
        public volatile string? Instance;
    }

    private readonly Dictionary<string, Selection> _known = new();

    public string? Get(string? session)
    {
        lock (_known) return session == null ? null : _known.GetValueOrDefault(session)?.Instance;
    }

    // Detach the previous selection before awaiting the reply. A lost or late response
    // must never attribute new calls to a stale editor or resurrect a deleted session.
    public Selection? BeginSelection(string? session)
    {
        if (session is not { Length: > 0 and <= 256 }) return null;
        lock (_known)
        {
            if (_known.Count >= 128 && !_known.ContainsKey(session)) _known.Remove(_known.Keys.First());
            return _known[session] = new Selection();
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
    private McpSessionTargets.Selection? _selection;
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
        var frames = sse ? new SseFrames() : null;
        try
        {
            while (true)
            {
                var length = await from.ReadAsync(buffer.AsMemory(), token);
                if (length == 0) break;
                await to.WriteAsync(buffer.AsMemory(0, length), token);
                if (!tracking) continue;
                if (frames != null)
                {
                    frames.Feed(buffer.AsSpan(0, length), captured, this);
                    tracking = !_finished;
                }
                else if (captured.Length + length > MaxBytes)
                {
                    tracking = false;
                    if (request) targets.Remove(session);
                }
                else captured.Write(buffer, 0, length);
            }

            if (tracking && !sse) Inspect(captured.GetBuffer().AsSpan(0, (int)captured.Length), request);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    // Scan UTF-8 once, including CRLF split across reads. The limit applies per event,
    // so even a long stream of progress notifications can end with a small receipt.
    private sealed class SseFrames
    {
        private bool _skipLf;
        private bool _oversized;
        private long _lineBytes;

        public void Feed(ReadOnlySpan<byte> bytes, MemoryStream data, NativeCallCapture capture)
        {
            while (!bytes.IsEmpty && !capture._finished)
            {
                if (_skipLf && bytes[0] == '\n') bytes = bytes[1..];
                _skipLf = false;
                var end = bytes.IndexOfAny((byte)'\r', (byte)'\n');
                var line = end < 0 ? bytes : bytes[..end];
                _lineBytes += line.Length;
                if (data.Length + line.Length > MaxBytes) _oversized = true;
                if (!_oversized) data.Write(line);
                if (end < 0) return;

                if (_lineBytes == 0)
                {
                    if (!_oversized && data.Length > 0)
                        capture.Inspect(data.GetBuffer().AsSpan(0, (int)data.Length), false);
                    data.SetLength(0);
                    _oversized = false;
                }
                else if (!_oversized)
                {
                    var start = (int)(data.Length - _lineBytes);
                    var field = data.GetBuffer().AsSpan(start, (int)_lineBytes);
                    if (field.StartsWith("data:"u8))
                    {
                        field[5..].CopyTo(field);
                        data.SetLength(data.Length - 5);
                        data.WriteByte((byte)'\n');
                    }
                    else data.SetLength(start);
                }
                _lineBytes = 0;
                _skipLf = bytes[end] == '\r';
                bytes = bytes[(end + 1)..];
            }
        }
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
                var selecting = tool == "set_active_instance";
                if (selecting) _selection = targets.BeginSelection(session);
                var instance = selecting ? Text(args?["instance"]) : Text(args?["unity_instance"]) ?? targets.Get(session);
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
            if (!failed && _selection != null &&
                Text(envelope["result"]?["structuredContent"]?["data"]?["instance"]) is { Length: > 0 and <= 240 } confirmed)
                _selection.Instance = confirmed;
            var outcome = failed
                ? RequestJournal.FailureState(envelope["error"]?.ToString() ?? RequestJournal.ToolFailure(envelope["result"]!))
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
