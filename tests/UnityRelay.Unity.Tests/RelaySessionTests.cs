using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using UnityRelay.Core.Mcp;

namespace UnityRelay.Unity.Tests;

public class RelaySessionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SessionReturnsBeforeStreamClosesAndIgnoresUnrelatedMessages(bool fail)
    {
        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        var endpoint = new Uri($"http://127.0.0.1:{((IPEndPoint)port.LocalEndpoint).Port}/");
        port.Stop();
        using var listener = new HttpListener();
        listener.Prefixes.Add(endpoint.AbsoluteUri);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = ServeAsync();

        async Task ServeAsync()
        {
            foreach (var method in new[] { "initialize", "notifications/initialized", "tools/call", "tools/list", "DELETE" })
            {
                var context = await listener.GetContextAsync().WaitAsync(token);
                using var response = context.Response;
                var request = context.Request;
                if (method == "initialize")
                {
                    Assert.Null(request.Headers["mcp-session-id"]);
                    response.Headers["mcp-session-id"] = "local-test";
                }
                else Assert.Equal("local-test", request.Headers["mcp-session-id"]);
                if (method == "DELETE")
                {
                    Assert.Equal("DELETE", request.HttpMethod);
                    break;
                }
                var input = await JsonNode.ParseAsync(request.InputStream, cancellationToken: token);
                Assert.Equal(method, input!["method"]!.ToString());
                if (method == "notifications/initialized")
                {
                    response.StatusCode = 202;
                    continue;
                }
                if (method == "tools/list")
                {
                    response.ContentType = "text/event-stream; charset=utf-8";
                    response.SendChunked = true;
                    var body = ": ping\r\n\r\ndata:\n\ndata: {\"method\":\"notifications/progress\"}\n\n" +
                        "data: {\"id\":12,\"result\":{}}\n\n" +
                        "data: {\"id\":3,\"method\":\"ping\"}\n\n" +
                        "event: message\r\ndata: {\"id\":3,\r\ndata: " +
                        (fail ? "\"error\":{\"message\":\"timeout\"}}" : "\"result\":{\"tools\":[]}}") + "\r\n\r\n";
                    await response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(body), token);
                    await response.OutputStream.FlushAsync(token);
                    await release.Task.WaitAsync(token);
                    continue;
                }
                var selection = input["params"]?["arguments"]?["instance"]?.ToString();
                var payload = new { id = input["id"], result = new { structuredContent = new { data = new { instance = selection } } } };
                response.ContentType = "application/json";
                var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(payload);
                response.ContentLength64 = bytes.Length;
                await response.OutputStream.WriteAsync(bytes, token);
            }
        }

        try
        {
            await using var session = await RelaySession.OpenAsync("Game", "D:/Game", token, endpoint);
            if (fail)
                Assert.Equal("timeout", (await Assert.ThrowsAsync<RelayRpcException>(() => session.ListAsync(token))).Message);
            else Assert.Empty((await session.ListAsync(token))["tools"]!.AsArray());
            release.TrySetResult();
        }
        finally { release.TrySetResult(); }
        await server;
    }
}
