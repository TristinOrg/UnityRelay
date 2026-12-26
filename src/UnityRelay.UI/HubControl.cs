using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using UnityRelay.UI.ViewModels;

namespace UnityRelay.UI;

internal sealed record HubRequest(string Command, string? Target, Automation? Operation = null);
internal sealed record HubResult(bool Ok, object? Data = null, string? Error = null);

internal static class HubControl
{
    private const string PipeName = "Tristin.UnityMCPHub.Control.v1";
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Started on the Avalonia dispatcher so that every request uses the same UI-bound sessions.
    public static async Task ListenAsync(MainViewModel model, Action exit, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try { await pipe.WaitForConnectionAsync(token); }
                catch
                {
                    pipe.Dispose();
                    throw;
                }
                _ = ServeAsync(pipe, model, exit, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private static async Task ServeAsync(NamedPipeServerStream pipe, MainViewModel model, Action exit, CancellationToken token)
    {
        using (pipe)
        try
        {
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            HubResult result;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var line = await reader.ReadLineAsync(timeout.Token);
                if (line == null)
                    return;
                var request = JsonSerializer.Deserialize<HubRequest>(line, Json) ?? throw new JsonException();
                if (request.Command == "stop")
                {
                    await writer.WriteLineAsync(JsonSerializer.Serialize(
                        new HubResult(true, new { stopping = true }), Json));
                    exit();
                    return;
                }
                if (request.Command == "automate" && request.Operation != null)
                {
                    using var disconnected = new CancellationTokenSource();
                    using var finished = new CancellationTokenSource();
                    var monitor = MonitorCallerAsync(reader, disconnected, finished.Token);
                    try { result = await model.AutomateAsync(request.Operation, token, disconnected.Token); }
                    finally
                    {
                        finished.Cancel();
                        await monitor;
                    }
                }
                else if (request.Command is "request" or "request-result")
                    result = model.GetRequest(request.Target, request.Command == "request-result");
                else if (request.Command is "events" or "activity-query")
                    result = await model.EventsAsync(request.Command, request.Target, token);
                else
                    result = new HubResult(true, await model.ControlAsync(request.Command, request.Target));
            }
            catch (Exception ex) { result = new HubResult(false, Error: ex.Message); }
            await writer.WriteLineAsync(JsonSerializer.Serialize(result, Json));
        }
        catch (IOException) { /* The requesting process has exited. */ }
    }

    // A CLI client keeps the duplex pipe open for the whole operation. Cancel its
    // preflight if that client disappears, but still collect any dispatched result.
    private static async Task MonitorCallerAsync(StreamReader reader, CancellationTokenSource disconnected,
        CancellationToken finished)
    {
        try { await reader.ReadLineAsync(finished); }
        catch (OperationCanceledException) when (finished.IsCancellationRequested) { return; }
        catch (IOException) { }
        if (!finished.IsCancellationRequested) disconnected.Cancel();
    }

    public static async Task<HubResult> SendAsync(HubRequest request)
    {
        var submitted = false;
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try { await pipe.ConnectAsync(request.Command == "stop" ? 2500 : 350); }
            catch (TimeoutException) when (request.Command == "stop")
            {
                return new HubResult(false, Error: "No running Relay responded.");
            }
            catch (TimeoutException)
            {
                using var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--background")
                {
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
                await pipe.ConnectAsync(10000);
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(8));
            using var reader = new StreamReader(pipe);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
            submitted = true;
            await writer.WriteLineAsync(JsonSerializer.Serialize(request, Json));
            var line = await reader.ReadLineAsync(timeout.Token);
            return JsonSerializer.Deserialize<HubResult>(line ?? throw new IOException("Hub closed."), Json)!;
        }
        catch (Exception ex) when (submitted && request.Operation?.RequestId != null)
        {
            return new HubResult(false, new { request.Operation.RequestId, status = "Unknown" },
                $"Control connection lost. Check the request before retrying. {ex.Message}");
        }
        catch (TimeoutException)
        {
            return new HubResult(false, Error: "Hub control unavailable. Exit older Hub versions and retry.");
        }
        catch (Exception ex) { return new HubResult(false, Error: ex.Message); }
    }
}
