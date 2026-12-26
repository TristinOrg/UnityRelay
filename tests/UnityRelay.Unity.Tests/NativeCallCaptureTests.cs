using System.Net;
using System.Net.Sockets;
using System.Text;
using UnityRelay.Core.Mcp;

namespace UnityRelay.Unity.Tests;

/// <summary>Exercises native HTTP MCP forwarding with a loopback stub and no Unity dependency.</summary>
public sealed class NativeCallCaptureTests
{
    private static Uri Address()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return new Uri($"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/");
    }

    [Theory]
    [InlineData("application/json", "{\"id\":4,\"result\":{\"isError\":true,\"content\":[{\"type\":\"text\",\"text\":\"connection lost\"}]}}", "Unknown")]
    [InlineData("application/json", "over-limit", "Unknown")]
    [InlineData("application/json", "{\"id\":4,\"result\":{\"isError\":false}}", "Succeeded")]
    [InlineData("application/json", "{\"id\":4,\"result\":{\"structuredContent\":{\"success\":false}}}", "Failed")]
    [InlineData("application/json", "{\"id\":4,\"error\":{\"code\":-32602}}", "Failed")]
    [InlineData("application/json", "{\"id\":9,\"result\":{}}", "Unknown")]
    [InlineData("text/event-stream", "data: {\"id\":1,\"result\":{}}\n\nevent: message\r\ndata: {\"id\":4,\"result\":{\"isError\":true}}\r\n\r\n", "Failed")]
    [InlineData("text/event-stream", "data: {\"id\":4,\"result\":{\"content\":[]}}\n\n", "Succeeded")]
    public async Task NativeTransportPreservesBodyAndTracksOnlyMatchingReceipts(string type, string body, string state)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = cancellation.Token;
        using var upstream = new HttpListener();
        var server = Address();
        upstream.Prefixes.Add(server.AbsoluteUri);
        upstream.Start();
        await using var proxy = new HttpMcpReverseProxy();
        var address = Address();
        await proxy.StartAsync(address, server, token);

        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        client.DefaultRequestHeaders.Add("mcp-session-id", "test-id");
        const string call = """
            {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"manage_scene","arguments":{"action":"get_active","private":"secret","unity_instance":"Test@1234"}}}
            """;
        using var content = new StringContent(call, Encoding.UTF8, "application/json");
        var responseTask = client.PostAsync(new Uri(address, "mcp"), content, token);
        var context = await upstream.GetContextAsync().WaitAsync(token);
        using var reader = new StreamReader(context.Request.InputStream);
        Assert.Equal(call, await reader.ReadToEndAsync(token));
        Assert.Equal("test-id", context.Request.Headers["mcp-session-id"]);
        if (body == "over-limit")
            body = System.Text.Json.JsonSerializer.Serialize(new { id = 4, result = new { data = new string('x', 140000) } });
        context.Response.ContentType = type;
        context.Response.SendChunked = true;
        var bytes = Encoding.UTF8.GetBytes(body);
        await context.Response.OutputStream.WriteAsync(bytes.AsMemory(0, 7), token);
        await context.Response.OutputStream.WriteAsync(bytes.AsMemory(7), token);
        context.Response.Close();

        using var response = await responseTask;
        Assert.Equal(body, await response.Content.ReadAsStringAsync(token));
        var id = Assert.Single(response.Headers.GetValues("X-UnityRelay-Request-Id"));
        var record = Assert.Single(proxy.Requests.Recent(2));
        Assert.Equal(id, record.RequestId);
        Assert.Equal("mcp", record.Source);
        Assert.Equal("Test@1234", record.Instance);
        Assert.Equal("get_active", record.Action);
        Assert.Equal(state, record.Status);
        Assert.DoesNotContain("secret", record.ToString());
    }
}
