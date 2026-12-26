using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;

namespace UnityRelay.Core.Mcp;

/// <summary>A Coplay session pinned to a single verified editor. One borrower at a time.</summary>
public sealed class RelaySession : IAsyncDisposable
{
    // Reuse loopback connections, never the session header or target of another borrower.
    private static readonly SocketsHttpHandler Transport = new()
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1)
    };
    private readonly HttpClient _http;
    private int _id;
    public string Instance { get; }

    private RelaySession(string instance, Uri endpoint)
    {
        _http = new HttpClient(Transport, disposeHandler: false)
            { BaseAddress = endpoint, Timeout = TimeSpan.FromMinutes(6) };
        Instance = instance;
        _http.DefaultRequestHeaders.Add("Accept", "application/json, text/event-stream");
    }

    public static async Task<RelaySession> OpenAsync(string project, string path, CancellationToken token, Uri? endpoint = null)
    {
        var session = new RelaySession($"{project}@{CoplayUnityInstance.ProjectHash(path)}",
            endpoint ?? new Uri("http://127.0.0.1:9000/mcp"));
        try
        {
            await session.RequestAsync("initialize", new
            {
                protocolVersion = "2025-06-18", capabilities = new { },
                clientInfo = new { name = "UnityRelay", version = "0.4.0" }
            }, token);
            using var ack = await session._http.PostAsJsonAsync("", new
                { jsonrpc = "2.0", method = "notifications/initialized" }, token);
            ack.EnsureSuccessStatusCode();
            await session.ConfirmSelectionAsync(token);
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    // Coplay resolves this locally. Reading editor/state instead would wait for a Unity frame.
    public async Task ConfirmSelectionAsync(CancellationToken token)
    {
        var selection = await RequestAsync("tools/call", new
            { name = "set_active_instance", arguments = new { instance = Instance } }, token);
        if (selection["structuredContent"]?["data"]?["instance"]?.GetValue<string>() != Instance)
            throw new InvalidOperationException($"Coplay did not confirm {Instance}.");
    }

    public Task<JsonNode> ListAsync(CancellationToken token) => RequestAsync("tools/list", new { }, token);

    public static void ValidateCall(string name, JsonObject arguments)
    {
        if (string.IsNullOrWhiteSpace(name) || name.StartsWith("--") ||
            name.Equals("set_active_instance", StringComparison.OrdinalIgnoreCase) ||
            arguments.Any(pair => pair.Key.Equals("unity_instance", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Select the target through UnityRelay only.");
    }

    public Task<JsonNode> CallAsync(string name, JsonObject arguments, CancellationToken token)
    {
        ValidateCall(name, arguments);
        return RequestAsync("tools/call", new { name, arguments }, token);
    }

    public async Task<JsonNode> ReadStateAsync(CancellationToken token)
    {
        var result = await RequestAsync("resources/read", new { uri = "mcpforunity://editor/state" }, token);
        var payload = JsonNode.Parse(result["contents"]![0]!["text"]!.GetValue<string>());
        var state = payload?["data"];
        if (state?["unity"]?["instance_id"]?.ToString() != Instance)
            throw new InvalidOperationException(payload?["message"]?.ToString() ?? "Unverified editor state.");
        if (state["advice"]?["ready_for_tools"] == null)
            throw new InvalidOperationException("Missing Coplay readiness advice.");
        return state;
    }

    public async Task<JsonNode> ReadAdviceAsync(CancellationToken token) =>
        (await ReadStateAsync(token))["advice"]!.DeepClone();

    private async Task<JsonNode> RequestAsync(string method, object parameters, CancellationToken token)
    {
        var id = ++_id;
        using var request = new HttpRequestMessage(HttpMethod.Post, "")
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id, method, @params = parameters })
        };
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (method == "initialize")
            _http.DefaultRequestHeaders.Add("mcp-session-id", response.Headers.GetValues("mcp-session-id").Single());
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        if (string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            // A server can leave the event stream open after returning the matching result.
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var frame = new StringBuilder();
            while (true)
            {
                var line = await reader.ReadLineAsync(token).ConfigureAwait(false);
                if (string.IsNullOrEmpty(line))
                {
                    if (frame.Length > 0)
                    {
                        if (Result(JsonNode.Parse(frame.ToString()), id) is { } result) return result;
                        frame.Clear();
                    }
                    if (line == null) break;
                }
                else if (line.StartsWith("data:", StringComparison.Ordinal) && !line.AsSpan(5).IsWhiteSpace())
                    frame.Append(line.AsSpan(line[5] == ' ' ? 6 : 5)).Append('\n');
            }
        }
        else if (Result(await JsonNode.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false), id)
                 is { } result) return result;
        throw new InvalidOperationException("Missing MCP response.");
    }

    private static JsonNode? Result(JsonNode? message, int id)
    {
        if (message is not JsonObject obj || obj["id"] is not JsonValue value ||
            !value.TryGetValue<int>(out var responseId) || responseId != id || obj.ContainsKey("method")) return null;
        if (obj["error"] != null)
            throw new RelayRpcException(obj["error"]?["message"]?.ToString() ?? "MCP request failed.");
        return obj["result"] ?? throw new InvalidDataException("Missing MCP result.");
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_http.DefaultRequestHeaders.Contains("mcp-session-id"))
            {
                using var timeout = new CancellationTokenSource(1000);
                using var response = await _http.DeleteAsync("", timeout.Token);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { }
        finally { _http.Dispose(); }
    }
}

/// <summary>A JSON-RPC error with a matching response ID, distinct from a lost response.</summary>
public sealed class RelayRpcException(string message) : Exception(message);
