using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace UnityRelay.Core.Mcp;

/// <summary>One short-lived Coplay session per invocation. Never share a client's active editor.</summary>
public sealed class RelaySession : IAsyncDisposable
{
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false })
        { BaseAddress = new Uri("http://127.0.0.1:9000/mcp"), Timeout = TimeSpan.FromMinutes(5) };
    private int _id;
    public string Instance { get; }

    private RelaySession(string instance)
    {
        Instance = instance;
        _http.DefaultRequestHeaders.Add("Accept", "application/json, text/event-stream");
    }

    public static async Task<RelaySession> OpenAsync(string project, string path, CancellationToken token)
    {
        var session = new RelaySession($"{project}@{CoplayUnityInstance.ProjectHash(path)}");
        try
        {
            await session.RequestAsync("initialize", new
            {
                protocolVersion = "2025-06-18", capabilities = new { },
                clientInfo = new { name = "UnityRelay", version = "0.3.0" }
            }, token);
            using var ack = await session._http.PostAsJsonAsync("", new
                { jsonrpc = "2.0", method = "notifications/initialized" }, token);
            ack.EnsureSuccessStatusCode();
            var selection = await session.RequestAsync("tools/call", new
                { name = "set_active_instance", arguments = new { instance = session.Instance } }, token);
            if (selection["structuredContent"]?["data"]?["instance"]?.GetValue<string>() != session.Instance)
                throw new InvalidOperationException($"Coplay did not confirm {session.Instance}.");
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    public Task<JsonNode> ListAsync(CancellationToken token) => RequestAsync("tools/list", new { }, token);

    public Task<JsonNode> CallAsync(string name, JsonObject arguments, CancellationToken token)
    {
        if (name.Equals("set_active_instance", StringComparison.OrdinalIgnoreCase) ||
            arguments.Any(pair => pair.Key.Equals("unity_instance", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Select the target through UnityRelay only.");
        return RequestAsync("tools/call", new { name, arguments }, token);
    }

    public async Task<JsonNode> ReadAdviceAsync(CancellationToken token)
    {
        var result = await RequestAsync("resources/read", new { uri = "mcpforunity://editor/state" }, token);
        var payload = JsonNode.Parse(result["contents"]![0]!["text"]!.GetValue<string>());
        var state = payload?["data"];
        if (state?["unity"]?["instance_id"]?.ToString() != Instance)
            throw new InvalidOperationException(payload?["message"]?.ToString() ?? "Unverified editor state.");
        return state["advice"]?.DeepClone() ?? throw new InvalidOperationException("Missing Coplay readiness advice.");
    }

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
            return message["result"] ?? throw new InvalidOperationException(
                message["error"]?["message"]?.ToString() ?? "Missing MCP result.");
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
