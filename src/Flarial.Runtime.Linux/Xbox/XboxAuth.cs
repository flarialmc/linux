using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Flarial.Runtime.Linux.Xbox;

/// <summary>Ports bol/auth.py: MSA device-code login (client 0000000048183522) and the XBL device/user/XSTS/SISU chain that fills device.json for winegdk.</summary>
internal sealed class XboxAuth : IXboxAuth
{
    const string ClientId = "0000000048183522";
    const string Scope = "service::user.auth.xboxlive.com::MBI_SSL";
    const string ConnectUrl = "https://login.live.com/oauth20_connect.srf";
    const string TokenUrl = "https://login.live.com/oauth20_token.srf";
    const int ReuseMargin = 1800, MinTtl = 60;

    // fields that must be present; Expiry (if any) must also be live
    static readonly (string Token, string? Expiry)[] Required =
    [
        ("device_token", "device_token_expiry"), ("user_token", "user_token_expiry"), ("xbl_token", "xbl_token_expiry"),
        ("sisu_token", "sisu_expiry"), ("sisu_rp", null), ("sisu_uhs", null),
        ("mp_token", "mp_expiry"), ("mp_rp", null), ("mp_uhs", null),
        ("realms_token", "realms_expiry"), ("realms_rp", null), ("realms_uhs", null), ("xbl_xuid", null),
    ];
    static readonly string[] EpochFields = ["user_token", "xbl_token", "achievements", "sisu", "mp", "realms", "lic"];

    static string KeyPath => Path.Combine(Paths.PreauthDir, "device-key.pem");
    static string IdPath => Path.Combine(Paths.PreauthDir, "device-id.txt");
    static string EpochPath => Path.Combine(Paths.PreauthDir, ".account-epoch");
    static string ProblemPath => Path.Combine(Paths.PreauthDir, "last-problem.txt");
    // held while sign-in or sign-out changes token.json, and while a refusal checks the token is unchanged before retiring files
    static readonly Lock TokenGate = new();

    public bool HasToken => Json.Field(Paths.MsaToken, "refresh_token") is { Length: > 0 };

    public string? Problem
    {
        get
        {
            try { return File.ReadAllText(ProblemPath).Trim() is { Length: > 0 } p ? p : null; }
            catch { return null; }
        }
    }

    static void SetProblem(string? problem)
    {
        try
        {
            if (problem is null) File.Delete(ProblemPath);
            else Json.WriteSecret(ProblemPath, problem + "\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
    public bool IsOnlineReady => IsComplete(Json.ReadObject(Paths.DeviceJson), MinTtl);

    // ---- MSA ----
    static async Task<JsonObject> PostForm(string url, Dictionary<string, string> form, CancellationToken ct)
    {
        using var res = await Download.Http.PostAsync(url, new FormUrlEncodedContent(form), ct);
        // a body that is not a JSON object (including a literal null) is no answer, never a refusal
        return JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))?.AsObject() ?? throw new JsonException("Microsoft's sign-in service sent an unexpected answer.");
    }

    static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    static int Num(JsonNode? n, int def) { try { return n is null ? def : (int)n.GetValue<JsonElement>().GetDouble(); } catch { return def; } }

    public async Task<DeviceCode> BeginDeviceCodeAsync(CancellationToken ct)
    {
        var d = await PostForm(ConnectUrl, new() { ["client_id"] = ClientId, ["scope"] = Scope, ["response_type"] = "device_code" }, ct);
        if (d["device_code"]?.GetValue<string>() is not { } dc || d["user_code"]?.GetValue<string>() is not { } uc)
            throw new InvalidOperationException("Microsoft device-code request failed: " + (d["error_description"] ?? d["error"]));
        var url = d["verification_uri"]?.GetValue<string>() is { Length: > 0 } v ? v : "https://www.microsoft.com/link";
        return new(uc, url, dc, TimeSpan.FromSeconds(Num(d["expires_in"], 900)), TimeSpan.FromSeconds(Math.Max(1, Num(d["interval"], 5))));
    }

    public async Task<bool> PollDeviceCodeAsync(DeviceCode code, CancellationToken ct)
    {
        var interval = code.Interval;
        var deadline = DateTime.UtcNow + code.ExpiresIn;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(interval, ct);
            // legacy live.com grant string, as WineGDK uses; no scope
            var t = await PostForm(TokenUrl, new() { ["client_id"] = ClientId, ["grant_type"] = "device_code", ["device_code"] = code.DeviceCodeValue }, ct);
            var e = t["error"]?.GetValue<string>();
            if (e == "authorization_pending") continue;
            if (e == "slow_down") { interval += TimeSpan.FromSeconds(5); continue; }
            if (e is not null) { Log("device code failed: " + e); return false; }
            if (t["refresh_token"]?.GetValue<string>() is { Length: > 0 } rt)
            {
                lock (TokenGate)
                {
                    // a new sign-in (possibly another account) must never reuse the previous account's cached session
                    if (!Retire(Paths.DeviceJson)) { Log("could not remove the previous Xbox Live session (device.json)"); return false; }
                    SaveToken(rt); SetProblem(null); return true;
                }
            }
        }
        return false;
    }

    static void SaveToken(string rt) =>
        Json.WriteSecret(Paths.MsaToken, new JsonObject { ["refresh_token"] = rt, ["obtained"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() }.ToJsonString(new() { WriteIndented = true }) + "\n");

    /// <summary>Makes a saved sign-in file unusable: deleted, or else atomically replaced by an empty object. False if neither worked.</summary>
    static bool Retire(string path)
    {
        try { File.Delete(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (!File.Exists(path)) return true;
        try { Json.WriteSecret(path, "{}\n"); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    public Task SignOutAsync()
    {
        lock (TokenGate)
            foreach (var f in new[] { Paths.MsaToken, Paths.DeviceJson, ProblemPath }) try { File.Delete(f); } catch { }
        return Task.CompletedTask;
    }

    // ---- refresh ----
    const string SignInAgain = " Sign in to Xbox Live again in the launcher's Settings > Accounts.";
    // the token is kept, so Accounts still shows Xbox Live as signed in, with only a Sign out button
    const string SignOutAndIn = " Sign out of Xbox Live in the launcher's Settings > Accounts, then sign in again.";
    const string Unreachable = "Could not reach Microsoft's sign-in service. Check the internet connection and launch again.";
    static readonly HashSet<string> OAuthErrors = ["invalid_request", "invalid_client", "invalid_grant", "unauthorized_client", "unsupported_grant_type",
        "invalid_scope", "access_denied", "interaction_required", "login_required", "consent_required", "server_error", "temporarily_unavailable"];

    public async Task<XboxSession> RefreshAsync(CancellationToken ct)
    {
        string? rt = Json.Field(Paths.MsaToken, "refresh_token"), access = null, problem = null;
        var unanswered = false; // Microsoft could not be asked (network, outage): not a refusal
        // a refused sign-in deleted the token: keep saying why until the user signs in again
        if (string.IsNullOrEmpty(rt)) return new(false, null, null, null, Problem);
        try
        {
            var t = await PostForm(TokenUrl, new() { ["client_id"] = ClientId, ["scope"] = Scope, ["grant_type"] = "refresh_token", ["refresh_token"] = rt }, ct);
            if (Str(t["refresh_token"]) is { Length: > 0 } fresh) { rt = fresh; SaveToken(fresh); access = Str(t["access_token"]); }
            else
            {
                // only a known OAuth error code is repeated to the user; anything else in the response is not
                var error = Str(t["error"]) is { } s && OAuthErrors.Contains(s) ? s : null;
                Log("msa refresh rejected: " + (error ?? "unrecognized response"));
                if (error == "invalid_grant")
                {
                    // revoked or expired for good (password change, signed out everywhere, long inactivity): retrying can never work.
                    // Its cached session goes too and is never used now, so the next sign-in (maybe another account) cannot pick it up.
                    problem = "Microsoft no longer accepts the saved Xbox Live sign-in (it was revoked or has expired)." + SignInAgain;
                    lock (TokenGate)
                    {
                        // a sign-in made while this request ran replaced the token: it was not refused, so leave it
                        if (Json.Field(Paths.MsaToken, "refresh_token") != rt) return new(false, null, null, null, problem);
                        if (!(Retire(Paths.MsaToken) & Retire(Paths.DeviceJson)))
                        {
                            Log("could not remove the refused sign-in (token.json or device.json)");
                            problem += " The launcher could not remove the old sign-in from its data folder: check that folder's permissions.";
                        }
                        SetProblem(problem);
                    }
                    return new(false, null, null, null, problem);
                }
                else if (error is "server_error" or "temporarily_unavailable") { unanswered = true; problem = Unreachable; }
                else
                {
                    // refused: its cached session must not come back online on a later launch that cannot reach Microsoft
                    problem = $"Microsoft did not renew the Xbox Live sign-in ({error ?? "no reason given"}).{SignOutAndIn}";
                    lock (TokenGate)
                    {
                        // a sign-in made while this request ran replaced the token: this refusal is not about it, so leave its files
                        if (Json.Field(Paths.MsaToken, "refresh_token") != rt) return new(false, null, null, null, problem);
                        if (!Retire(Paths.DeviceJson))
                        {
                            Log("could not remove the refused session (device.json)");
                            problem += " The launcher could not remove the old sign-in from its data folder: check that folder's permissions.";
                        }
                        SetProblem(problem);
                    }
                    return new(false, null, rt, null, problem);
                }
            }
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            Log("msa refresh transport failure: " + e.GetType().Name);
            unanswered = true;
            problem = Unreachable;
        }

        var cached = Json.ReadObject(Paths.DeviceJson);
        if (access is null)
        {
            // a refusal and a new sign-in retire device.json, so a cache on disk belongs to this never-refused sign-in.
            // It stays usable while Microsoft cannot be asked: no answer, an answer that is not a JSON object, server_error or
            // temporarily_unavailable. Any other answer without a new token counts as a refusal.
            if (unanswered && IsComplete(cached, MinTtl)) { Log("msa unreachable, using the cached session"); return Session(cached, rt); }
            problem ??= "The Xbox Live sign-in could not be renewed." + SignOutAndIn;
            SetProblem(problem);
            return new(false, null, rt, null, problem);
        }
        if (IsComplete(cached, ReuseMargin)) return Session(cached, rt);
        try
        {
            var (built, why) = await BuildDeviceJson(access, cached, ct);
            if (built is not null) return Session(built, rt);
            problem = why;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            Log("xbl chain failed: " + e.GetType().Name + " " + e.Message);
            // Microsoft renewed the sign-in just before this, so the connection works
            problem = "Xbox Live's sign-in servers are not responding. Launch again in a few minutes.";
        }
        // never replace a good file with partial data; a still-valid (>=60 s) cache is usable
        if (IsComplete(cached, MinTtl)) return Session(cached, rt);
        problem ??= "The Xbox Live session could not be prepared." + SignOutAndIn;
        SetProblem(problem);
        return new(false, null, rt, null, problem);
    }

    /// <summary>An online session: whatever went wrong before is over.</summary>
    static XboxSession Session(JsonObject dev, string? rt)
    {
        SetProblem(null);
        return new(true, Paths.DeviceJson, rt, dev["xbl_gamertag"]?.GetValue<string>());
    }

    /// <summary>All required fields present and every expiry more than minTtl seconds away.</summary>
    static bool IsComplete(JsonObject o, int minTtl) => Missing(o, minTtl).Count == 0;

    /// <summary>Names of the required fields that are absent or expire within minTtl seconds (field names only, never values).</summary>
    static List<string> Missing(JsonObject o, int minTtl)
    {
        List<string> missing = [];
        foreach (var (tok, exp) in Required)
        {
            if (o[tok] is not JsonValue v || !v.TryGetValue<string>(out var s) || s.Length == 0) missing.Add(tok);
            else if (exp is not null && (ParseExpiry(o[exp]) is not { } at || at <= DateTimeOffset.UtcNow.AddSeconds(minTtl))) missing.Add(exp);
        }
        return missing;
    }

    /// <summary>
    /// What to tell the user when the chain ended incomplete. Xbox answers account problems with an XErr code; the known ones
    /// get their own advice. failures holds "host HTTP status [XErr n]" only.
    /// </summary>
    internal static string Explain(IReadOnlyList<string> failures, IReadOnlyList<string> missing)
    {
        static bool Has(IReadOnlyList<string> f, string code) => f.Any(x => x.EndsWith("XErr " + code, StringComparison.Ordinal));
        if (Has(failures, "2148916233")) return "This Microsoft account has no Xbox profile yet. Sign in once at https://www.xbox.com to create one, then launch again.";
        if (Has(failures, "2148916235")) return "Xbox Live is not available in this Microsoft account's country or region.";
        if (Has(failures, "2148916236") || Has(failures, "2148916237")) return "This Microsoft account must complete adult verification before it can use Xbox Live. Sign in at https://account.xbox.com to finish it.";
        if (Has(failures, "2148916238")) return "This is a child account: an adult has to add it to a Microsoft family at https://account.microsoft.com/family before it can sign in to Xbox Live here.";
        var detail = string.Join("; ", failures.Distinct().Take(4));
        return "Xbox Live refused part of the sign-in" + (detail.Length > 0 ? $" ({detail})" : "") +
            (missing.Count > 0 ? $", so these were missing: {string.Join(", ", missing.Take(6))}" : "") +
            ". Check that the computer's clock and time zone are correct." + SignOutAndIn;
    }

    // Xbox NotAfter has 7 fractional digits; .NET parses up to 7
    static DateTimeOffset? ParseExpiry(JsonNode? n) =>
        n is JsonValue v && v.TryGetValue<string>(out var s) && DateTimeOffset.TryParse(s, null, System.Globalization.DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    // ---- XBL chain ----
    static (ECDsa Key, string Id) DeviceIdentity()
    {
        var key = ECDsa.Create();
        try
        {
            key.ImportFromPem(File.ReadAllText(KeyPath));
            var id = File.ReadAllText(IdPath).Trim();
            if (id.Length > 0) return (key, id);
        }
        catch { }
        key.Dispose();
        key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var newId = "{" + Guid.NewGuid().ToString().ToUpperInvariant() + "}";
        Json.WriteSecret(KeyPath, key.ExportPkcs8PrivateKeyPem() + "\n");
        Json.WriteSecret(IdPath, newId);
        return (key, newId);
    }

    // header = base64(ver(4) | ts(8) | r||s); signed input has a 0 after every field
    static string SignHeader(ECDsa key, string path, byte[] body)
    {
        var ts = (ulong)((DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0 + 11644473600) * 1e7);
        var ver = new byte[] { 0, 0, 0, 1 };
        var tsb = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(tsb, ts);
        using var ms = new MemoryStream();
        foreach (var part in new[] { ver, tsb, "POST"u8.ToArray(), Encoding.UTF8.GetBytes(path), [], body })
        { ms.Write(part); ms.WriteByte(0); }
        var sig = key.SignData(ms.ToArray(), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return Convert.ToBase64String([.. ver, .. tsb, .. sig]);
    }

    static async Task<JsonObject?> Post(ECDsa key, string url, JsonObject body, List<string> failures, CancellationToken ct, HttpClient? http = null, TimeSpan? timeout = null)
    {
        var bytes = Encoding.UTF8.GetBytes(body.ToJsonString());
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(bytes) };
        req.Content.Headers.ContentType = new("application/json");
        req.Headers.TryAddWithoutValidation("User-Agent", "XAL Xbox Live Game (Windows; SDK; 1.0.0.0)");
        req.Headers.TryAddWithoutValidation("x-xbl-contract-version", "1");
        req.Headers.TryAddWithoutValidation("Signature", SignHeader(key, new Uri(url).AbsolutePath, bytes));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(15));
        using var res = await (http ?? Download.Http).SendAsync(req, cts.Token);
        var text = await res.Content.ReadAsStringAsync(cts.Token);
        if (!res.IsSuccessStatusCode)
        {
            // XErr only, never the body: 2148916233-35 no profile/region, 2148916236-38 age/family, clock skew breaks XSTS
            string? err = null;
            try { err = JsonNode.Parse(text)?["XErr"]?.ToString(); } catch { }
            if (err is not { Length: > 0 } || !err.All(char.IsAsciiDigit)) err = null; // only a numeric code reaches xbox.log or the user
            Log($"{new Uri(url).Host} HTTP {(int)res.StatusCode} XErr={err}");
            failures.Add($"{new Uri(url).Host} HTTP {(int)res.StatusCode}" + (err is null ? "" : " XErr " + err));
            return null;
        }
        return JsonNode.Parse(text)?.AsObject();
    }

    /// <summary>The cached device token (valid for two weeks) if it belongs to this device key and outlives a day's session.</summary>
    internal static (string? Token, string? Expiry) ReusableDeviceToken(JsonObject cached, string deviceId, string keyBlob) =>
        Str(cached["device_id"]) == deviceId && Str(cached["ecc_private_blob_b64"]) == keyBlob
        && Str(cached["device_token"]) is { Length: > 0 } token
        && ParseExpiry(cached["device_token_expiry"]) is { } expiry && expiry > DateTimeOffset.UtcNow.AddDays(1)
            ? (token, Str(cached["device_token_expiry"])) : (null, null);

    sealed class RefusedException(string failure) : Exception(failure);

    /// <summary>Null (with the refusal in failures) if every server refused the request; throws if any of them could not answer.</summary>
    static async Task<JsonObject?> RequestDeviceToken(ECDsa key, JsonObject body, List<string> failures, CancellationToken ct)
    {
        try
        {
            return await DeviceAuth.RequestAsync(async (http, token) =>
            {
                List<string> refused = [];
                return await Post(key, "https://device.auth.xboxlive.com/device/authenticate", body, refused, token, http, DeviceAuth.AttemptTimeout)
                    ?? throw new RefusedException(refused.FirstOrDefault() ?? "device.auth.xboxlive.com sent no token");
            }, ct);
        }
        catch (AggregateException e) when (e.InnerExceptions.All(x => x is RefusedException && x.Message.Contains(" HTTP 4")))
        {
            failures.AddRange(e.InnerExceptions.Select(x => x.Message).Distinct());
            return null;
        }
    }

    static async Task<(JsonObject? Built, string? Problem)> BuildDeviceJson(string access, JsonObject cached, CancellationToken ct)
    {
        List<string> failures = [];
        Directory.CreateDirectory(Paths.PreauthDir);
        var (key, deviceId) = DeviceIdentity();
        using var _ = key;
        var p = key.ExportParameters(true);
        static string B64(byte[] b) => Convert.ToBase64String(b);
        JsonObject Proof() => new() { ["alg"] = "ES256", ["crv"] = "P-256", ["kty"] = "EC", ["use"] = "sig", ["x"] = B64(p.Q.X!), ["y"] = B64(p.Q.Y!) };

        // BCRYPT_ECCPRIVATE_BLOB: magic 'ECS2' LE | 32 LE | X | Y | d (big-endian)
        var blob = B64([0x45, 0x43, 0x53, 0x32, 32, 0, 0, 0, .. p.Q.X!, .. p.Q.Y!, .. p.D!]);

        var (deviceToken, deviceExpiry) = ReusableDeviceToken(cached, deviceId, blob);
        if (deviceToken is null)
        {
            var dev = await RequestDeviceToken(key, new()
            {
                ["RelyingParty"] = "http://auth.xboxlive.com", ["TokenType"] = "JWT",
                ["Properties"] = new JsonObject { ["AuthMethod"] = "ProofOfPossession", ["Id"] = deviceId, ["DeviceType"] = "Win32", ["Version"] = "10.0.22631", ["ProofKey"] = Proof() },
            }, failures, ct);
            (deviceToken, deviceExpiry) = (Str(dev?["Token"]), Str(dev?["NotAfter"]));
        }
        if (deviceToken is null) return (null, Explain(failures, ["device_token"]));

        var user = await Post(key, "https://user.auth.xboxlive.com/user/authenticate", new()
        {
            ["RelyingParty"] = "http://auth.xboxlive.com", ["TokenType"] = "JWT",
            ["Properties"] = new JsonObject { ["AuthMethod"] = "RPS", ["SiteName"] = "user.auth.xboxlive.com", ["RpsTicket"] = "t=" + access },
        }, failures, ct);
        var userToken = user?["Token"]?.GetValue<string>();
        if (userToken is null) return (null, Explain(failures, ["user_token"]));

        Task<JsonObject?> Xsts(string rp, bool deviceBound, List<string> sink)
        {
            var props = new JsonObject { ["SandboxId"] = "RETAIL", ["UserTokens"] = new JsonArray(userToken) };
            if (deviceBound) { props["DeviceToken"] = deviceToken; props["ProofKey"] = Proof(); }
            return Post(key, "https://xsts.auth.xboxlive.com/xsts/authorize", new() { ["RelyingParty"] = rp, ["TokenType"] = "JWT", ["Properties"] = props }, sink, ct);
        }

        // SISU first (only it returns modern gamertag claims), then device-bound XSTS, then plain XSTS (#149: some accounts get 403 from SISU)
        // a refusal that a fallback recovered from says nothing about the account: only a failed authorization reports its attempts
        async Task<JsonObject?> Authorize(string rp, bool optional = false)
        {
            List<string> tried = [];
            var sisu = await Post(key, "https://sisu.xboxlive.com/authorize", new()
            {
                ["AccessToken"] = "t=" + access, ["AppId"] = ClientId, ["deviceToken"] = deviceToken, ["Sandbox"] = "RETAIL",
                ["UseModernGamertag"] = true, ["SiteName"] = "user.auth.xboxlive.com", ["RelyingParty"] = rp,
                ["OfferTermsAcceptance"] = true, ["AcceptOffers"] = true, ["ProofKey"] = Proof(),
            }, tried, ct);
            if (sisu?["AuthorizationToken"] is JsonObject a && a["Token"] is not null) return a;
            foreach (var bound in new[] { true, false })
                if (await Xsts(rp, bound, tried) is { } x && x["Token"] is not null) return x;
            if (!optional) failures.AddRange(tried);
            return null;
        }

        static string? Uhs(JsonObject? o) => o?["DisplayClaims"]?["xui"]?[0]?["uhs"]?.GetValue<string>();
        static string? Exp(JsonObject? o) => o?["NotAfter"]?.GetValue<string>();
        static string? Tok(JsonObject? o) => o?["Token"]?.GetValue<string>();

        var ach = await Xsts("http://xboxlive.com", false, []); // optional: its refusal is not a sign-in failure
        var xbl = await Authorize("http://xboxlive.com");
        var claims = xbl?["DisplayClaims"]?["xui"]?[0]?.AsObject();
        const string pfRp = "https://b980a380.minecraft.playfabapi.com/", mpRp = "https://multiplayer.minecraft.net/", realmsRp = "https://pocket.realms.minecraft.net/", licRp = "http://licensing.xboxlive.com";
        var pf = await Authorize(pfRp);
        var mp = await Authorize(mpRp);
        var realms = await Authorize(realmsRp);
        var lic = await Authorize(licRp, optional: true); // not required: its refusal is not why a sign-in failed

        string? Claim(string n) => claims?[n]?.GetValue<string>();
        var o = new JsonObject
        {
            ["_account_epoch"] = File.Exists(EpochPath) ? File.ReadAllText(EpochPath).Trim() : "legacy",
            ["device_id"] = deviceId,
            ["ecc_private_blob_b64"] = blob,
            ["device_token"] = deviceToken,
            ["device_token_expiry"] = deviceExpiry,
            ["user_token"] = userToken,
            ["user_token_expiry"] = Exp(user),
            ["xbl_token"] = Tok(xbl),
            ["xbl_token_expiry"] = Exp(xbl),
            ["xbl_xuid"] = Claim("xid"),
            ["xbl_gamertag"] = Claim("gtg"),
            ["xbl_age_group"] = Claim("agg"),
            ["xbl_uhs"] = Claim("uhs"),
            ["sisu_rp"] = Tok(pf) is null ? null : pfRp, ["sisu_token"] = Tok(pf), ["sisu_uhs"] = Uhs(pf), ["sisu_expiry"] = Exp(pf),
            ["mp_rp"] = Tok(mp) is null ? null : mpRp, ["mp_token"] = Tok(mp), ["mp_uhs"] = Uhs(mp), ["mp_expiry"] = Exp(mp),
            ["realms_rp"] = Tok(realms) is null ? null : realmsRp, ["realms_token"] = Tok(realms), ["realms_uhs"] = Uhs(realms), ["realms_expiry"] = Exp(realms),
            ["lic_rp"] = Tok(lic) is null ? null : licRp, ["lic_token"] = Tok(lic), ["lic_uhs"] = Uhs(lic), ["lic_expiry"] = Exp(lic),
            ["obtained"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
        // optional achievements block: all three or none, expiry must be live
        if (Tok(ach) is { } at && Uhs(ach) is { } au && ParseExpiry(ach!["NotAfter"]) is { } ae && ae > DateTimeOffset.UtcNow.AddSeconds(MinTtl))
        { o["achievements_token"] = at; o["achievements_uhs"] = au; o["achievements_expiry"] = Exp(ach); }
        foreach (var (c, f) in new[] { ("mgt", "xbl_modern_gamertag"), ("mgs", "xbl_modern_gamertag_suffix"), ("umg", "xbl_unique_modern_gamertag") })
            if (Claim(c) is { } val) o[f] = val;
        if (claims?["prv"] is { } prv) o["xbl_privileges"] = Privileges(prv);

        // winegdk cannot parse ISO; give it decimal epoch seconds
        foreach (var f in EpochFields)
            if (ParseExpiry(o[f + "_expiry"]) is { } d) o[f + "_expiry_epoch"] = d.ToUnixTimeSeconds().ToString();

        if (Missing(o, MinTtl) is { Count: > 0 } missing)
        {
            Log("xbl chain incomplete (" + string.Join(", ", missing) + "); keeping existing device.json");
            return (null, Explain(failures, missing));
        }
        Json.WriteSecret(Paths.DeviceJson, o.ToJsonString(new() { WriteIndented = true }));
        return (o, null);
    }

    // space-separated sorted unique uint list (accepts string or array claim)
    static string Privileges(JsonNode raw)
    {
        var parts = raw is JsonArray arr ? arr.Select(x => x?.ToString() ?? "") : raw.ToString().Split([' ', ',', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', parts.Select(s => uint.TryParse(s, out var u) ? (uint?)u : null).Where(u => u.HasValue).Select(u => u!.Value).Distinct().Order());
    }

    static void Log(string msg)
    {
        try { Directory.CreateDirectory(Paths.Logs); File.AppendAllText(Path.Combine(Paths.Logs, "xbox.log"), $"{DateTime.Now:s} {msg}\n"); } catch { }
    }
}
