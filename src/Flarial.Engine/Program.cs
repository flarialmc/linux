// The game backend of the V3 launcher (flarialmc/launcher) on Linux. The launcher starts it and talks to it over stdin/stdout,
// one JSON object per line:
//   request  {"id":1,"method":"launch","params":{...}}      {"method":"cancel","params":{"id":1}}
//   reply    {"id":1,"result":...} or {"id":1,"error":"message"}
//   progress {"id":1,"progress":42,"installing":false}
//   notice   {"notice":"text for the player"}
// It exits when stdin closes. The game keeps running. Tokens are only ever read from stdin, never logged.
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Flarial.Runtime.Linux;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("linux")]

namespace Flarial.Engine;

static class Program
{
    static readonly Lock s_writing = new();
    static readonly ConcurrentDictionary<long, CancellationTokenSource> s_running = new();
    static StreamWriter s_output = null!;

    static async Task Main()
    {
        s_output = new(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        // nothing the backend prints may end up between the replies
        Console.SetOut(Console.Error);

        Environment.CurrentDirectory = Directory.CreateDirectory(LinuxPlatform.LauncherDataDirectory).FullName;
        LinuxPlatform.Use();
        LinuxPlatform.Notify = static text => Write(new() { ["notice"] = text });
        LinuxEngine.Watch();

        using StreamReader input = new(Console.OpenStandardInput(), new UTF8Encoding(false));
        while (await input.ReadLineAsync() is { } line)
        {
            JsonObject? request;
            try { request = JsonNode.Parse(line) as JsonObject; }
            catch (System.Text.Json.JsonException) { continue; }
            if (request?["method"]?.GetValue<string>() is not { } method) continue;
            var parameters = request["params"] as JsonObject ?? [];

            if (method == "cancel")
            {
                if (parameters["id"]?.GetValue<long>() is { } other && s_running.TryGetValue(other, out var source)) source.Cancel();
                continue;
            }
            if (request["id"]?.GetValue<long>() is { } id)
            {
                // registered before the next line is read, so a cancel right behind it finds it
                CancellationTokenSource cancel = new();
                s_running[id] = cancel;
                _ = Task.Run(() => AnswerAsync(id, method, parameters, cancel));
            }
        }
    }

    static async Task AnswerAsync(long id, string method, JsonObject parameters, CancellationTokenSource cancel)
    {
        JsonObject reply = new() { ["id"] = id };
        try { reply["result"] = await RunAsync(id, method, parameters, cancel.Token); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { reply["error"] = "cancelled"; }
        catch (Exception e) { reply["error"] = e.Message; }
        finally { s_running.TryRemove(id, out _); }
        Write(reply);
    }

    static async Task<JsonNode?> RunAsync(long id, string method, JsonObject parameters, CancellationToken ct)
    {
        string Text(string name) => parameters[name]?.GetValue<string>() ?? throw new ArgumentException($"{method} needs {name}.");

        switch (method)
        {
            case "accounts":
                var (signedIn, _, email) = await LinuxAccounts.GetMicrosoftAsync(ct);
                var xbox = LinuxAccounts.GetXbox();
                return new JsonObject { ["microsoft"] = signedIn, ["name"] = xbox.Gamertag ?? email, ["xbox"] = xbox.SignedIn };

            case "signInMicrosoft":
                return await LinuxAccounts.SignInMicrosoftAsync(ct);

            // Minecraft's own sign-in doesn't work under Wine, so this second one gives it its Xbox session
            case "beginXbox":
                var (code, address, _) = await LinuxAccounts.BeginXboxAsync(ct);
                return new JsonObject { ["code"] = code, ["address"] = address };
            case "finishXbox":
                return await LinuxAccounts.PollXboxAsync(ct);

            case "signOut":
                await LinuxAccounts.SignOutXboxAsync();
                await LinuxAccounts.SignOutMicrosoftAsync(ct);
                return true;

            case "missingTools":
                var missing = SystemDependencies.Missing();
                if (missing.Count == 0) return null;
                var plan = SystemDependencies.InstallationPlan(missing);
                return new JsonObject
                {
                    ["tools"] = string.Join(", ", missing.Select(static tool => tool.Command)),
                    ["command"] = plan is null ? null : SystemDependencies.ManualCommand(plan),
                };

            case "install":
                var links = (parameters["links"] as JsonArray ?? []).Select(static link => link!.GetValue<string>()).ToArray();
                var last = (-1, false);
                await LinuxEngine.InstallAsync(Text("version"), links, (percentage, installing) =>
                {
                    lock (s_writing)
                    {
                        if (last == (percentage, installing)) return;
                        last = (percentage, installing);
                    }
                    Write(new() { ["id"] = id, ["progress"] = percentage, ["installing"] = installing });
                }, ct);
                return true;

            case "remove":
                return LinuxEngine.Remove(Text("version"));

            case "launch":
                return LinuxEngine.Launch(Text("version"), parameters["link"]?.GetValue<string>(), ct);

            case "inject":
                LinuxEngine.Inject(Text("dll"), parameters["processId"]!.GetValue<uint>(), parameters["payload"]?.GetValue<string>(), ct);
                return true;

            default:
                throw new ArgumentException($"Unknown method {method}.");
        }
    }

    static void Write(JsonObject message)
    {
        var line = message.ToJsonString();
        try { lock (s_writing) s_output.WriteLine(line); }
        catch (IOException) { } // the launcher closed
    }
}
