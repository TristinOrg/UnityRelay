using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using UnityRelay.Core.Mcp;

namespace UnityRelay.UI;

internal static class RelayCommands
{
    private sealed record Editor(string Project, string Path, int Pid, string State, string? Error);
    private sealed record Report(Editor Editor, bool Ready, object? Advice, string? Issue);

    private static string Target(string arg) => arg is "." or ".." ? Path.GetFullPath(arg) : arg;

    private static async Task<JsonElement> QueryAsync(string command, string? target, CancellationToken token)
    {
        var result = await HubControl.SendAsync(new HubRequest(command, target)).WaitAsync(token);
        if (!result.Ok) throw new InvalidOperationException(result.Error);
        return (JsonElement)result.Data!;
    }

    private static async Task<Report> InspectAsync(Editor editor, CancellationToken token)
    {
        if (editor.State != "Connected")
            return new(editor, false, null, editor.Error ?? (editor.State == "Available"
                ? $"Run unity-relay connect {editor.Pid}." : "Waiting for Coplay registration. Check Unity package reload and dialogs."));
        try
        {
            await using var session = await RelaySession.OpenAsync(editor.Project, editor.Path, token);
            var advice = await session.ReadAdviceAsync(token);
            return new(editor, advice["ready_for_tools"]?.GetValue<bool>() == true, advice, null);
        }
        catch (Exception ex) when (!token.IsCancellationRequested) { return new(editor, false, null, ex.Message); }
    }

    public static async Task<HubResult> ForwardAsync(string[] args)
    {
        JsonObject arguments = new();
        if (args is ["call", .., "--args", var json])
        {
            if (json == "-") json = await Console.In.ReadToEndAsync();
            arguments = JsonNode.Parse(json) as JsonObject ?? throw new ArgumentException("Expected a JSON object.");
            args = args[..^2];
        }
        if (args is not (["tools"] or ["tools", _] or ["call", _] or ["call", _, _]))
            throw new ArgumentException("Expected tools [project] or call [project] <tool> [--args JSON|-].");
        var list = args[0] == "tools";
        var target = Target(args.Length == (list ? 2 : 3) ? args[1] : ".");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        var data = await QueryAsync("status", target, token);
        var editor = data.Deserialize<Editor>(HubControl.Json)!;
        if (editor.State != "Connected")
            return new(false, editor, $"Editor is {editor.State}. Run unity-relay doctor.");
        await using var session = await RelaySession.OpenAsync(editor.Project, editor.Path, token);
        var result = list ? await session.ListAsync(token) : await session.CallAsync(args[^1], arguments, token);
        var failed = result["isError"]?.GetValue<bool>() == true ||
            result["structuredContent"]?["success"]?.ToString() == "false";
        return new(!failed, new { session.Instance, result }, failed ? "Coplay tool failed." : null);
    }

    public static async Task<HubResult> CheckAsync(string[] args)
    {
        var wait = args[0] == "wait";
        var seconds = 30;
        if (wait && args is [.., "--timeout", var value])
        {
            if (!int.TryParse(value, out seconds) || seconds is < 1 or > 360)
                throw new ArgumentException("Timeout must be 1 to 360 seconds.");
            args = args[..^2];
        }
        if (args.Length > 2 || args is [_, "--timeout"]) throw new ArgumentException("Invalid target or timeout.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        var token = deadline.Token;
        Report? last = null;
        try
        {
            if (!wait && args.Length == 1)
            {
                var data = await QueryAsync("list", null, token);
                var editors = data.GetProperty("editors").Deserialize<Editor[]>(HubControl.Json)!;
                var reports = await Task.WhenAll(editors.Select(e => InspectAsync(e, token)));
                var ok = reports.Length > 0 && reports.All(r => r.Ready);
                return new(ok, new { service = data.GetProperty("service"), error = data.GetProperty("error"), reports },
                    ok ? null : "No editors or at least one editor is not ready.");
            }
            var target = Target(args.Length == 2 ? args[1] : ".");
            do
            {
                var data = await QueryAsync("status", target, token);
                var editor = data.Deserialize<Editor>(HubControl.Json)!;
                target = editor.Path;
                last = await InspectAsync(editor, token);
                if (last.Ready || !wait || editor.State == "Error")
                    return new(last.Ready, last, last.Ready ? null : last.Issue ?? "Editor is busy.");
                await Task.Delay(750, token);
            } while (true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new(false, last, $"Timed out after {seconds} seconds.");
        }
    }
}
