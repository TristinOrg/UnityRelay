using Avalonia;
using System;
using System.Threading;
using System.Text.Json;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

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
                Console.WriteLine("unity-relay auto on|off|status | list | stop | resolve [directory] | status [project] | activity [project] | connect <project|--all> | disconnect <project|--all>");
                Console.WriteLine("unity-relay doctor [project] | wait [project] [--timeout seconds]");
                Console.WriteLine("unity-relay tools [project] | call [project] <tool> [--args JSON|-]");
                Console.WriteLine("Use the exact project name, full path, or Unity PID. Output is JSON.");
                return 0;
            }
            try
            {
                var result = RunAsync(args).GetAwaiter().GetResult();
                Console.WriteLine(JsonSerializer.Serialize(result, HubControl.Json));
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

    private static async System.Threading.Tasks.Task<HubResult> RunAsync(string[] args)
    {
        if (args[0] is "tools" or "call")
            return await RelayCommands.ForwardAsync(args);
        if (args[0] is "doctor" or "wait")
            return await RelayCommands.CheckAsync(args);
        if (args is ["resolve"] or ["resolve", _])
            args = ["status", Path.GetFullPath(args.Length == 1 ? "." : args[1])];
        if (args is ["status" or "activity" or "connect" or "disconnect"])
            args = [args[0], "."];
        if (args.Length == 2 && args[1] is "." or "..")
            args[1] = Path.GetFullPath(args[1]);
        if (args is not ["auto", "on" or "off" or "status"] && args is not ["list" or "stop"] && args is not ["connect" or "disconnect" or "status" or "activity", _])
        {
            throw new ArgumentException("Invalid arguments. Run unity-relay --help.");
        }
        return await HubControl.SendAsync(new HubRequest(args[0], args.Length == 2 ? args[1] : null));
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
