using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Flarial.Runtime.Linux;
using Flarial.Runtime.Linux.Engine;
using Flarial.Runtime.Linux.Injection;
using Flarial.Runtime.Linux.Launch;
using Flarial.Runtime.Linux.Xbox;
using Flarial.Runtime.Linux.Xodus;
using Flarial.Runtime.Services;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("linux")]

static void Check(bool ok, string name)
{
    if (!ok) throw new Exception(name);
    Console.WriteLine("ok   " + name);
}

static async Task<string> Failure(Task operation)
{
    try { await operation; }
    catch (Exception e) when (e is IOException or InvalidOperationException) { return e.Message; }
    throw new Exception("Expected failure");
}

// A server that accepts connections but answers no TLS handshake until <silent> connections were made.
static async Task CheckReconnectAsync(CancellationToken stop)
{
    using var key = RSA.Create(2048);
    using var created = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
        .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    using var certificate = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12), null);

    foreach (var silent in new[] { 2, int.MaxValue })
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var accepted = 0;
        var clients = new List<TcpClient>();
        using var done = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var serving = Task.Run(async () =>
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync(done.Token);
                clients.Add(client);
                if (++accepted <= silent) continue;
                var stream = new SslStream(client.GetStream());
                await stream.AuthenticateAsServerAsync(certificate);
                using var reader = new StreamReader(stream, leaveOpen: true);
                while (await reader.ReadLineAsync(done.Token) is { Length: > 0 }) { }
                await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"u8.ToArray(), done.Token);
            }
        });
        using var http = new HttpClient(new ReconnectingHandler(new()
        {
            SslOptions = new() { RemoteCertificateValidationCallback = (_, _, _, _) => true }
        }, TimeSpan.FromMilliseconds(400)));
        var send = http.PostAsync("https://" + listener.LocalEndpoint, new StringContent("body"), stop).WaitAsync(TimeSpan.FromSeconds(10), stop);
        if (silent == 2)
        {
            using var response = await send;
            Check(await response.Content.ReadAsStringAsync(stop) == "ok" && accepted == 3, "an unanswered TLS handshake is retried on a new connection");
        }
        else
        {
            try { await send; throw new Exception("silent server reported success"); }
            catch (OperationCanceledException) { }
            Check(accepted == 5, "a server that never answers fails after a bounded number of connections");
        }
        done.Cancel();
        try { await serving; } catch (OperationCanceledException) { }
        clients.ForEach(client => client.Dispose());
    }
}

var root = Directory.CreateTempSubdirectory("flarial-runtime-").FullName;
Environment.SetEnvironmentVariable("XDG_DATA_HOME", root);
Environment.SetEnvironmentVariable("FLARIAL_LINUX_SEED_FROM", null);
Environment.SetEnvironmentVariable("NO_PROXY", "127.0.0.1");
Environment.SetEnvironmentVariable("no_proxy", "127.0.0.1");
using var server = new TcpListener(IPAddress.Loopback, 0);
server.Start();
var host = "http://" + server.LocalEndpoint;
using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
async Task Respond(TcpClient connection)
{
    using var client = connection;
    var stream = client.GetStream();
    using var reader = new StreamReader(stream);
    var request = await reader.ReadLineAsync(stop.Token);
    if (request is null) return;
    var resumed = false;
    var second = false;
    while (await reader.ReadLineAsync(stop.Token) is { Length: > 0 } header)
    {
        resumed |= header.StartsWith("Range:", StringComparison.OrdinalIgnoreCase);
        second |= header.EndsWith("bytes=2-");
    }
    if (request.Contains("/silent "))
    {
        await reader.ReadLineAsync(stop.Token);
        return;
    }
    var (response, body) = request.Split(' ')[1] switch
    {
        "/segmented" when second => ("206 Partial Content\r\nContent-Range: bytes 2-2/3\r\nContent-Length: 1", "c"),
        "/segmented" when resumed => ("206 Partial Content\r\nContent-Range: bytes 1-1/3\r\nContent-Length: 1", "b"),
        "/missing" => ("404 Not Found\r\nContent-Length: 0", ""),
        "/unavailable" => ("503 Service Unavailable\r\nContent-Length: 99999999999999", ""),
        "/file" when resumed => ("206 Partial Content\r\nContent-Range: bytes 1-2/3\r\nContent-Length: 2", "bc"),
        "/expired" when resumed => ("416 Range Not Satisfiable\r\nContent-Length: 0", ""),
        "/file" or "/expired" => ("200 OK\r\nContent-Length: 3", "abc"),
        _ => ("200 OK\r\nContent-Length: 4096", "")
    };
    await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {response}\r\nConnection: close\r\n\r\n{body}"), stop.Token);
}
var serving = Task.Run(async () =>
{
    try
    {
        while (!stop.IsCancellationRequested)
            _ = Respond(await server.AcceptTcpClientAsync(stop.Token));
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
});
try
{
    Paths.Ensure();
    Check(Paths.Root.StartsWith(root + "/"), "isolated runtime directory");
    Directory.CreateDirectory(Paths.XodusDir);
    File.WriteAllText(Path.Combine(Paths.XodusHome, ".xodus-keyring.ron"), "\"user-tokens\" \"user-DA\"");
    File.WriteAllText(Paths.XodusBin, """
        #!/bin/sh
        set -eu
        if [ "$1" = login ]; then exec sleep 30; fi
        cd "$3"
        echo "${2##*/}" >> attempts
        case "${2##*/}" in
            terminal)
                printf '\033[2KDownloading ntfs...              183.79 MiB/    2.32 GiB   8.31 MiB/s [#>---]   8%%not entitled to this content\r'
                exit 0 ;;
            disk)
                printf 'hurt_land1.fsb     0 B/    1 MiB  0 B/s [----] 0%%No space left on device\r'
                exit 0 ;;
            waiting) touch .xodus-streaming-tmp.msixvc; exec sleep 30 ;;
            partial)
                for file in Minecraft.Windows.exe appxmanifest.xml .xodus-streaming.msixvc; do echo partial > "$file"; done
                echo "download interrupted at https://example.invalid/private-download"
                exit 1 ;;
            invalid) touch Minecraft.Windows.exe appxmanifest.xml .xodus-streaming.msixvc; exit 0 ;;
            license) echo 'the license could not be read'; seq 1 60; exit 0 ;;
            empty|unavailable) exit 0 ;;
            race|always)
                if [ ! -e raced ] || [ "${2##*/}" = always ]; then
                    touch raced .xodus-streaming-tmp.msixvc
                    printf 'Initializing    2 MiB/    2 GiB  2 MiB/s [----] 0%%cache ended before cached_len\r'
                    exit 1
                fi ;;
        esac
        test ! -e .xodus-streaming-tmp.msixvc
        printf '\033[2KDownloading    1 MiB/    2 MiB  1 MiB/s [##--] 50%%\r'
        for file in Minecraft.Windows.exe appxmanifest.xml .xodus-streaming.msixvc; do echo data > "$file"; done
        """);
    File.SetUnixFileMode(Paths.XodusBin, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    var xodus = new XodusClient();
    Check(XodusClient.ParseProgress("Downloading ntfs...  500 MB/  1 GB  15 MB/s [##--] 50%") == 0.5, "NTFS phase is aggregate progress");
    Check(XodusClient.ParseProgress("Downloading file  1 MiB/  2 MiB [##--] 50%") is null, "individual files never drive progress");
    Check(XboxAuth.Explain(["sisu.xboxlive.com HTTP 403", "xsts.auth.xboxlive.com HTTP 401 XErr 2148916238"], ["mp_token"]).Contains("child account"),
        "a known Xbox account error gets its own advice");
    Check(XboxAuth.Explain(["xsts.auth.xboxlive.com HTTP 401 XErr 2148916233"], ["xbl_token"]).Contains("no Xbox profile"), "missing Xbox profile is named");
    var unknownXbox = XboxAuth.Explain(["sisu.xboxlive.com HTTP 403", "xsts.auth.xboxlive.com HTTP 400"], ["realms_token"]);
    Check(unknownXbox.Contains("HTTP 400") && unknownXbox.Contains("realms_token") && unknownXbox.Contains("Sign out of Xbox Live"),
        "an unknown Xbox refusal says which step failed and what to do");
    Func<CancellationToken, Task<string>> hangs = async ct => { await Task.Delay(Timeout.Infinite, ct); return ""; };
    Func<CancellationToken, Task<string>> fails = _ => Task.FromException<string>(new HttpRequestException("reset"));
    var extraAttempts = 0;
    Check(await DeviceAuth.FirstSuccessAsync([_ => Task.FromResult("token"), _ => { extraAttempts++; return Task.FromResult("extra"); }],
        TimeSpan.FromSeconds(5), stop.Token) == "token" && extraAttempts == 0, "a healthy Xbox device server gets the only request");
    Check(await DeviceAuth.FirstSuccessAsync([hangs, fails, hangs, _ => Task.FromResult("token")], TimeSpan.FromMilliseconds(20), stop.Token)
        .WaitAsync(TimeSpan.FromSeconds(10)) == "token", "hung and failing Xbox device servers do not block a healthy one");
    try { await DeviceAuth.FirstSuccessAsync([fails, fails], TimeSpan.FromMilliseconds(20), stop.Token); throw new Exception("failed servers reported success"); }
    catch (AggregateException e) { Check(e.InnerExceptions.Count == 2, "every failed Xbox device server is reported"); }
    using (var cancelled = new CancellationTokenSource(50))
        try { await DeviceAuth.FirstSuccessAsync([hangs], TimeSpan.FromSeconds(5), cancelled.Token); throw new Exception("cancellation ignored"); }
        catch (OperationCanceledException) { Check(true, "cancelling the launch cancels the Xbox device request"); }
    System.Text.Json.Nodes.JsonObject CachedDevice(double days) => new()
    {
        ["device_id"] = "{A}", ["ecc_private_blob_b64"] = "key", ["device_token"] = "token",
        ["device_token_expiry"] = DateTimeOffset.UtcNow.AddDays(days).ToString("o"),
    };
    Check(XboxAuth.ReusableDeviceToken(CachedDevice(10), "{A}", "key").Token == "token", "a current Xbox device token is reused");
    Check(XboxAuth.ReusableDeviceToken(CachedDevice(0.5), "{A}", "key").Token is null
        && XboxAuth.ReusableDeviceToken(CachedDevice(10), "{B}", "key").Token is null
        && XboxAuth.ReusableDeviceToken(CachedDevice(10), "{A}", "other").Token is null
        && XboxAuth.ReusableDeviceToken([], "{A}", "key").Token is null, "an expiring, foreign or missing Xbox device token is not reused");
    string Dir(string name) => Path.Combine(root, name);
    string[] Attempts(string name) => File.ReadAllLines(Path.Combine(Dir(name), "attempts"));
    var progress = new Recorder();
    Task Install(string name, params string[] mirrors) => xodus.InstallAsync(
        new(Edition.Release, "1.26.65", "1.26.65.1", mirrors.Select(m => host + "/" + m).ToArray()),
        Dir(name), progress, stop.Token);

    var game = new LinuxGameService();
    Check(game.InstalledVersion is null, "a clean install has no active game");
    var catalog = """
        {"release":{"1.26.65.1":[null,5,"GOOD","GOOD","BAD"],"1.26.65.0":["GOOD"],"1.26.9":["GOOD"],
        "1.26.6.4.3":["GOOD"],"1.26.-1":["GOOD"],"1.26.70":["BAD"]}}
        """.Replace("GOOD", "http://assets1.xboxlive.com/x/7792d9ce-355a-493c-afbd-768f4a77c3b0/g.msixvc")
           .Replace("BAD", "http://assets1.xboxlive.com/x/7792d9ce-355a-493c-afbd-768f4a77c3b0-other/g.msixvc");
    File.WriteAllText(Path.Combine(Paths.Cache, "gdk-links.json"), catalog);
    var listed = await game.ListVersionsAsync(stop.Token);
    Check(listed.Select(v => v.Version).SequenceEqual(["1.26.65", "1.26.9"]) && listed[0].DownloadUris.Count == 1,
        "the picker uses validated cached builds in numeric order");
    try
    {
        await game.ListVersionsAsync(new CancellationToken(true));
        throw new Exception("catalog cancellation ignored");
    }
    catch (OperationCanceledException) { }
    var failure = await Failure(Install("empty", "empty"));
    Check(!xodus.IsInstalled(Dir("empty")) && failure.Contains("did not complete"), "exit zero alone is never success");
    failure = await Failure(Install("partial", "partial"));
    Check(!xodus.IsInstalled(Dir("partial")) && failure.Contains("interrupted") && !failure.Contains("private-download"),
        "a failed exit cannot publish incomplete files or expose a download URL");
    await Install("partial", "good");
    Check(xodus.IsInstalled(Dir("partial")), "retry completes a previously interrupted build");
    await Install("invalid", "invalid", "good");
    Check(Attempts("invalid").Length == 2, "empty files cannot masquerade as an installed build");
    failure = await Failure(Install("license", "license", "good"));
    Check(failure.Contains("license") && Attempts("license").Length == 1, "license failure survives a noisy exit");
    await Install("fallback", "empty", "good");
    Check(Attempts("fallback").SequenceEqual(["empty", "good"]) && progress.Values.Contains(0.5), "mirror fallback and real progress");
    failure = await Failure(Install("account", "terminal", "good"));
    Check(failure.Contains("does not own") && Attempts("account").Length == 1, "terminal error on a bar stops retry");
    failure = await Failure(Install("space", "disk", "good"));
    Check(failure.Contains("disk space") && Attempts("space").Length == 1, "disk error stops retry");
    var log = File.ReadAllText(Path.Combine(Paths.Logs, "xodus.log"));
    Check(log.Contains("not entitled") && log.Contains("game files: False") && !log.Contains("hurt_land1"), "only diagnostics survive redraws");
    await Install("race", "race");
    Check(Attempts("race").Length == 2 && xodus.IsInstalled(Dir("race")), "short cache read recovers on clean retry");
    failure = await Failure(Install("bounded", "always"));
    Check(Attempts("bounded").Length is > 1 and <= 4 && failure.Contains("cache", StringComparison.OrdinalIgnoreCase), "retry limit");
    await Install("badsize", "unavailable", "good");
    Check(xodus.IsInstalled(Dir("badsize")), "ignore HTTP error response size");
    using var cancel = new CancellationTokenSource(200);
    try
    {
        await xodus.InstallAsync(new(Edition.Release, "1.26.65", "1.26.65.1", [host + "/silent"]), Dir("cancel"), null, cancel.Token);
        throw new Exception("caller cancellation ignored");
    }
    catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
    Check(!File.Exists(Path.Combine(Dir("cancel"), "attempts")), "cancelled probe never starts the CLI");
    using var loginCancel = new CancellationTokenSource(300);
    Check(!await xodus.LoginAsync(loginCancel.Token), "cancelling a stuck sign-in closes the helper");
    using var downloadCancel = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
    var waiting = xodus.InstallAsync(new(Edition.Release, "1.26.65", "1.26.65.1", [host + "/waiting", host + "/good"]), Dir("waiting"), null, downloadCancel.Token);
    var scratch = Path.Combine(Dir("waiting"), ".xodus-streaming-tmp.msixvc");
    while (!File.Exists(scratch) && !waiting.IsCompleted) await Task.Delay(10, stop.Token);
    failure = await Failure(xodus.LogoutAsync(stop.Token));
    Check(failure.Contains("in progress"), "sign-out cannot interrupt a download");
    downloadCancel.Cancel();
    try
    {
        await waiting;
        throw new Exception("download cancellation ignored");
    }
    catch (OperationCanceledException) when (downloadCancel.IsCancellationRequested) { }
    Check(Attempts("waiting").Length == 1 && !File.Exists(scratch), "cancel cleans temporary packages and stops mirror retries");

    var before = Environment.TickCount64;
    var code = await Proc.RunAsync(Proc.Info("/bin/sh", ["-c", "sleep 3 & exit 0"]), null, TimeSpan.FromMilliseconds(250));
    Check(code == -1 && Environment.TickCount64 - before < 2500, "inherited output pipes cannot defeat a timeout");
    try
    {
        await Proc.RunAsync(Proc.Info("touch", [Dir("ran")]), null, TimeSpan.FromSeconds(3), new CancellationToken(true));
        throw new Exception("pre-cancelled process ran");
    }
    catch (OperationCanceledException) { }
    Check(!File.Exists(Dir("ran")), "a pre-cancelled operation never starts a helper");
    try
    {
        await Download.FileAsync(host + "/missing", Dir("missing"), null, ct: stop.Token).WaitAsync(TimeSpan.FromSeconds(2));
        throw new Exception("missing download reported success");
    }
    catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound) { }
    Check(!File.Exists(Dir("missing")), "permanent HTTP errors stop immediately");
    foreach (var (route, prefix) in new[] { ("file", "a"), ("file", "x"), ("expired", "oversized"), ("segmented", "a") })
    {
        var path = Dir(route + "-" + prefix);
        File.WriteAllText(path + ".part", prefix);
        await Download.FileAsync(host + "/" + route, path, "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", ct: stop.Token);
        Check(File.ReadAllText(path) == "abc" && !File.Exists(path + ".part"), "verified resume with prefix " + prefix);
    }
    await CheckReconnectAsync(stop.Token);
    bool Ready(string mode, bool seen, double? seconds) => InjectorCore.WindowIsReady(mode, seen, seconds is { } age ? TimeSpan.FromSeconds(age) : null);
    Check(!Ready("menu", false, null) && !Ready("menu", false, 3), "a new window alone does not start the injection");
    Check(Ready("menu", false, 31) && !Ready("menu", true, 31), "the window is only the signal when the game never creates its menu lock");
    Check(Ready("swapchain", true, 0) && !Ready("swapchain", false, null), "the swapchain setting injects as soon as the window exists");
    Directory.CreateDirectory(Dir("new-engine"));
    File.WriteAllText(Dir("new-engine/ready"), "ready");
    Directory.CreateSymbolicLink(Dir("linked-engine"), Dir("fallback"));
    Paths.ReplaceDirectory(Dir("new-engine"), Dir("linked-engine"));
    Check(File.Exists(Dir("linked-engine/ready")) && xodus.IsInstalled(Dir("fallback")), "engine replacement never modifies a linked install");
    var engine = new EngineManager();
    File.WriteAllText(Paths.EngineRev, EngineManager.PinnedRevision);
    var cryptbase = Path.Combine(Paths.Engine, "files/lib/wine/x86_64-windows/cryptbase.dll");
    foreach (var file in new[] { Paths.Wine, Paths.Wineserver, cryptbase })
    {
        Check(!engine.IsProtonReady, "incomplete engine must be repaired before startup");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "file");
    }
    Check(!engine.IsProtonReady, "non-executable Wine is not ready");
    foreach (var file in new[] { Paths.Wine, Paths.Wineserver })
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    Check(engine.IsProtonReady, "complete Proton installation");

    string Release(string name) => Paths.GameDir("release", name);
    foreach (var version in new[] { "1.26.9", "1.26.70.1", "unknown", "etc" })
    {
        Directory.CreateDirectory(Release(version));
        foreach (var file in new[] { "Minecraft.Windows.exe", "appxmanifest.xml", ".xodus-streaming.msixvc" })
            File.WriteAllText(Path.Combine(Release(version), file), "file");
    }
    Check(game.InstalledVersions.SequenceEqual(["1.26.70", "1.26.9"]) && game.InstalledVersion == "1.26.70", "newest numeric release wins");
    File.WriteAllText(Paths.Content, "keep");
    try { game.SelectVersion("1.26.9"); }
    catch (IOException) { }
    Check(File.ReadAllText(Paths.Content) == "keep", "selection preserves unrelated content");
    File.Delete(Paths.Content);
    File.CreateSymbolicLink(Paths.Content, "games/release/1.26.9");
    Check(game.InstalledVersion == "1.26.9" && game.SelectVersion("1.26.70") && game.InstalledVersion == "1.26.70", "relative links and four-part selection");
    Check(!game.DeleteVersion("etc") && Directory.Exists(Release("etc")), "delete ignores unrelated folders");
    Check(game.DeleteVersion("1.26.70") && !Directory.Exists(Release("1.26.70.1")) && game.InstalledVersion == "1.26.9", "deleting the active build selects the next installed game");
    Directory.CreateSymbolicLink(Release("1.26.65"), Dir("fallback"));
    Check(game.SelectVersion("1.26.65") && game.DeleteVersion("1.26.65") && xodus.IsInstalled(Dir("fallback")), "deleting a linked build preserves the source");
    Check(game.DeleteVersion("1.26.9") && game.InstalledVersion is null && new FileInfo(Paths.Content).LinkTarget is null, "deleting the final build clears the link");
    File.WriteAllText(Paths.Settings, """{"diagnostics":"invalid","custom_env":[],"ray_tracing":true}""");
    Check(!Settings.Diagnostics && Settings.CustomEnv == "" && Settings.RayTracing, "ignore malformed settings individually");
    File.WriteAllText(Paths.Settings, """{"inject_delay":2147483647,"inject_settle_ms":-1}""");
    Check(Settings.InjectDelaySeconds == 120 && Settings.InjectSettleMs == 0, "invalid timing settings fall back to safe defaults");
    string Options(string user) => Path.Combine(Dir("Users"), user, "games", "com.mojang", "minecraftpe", "options.txt");
    foreach (var user in new[] { "1", "Shared" })
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Options(user))!);
        File.WriteAllText(Options(user), user + ":a\r\nkeyboard_type_0_key.jump:32\r\n");
    }
    GameContent.DataDirectoryOverride = root;
    GameOptions.Protect();
    File.WriteAllText(Options("1"), "1:a\r\nkeyboard_type");
    File.WriteAllText(Options("Shared"), "");
    GameOptions.Protect();
    Check(new[] { "1", "Shared" }.All(user => File.ReadAllText(Options(user)) == user + ":a\r\nkeyboard_type_0_key.jump:32\r\n"), "a save cut off by a crash gets the last complete settings back");
    File.WriteAllText(Options("1"), "1:b\r\n");
    GameOptions.Protect();
    Check(File.ReadAllText(Options("1")) == "1:b\r\n", "a complete save is kept, however much it changed");
    File.WriteAllText(Options("1"), "1:");
    GameOptions.Protect();
    Check(File.ReadAllText(Options("1")) == "1:b\r\n", "the copy follows the newest complete save");
    GameContent.DataDirectoryOverride = Path.Combine(Paths.Settings, "blocked");
    GameOptions.Protect();
    Check(!Directory.Exists(GameContent.DataDirectoryOverride), "an unusable data folder does not stop a launch");
    GameContent.DataDirectoryOverride = null;
    const string venus = """
        info:  Found device: Virtio-GPU Venus (Intel(R) UHD Graphics (JSL)) (venus 25.0.7)
        info:    Skipping: Device does not support required feature 'khrLoadStoreOpNone' (extension: VK_KHR_load_store_op_none)
        info:  Found device: llvmpipe (LLVM 15.0.6, 128 bits) (llvmpipe 0.0.1)
        info:    Skipping: Software driver

        """;
    Check(LinuxInjector.GpuRefusal(venus + "warn:  DXVK: No adapters found. Please check your device filter settings\n") ==
        "Virtio-GPU Venus (Intel(R) UHD Graphics (JSL)) (venus 25.0.7): Device does not support required feature 'khrLoadStoreOpNone' (extension: VK_KHR_load_store_op_none)", "name the GPU DXVK turned down and why");
    Check(LinuxInjector.GpuRefusal(venus) is null, "a skipped GPU beside a usable one is no refusal");
    var xprop = Dir("xprop");
    var pathBefore = Environment.GetEnvironmentVariable("PATH");
    Environment.SetEnvironmentVariable("PATH", root + ":" + pathBefore);
    try
    {
        File.WriteAllText(xprop, "#!/bin/sh\necho '_NET_CLIENT_LIST: no such atom on any window.'\n");
        File.SetUnixFileMode(xprop, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Check(GameWatch.HasWindow(123) is null, "a missing X11 property cannot mark a running game as hung");
        File.WriteAllText(xprop, "#!/bin/sh\ncase $1 in -root) echo '_NET_CLIENT_LIST(WINDOW): window id # 0x1';; *) echo '_NET_WM_PID(CARDINAL) = 123';; esac\n");
        var probe = File.ReadAllText(xprop);
        File.WriteAllText(xprop, probe.Replace("(CARDINAL) = 123", ": no such atom"));
        Check(GameWatch.HasWindow(123) is null, "missing window ownership is inconclusive");
        File.WriteAllText(xprop, probe);
        Check(GameWatch.HasWindow(123) == true && GameWatch.HasWindow(456) == false, "identify an X11 game window");
    }
    finally { Environment.SetEnvironmentVariable("PATH", pathBefore); }
    await Install("timeout", "silent");
    Check(xodus.IsInstalled(Dir("timeout")), "silent size probe cannot block streaming");
}
finally
{
    stop.Cancel();
    await serving;
    Directory.Delete(root, true);
}

sealed class Recorder : IProgress<double>
{
    public readonly List<double> Values = [];
    public void Report(double value) => Values.Add(value);
}
