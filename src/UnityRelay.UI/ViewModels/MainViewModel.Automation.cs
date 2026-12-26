using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using UnityRelay.Core.Mcp;
using UnityRelay.Core.Models;
using UnityRelay.Unity;

namespace UnityRelay.UI.ViewModels;

public partial class MainViewModel
{
    private RequestJournal Journal => _mcpProxy.Requests;
    private readonly TemporaryResults _results = new();

    internal HubResult GetRequest(string? id, bool includeResult)
    {
        if (!includeResult && id?.StartsWith("last:") == true && int.TryParse(id[5..], out var count) && count is >= 1 and <= 256)
            return new(true, Journal.Recent(count));
        var receipt = Journal.Find(id ?? "");
        if (receipt == null)
            return new(false, Error: "No retained receipt. This does not prove the operation was never sent.");
        if (!includeResult) return new(true, receipt);
        var result = _results.Read(receipt, Environment.TickCount64);
        if (result == null)
            return new(false, new { receipt.Instance, receipt.RequestId, receipt.Status },
                "Result not retained or expired. Check the receipt and target before retrying.");
        return new(true, new { receipt.Instance, receipt.RequestId, receipt.Status, result });
    }

    internal async Task<HubResult> AutomateAsync(Automation op, CancellationToken stopping, CancellationToken caller)
    {
        op.Validate();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        budget.CancelAfter(TimeSpan.FromSeconds(op.Seconds));
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(caller, budget.Token);
        var token = pending.Token;
        try
        {
            await _startup.WaitAsync(token);
            while (IsScanning && EditorInstances.Count == 0) await Task.Delay(40, token);
            if (StartupError != null) return new(false, Error: StartupError);
            if (op.Target == "--all")
            {
                var editors = EditorInstances.ToArray();
                if (editors.Length == 0) return new(false, Error: "No open Unity Editors.");
                var reports = await Task.WhenAll(editors.Select(e => RunForEditorAsync(e, op, token, budget.Token)));
                var ok = reports.All(r => r.Ok);
                if (op.Command == "doctor")
                    return new(ok, new { service = ServiceStatus, reports = reports.Select(r => r.Data).ToArray() },
                        ok ? null : "At least one editor is not ready.");
                return new(ok, reports.Select(r => r.Data).ToArray(), ok ? null : "Some projects are unavailable.");
            }
            // Resolve exactly once. Do not retarget a pending command to another PID after an editor restart.
            EditorInstance editor;
            try { editor = EditorTarget.Resolve(EditorInstances, op.Target); }
            catch (InvalidOperationException)
            {
                await ScanEditorsAsync().WaitAsync(token);
                editor = EditorTarget.Resolve(EditorInstances, op.Target);
            }
            return await RunForEditorAsync(editor, op, token, budget.Token);
        }
        catch (OperationCanceledException)
        {
            return new(false, Error: "Cancelled or timed out before target resolution. No tool sent.");
        }
    }

    private static string? Value(JsonNode? node) =>
        node is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;

    private async Task<HubResult> RunForEditorAsync(EditorInstance editor, Automation op,
        CancellationToken pending, CancellationToken execution)
    {
        var instance = $"{editor.ProjectName}@{CoplayUnityInstance.ProjectHash(editor.ProjectPath)}";
        var arguments = op.Arguments ?? new JsonObject();
        string? id = null;
        if (op.Command == "call")
        {
            try
            {
                id = Journal.Begin(instance, op.Tool!, Value(arguments["action"]),
                    Value(arguments["prefabPath"] ?? arguments["prefab_path"] ?? arguments["assetPath"]
                        ?? arguments["path"] ?? arguments["target"] ?? arguments["name"]), op.RequestId);
            }
            catch (InvalidOperationException ex)
            {
                return new(false, new { instance, op.RequestId, status = "Rejected", sent = false }, ex.Message);
            }
        }
        var sent = false;
        string? issue = null;
        JsonNode? state = null;
        RelaySession? session = null;
        string? registration = null;
        var reusable = false;

        HubResult Failure(string reason, string status)
        {
            if (id != null) Journal.Finish(id, status, reason);
            if (op.Command is "context" or "doctor" or "wait")
                return Snapshot(editor, op, state, reason);
            return new(false, new { instance, requestId = id, status, sent }, reason);
        }

        try
        {
            while (true)
            {
                pending.ThrowIfCancellationRequested();
                if (!EditorInstances.Contains(editor))
                    return Failure("Editor closed. Resolve the target again.", "Failed");
                if (editor.State == EditorState.Error)
                    return Failure(editor.ErrorMessage ?? "Editor error.", "Failed");
                if (editor.State != EditorState.Connected || !_ready)
                {
                    issue = !_ready ? ServiceStatus : editor.State == EditorState.Available
                        ? $"Not connected. Run unity-relay connect {editor.ProcessId}."
                        : $"Editor is {editor.State}. Waiting for Coplay registration.";
                }
                else
                {
                    issue = null;
                    registration = _registrations.GetValueOrDefault(editor);
                    var cached = Borrow(editor, op.Scope);
                    session = cached;
                    try
                    {
                        session ??= await RelaySession.OpenAsync(editor.ProjectName, editor.ProjectPath, pending,
                            new Uri(CoplayEndpoint, "mcp"));
                        if (op.Wait || op.Command is "context" or "wait" or "doctor")
                        {
                            state = await session.ReadStateAsync(pending);
                            PublishReadiness(editor, state["advice"]!["ready_for_tools"]!.GetValue<bool>());
                        }
                        else if (cached != null)
                            await session.ConfirmSelectionAsync(pending);
                        if (op.Wait && state?["advice"]?["ready_for_tools"]?.GetValue<bool>() != true)
                            issue = "Blocked: " + state?["advice"]?["blocking_reasons"]?.ToJsonString();
                        else if (editor.State == EditorState.Connected && EditorInstances.Contains(editor) &&
                            registration == _registrations.GetValueOrDefault(editor))
                            break;
                        else issue = "Editor disconnected during preflight.";
                    }
                    catch (Exception ex) when (!pending.IsCancellationRequested)
                    {
                        issue = ex.Message;
                        // A stale cached session can be replaced before dispatch, never after it.
                        if (cached != null)
                        {
                            _ = cached.DisposeAsync();
                            session = null;
                            continue;
                        }
                    }
                    if (session != null) _ = session.DisposeAsync();
                    session = null;
                }
                if (!op.Wait) return Failure(issue ?? "Editor unavailable.", "Failed");
                await Task.Delay(650, pending);
            }

            pending.ThrowIfCancellationRequested();
            if (op.Command is "doctor" or "wait" or "context")
            {
                bool? unsaved = null;
                if (op.Scene && state?["advice"]?["ready_for_tools"]?.GetValue<bool>() == true)
                {
                    var scene = await session.CallAsync("manage_scene", new JsonObject { ["action"] = "get_active" }, pending);
                    unsaved = scene["structuredContent"]?["data"]?["isDirty"]?.GetValue<bool>();
                    if (unsaved == null) issue = "Active scene dirty flag unavailable.";
                }
                reusable = true;
                return Snapshot(editor, op, state, issue, unsaved);
            }
            if (op.Command == "tools")
            {
                var tools = await session.ListAsync(pending);
                reusable = true;
                if (op.Tool == null)
                {
                    ToolDirectory.Filter(tools, op.Search, op.NamesOnly);
                    return new(true, new { instance, result = tools });
                }
                var schema = tools["tools"]?.AsArray().FirstOrDefault(t => t?["name"]?.ToString() == op.Tool);
                if (schema == null) return new(false, new { instance }, $"Unknown tool: {op.Tool}");
                if (!op.Parameters) return new(true, new { instance, schema });
                var signature = ToolDirectory.Parameters(schema);
                signature["instance"] = instance;
                return new(true, signature);
            }

            // No retry past this point. Keep reading the outcome if the requesting CLI exits.
            Journal.MarkSent(id!);
            sent = true;
            var result = await session.CallAsync(op.Tool!, arguments, execution);
            var failed = RelayOutput.Failed(result);
            var reason = failed ? Value(result["structuredContent"]?["error"]) ??
                (result["content"] is JsonArray { Count: > 0 } content ? Value(content[0]?["text"]) : null)
                ?? "Coplay tool failed." : null;
            var outcome = !failed ? "Succeeded" : RequestJournal.FailureState(reason);
            var receipt = Journal.Finish(id!, outcome, reason);
            reusable = !failed;
            if (!failed && op.KeepResult)
            {
                var retained = _results.Keep(receipt, result, Environment.TickCount64);
                return new(true, new { instance, requestId = id, status = outcome, retained, result });
            }
            return new(!failed, new { instance, requestId = id, status = outcome, result },
                failed ? outcome == "Unknown" ? "Result unknown. Verify before retrying." : "Coplay tool failed." : null);
        }
        catch (OperationCanceledException)
        {
            return sent ? Failure("Result unknown after timeout or shutdown. Verify before retrying.", "Unknown")
                : Failure($"Cancelled or timed out before dispatch. {issue}".Trim(), "Cancelled");
        }
        catch (Exception ex)
        {
            var outcome = !sent ? "Failed" : ex is RelayRpcException ? RequestJournal.FailureState(ex.Message) : "Unknown";
            return Failure(ex.Message, outcome);
        }
        finally
        {
            if (session != null) ReturnSession(editor, reusable ? op.Scope : null, registration, session);
        }
    }

    private HubResult Snapshot(EditorInstance editor, Automation op, JsonNode? state, string? issue, bool? unsaved = null)
    {
        var ready = issue == null && state?["advice"]?["ready_for_tools"]?.GetValue<bool>() == true;
        if (op.Command != "context")
            return new(ready, new { editor = Describe(editor), ready, advice = state?["advice"], issue },
                ready ? null : issue ?? "Editor is busy.");

        var recent = _activityLogs.TryGetValue(editor, out var log)
            ? log.Entries.Take(op.Last).Select(entry => entry.Summary).ToArray() : [];
        return new(issue == null, new
        {
            project = editor.ProjectName, pid = editor.ProcessId, unity = editor.Version,
            connected = editor.State == EditorState.Connected, ready,
            scene = state?["editor"]?["active_scene"]?["path"],
            playing = state?["editor"]?["play_mode"]?["is_playing"], unsaved,
            compiling = state?["compilation"]?["is_compiling"],
            updating = state?["assets"]?["is_updating"],
            blockers = ready ? null : state?["advice"]?["blocking_reasons"],
            recentActivity = recent.Length > 0 ? recent : null, issue
        }, issue);
    }
}
