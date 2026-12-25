using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Flarial.Runtime.Game;
using Flarial.Runtime.Platform;
using Flarial.Runtime.Versions;

namespace Flarial.Runtime.Linux;

/// <summary>What Flarial.Engine (the V3 launcher's backend) needs from this one. Failures are exceptions with a message for the player.</summary>
public static class LinuxEngine
{
    static LinuxGameService Game => (LinuxGameService)Platform.Platform.Game;

    /// <summary>Cleans up games that outlive their window, like the UI does through its status subscription.</summary>
    public static void Watch() => Game.StatusChanged += static () => { };

    public static Task InstallAsync(string version, string[] links, Action<int, bool> progress, CancellationToken ct) =>
        Game.InstallAsync(new VersionItem(new GameVersion(version), links), progress, ct);

    public static bool Remove(string version) => Game.DeleteVersion(version);

    /// <summary>Starts an installed version and returns the host process id once the process exists.</summary>
    public static uint Launch(string version, string? link, CancellationToken ct)
    {
        if (!Game.InstalledVersions.Contains(version)) throw new InvalidOperationException($"Minecraft {version} is not installed.");
        if (Game.InstalledVersion != version && !Game.SelectVersion(version)) throw new InvalidOperationException("Minecraft is busy. Close it and try again.");
        LinuxPlatform.LaunchBegin("launch from the V3 launcher");
        return WithMessage("Minecraft did not start.", () => Game.Launch(link, ct));
    }

    /// <summary>Waits until the game can take the DLL (see InjectorCore), then loads it.</summary>
    public static void Inject(string dll, uint processId, string? payload, CancellationToken ct)
    {
        ModificationLibrary library = new(dll);
        if (!library.IsLoadable) throw new InvalidOperationException("The DLL is damaged.");
        // the client's dependencies load first; a custom DLL without imports is fine too
        var libraries = library.Open() is { Imports.Count: > 0 } ? library.AsImports() : [Path.GetFullPath(dll)];
        WithMessage<uint>("Injection failed.", () => ((LinuxInjector)Platform.Platform.Injector).Inject(libraries, processId, payload, ct) ? processId : null);
    }

    /// <summary>The backend explains failures through Notify, which the old UI shows as a notification.</summary>
    static T WithMessage<T>(string fallback, Func<T?> work) where T : struct
    {
        string? message = null;
        var before = LinuxPlatform.Notify;
        LinuxPlatform.Notify = text => { message = text; before?.Invoke(text); };
        try { return work() ?? throw new InvalidOperationException(message ?? fallback); }
        finally { LinuxPlatform.Notify = before; }
    }
}
