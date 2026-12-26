using Avalonia;
using System;
using System.Threading;
using System.Text.Json;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Collections.Generic;
using System.Linq;
using UnityRelay.Core.Mcp;

namespace UnityRelay.UI;

sealed class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(uint processId);

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] != "--background")
        {
            if (!Console.IsOutputRedirected)
                AttachConsole(uint.MaxValue);
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
            if (args[0] is "--help" or "help" or "-h")
            {
                Console.WriteLine("""
                    unity-relay list | stop | resolve [directory] | status [project] | (connect|disconnect) [project|--all]
                    unity-relay auto|auto-install on|off|status
                    unity-relay package status|install|update|repair|uninstall [project]
                    unity-relay context [project|--all] [--scene] [--last 0..60]
                    unity-relay doctor [project|--all] | wait [project|--all] [--timeout seconds]
                    unity-relay tools [project] [--search text|--params name|--schema name]
                    unity-relay call [project] <tool> [--args JSON|-] [--id key] [--keep-result]
                    unity-relay request [id [--result]|--last 1..256]
                    unity-relay activity [project|--all] [--last 1..60] [--since n] [--changes|--errors]
                    unity-relay watch [project|--all] [--since n] [--json] [--once]
                    tools/call: --wait. context/doctor/wait/tools/call: --timeout 1..360, --session client-key.
                    JSON: --compact (default) or --raw. Compact: --fields a,b.c, --max-chars n (min 128).
                    Target by name, full path or PID. Default: current directory. Doctor defaults to all.
                    """);
                return 0;
            }
            try
            {
                if (args[0] == "watch") return RelayWatch.RunAsync(args).GetAwaiter().GetResult();
                var raw = false;
                var compact = false;
                string? fields = null;
                int? maxChars = null;
                var command = new List<string> { args[0] };
                for (var i = 1; i < args.Length; i++)
                {
                    switch (args[i])
                    {
                        case "--raw": raw = true; break;
                        case "--compact": compact = true; break;
                        case "--json": break;
                        case "--fields" when fields == null && i + 1 < args.Length:
                            fields = args[++i];
                            if (fields.StartsWith("--")) throw new ArgumentException("Missing --fields value.");
                            break;
                        case "--max-chars" when maxChars == null && i + 1 < args.Length:
                            maxChars = RelayCommands.Limit(args[++i], 128, int.MaxValue, "--max-chars");
                            break;
                        default: command.Add(args[i]); break;
                    }
                }
                if (raw && compact) throw new ArgumentException("Choose --raw or --compact.");
                if (!raw && maxChars == null && Environment.GetEnvironmentVariable("UNITY_RELAY_MAX_CHARS") is { Length: > 0 } limit)
                    maxChars = RelayCommands.Limit(limit, 128, int.MaxValue, "UNITY_RELAY_MAX_CHARS");
                RelayOutput.Validate(raw, fields, maxChars);
                if (command[0] == "context" && !command.Contains("--scene") &&
                    fields?.Split(',', StringSplitOptions.TrimEntries).Contains("unsaved") == true)
                    command.Add("--scene");
                if (command[0] == "activity" && !raw && !command.Contains("--last") && !command.Contains("--since"))
                    command.AddRange(["--last", "5"]);
                var result = RelayCommands.RunAsync(command.ToArray(), raw).GetAwaiter().GetResult();
                var envelope = JsonSerializer.SerializeToNode(result, HubControl.Json)!;
                Console.WriteLine(RelayOutput.Render(envelope, raw, fields, maxChars));
                return result.Ok ? 0 : 1;
            }
            catch (Exception ex)
            {
                Console.WriteLine(JsonSerializer.Serialize(new HubResult(false, Error: ex.Message), HubControl.Json));
                return ex is ArgumentException or JsonException ? 2 : 1;
            }
        }

        // A second Hub must never recover the running Hub's package transactions.
        using var instance = new Mutex(true, "Tristin.UnityMCPHub", out var first);
        if (first)
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return 0;
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
}
