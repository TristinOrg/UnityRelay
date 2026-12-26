using System;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using UnityRelay.Unity;

namespace UnityRelay.UI;

/// <summary>Local pipe request shared by activity queries and watch clients.</summary>
internal sealed record EventQuery(string Target, long? Since, int Last, bool Changes, bool Errors,
    bool Poll = false, string? Epoch = null)
{
    public static EventQuery Parse(string[] args)
    {
        var watch = args[0] == "watch";
        string? target = null;
        long? since = null;
        int? last = null;
        bool changes = false, errors = false;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--since" when since == null:
                    if (++i >= args.Length || !long.TryParse(args[i], out var cursor) || cursor < 0)
                        throw new ArgumentException("--since requires a nonnegative sequence number.");
                    since = cursor;
                    break;
                case "--last" when !watch && last == null:
                    if (++i >= args.Length || !int.TryParse(args[i], out var count) ||
                        count is < 1 or > CoplayActivityLog.Capacity)
                        throw new ArgumentException($"--last must be 1 to {CoplayActivityLog.Capacity}.");
                    last = count;
                    break;
                case "--changes" when !watch && !errors && !changes:
                    changes = true;
                    break;
                case "--errors" when !watch && !changes && !errors:
                    errors = true;
                    break;
                case "--json" or "--once" when watch:
                    break;
                case var value when target == null && (value == "--all" || !value.StartsWith("--")):
                    target = value;
                    break;
                default:
                    throw new ArgumentException($"Invalid or repeated {args[0]} option: {args[i]}.");
            }
        }
        if (target is null or "." or "..")
            target = Path.GetFullPath(target ?? ".");
        return new(target, since, last ?? CoplayActivityLog.Capacity, changes, errors);
    }
}

/// <summary>Reads one activity page or follows compact JSON lines with a resumable cursor.</summary>
internal static class RelayWatch
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static Task<HubResult> FetchAsync(string command, EventQuery query) =>
        HubControl.SendAsync(new HubRequest(command, JsonSerializer.Serialize(query, Json)));

    internal static Task<HubResult> ActivityAsync(string[] args) =>
        FetchAsync("activity-query", EventQuery.Parse(args));

    internal static async Task<int> RunAsync(string[] args)
    {
        var query = EventQuery.Parse(args);
        var once = Array.IndexOf(args, "--once") >= 0;
        while (true)
        {
            var result = await FetchAsync("events", query);
            if (!result.Ok)
            {
                Console.WriteLine(JsonSerializer.Serialize(result, Json));
                return 1;
            }
            var page = (JsonElement)result.Data!;
            foreach (var item in page.GetProperty("events").EnumerateArray())
                Console.WriteLine(JsonSerializer.Serialize(item, Json));
            if (once) return 0;
            query = query with
            {
                Target = page.GetProperty("target").GetString()!,
                Since = page.GetProperty("cursor").GetInt64(),
                Epoch = page.TryGetProperty("epoch", out var epoch) ? epoch.GetString() : null,
                Poll = true
            };
        }
    }
}
