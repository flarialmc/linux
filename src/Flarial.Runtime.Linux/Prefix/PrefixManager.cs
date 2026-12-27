// Wine prefix + game-directory fixups. Behaviour ported from BedrockOnLinux (MIT, see Native/LICENSE-BedrockOnLinux);
// XCurl.dll / libHttpClient.GDK.dll come from minecraft-linux/mcpelauncher-gdk-dependencies (MIT, see LICENSE-mcpelauncher-gdk-dependencies).
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Flarial.Runtime.Linux.Engine;
using Flarial.Runtime.Linux.Launch;

namespace Flarial.Runtime.Linux.Prefix;

internal sealed class PrefixManager(IEngine engine) : IPrefix
{
    const int SetupVersion = 2; // bump to re-apply registry tweaks
    const string GdkDepsUrl = "https://github.com/minecraft-linux/mcpelauncher-gdk-dependencies/releases/download/v0.0.0";
    const string CacertUrl = "https://curl.se/ca/cacert.pem";
    const string WineGdkKey = @"HKEY_LOCAL_MACHINE\Software\Wine\WineGDK";
    // Known builds of the engine's xgameruntime.dll and where their certificate jump is (docs/xgameruntime-cert-patch.md).
    // The function is the same code in every listed build, only moved, so the jump keeps its bytes and its in-function target.
    static readonly byte[] XgrOrig = [0x0F, 0x84, 0xBB, 0xF6, 0xFF, 0xFF];
    static readonly byte[] XgrPatch = [0x0F, 0x84, 0x1C, 0xFD, 0xFF, 0xFF];
    static readonly (string Sha, int Offset)[] XgrBuilds =
    [
        ("f1d5569ce40ab9b973336a5f3cf2e65b367dc535029d243e3850748b16ceb47e", 0xEB72), // native18, native20
        ("c10640da818033598d67a5548b124ee810da153c716614f41cd43c10c0c9c344", 0xEB32), // native21, native22
        ("594ed109e3a4d88c89543564c03daee43d61dcf0d96bc305795fd7ede11ca2bc", 0xEA52), // native31
    ];
    // d3d12core.dll (vkd3d-proton): two "mov [dirty_mask], r11" become "or", so binding one descriptor heap keeps the other's pending bind.
    // Without it Flarial's menu and HUD stay invisible on Intel GPUs (docs/vkd3d-descriptor-heap-patch.md).
    static readonly byte[] HeapOrig = [0x4C, 0x89, 0x9B, 0x78, 0x14, 0x00, 0x00, 0x4C, 0x89, 0x9B, 0xB0, 0x1E, 0x00, 0x00];
    static readonly byte[] HeapPatch = [0x4C, 0x09, 0x9B, 0x78, 0x14, 0x00, 0x00, 0x4C, 0x09, 0x9B, 0xB0, 0x1E, 0x00, 0x00];
    static readonly (string Sha, int Offset)[] HeapBuilds =
    [
        ("fb087ac16045927ffe2003ef210925b53d701add127927957fc0e8647c89b8aa", 0xB32CA), // native31
    ];

    static readonly (string Name, string Sha)[] GdkDeps =
    [
        ("libHttpClient.GDK.dll", "718f0c6842c8e35d7cac5c18ec025404c83be03ec035f0d3904e70d6508b9e24"),
        ("XCurl.dll", "28443194e9860733f24294219bcb45226677636f9721d4bf145094d977f7161f"),
    ];

    const string Tweaks = """
        Windows Registry Editor Version 5.00

        [HKEY_LOCAL_MACHINE\Software\Microsoft\Windows NT\CurrentVersion\OEM]
        "ConsoleMode"=dword:00000008

        [HKEY_LOCAL_MACHINE\Software\Microsoft\WindowsRuntime\ActivatableClassId\Microsoft.Windows.Storage.Pickers.FileOpenPicker]
        "DllPath"="C:\\windows\\system32\\windows.storage.dll"

        [HKEY_LOCAL_MACHINE\Software\Microsoft\WindowsRuntime\ActivatableClassId\Windows.Storage.Pickers.FileSavePicker]
        "DllPath"="C:\\windows\\system32\\windows.storage.dll"

        [HKEY_LOCAL_MACHINE\Software\Microsoft\WindowsRuntime\ActivatableClassId\Windows.Security.Credentials.PasswordVault]
        "DllPath"="C:\\windows\\system32\\flarial_vault.dll"
        "ActivationType"=dword:00000000
        "Threading"=dword:00000000
        "TrustLevel"=dword:00000000

        [HKEY_LOCAL_MACHINE\Software\Microsoft\WindowsRuntime\ActivatableClassId\Windows.Security.Credentials.PasswordCredential]
        "DllPath"="C:\\windows\\system32\\flarial_vault.dll"
        "ActivationType"=dword:00000000
        "Threading"=dword:00000000
        "TrustLevel"=dword:00000000

        [HKEY_LOCAL_MACHINE\Software\Microsoft\Windows\CurrentVersion\Internet Settings\WinHttp]
        "DefaultSecureProtocols"=dword:000009a0

        [HKEY_LOCAL_MACHINE\Software\Microsoft\SchannelTLS\Protocols\TLS 1.3\Client]
        "DisabledByDefault"=dword:00000001

        [HKEY_CURRENT_USER\Environment]
        "MICROSOFT_WINDOWSAPPRUNTIME_BOOTSTRAP_INITIALIZE_SHOWUI"="0"
        "MICROSOFT_WINDOWSAPPRUNTIME_BOOTSTRAP_INITIALIZE_FAILFAST"="0"
        "MICROSOFT_WINDOWSAPPRUNTIME_DEPLOYMENT_INITIALIZE_ONERRORSHOWUI"="0"
        """;

    static string Pfx => Paths.Prefix;
    static string Log => Path.Combine(Paths.Logs, "prefix.log");
    static string Marker => Path.Combine(Pfx, ".flarial-prefix");
    string Want => $"{SetupVersion}|{engine.Revision}";

    static bool Valid =>
        Directory.Exists(Path.Combine(Pfx, "drive_c", "windows", "system32")) && StartsWithReg("system.reg") && StartsWithReg("user.reg");

    static bool StartsWithReg(string f)
    {
        try
        {
            using var s = File.OpenRead(Path.Combine(Pfx, f));
            var b = new byte[22]; var n = s.Read(b);
            return Encoding.ASCII.GetString(b, 0, n) == "WINE REGISTRY Version ";
        }
        catch { return false; }
    }

    public bool IsReady => engine.IsProtonReady && engine.IsUmuReady && Valid &&
        File.Exists(Marker) && File.ReadAllText(Marker).Trim() == Want;

    // ---- process helpers -------------------------------------------------------------------------------------------

    /// <summary>Headless env for wine run directly against the prefix (no window, no menu entries).</summary>
    Dictionary<string, string?> WineEnv() => new()
    {
        ["WINEPREFIX"] = Pfx, ["WINEDEBUG"] = "-all", ["WINEDLLOVERRIDES"] = "winemenubuilder.exe=d",
        ["DISPLAY"] = null, ["WAYLAND_DISPLAY"] = null, ["XAUTHORITY"] = null, ["SDL_VIDEODRIVER"] = "dummy",
    };

    static async Task<int> Run(System.Diagnostics.ProcessStartInfo i, TimeSpan timeout, CancellationToken ct) =>
        await Proc.RunAsync(i, Log, timeout, ct);

    async Task Wine(IEnumerable<string> args, TimeSpan timeout, CancellationToken ct, TimeSpan? serverWait = null)
    {
        var code = await Run(Proc.Info(engine.Wine, args, WineEnv()), timeout, ct);
        // let the prefix wineserver exit so the registry hits disk
        await Run(Proc.Info(engine.Wineserver, ["-w"], WineEnv()), serverWait ?? TimeSpan.FromSeconds(60), ct);
        if (code != 0) throw new IOException($"wine {string.Join(' ', args)} failed ({code}); see {Log}");
    }

    Dictionary<string, string?> UmuEnv(bool nativeCryptbase) => new()
    {
        ["PROTONPATH"] = engine.ProtonDir, ["PROTON_VERB"] = "run", ["WINEPREFIX"] = Pfx,
        ["STEAM_COMPAT_CLIENT_INSTALL_PATH"] = Paths.SteamCompat, ["UMU_FOLDERS_PATH"] = Paths.Root,
        ["UMU_RUNTIME_UPDATE"] = "0", ["PROTON_USE_WOW64"] = "1", ["GAMEID"] = "umu-default",
        ["DISPLAY"] = null, ["WAYLAND_DISPLAY"] = null, ["XAUTHORITY"] = null, ["PROTON_ENABLE_WAYLAND"] = null,
        ["SDL_VIDEODRIVER"] = "dummy", ["WINEDEBUG"] = "-all",
        ["WINEDLLOVERRIDES"] = (nativeCryptbase ? "cryptbase=n,b" : "cryptbase=b") + ";winevulkan=;dxgi=;d3d11=;d3d12=",
    };

    string EngineDlls(string arch) => Path.Combine(engine.ProtonDir, "files", "lib", "wine", arch);

    // ---- IPrefix ---------------------------------------------------------------------------------------------------

    public async Task EnsureSetupAsync(IProgress<double>? progress, CancellationToken ct)
    {
        Paths.Ensure();
        await engine.EnsureProtonAsync(null, ct);
        await engine.EnsureUmuAsync(null, ct);
        PatchEngineDlls();
        if (IsReady) { progress?.Report(1); return; }
        Directory.CreateDirectory(Pfx);

        if (!Valid)
        {
            // The engine's advapi32 forwards SystemFunction036 to cryptbase, which a brand-new prefix does not have yet: every wineboot
            // service then aborts into winedbg and wineboot never returns. Seed the native cryptbase first (as BedrockOnLinux does) and
            // stop a wineboot whose log shows that abort instead of waiting out the timeout.
            var runtimeCached = Directory.Exists(Path.Combine(Paths.UmuDir, "steamrt3"));
            var timeout = TimeSpan.FromMinutes(runtimeCached ? 8 : 30); // first run without the cached runtime also downloads steamrt3 (~900 MB)
            for (var attempt = 0; attempt < 2 && !Valid; attempt++)
            {
                SeedCryptbase();
                var start = File.Exists(Log) ? new FileInfo(Log).Length : 0;
                using var watch = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var abort = false;
                var guard = Task.Run(async () =>
                {
                    while (!watch.IsCancellationRequested)
                    {
                        await Task.Delay(2000);
                        if (LogHasRngAbort(start)) { abort = true; await Kill(); watch.Cancel(); }
                    }
                });
                try { await Run(Proc.Info("python3", [engine.UmuRun, "wineboot", "-u"], UmuEnv(true), Paths.Root), timeout, watch.Token); }
                catch (OperationCanceledException) when (abort && !ct.IsCancellationRequested) { }
                finally { watch.Cancel(); try { await guard; } catch { } }
                progress?.Report(0.6);
            }
            if (!Valid) throw new IOException($"wineboot did not create a prefix; see {Log}");
        }
        else RefreshEngineDlls();
        // wineboot via umu may leave the wineserver running; wait for it before we poke the registry
        await Run(Proc.Info(engine.Wineserver, ["-w"], WineEnv()), TimeSpan.FromSeconds(60), ct);

        InstallVaultDll();
        await ImportRegAsync(Tweaks, ct);
        File.WriteAllText(Marker, Want);
        progress?.Report(1);
    }

    bool LogHasRngAbort(long from)
    {
        try
        {
            using var f = new FileStream(Log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            f.Seek(Math.Min(from, f.Length), SeekOrigin.Begin);
            return new StreamReader(f).ReadToEnd().Contains("SystemFunction036");
        }
        catch { return false; }
    }

    Task Kill() => Run(Proc.Info(engine.Wineserver, ["-k"], WineEnv()), TimeSpan.FromSeconds(30), default);

    void SeedCryptbase()
    {
        var sys32 = Path.Combine(Pfx, "drive_c", "windows", "system32");
        Directory.CreateDirectory(sys32);
        File.Copy(Path.Combine(EngineDlls("x86_64-windows"), "cryptbase.dll"), Path.Combine(sys32, "cryptbase.dll"), true);
    }

    /// <summary>Fake Windows.Security.Credentials.PasswordVault (Wine has none), see Native/flarial_vault.cpp.</summary>
    static void InstallVaultDll()
    {
        var sys32 = Path.Combine(Pfx, "drive_c", "windows", "system32");
        Directory.CreateDirectory(sys32);
        using var s = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("flarial_vault.dll")!;
        using var f = File.Create(Path.Combine(sys32, "flarial_vault.dll"));
        s.CopyTo(f);
    }

    /// <summary>Engine changed: re-copy its builtin DLLs over the prefix's (saves live elsewhere and are untouched).</summary>
    void RefreshEngineDlls()
    {
        PatchEngineDlls();
        foreach (var (arch, dst) in new[] { ("x86_64-windows", "system32"), ("i386-windows", "syswow64") })
        {
            var to = Path.Combine(Pfx, "drive_c", "windows", dst);
            if (!Directory.Exists(EngineDlls(arch)) || !Directory.Exists(to)) continue;
            foreach (var f in Directory.EnumerateFiles(EngineDlls(arch)))
                File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
        }
    }

    void PatchEngineDlls()
    {
        PatchEngineDll("xgameruntime", Path.Combine("x86_64-windows", "xgameruntime.dll"), PatchXgameruntime);
        // Proton copies this one into the prefix on every launch
        PatchEngineDll("d3d12core", Path.Combine("vkd3d-proton", "x86_64-windows", "d3d12core.dll"), PatchD3D12Core);
    }

    void PatchEngineDll(string name, string file, Func<string, bool> patch)
    {
        try
        {
            var protonDir = new DirectoryInfo(engine.ProtonDir).ResolveLinkTarget(true)?.FullName ?? engine.ProtonDir;
            patch(Path.Combine(protonDir, "files", "lib", "wine", file));
        }
        catch (Exception e)
        {
            LaunchLog.Phase($"{name} patch: failed {e.Message}");
        }
    }

    internal static bool PatchXgameruntime(string target) => PatchDll("xgameruntime", target, XgrOrig, XgrPatch, XgrBuilds);
    internal static bool PatchD3D12Core(string target) => PatchDll("d3d12core", target, HeapOrig, HeapPatch, HeapBuilds);

    /// <summary>True when the DLL carries the patch afterwards.</summary>
    static bool PatchDll(string name, string target, byte[] original, byte[] patched, (string Sha, int Offset)[] builds)
    {
        if (!File.Exists(target)) return false;
        target = new FileInfo(target).ResolveLinkTarget(true)?.FullName ?? target;
        if (!File.Exists(target)) return false;
        var bytes = File.ReadAllBytes(target);
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        foreach (var (buildSha, offset) in builds)
        {
            if (bytes.Length < offset + original.Length) continue;
            var site = bytes.AsSpan(offset, original.Length);
            if (sha == buildSha && site.SequenceEqual(original))
            {
                patched.CopyTo(site);
                var tmp = target + ".tmp-" + Guid.NewGuid().ToString("N");
                try
                {
                    File.WriteAllBytes(tmp, bytes);
                    File.Move(tmp, target, true);
                    LaunchLog.Phase($"{name} patch: applied");
                }
                finally
                {
                    if (File.Exists(tmp)) File.Delete(tmp);
                }
                return true;
            }
            if (site.SequenceEqual(patched))
            {
                // only this build patched by us: the unpatched bytes must hash to the known build
                var orig = (byte[])bytes.Clone();
                original.CopyTo(orig.AsSpan(offset));
                if (Convert.ToHexStringLower(SHA256.HashData(orig)) == buildSha)
                {
                    LaunchLog.Phase($"{name} patch: already applied");
                    return true;
                }
            }
        }
        LaunchLog.Phase($"{name} patch: unknown hash {sha}");
        return false;
    }

    async Task ImportRegAsync(string reg, CancellationToken ct, bool quick = false)
    {
        var file = Path.Combine(Paths.Run, "prefix-" + Guid.NewGuid().ToString("N") + ".reg");
        Directory.CreateDirectory(Paths.Run);
        await using (var fs = new FileStream(file, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite }))
            await fs.WriteAsync(new UTF8Encoding(false).GetBytes(reg.Replace("\r", "").Replace("\n", "\r\n")), ct);
        try { await Wine(["reg", "import", WinPath(file)], quick ? TimeSpan.FromSeconds(8) : TimeSpan.FromMinutes(3), ct, quick ? TimeSpan.FromSeconds(3) : null); }
        finally { File.Delete(file); }
    }

    static string WinPath(string unix) => "Z:" + unix.Replace('/', '\\');

    public async Task SetRefreshTokenAsync(string? token, CancellationToken ct)
    {
        // no wineserver holds the prefix right now: patch system.reg directly (saves ~4 s of wine spawn + wineserver linger)
        if (Valid && Launch.ProcScan.WinePids().Count == 0 && HiveEdit.SetString(Path.Combine(Pfx, "system.reg"), @"Software\\Wine\\WineGDK", "RefreshToken", token)) return;
        var value = token is null ? "-" : "\"" + token.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        try { await ImportRegAsync($"Windows Registry Editor Version 5.00\n\n[{WineGdkKey}]\n\"RefreshToken\"={value}\n", ct, quick: true); } // a launch never waits long on a stale wineserver
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // non-fatal: device.json via WINEGDK_PREAUTH_DEVICE still carries auth
            var msg = $"{DateTime.Now:O} refresh token write failed, continuing launch: {e.Message}\n";
            try { Directory.CreateDirectory(Paths.Logs); File.AppendAllText(Log, msg); File.AppendAllText(Path.Combine(Paths.Logs, "launch.log"), msg); } catch { }
        }
    }

    public async Task PrepareGameAsync(string gameDir, IProgress<double>? progress, CancellationToken ct)
    {
        // CA bundle (Proton needs it next to the game, else all TLS fails); refreshed every run
        var cacert = Path.Combine(Paths.Cache, "cacert.pem");
        if (!Paths.HasData(cacert)) await Download.FileAsync(CacertUrl, cacert, null, ct: ct);
        foreach (var b in new[] { gameDir, Path.GetDirectoryName(Path.GetFullPath(gameDir).TrimEnd('/'))! })
        {
            var crt = Path.Combine(b, "etc", "ssl", "certs", "ca-bundle.crt");
            Directory.CreateDirectory(Path.GetDirectoryName(crt)!);
            if (File.Exists(crt) && new FileInfo(crt).Length == new FileInfo(cacert).Length && File.ReadAllBytes(crt).AsSpan().SequenceEqual(File.ReadAllBytes(cacert))) continue;
            File.Copy(cacert, crt, true);
        }
        progress?.Report(0.2);

        // XCurl.dll / libHttpClient.GDK.dll swap, original kept as *.flarial-orig
        foreach (var (name, sha) in GdkDeps)
        {
            var cached = Path.Combine(Paths.Cache, "gdkdeps-" + name);
            var dst = Path.Combine(gameDir, name);
            // both files already verified (size+mtime unchanged since): nothing to hash, download or swap
            if (File.Exists(cached) && File.Exists(dst) && await HashCache.Sha256Async(cached) == sha && await HashCache.Sha256Async(dst) == sha) continue;
            await Download.FileAsync($"{GdkDepsUrl}/{name}", cached, sha, ct: ct);
            if (File.Exists(dst) && await Download.Sha256Async(dst) == sha) continue;
            if (File.Exists(dst) && !File.Exists(dst + ".flarial-orig") && !File.Exists(dst + ".bol-orig")) File.Copy(dst, dst + ".flarial-orig");
            File.Copy(cached, dst, true);
        }
        progress?.Report(0.4);

        await InstallGameInputAsync(Path.Combine(gameDir, "Installers", "GameInputRedist.msi"), ct);
        progress?.Report(1);
    }

    async Task InstallGameInputAsync(string msi, CancellationToken ct)
    {
        if (!File.Exists(msi) || !Valid) return;
        var sha = await HashCache.Sha256Async(msi);
        var done = Path.Combine(Pfx, ".flarial-gameinput");
        var dll = Path.Combine(Pfx, "drive_c", "Program Files", "Microsoft GameInput", "x64", "GameInputRedist.dll");
        if (File.Exists(done) && File.ReadAllText(done).Trim() == sha && File.Exists(dll)) return;
        await Wine(["msiexec", "/i", WinPath(msi), "/qn"], TimeSpan.FromMinutes(3), ct);
        if (!File.Exists(dll)) throw new IOException($"GameInput redist install produced no GameInputRedist.dll; see {Log}");
        // the MSI places the files but not the loader's RedistDir
        await ImportRegAsync("""
            Windows Registry Editor Version 5.00

            [HKEY_LOCAL_MACHINE\Software\Microsoft\GameInput]
            "RedistDir"="C:\\Program Files\\Microsoft GameInput\\x64"

            [HKEY_LOCAL_MACHINE\Software\Wow6432Node\Microsoft\GameInput]
            "RedistDir"="C:\\Program Files\\Microsoft GameInput\\x64"
            """, ct);
        File.WriteAllText(done, sha);
    }
}
