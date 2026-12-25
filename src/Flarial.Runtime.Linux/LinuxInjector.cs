using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Flarial.Runtime.Linux.Injection;
using Flarial.Runtime.Linux.Launch;
using Flarial.Runtime.Platform;

namespace Flarial.Runtime.Linux;

/// <summary>Injects a DLL into the Wine process hosting Minecraft with `wine injector.exe` against the live prefix.</summary>
public sealed class LinuxInjector : IInjector
{
    static readonly IInjectorCore Core = new InjectorCore(Backend.Engine);
    static string s_last = "Flarial.Client.";

    public bool IsClientRunning => LinuxGameService.Core.FindGamePid() is { } pid && !GameWatch.Hung(pid) && (Core.IsModuleLoaded(pid, "Flarial.Client.") || Core.IsModuleLoaded(pid, s_last));

    /// <summary>Imports are resolved inside the prefix's system directory.</summary>
    public string SystemDirectory => @"C:\windows\system32";

    static bool IsApiSet(string path)
    {
        var n = path[(path.LastIndexOfAny(['\\', '/']) + 1)..];
        return n.StartsWith("api-ms-", StringComparison.OrdinalIgnoreCase) || n.StartsWith("ext-ms-", StringComparison.OrdinalIgnoreCase);
    }

    const int MaxRetries = 2;

    /// <summary>What the game printed in the attempt that just died.</summary>
    static string GameOutput()
    {
        try
        {
            using var f = new FileStream(LaunchLog.ProtonLog ?? Path.Combine(Paths.Logs, "minecraft.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (LaunchLog.ProtonLog is null) f.Seek(Math.Clamp(LaunchLog.GameLogOffset, 0, f.Length), SeekOrigin.Begin);
            return new StreamReader(f).ReadToEnd();
        }
        catch { return ""; }
    }

    /// <summary>The wine crash line, for launch.log.</summary>
    static string CrashLine(string output) =>
        output.Split('\n').LastOrDefault(l => l.Contains("Unhandled", StringComparison.Ordinal) || l.Contains("wine: ", StringComparison.Ordinal))?.Trim() ?? "no crash line in the game log";

    /// <summary>
    /// Why DXVK can use none of the GPUs, or null when it found one. Minecraft then crashes in DXVK's dxgi.dll on every start, for example
    /// on ChromeOS (Mesa's Venus driver lacks VK_KHR_load_store_op_none).
    /// </summary>
    internal static string? GpuRefusal(string output)
    {
        if (!output.Contains("DXVK: No adapters found", StringComparison.Ordinal)) return null;
        const string Found = "Found device: ", Skipping = "Skipping: ";
        string gpu = "", reason = "no Vulkan GPU found";
        foreach (var line in output.Split('\n'))
        {
            if (line.IndexOf(Found, StringComparison.Ordinal) is >= 0 and var f) gpu = line[(f + Found.Length)..].Trim();
            else if (line.IndexOf(Skipping, StringComparison.Ordinal) is >= 0 and var s && !line.Contains("Software driver", StringComparison.Ordinal))
                reason = $"{gpu}: {line[(s + Skipping.Length)..].Trim()}";
        }
        return reason;
    }

    public bool Inject(IReadOnlyList<string> libraries, uint processId, string? payload) => Inject(libraries, processId, payload, CancellationToken.None);

    internal bool Inject(IReadOnlyList<string> libraries, uint processId, string? payload, CancellationToken ct)
    {
        var dllPath = libraries[^1];
        // the wait cap counts from a launch we did ourselves; an already running game needs none
        var wait = TimeSpan.FromSeconds(Settings.InjectDelaySeconds) - (DateTime.UtcNow - LinuxGameService.LastLaunchUtc);
        if (wait < TimeSpan.Zero) wait = TimeSpan.Zero;
        // api-ms-win-* / ext-ms-win-* are virtual api-set names the loader resolves itself: there is no such file in system32, so loading
        // them by path always fails (upstream Windows has stubs on disk). Skip them; the client's real dependencies are still pre-loaded.
        var last = libraries.Count - 1;
        libraries = libraries.Where((l, i) => i == last || !IsApiSet(l)).ToList();
        // Wine's bcrypt lacks RSA-OAEP encryption, which the client's API gateway needs: load our compatibility shim first (docs/wine-bcrypt-oaep.md).
        // It is a dependency like the client's others (injected before the client DLL, which stays last) and is best-effort at runtime.
        Core.EnsureInjectorExeAsync(CancellationToken.None).GetAwaiter().GetResult();
        libraries = [Paths.BcryptShim, .. libraries];
        var r = Core.InjectAsync(libraries, processId, wait, payload, ct).GetAwaiter().GetResult();
        // intermittent engine crash during startup (before the client exists): relaunch, at most twice, never in a loop
        for (var retry = 1; !r.Ok && r.Message == "Minecraft exited before injection." && retry <= MaxRetries && DateTime.UtcNow - LinuxGameService.LastLaunchUtc < TimeSpan.FromMinutes(2); retry++)
        {
            var output = GameOutput();
            LaunchLog.Note($"startup crash {retry}: {CrashLine(output)}");
            if (!LinuxGameService.UseWineD3D && !Settings.CustomEnv.Split((char[]?)null).Any(v => v.StartsWith("PROTON_USE_WINED3D=", StringComparison.Ordinal)) && GpuRefusal(output) is { } refusal)
            {
                LinuxGameService.UseWineD3D = true;
                LaunchLog.Note($"DXVK cannot use any GPU ({refusal}): switching to WineD3D");
                LinuxPlatform.Notify?.Invoke($"Minecraft's Vulkan renderer cannot use this GPU ({refusal}). Starting with OpenGL instead, which is slower and has no Vibrant Visuals.");
            }
            else LinuxPlatform.Notify?.Invoke("Minecraft crashed during startup, retrying...");
            LinuxGameService.Core.KillAsync(CancellationToken.None).GetAwaiter().GetResult(); // wineserver -k, then the umu/xodus chain, until the prefix is empty
            if (LinuxGameService.Current?.Launch() is not { } pid) { LaunchLog.Note($"retry {retry}: relaunch failed"); break; }
            LaunchLog.Note($"retry {retry}: relaunched (pid {pid})");
            processId = pid;
            r = Core.InjectAsync(libraries, pid, TimeSpan.FromSeconds(Settings.InjectDelaySeconds), payload, ct).GetAwaiter().GetResult();
        }
        if (r.Ok) s_last = Path.GetFileName(dllPath);
        else
        {
            LinuxPlatform.Notify?.Invoke("Injection failed: " + r.Message);
            try { File.AppendAllText(Path.Combine(Paths.Logs, "launcher.log"), $"{DateTime.Now:s} inject failed: {r.Message}\n"); } catch { }
        }
        return r.Ok;
    }
}
