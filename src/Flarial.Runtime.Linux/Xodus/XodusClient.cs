using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Flarial.Runtime.Linux.Xodus;

/// <summary>Drives the downloaded xodus-cli (GPL-3.0, subprocess only; see NOTICE.txt). Behavior ported from BedrockOnLinux (MIT).</summary>
internal sealed partial class XodusClient : IXodus
{
    const string Rev = "64d39eb87a56-p15";
    const string CliUrl = "https://github.com/Wyze3306/BedrockOnLinux/releases/download/xodus-" + Rev + "/xodus-cli-" + Rev + ".tar.gz";
    const string CliSha = "438a4b7189043b1a82a062ebd059fffedcc30741352ad8ddcb43ed1a03f5c42b";
    const string GdkLinksUrl = "https://raw.githubusercontent.com/MinecraftBedrockArchiver/GdkLinks/master/urls.json";
    const string Incomplete = ".flarial-installing";
    const string PackageCache = ".xodus-streaming.msixvc";
    const string Exe = "Minecraft.Windows.exe";
    static readonly TimeSpan GdkLinksTtl = TimeSpan.FromHours(12);
    static readonly TimeSpan StallLimit = TimeSpan.FromMinutes(3);
    static readonly TimeSpan FirstOutputLimit = TimeSpan.FromSeconds(90); // silence before xodus-cli printed anything at all: it is waiting on something (auth) that will not come

    static string Log => Path.Combine(Paths.Logs, "xodus.log");
    static string Keyring => Path.Combine(Paths.XodusHome, ".xodus-keyring.ron");
    static bool Seeded => File.Exists(Path.Combine(Paths.Root, ".seeded"));

    static string ContentId(Edition e) => e == Edition.Release ? "7792d9ce-355a-493c-afbd-768f4a77c3b0" : "98bd2335-9b01-4e4c-bd05-ccc01614078b";

    // ---------------------------------------------------------------- binary

    static readonly SemaphoreSlim InstallLock = new(1, 1);

    public async Task EnsureInstalledAsync(IProgress<double>? progress, CancellationToken ct)
    {
        await InstallLock.WaitAsync(ct);
        try { await EnsureBinaryAsync(progress, ct); }
        finally { InstallLock.Release(); }
    }

    static async Task EnsureBinaryAsync(IProgress<double>? progress, CancellationToken ct)
    {
        var revFile = Path.Combine(Paths.XodusDir, ".rev");
        if (Paths.Executable(Paths.XodusBin) && (Seeded || File.Exists(revFile) && File.ReadAllText(revFile).Trim() == Rev)) { progress?.Report(1); return; }

        Directory.CreateDirectory(Paths.Cache);
        var tar = Path.Combine(Paths.Cache, $"xodus-cli-{Rev}.tar.gz");
        await Download.FileAsync(CliUrl, tar, CliSha, (d, t) => progress?.Report(t > 0 ? 0.9 * d / t : 0), ct);
        ct.ThrowIfCancellationRequested();

        var tmp = Paths.XodusDir + ".new";
        if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        Directory.CreateDirectory(tmp);
        if (await Proc.RunAsync(Proc.Info("tar", ["-xzf", tar, "-C", tmp]), Log, TimeSpan.FromMinutes(2), ct) != 0 || !Paths.HasData(Path.Combine(tmp, "xodus-cli")))
            throw new IOException("could not extract xodus-cli");
        File.WriteAllText(Path.Combine(tmp, ".rev"), Rev);
        File.SetUnixFileMode(Path.Combine(tmp, "xodus-cli"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        ct.ThrowIfCancellationRequested();
        Paths.ReplaceDirectory(tmp, Paths.XodusDir);
        progress?.Report(1);
    }

    static void RequireBinary()
    {
        if (!File.Exists(Paths.XodusBin)) throw new FileNotFoundException("xodus-cli is not installed", Paths.XodusBin);
    }

    // ---------------------------------------------------------------- environment

    /// <summary>xodus-cli runs with HOME/XDG_* inside Paths.XodusHome so its keyring/device registration persists and never touches the real HOME.</summary>
    static void ApplyXodusHome(IDictionary<string, string?> env)
    {
        var h = Paths.XodusHome;
        env["HOME"] = h;
        env["XDG_DATA_HOME"] = Path.Combine(h, ".local", "share");
        env["XDG_CACHE_HOME"] = Path.Combine(h, ".cache");
        env["XDG_STATE_HOME"] = Path.Combine(h, ".local", "state");
        // XDG_CONFIG_HOME is left alone as in the original (xodus keeps its keyring directly in HOME)
    }

    static Dictionary<string, string?> CliEnv(bool pty = false)
    {
        Dictionary<string, string?> env = [];
        ApplyXodusHome(env);
        if (pty && Environment.GetEnvironmentVariable("TERM") is null or "" or "dumb" or "unknown") env["TERM"] = "xterm-256color";
        return env;
    }

    // ---------------------------------------------------------------- account

    public bool IsLoggedIn
    {
        get
        {
            try
            {
                var b = File.ReadAllBytes(Keyring);
                return Contains(b, "\"user-tokens\""u8) && Contains(b, "\"user-DA\""u8);
            }
            catch { return false; }
        }
    }

    static bool Contains(byte[] hay, ReadOnlySpan<byte> needle) => hay.AsSpan().IndexOf(needle) >= 0;

    /// <summary>Reads only the "username" field of the user-DA entry (account name, not a token). Gamertag is not stored by xodus.</summary>
    public Task<AccountInfo> GetAccountAsync(CancellationToken ct)
    {
        if (!IsLoggedIn) return Task.FromResult(new AccountInfo(false, null, null));
        string? name = null;
        try
        {
            // RON: ... user: "user-DA") : { "<uuid>": (secret: [123, 34, ...]) } ...; the secret is a JSON blob given as bytes.
            var text = File.ReadAllText(Keyring, Encoding.Latin1);
            var at = text.IndexOf("user: \"user-DA\"", StringComparison.Ordinal);
            if (at >= 0)
            {
                var m = SecretBytes().Match(text, at);
                var next = text.IndexOf("user: \"", at + 10, StringComparison.Ordinal);
                if (m.Success && (next < 0 || m.Index < next))
                {
                    var bytes = m.Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(byte.Parse).ToArray();
                    name = JsonNode.Parse(bytes)?["username"]?.GetValue<string>();
                }
            }
        }
        catch { }
        return Task.FromResult(new AccountInfo(true, null, name is { Length: > 0 } ? name : null));
    }

    [GeneratedRegex(@"secret:\s*\[([\d,\s]+)\]")]
    private static partial Regex SecretBytes();

    static readonly SemaphoreSlim AccountOperation = new(1, 1);

    public async Task<bool> LoginAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RequireBinary();
        if (!AccountOperation.Wait(0)) throw new InvalidOperationException("A Microsoft account operation is already in progress.");
        try
        {
            ResetWebviewState();
            var info = Proc.Info("setsid", ["-w", Paths.XodusBin, "login"], CliEnv());
            XodusLoginEnvironment.Apply(info.Environment, File.Exists("/proc/driver/nvidia/version"));
            var code = await Proc.RunAsync(info, Log, TimeSpan.FromMinutes(5), ct);
            if (code == -1)
            {
                File.AppendAllText(Log, "Microsoft sign-in timed out after 5 minutes.\n");
                throw new TimeoutException("The Microsoft window did not finish signing in within 5 minutes. Try signing in again.");
            }
            var linked = code == 0 && IsLoggedIn;
            File.AppendAllText(Log, $"-- login exit {code}, signed in: {linked}\n");
            return linked;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        finally { AccountOperation.Release(); }
    }

    public async Task LogoutAsync(CancellationToken ct)
    {
        RequireBinary();
        if (!AccountOperation.Wait(0)) throw new InvalidOperationException("A Microsoft account operation is already in progress.");
        try
        {
            var code = await Proc.RunAsync(Proc.Info(Paths.XodusBin, ["logout"], CliEnv()), Log, TimeSpan.FromMinutes(1), ct);
            if (code != 0 || IsLoggedIn) throw new IOException("Microsoft sign-out did not complete. Try again.");
            ResetWebviewState();
        }
        finally { AccountOperation.Release(); }
    }

    static void ResetWebviewState()
    {
        foreach (var sub in new[] { Path.Combine(".local", "share"), ".cache", Path.Combine(".local", "state") })
            try { Directory.Delete(Path.Combine(Paths.XodusHome, sub, "xodus-cli"), true); } catch (DirectoryNotFoundException) { } catch { }
    }

    static void Kill(Process p) { try { p.Kill(true); } catch { } }

    // ---------------------------------------------------------------- versions

    public async Task<IReadOnlyList<GameBuild>> ListVersionsAsync(Edition edition, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var cache = Path.Combine(Paths.Cache, "gdk-links.json");
        IReadOnlyList<GameBuild>? previous = null;
        try
        {
            if (File.Exists(cache))
            {
                previous = ParseGdkLinks(await File.ReadAllTextAsync(cache, ct), edition);
                if (previous.Count > 0 && DateTime.UtcNow - File.GetLastWriteTimeUtc(cache) < GdkLinksTtl) return previous;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException) { }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var text = await Download.Http.GetStringAsync(GdkLinksUrl, timeout.Token);
            var builds = ParseGdkLinks(text, edition);
            if (builds.Count == 0) throw new InvalidDataException("No valid download locations were listed.");
            try { Json.WriteSecret(cache, text); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return builds;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException)
        {
            ct.ThrowIfCancellationRequested();
            if (previous is { Count: > 0 }) return previous;
            throw new IOException("Could not load the list of Minecraft builds. Check your connection and try again.", e);
        }
    }

    internal static IReadOnlyList<GameBuild> ParseGdkLinks(string json, Edition edition)
    {
        using var document = JsonDocument.Parse(json);
        var section = edition == Edition.Release ? "release" : "preview";
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty(section, out var channel) || channel.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("The list of Minecraft builds has no such section.");

        var cid = ContentId(edition);
        List<(Version Key, GameBuild Build)> found = [];
        foreach (var item in channel.EnumerateObject())
        {
            if (item.Value.ValueKind != JsonValueKind.Array || !Version.TryParse(item.Name, out var version) ||
                version.Build < 0 || version.ToString() != item.Name) continue;
            var urls = item.Value.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.String)
                .Select(n => n.GetString()!).Where(u => ValidUrl(u, cid)).Distinct().ToList();
            if (urls.Count > 0) found.Add((version, new(edition, version.ToString(3), item.Name, urls)));
        }
        return found.OrderByDescending(f => f.Key).Select(f => f.Build).DistinctBy(b => b.Version).ToList();
    }

    static bool ValidUrl(string url, string contentId)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return false;
        return (u.Host == "xboxlive.com" || u.Host.EndsWith(".xboxlive.com", StringComparison.OrdinalIgnoreCase))
            && u.AbsolutePath.EndsWith(".msixvc", StringComparison.OrdinalIgnoreCase)
            && u.AbsolutePath.Split('/').Contains(contentId, StringComparer.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------- install

    public bool IsInstalled(string gameDir) => !File.Exists(Path.Combine(gameDir, Incomplete)) && HasFiles(gameDir);

    static bool HasFiles(string dir) => HasBuild(dir) && Paths.HasData(Path.Combine(dir, PackageCache));

    static bool HasBuild(string dir) => Paths.HasData(Path.Combine(dir, Exe)) && Paths.HasData(Path.Combine(dir, "appxmanifest.xml"));

    [GeneratedRegex(@"https?://\S+", RegexOptions.IgnoreCase)] private static partial Regex Url();
    [GeneratedRegex(@"package was not found|is it owned by the user|not entitled to this content", RegexOptions.IgnoreCase)] private static partial Regex NotOwned();
    [GeneratedRegex(@"unable to initialize credentials|invalid sts token|no user token|not logged in|didn't log in|un(sup|sp)ported (user )?token|failed to get exchange ms token|licensing service refused the request \(HTTP 401\)", RegexOptions.IgnoreCase)] private static partial Regex NoCreds();
    [GeneratedRegex(@"not enough free disk space|no space left on device|disk quota exceeded", RegexOptions.IgnoreCase)] private static partial Regex NoRoom();
    [GeneratedRegex(@"device group is full", RegexOptions.IgnoreCase)] private static partial Regex DeviceFull();
    [GeneratedRegex(@"the license could not be read|unexpected number of content keys", RegexOptions.IgnoreCase)] private static partial Regex UnreadableLicense();
    [GeneratedRegex(@"\S.{0,29}?\s{2,}[\d.]+\s*[KMGT]?i?B\s*/\s*[\d.]+\s*[KMGT]?i?B[^\[\]]{0,60}\[[^\]]*\]\s*\d+\s*%")] private static partial Regex BarFrame();
    [GeneratedRegex(@"^\s*(?<msg>\S[^\d]*?)\s+(?<done>[\d.]+)\s*(?<du>[KMGT]?i?B)\s*/\s*(?<total>[\d.]+)\s*(?<tu>[KMGT]?i?B)")] private static partial Regex Bar();
    [GeneratedRegex(@"\x1b\[[0-9;?]*[A-Za-z]")] private static partial Regex Ansi();

    static long Bytes(string v, string unit) => (long)(double.Parse(v, System.Globalization.CultureInfo.InvariantCulture) * unit switch
    {
        "KiB" => 1L << 10, "MiB" => 1L << 20, "GiB" => 1L << 30, "TiB" => 1L << 40,
        "KB" => 1000L, "MB" => 1000000L, "GB" => 1000000000L, "TB" => 1000000000000L, _ => 1L
    });

    /// <summary>Parses one pty line; reports only the aggregate "Initializing"/"Downloading" bar (per-file bars would jump backwards).</summary>
    internal static double? ParseProgress(string line)
    {
        var m = Bar().Match(Ansi().Replace(line, ""));
        if (!m.Success || m.Groups["msg"].Value.Trim() is not ("Initializing" or "Downloading ntfs..." or "Downloading")) return null;
        try
        {
            var total = Bytes(m.Groups["total"].Value, m.Groups["tu"].Value);
            return total > 0 ? Math.Min(1.0, (double)Bytes(m.Groups["done"].Value, m.Groups["du"].Value) / total) : null;
        }
        catch (FormatException) { return null; }
    }

    public async Task InstallAsync(GameBuild build, string destDir, IProgress<double>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!AccountOperation.Wait(0)) throw new InvalidOperationException("A Microsoft account operation is already in progress.");
        try { await InstallCoreAsync(build, destDir, progress, ct); }
        finally { AccountOperation.Release(); }
    }

    async Task InstallCoreAsync(GameBuild build, string destDir, IProgress<double>? progress, CancellationToken ct)
    {
        RequireBinary();
        if (!IsLoggedIn) throw new InvalidOperationException("Minecraft is downloaded with your own Microsoft account: sign in first.");
        if (build.Urls.Count == 0) throw new InvalidOperationException("This Minecraft build has no download location.");
        if (new DirectoryInfo(destDir).LinkTarget is not null)
            throw new IOException("Cannot install into a linked game directory. Choose a local game directory.");
        Directory.CreateDirectory(destDir);

        if (IsInstalled(destDir)) { progress?.Report(1); return; }
        var marker = Path.Combine(destDir, Incomplete);
        File.WriteAllText(marker, "");
        DropCache(destDir);

        var size = await PackageSizeAsync(build.Urls, ct);
        var need = size > 0 && size < long.MaxValue / 2 ? size + Math.Max(size / 8, 256L << 20) : 1L << 30;
        void CheckSpace()
        {
            long free; try { free = new DriveInfo(destDir).AvailableFreeSpace; } catch { free = long.MaxValue; }
            if (free < need) throw new IOException($"Not enough free disk space in {destDir}: need {need >> 20} MiB, have {free >> 20} MiB.");
        }

        CheckSpace();

        var failure = "";
        var cacheRetries = 3;
        var mirror = 0;
        while (mirror < build.Urls.Count)
        {
            ct.ThrowIfCancellationRequested();
            int code;
            string? last;
            bool cacheShort;
            try
            {
                (code, last, cacheShort) = await RunStreamingAsync(build.Urls[mirror], destDir, progress, ct);
                if (code == 0 && !cacheShort && HasFiles(destDir))
                {
                    File.Delete(marker);
                    progress?.Report(1);
                    return;
                }
            }
            finally { DropCache(destDir); }

            if (cacheShort)
            {
                CheckSpace();
                if (cacheRetries > 0)
                {
                    cacheRetries--;
                    continue;
                }
                last = "Xodus could not read the downloaded package cache";
            }
            last ??= HasBuild(destDir) ? "the package cache is missing" : $"Xodus exited with code {code} before installing the game";
            failure = "The Minecraft download " + (code == 0 ? "did not complete" : "failed") + $": {last} (see {Log}).";
            mirror++;
        }
        throw new IOException(failure);
    }

    static Exception? TerminalError(string text)
    {
        if (DeviceFull().IsMatch(text)) return new InvalidOperationException("The account has reached its limit of ten Microsoft Store download devices. Remove some at https://account.microsoft.com/devices/content and try again.");
        if (NotOwned().IsMatch(text)) return new InvalidOperationException("This Microsoft account does not own Minecraft Bedrock Edition.");
        if (NoCreds().IsMatch(text)) return new InvalidOperationException("The Microsoft sign-in has expired: sign in again.");
        if (UnreadableLicense().IsMatch(text)) return new InvalidOperationException("Xodus could not read the Minecraft license. Sign in again with the Microsoft account that owns Minecraft.");
        if (NoRoom().IsMatch(text)) return new IOException("Not enough free disk space for the Minecraft download.");
        if (text.Contains("failed to determine available space", StringComparison.OrdinalIgnoreCase)) return new IOException("Xodus could not check the available disk space.");
        return null;
    }

    static void DropCache(string dest)
    {
        var stale = Directory.GetFiles(dest, ".xodus-streaming-tmp*.msixvc").ToList();
        if (File.Exists(Path.Combine(dest, Incomplete))) stale.Add(Path.Combine(dest, PackageCache));
        foreach (var f in stale) try { File.Delete(f); } catch { }
    }

    static async Task<long> PackageSizeAsync(IEnumerable<string> urls, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        foreach (var u in urls)
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Head, u);
                using var res = await Download.Http.SendAsync(req, timeout.Token);
                if (res.IsSuccessStatusCode && res.Content.Headers.ContentLength is > 0 and var n) return n;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return 0; }
            catch (HttpRequestException) { }
        return 0;
    }

    /// <summary>xodus-cli draws indicatif bars only on a tty, so it runs under util-linux `script` (a pty) sized 24x120.</summary>
    static async Task<(int Code, string? Last, bool CacheShort)> RunStreamingAsync(string url, string dest, IProgress<double>? progress, CancellationToken ct)
    {
        var source = new Uri(url);
        using var log = new StreamWriter(Log, true, Encoding.UTF8) { AutoFlush = true };
        log.WriteLine($"== streaming {source.Host}/{Path.GetFileName(source.AbsolutePath)} -> {dest}");
        var env = CliEnv(pty: true);
        env["SHELL"] = "/bin/sh";
        env["FLARIAL_X_BIN"] = Paths.XodusBin; env["FLARIAL_X_SRC"] = url; env["FLARIAL_X_DST"] = dest;
        var info = Proc.Info("script", ["-qec", "stty cols 120 rows 24 2>/dev/null; exec \"$FLARIAL_X_BIN\" streaming \"$FLARIAL_X_SRC\" \"$FLARIAL_X_DST\"", "/dev/null"], env);
        using var p = Process.Start(info)!;
        p.StandardInput.Close();
        using var reg = ct.Register(() => Kill(p));
        using var drain = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var scriptError = p.StandardError.ReadToEndAsync(drain.Token);

        string? last = null;
        Exception? terminal = null;
        var cacheShort = false;
        var lastActivity = Environment.TickCount64;
        var spoke = false;
        double? lastProgress = null;
        var pump = Task.Run(async () =>
        {
            var buf = new char[8192]; var line = new StringBuilder(); int n;
            void Flush()
            {
                var s = Ansi().Replace(line.ToString(), "").Trim(); line.Clear();
                if (s.Length == 0) return;
                if (!Volatile.Read(ref spoke))
                {
                    Interlocked.Exchange(ref lastActivity, Environment.TickCount64);
                    Volatile.Write(ref spoke, true);
                }
                if (ParseProgress(s) is { } f && f != lastProgress)
                {
                    lastProgress = f;
                    Interlocked.Exchange(ref lastActivity, Environment.TickCount64);
                    progress?.Report(f);
                }
                if (terminal is null && TerminalError(s) is { } error)
                {
                    terminal = error;
                    Kill(p);
                }
                if (s.Contains("cache ended before cached_len", StringComparison.OrdinalIgnoreCase)) cacheShort = true;
                s = BarFrame().Replace(s, " ").Trim();
                if (s.Length == 0 || Bar().IsMatch(s)) return;
                if (s.Length > 1000) s = s[..1000];
                s = Url().Replace(s, "[URL]");
                log.WriteLine(s);
                if (!s.Contains("RUST_BACKTRACE", StringComparison.Ordinal)) last = s;
            }
            while ((n = await p.StandardOutput.ReadAsync(buf, drain.Token)) > 0)
            {
                foreach (var c in buf.AsSpan(0, n))
                    if (c is '\r' or '\n') Flush();
                    else if (c != '\0' && line.Length < 32768) line.Append(c);
            }
            Flush();
        });

        // a stalled connection is retried by xodus-cli forever without a word: give up on this mirror after StallLimit of silence
        var exit = p.WaitForExitAsync(CancellationToken.None);
        string? stopped = null;
        while (!exit.IsCompleted)
        {
            await Task.WhenAny(exit, Task.Delay(2000));
            if (pump.IsFaulted) Kill(p);
            var started = Volatile.Read(ref spoke);
            var limit = started ? StallLimit : FirstOutputLimit;
            if (Environment.TickCount64 - Interlocked.Read(ref lastActivity) > limit.TotalMilliseconds && !p.HasExited)
            {
                stopped = started ? "No download progress for 3 minutes." : "Xodus did not respond for 90 seconds.";
                Kill(p);
            }
        }
        await exit;
        drain.CancelAfter(TimeSpan.FromSeconds(5));
        try { await Task.WhenAll(pump, scriptError); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException("Xodus exited without closing its output.");
        }
        var error = Url().Replace((await scriptError).Trim(), "[URL]");
        if (error.Length > 0) { log.WriteLine(error); last = error; }
        if (stopped is not null) { last = stopped; log.WriteLine(stopped); }
        log.WriteLine($"-- exit {p.ExitCode}, progress: {lastProgress?.ToString("P1") ?? "none"}, game files: {HasBuild(dest)}, package cache: {File.Exists(Path.Combine(dest, PackageCache))}");
        ct.ThrowIfCancellationRequested();
        terminal ??= TerminalError(error);
        if (terminal is not null) throw terminal;
        return (p.ExitCode, last, cacheShort || error.Contains("cache ended before cached_len", StringComparison.OrdinalIgnoreCase));
    }

    // ---------------------------------------------------------------- run

    public Process StartRun(string gameDir, string wrapperPath, IDictionary<string, string?> env, string workingDirectory, string logPath)
    {
        RequireBinary();
        Dictionary<string, string?> e = new(env);
        // the wrapper restores the game's real HOME/XDG_* from FLARIAL_REAL_*; only vars that were actually set are handed over
        string? Real(string k) => e.TryGetValue(k, out var v) ? v : Environment.GetEnvironmentVariable(k);
        e["FLARIAL_REAL_HOME"] = Real("HOME") ?? Paths.Home;
        foreach (var k in new[] { "CONFIG_HOME", "CACHE_HOME", "DATA_HOME", "STATE_HOME" })
            e["FLARIAL_REAL_XDG_" + k] = Real("XDG_" + k);
        ApplyXodusHome(e);

        // sh only opens the log and execs: no pumping threads, and the returned pid is xodus-cli itself. Its memfds are inherited by the wrapper.
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        ProcessStartInfo info = new("/bin/sh") { UseShellExecute = false, WorkingDirectory = workingDirectory };
        foreach (var a in new[] { "-c", "l=$1; shift; exec \"$@\" </dev/null >>\"$l\" 2>&1", "sh", logPath, Paths.XodusBin, "run", gameDir, wrapperPath }) info.ArgumentList.Add(a);
        foreach (var (k, v) in e)
            if (v is null) info.Environment.Remove(k); else info.Environment[k] = v;
        return Process.Start(info)!;
    }
}
