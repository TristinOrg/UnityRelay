using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using UnityRelay.Core.Mcp;

namespace UnityRelay.UI;

/// <summary>Validated on both sides of the local control pipe.</summary>
internal sealed record Automation(string Command, string Target, string? Tool, JsonObject? Arguments,
    bool Wait, int Seconds, string? Scope, string? RequestId, int Last, bool Scene,
    string? Search = null, bool Parameters = false, bool NamesOnly = false, bool KeepResult = false)
{
    public void Validate()
    {
        if (Command is not ("context" or "doctor" or "wait" or "call" or "tools") ||
            string.IsNullOrWhiteSpace(Target) || (Target == "--all" && Command is not ("context" or "doctor" or "wait")) ||
            Seconds is < 1 or > 360 || Last is < 0 or > 60 || Scope is { Length: 0 or > 96 })
            throw new ArgumentException("Invalid operation, target, session or limit.");
        if (Command == "call")
            RelaySession.ValidateCall(Tool ?? "", Arguments ?? new JsonObject());
        if (Command == "tools" && (Search != null && (Tool != null || string.IsNullOrWhiteSpace(Search))
            || Parameters && string.IsNullOrWhiteSpace(Tool)))
            throw new ArgumentException("Choose --search text, --params name or --schema name.");
    }
}

internal static class RelayCommands
{
    private static string Target(string arg) => arg is "." or ".." ? Path.GetFullPath(arg) : arg;

    public static async Task<HubResult> RunAsync(string[] args, bool raw)
    {
        if (args[0] is "context" or "doctor" or "wait" or "call" or "tools")
            return await AutomateAsync(args, raw);
        if (args[0] == "activity")
            return await RelayWatch.ActivityAsync(args);
        if (args is ["request"] or ["request", "--last", _])
        {
            var count = args.Length == 1 ? 5 : Limit(args[2], 1, 256, "--last");
            return await HubControl.SendAsync(new("request", $"last:{count}"));
        }
        if (args is ["request", var id] && !id.StartsWith("--"))
            return await HubControl.SendAsync(new("request", id));
        if (args is ["request", var key, "--result"] && !key.StartsWith("--"))
            return await HubControl.SendAsync(new("request-result", key));
        if (args is ["resolve"] or ["resolve", _])
            args = ["status", Path.GetFullPath(args.Length == 1 ? "." : args[1])];
        if (args is ["status" or "connect" or "disconnect"]) args = [args[0], "."];
        if (args is ["package", "status" or "install" or "update" or "repair" or "uninstall", ..] &&
            args.Length <= 3 && (args.Length == 2 || !args[2].StartsWith("--")))
            return await HubControl.SendAsync(new("package-" + args[1], Target(args.Length == 3 ? args[2] : ".")));
        if (args is ["auto" or "auto-install", "on" or "off" or "status"] or ["list" or "stop"])
            return await HubControl.SendAsync(new(args[0], args.Length == 2 ? args[1] : null));
        if (args is ["connect" or "disconnect" or "status", var project])
            return await HubControl.SendAsync(new(args[0], Target(project)));
        throw new ArgumentException("Invalid arguments. Run unity-relay --help.");
    }

    internal static int Limit(string value, int min, int max, string name)
    {
        if (!int.TryParse(value, out var n) || n < min || n > max)
            throw new ArgumentException($"{name} expects {min} to {max}.");
        return n;
    }

    private static async Task<HubResult> AutomateAsync(string[] args, bool raw)
    {
        var command = args[0];
        var wait = command == "wait";
        var seconds = command is "tools" or "call" ? 300 : 30;
        var scope = Environment.GetEnvironmentVariable("UNITY_RELAY_SESSION");
        var scene = false;
        var last = 2;
        string? requestId = null, schema = null, search = null, json = null;
        var positionals = new List<string>();
        var options = new HashSet<string>();
        for (var i = 1; i < args.Length; i++)
        {
            var option = args[i];
            if (!option.StartsWith("--") || option == "--all")
            {
                positionals.Add(option);
                continue;
            }
            if (!options.Add(option)) throw new ArgumentException($"Repeated option: {option}.");
            string Take() => ++i < args.Length && !args[i].StartsWith("--") ? args[i]
                : throw new ArgumentException($"Missing value for {option}.");
            switch (option)
            {
                case "--args" when command == "call": json = Take(); break;
                case "--id" when command == "call": requestId = Take(); break;
                case "--keep-result" when command == "call": break;
                case "--wait" when command is "call" or "tools": wait = true; break;
                case "--search" when command == "tools": search = Take(); break;
                case "--params" or "--schema" when command == "tools" && schema == null: schema = Take(); break;
                case "--timeout": seconds = Limit(Take(), 1, 360, option); break;
                case "--session": scope = Take(); break;
                case "--last" when command == "context": last = Limit(Take(), 0, 60, option); break;
                case "--scene" when command == "context": scene = true; break;
                default: throw new ArgumentException($"Invalid {command} option: {option}.");
            }
        }
        if (command == "call" && positionals.Count is not (1 or 2) ||
            command != "call" && positionals.Count > 1)
            throw new ArgumentException("Invalid target or tool. Run unity-relay --help.");
        var target = positionals.Count == (command == "call" ? 2 : 1) ? Target(positionals[0])
            : command == "doctor" ? "--all" : Target(".");
        if (json == "-") json = await Console.In.ReadToEndAsync();
        JsonObject? arguments = null;
        if (json != null)
            arguments = JsonNode.Parse(json) as JsonObject ?? throw new ArgumentException("Expected a JSON object.");
        if (command == "call") requestId ??= Guid.NewGuid().ToString("N")[..16];
        var op = new Automation(command, target, command == "call" ? positionals[^1] : schema, arguments,
            wait, seconds, scope, requestId, last, scene, search, options.Contains("--params"), command == "tools" && !raw,
            options.Contains("--keep-result"));
        op.Validate();
        return await HubControl.SendAsync(new("automate", target, op));
    }
}
