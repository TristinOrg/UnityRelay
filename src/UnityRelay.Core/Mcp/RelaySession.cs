using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace UnityRelay.Core.Mcp;

/// <summary>A Coplay session pinned to a single verified editor. One borrower at a time.</summary>
public sealed class RelaySession : IAsyncDisposable
{
    private readonly HttpClient _http;
    private int _id;
    public string Instance { get; }

    private RelaySession(string instance, Uri endpoint)
    {
        _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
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
        using var response = await _http.PostAsJsonAsync("", new
            { jsonrpc = "2.0", id, method, @params = parameters }, token);
        response.EnsureSuccessStatusCode();
        if (method == "initialize")
            _http.DefaultRequestHeaders.Add("mcp-session-id", response.Headers.GetValues("mcp-session-id").Single());
        var body = await response.Content.ReadAsStringAsync(token);
        var frames = response.Content.Headers.ContentType?.MediaType == "text/event-stream"
            ? body.Split('\n').Where(line => line.StartsWith("data:")).Select(line => line[5..])
            : new[] { body };
        foreach (var frame in frames)
        {
            var message = JsonNode.Parse(frame);
            if (message?["id"]?.ToString() != id.ToString()) continue;
            if (message["error"] != null)
                throw new RelayRpcException(message["error"]?["message"]?.ToString() ?? "MCP request failed.");
            return message["result"] ?? throw new InvalidDataException("Missing MCP result.");
        }
        throw new InvalidOperationException("Missing MCP response.");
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
