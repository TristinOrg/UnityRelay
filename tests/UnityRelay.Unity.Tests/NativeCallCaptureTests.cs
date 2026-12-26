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

    [Fact]
    public async Task LostSelectionCannotAttributeAnUnqualifiedCallToThePreviousProject()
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
        client.DefaultRequestHeaders.Add("mcp-session-id", "switching-client");

        async Task<string?> SendAsync(string tool, object arguments, string result)
        {
            var json = System.Text.Json.JsonSerializer.Serialize(new
                { id = 4, method = "tools/call", @params = new { name = tool, arguments } });
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            var responseTask = client.PostAsync(new Uri(address, "mcp"), content, token);
            var context = await upstream.GetContextAsync().WaitAsync(token);
            await context.Request.InputStream.CopyToAsync(Stream.Null, token);
            context.Response.ContentType = "application/json";
            context.Response.Close(Encoding.UTF8.GetBytes(result), willBlock: true);
            using var response = await responseTask;
            var id = Assert.Single(response.Headers.GetValues("X-UnityRelay-Request-Id"));
            return proxy.Requests.Find(id)!.Instance;
        }

        const string success = """{"id":4,"result":{"content":[]}}""";
        const string selected = """{"id":4,"result":{"structuredContent":{"success":true,"data":{"instance":"First@1234"}}}}""";
        await SendAsync("set_active_instance", new { instance = "First" }, selected);
        Assert.Equal("Other@8888", await SendAsync("manage_scene", new { unity_instance = "Other@8888" }, success));
        Assert.Equal("First@1234", await SendAsync("manage_scene", new { }, success));
        await SendAsync("set_active_instance", new { instance = "Second" }, """{"id":99,"result":{}}""");
        Assert.Null(await SendAsync("manage_scene", new { }, success));
    }

    [Theory]
    [InlineData("text/event-stream", ": ping\r\n\r\ndata: {\"id\":4,\"result\":{\"content\":[]}}\r\n\r\n: trailing\n\n", "Succeeded")]
    [InlineData("text/event-stream", "progress", "Succeeded")]
    [InlineData("text/event-stream", "event: message\rdata: {\"id\":4,\r\ndata: \"result\":{\"content\":[]}}\n\r\n", "Succeeded")]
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
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "mcp"))
        {
            Content = new StringContent(call, Encoding.UTF8, "application/json")
        };
        var responseTask = client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
        var context = await upstream.GetContextAsync().WaitAsync(token);
        using var reader = new StreamReader(context.Request.InputStream);
        Assert.Equal(call, await reader.ReadToEndAsync(token));
        Assert.Equal("test-id", context.Request.Headers["mcp-session-id"]);
        if (body == "over-limit")
            body = System.Text.Json.JsonSerializer.Serialize(new { id = 4, result = new { data = new string('x', 140000) } });
        if (body == "progress")
            body = "data: " + new string('x', 140000) + "\r\n\r\ndata: {\"id\":4,\"result\":{\"content\":[]}}\n\n";
        context.Response.ContentType = type;
        context.Response.SendChunked = true;
        var bytes = Encoding.UTF8.GetBytes(body);
        await context.Response.OutputStream.WriteAsync(bytes.AsMemory(0, 7), token);
        // Force a partial read before sending remaining bytes. One SSE case splits a CRLF.
        using var response = await responseTask;
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        var prefix = new byte[7];
        await stream.ReadExactlyAsync(prefix, token);
        Assert.Equal(bytes[..7], prefix);
        await context.Response.OutputStream.WriteAsync(bytes.AsMemory(7), token);
        context.Response.Close();

        using var output = new MemoryStream();
        output.Write(prefix);
        await stream.CopyToAsync(output, token);
        Assert.Equal(body, Encoding.UTF8.GetString(output.ToArray()));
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
