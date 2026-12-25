using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Flarial.Runtime.Linux.Launch;
using Flarial.Runtime.Platform;
using Flarial.Runtime.Versions;

namespace Flarial.Runtime.Linux;

/// <summary>Wine/Proton game backend: installs builds with xodus-cli, launches them through umu + GDK-Proton-xuser.</summary>
public sealed class LinuxGameService : IGameService
{
    internal static readonly ILauncherCore Core = new LauncherCore(Backend.Engine, Backend.Xodus, Backend.Prefix, Backend.Xbox);
    internal static DateTime LastLaunchUtc;
    internal static LinuxGameService? Current;
    /// <summary>DXVK turned down every GPU in this session: launch on WineD3D (Direct3D 11 over OpenGL) from then on.</summary>
    internal static bool UseWineD3D;
    public LinuxGameService() => Current = this;

    public bool IsGamingServicesInstalled => true; // Windows-only concept
    public bool RequiresInstalledGame => false;    // installing a version creates the install on Linux
    public bool IsSideloaded => false;

    public bool IsInstalled => InstalledVersions.Count > 0;
    public bool IsRunning => Core.FindGamePid() is not null;

    static readonly SemaphoreSlim Operation = new(1, 1);

    static List<string> ReleaseDirs()
    {
        var root = Path.Combine(Paths.Games, "release");
        if (!Directory.Exists(root)) return [];
        try
        {
            return Directory.GetDirectories(root)
                .Select(dir => (Dir: dir, Version: Version.TryParse(Path.GetFileName(dir), out var v) ? v : null))
                .Where(d => d.Version is { Build: >= 0 } && d.Version.ToString() == Path.GetFileName(d.Dir) && Backend.Xodus.IsInstalled(d.Dir))
                .OrderByDescending(d => d.Version).Select(d => d.Dir).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LaunchLog.Note($"Could not list installed games: {e.Message}");
            return [];
        }
    }

    internal static string? ActiveDir() => ActiveDir(ReleaseDirs());

    static string? ActiveDir(List<string> dirs)
    {
        var target = new DirectoryInfo(Paths.Content).LinkTarget is { } link ? Path.GetFullPath(link, Paths.Root) : null;
        return target is not null && dirs.Contains(target) ? target : dirs.FirstOrDefault();
    }

    static string VersionOf(string dir) => Version.Parse(Path.GetFileName(dir)).ToString(3);

    public string? InstalledVersion => ActiveDir() is { } d ? VersionOf(d) : null;
    public IReadOnlyList<string> InstalledVersions => ReleaseDirs().Select(VersionOf).Distinct().ToList();

    public async Task<IReadOnlyList<VersionItem>> ListVersionsAsync(CancellationToken ct) =>
        (await Backend.Xodus.ListVersionsAsync(Edition.Release, ct))
            .Select(build => new VersionItem(new GameVersion(build.Version), build.Urls.ToArray())).ToList();

    public bool SelectVersion(string version) => ChangeVersion(version, false);
    public bool DeleteVersion(string version) => ChangeVersion(version, true);

    bool ChangeVersion(string version, bool delete)
    {
        if (!Operation.Wait(0)) return false;
        try
        {
            if (Core.FindGamePid() is not null) return false;
            var dirs = ReleaseDirs();
            var active = ActiveDir(dirs);
            var dir = active is not null && VersionOf(active) == version ? active : dirs.FirstOrDefault(d => VersionOf(d) == version);
            if (dir is null) return false;
            if (!delete) Paths.SetLink(Paths.Content, dir);
            else
            {
                if (active == dir) Paths.SetLink(Paths.Content, dirs.FirstOrDefault(d => d != dir));
                if (new DirectoryInfo(dir).LinkTarget is not null) File.Delete(dir);
                else Directory.Delete(dir, true);
            }
            Raise();
            return true;
        }
        finally { Operation.Release(); }
    }

    // ---- status events (polled: the game can start/stop outside the launcher)
    Action? _changed; SynchronizationContext? _context; Timer? _timer; string _last = "";

    public event Action? StatusChanged
    {
        add
        {
            _changed += value; _context ??= SynchronizationContext.Current;
            _timer ??= new(_ => Poll(), null, 2000, 2000);
        }
        remove { _changed -= value; }
    }

    int _polling;

    void Poll()
    {
        if (Interlocked.Exchange(ref _polling, 1) != 0) return;
        try { PollGame(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LaunchLog.Note($"Could not refresh game status: {e.Message}");
        }
        finally { Volatile.Write(ref _polling, 0); }
    }

    void PollGame()
    {
        var pid = Core.FindGamePid();
        if (pid is { } id && GameWatch.Hung(id) && Operation.Wait(0))
        {
            try
            {
                if (Core.FindGamePid() == pid && GameWatch.Hung(pid.Value))
                {
                    LaunchLog.Note($"game pid {pid} outlived its window by 5 s: cleaning up the stale instance");
                    Core.KillAsync(CancellationToken.None).GetAwaiter().GetResult();
                    pid = Core.FindGamePid();
                }
            }
            finally { Operation.Release(); }
        }
        var s = $"{InstalledVersion}|{pid}"; if (s != _last) { _last = s; Raise(); }
    }

    void Raise()
    {
        var h = _changed; if (h is null) return;
        if (_context is { } c) c.Post(_ => h(), null); else h();
    }

    // ---- install
    public Task InstallAsync(VersionItem version, Action<int, bool> progress) => InstallAsync(version, progress, CancellationToken.None);

    internal async Task InstallAsync(VersionItem version, Action<int, bool> progress, CancellationToken ct)
    {
        if (!Operation.Wait(0)) throw new InvalidOperationException("Another game operation is in progress.");
        try
        {
            if (await Task.Run(Core.FindGamePid) is not null) throw new InvalidOperationException("Close Minecraft before installing a version.");
            await InstallCoreAsync(version, progress, ct);
        }
        finally { Operation.Release(); }
    }

    async Task InstallCoreAsync(VersionItem version, Action<int, bool> progress, CancellationToken ct)
    {
        if (!Backend.Xodus.IsLoggedIn) throw new InvalidOperationException("Sign in to your Microsoft account in Settings > Accounts to download Minecraft.");
        var engine = Backend.Engine;
        var needProton = !engine.IsProtonReady; var needUmu = !engine.IsUmuReady; var needPrefix = !Backend.Prefix.IsReady;

        // work units: engine download dominates; the game download is the rest
        double wP = needProton ? 30 : 0, wU = needUmu ? 3 : 0, wX = 3, wPf = needPrefix ? 12 : 0, wG = 45, wPrep = 3;
        var total = wP + wU + wX + wPf + wG + wPrep; double done = 0;
        IProgress<double> Rep(double w, bool installing)
        {
            var start = done;
            return new Progress<double>(f =>
            {
                if (start == done) progress((int)((start + w * Math.Clamp(f, 0, 1)) / total * 100), installing);
            });
        }

        progress(0, false);
        await Backend.Xodus.EnsureInstalledAsync(Rep(wX, false), ct); done += wX;
        progress((int)(done / total * 100), false);

        // game first: sign-in / ownership / disk problems fail within seconds, before the multi-GB engine download and the prefix setup
        var dest = Paths.GameDir("release", version.Version);
        GameBuild build = new(Edition.Release, version.Version, version.Version, version.DownloadUris);
        await Backend.Xodus.InstallAsync(build, dest, Rep(wG, false), ct); done += wG;

        if (needProton) { await engine.EnsureProtonAsync(Rep(wP, false), ct); done += wP; }
        if (needUmu) { await engine.EnsureUmuAsync(Rep(wU, false), ct); done += wU; }

        if (needPrefix)
        {
            LinuxPlatform.Notify?.Invoke("Preparing Wine for the first time, this can take a few minutes.");
            var t0 = DateTime.UtcNow; // no real progress from wineboot: creep towards the end of its slice
            var rep = Rep(wPf, true); // Progress<T> posts to the UI thread; the timer thread must not touch the view models
            using var tick = new Timer(_ => rep.Report(1 - Math.Exp(-(DateTime.UtcNow - t0).TotalSeconds / 90)), null, 0, 1000);
            await Backend.Prefix.EnsureSetupAsync(null, ct); done += wPf;
            LinuxPlatform.Notify?.Invoke("Wine is ready.");
        }

        progress((int)(done / total * 100), true);
        await Backend.Prefix.PrepareGameAsync(dest, null, ct);

        // the installed build becomes the selected one
        Paths.SetLink(Paths.Content, dest);
        progress(100, true);
        Raise();
    }

    // ---- launch

    /// <summary>xodus-cli run refuses before Minecraft starts (license/device/sign-in problems); say why instead of only "Launch Failure".</summary>
    static string? LaunchError(string log, long from)
    {
        string text;
        try
        {
            using var f = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            f.Seek(Math.Min(from, f.Length), SeekOrigin.Begin);
            text = new StreamReader(f).ReadToEnd();
        }
        catch { return null; }

        if (text.Contains("device group is full", StringComparison.OrdinalIgnoreCase))
            return "Minecraft cannot start: this Microsoft account has no free Store device slot (ten maximum). Remove old devices at account.microsoft.com/devices/content, then sign in again in Settings > Accounts.";
        if (text.Contains("not entitled to this content", StringComparison.OrdinalIgnoreCase) || text.Contains("package was not found", StringComparison.OrdinalIgnoreCase))
            return "Minecraft cannot start: this Microsoft account does not own Minecraft Bedrock Edition.";
        if (System.Text.RegularExpressions.Regex.IsMatch(text, "unable to initialize credentials|invalid sts token|no user token|not logged in|didn't log in|failed to get exchange ms token", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return "Minecraft cannot start: the Microsoft sign-in has expired. Sign in again in Settings > Accounts.";
        if (text.Contains("no space left on device", StringComparison.OrdinalIgnoreCase))
            return "Minecraft could not start. Check free space on the game drive and in /dev/shm.";
        if (text.Contains("flarial: cannot stage", StringComparison.OrdinalIgnoreCase))
            return "Minecraft could not start. Check that the staging directory is writable and has enough space.";
        return null;
    }
    // the injector starts a crashed game again without knowing about these
    string? _link;
    CancellationToken _launchCancelled;

    public uint? Launch() => Launch(_link, _launchCancelled);

    /// <param name="link">A minecraft:// link the game opens when it starts.</param>
    internal uint? Launch(string? link, CancellationToken ct)
    {
        if (!Operation.Wait(0)) return null;
        (_link, _launchCancelled) = (link, ct);
        try { return LaunchSelected(link, ct); }
        finally { Operation.Release(); }
    }

    uint? LaunchSelected(string? link, CancellationToken ct)
    {
        if (Core.FindGamePid() is { } running)
        {
            if (!GameWatch.Hung(running)) return running;
            LaunchLog.Note($"Launch: game pid {running} has no window, treating it as a stale instance and cleaning up");
            Core.KillAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        if (ActiveDir() is not { } dir) return null;
        try
        {
            if (!Backend.Prefix.IsReady)
            {
                LinuxPlatform.Notify?.Invoke("Preparing Wine for the first time, this can take a few minutes.");
                Backend.Prefix.EnsureSetupAsync(null, CancellationToken.None).GetAwaiter().GetResult();
                LinuxPlatform.Notify?.Invoke("Wine is ready, starting Minecraft.");
            }
            var log = Path.Combine(Paths.Logs, "minecraft.log");
            var logStart = File.Exists(log) ? new FileInfo(log).Length : 0;
            var pid = Core.LaunchAsync(dir, LaunchSettings.Current with { Link = link, WineD3D = UseWineD3D }, ct).GetAwaiter().GetResult();
            if (pid is { })
            {
                LastLaunchUtc = DateTime.UtcNow;
                if (Core.LastXboxProblem is { } xbox)
                    LinuxPlatform.Notify?.Invoke("Minecraft started signed out of Xbox Live, so its Sign In button will end at \"Error Code: Drowned\". " + xbox);
            }
            else LinuxPlatform.Notify?.Invoke(LaunchError(log, logStart) ?? $"Minecraft did not start. Check {log} and launch.log for this attempt.");
            Raise();
            return pid;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e)
        {
            try { File.AppendAllText(Path.Combine(Paths.Logs, "launcher.log"), $"{DateTime.Now:s} launch failed: {e}\n"); } catch { }
            LinuxPlatform.Notify?.Invoke("Minecraft could not be started: " + e.Message);
            return null;
        }
    }
}
