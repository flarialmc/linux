using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Flarial.Runtime.Linux;

/// <summary>Resumable HTTP download with optional pinned SHA-256.</summary>
static class Download
{
    public static readonly HttpClient Http = Create();

    static HttpClient Create()
    {
        var c = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(30), AutomaticDecompression = DecompressionMethods.None });
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Flarial-Linux/1.0");
        return c;
    }

    public static async Task<string> Sha256Async(string path, CancellationToken ct = default)
    {
        await using var s = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(s, ct));
    }

    /// <summary>Synchronous hash for property getters that may run on the UI thread (blocking on <see cref="Sha256Async"/> there deadlocks).</summary>
    public static string Sha256(string path)
    {
        using var s = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(s));
    }

    /// <summary>Downloads to <paramref name="dest"/> (via .part, resuming). progress(done,total).</summary>
    public static async Task FileAsync(string url, string dest, string? sha256, Action<long, long>? progress = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (Paths.HasData(dest) && (sha256 is null || await Sha256Async(dest, ct) == sha256)) { var n = new FileInfo(dest).Length; progress?.Invoke(n, n); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        var part = dest + ".part";

        var segments = 0;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                long have = sha256 is not null && File.Exists(part) ? new FileInfo(part).Length : 0;
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (have > 0) req.Headers.Range = new(have, null);
                using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);

                if (res.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && have > 0 && attempt < 4) { File.Delete(part); continue; }
                res.EnsureSuccessStatusCode();
                var total = res.Content.Headers.ContentLength ?? 0;
                var end = total;
                if (res.StatusCode != HttpStatusCode.PartialContent) have = 0;
                else
                {
                    if (res.Content.Headers.ContentRange is not { Unit: "bytes", To: long to, Length: long length } range ||
                        range.From != have || to < have || to >= length || sha256 is null)
                    {
                        File.Delete(part);
                        if (have > 0 && attempt < 4) continue;
                        throw new InvalidDataException("The server returned an unexpected download range.");
                    }
                    total = length;
                    end = to + 1;
                }

                await using (var src = await res.Content.ReadAsStreamAsync(ct))
                await using (var dst = new FileStream(part, have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write))
                {
                    var buf = new byte[1 << 17]; int r; long done = have, lastReport = 0;
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    while (true)
                    {
                        idle.CancelAfter(TimeSpan.FromSeconds(60));
                        try { r = await src.ReadAsync(buf, idle.Token); }
                        catch (IOException e) { throw new HttpRequestException("The download was interrupted.", e); }
                        if (r == 0) break;
                        await dst.WriteAsync(buf.AsMemory(0, r), ct); done += r;
                        if (done - lastReport >= 1 << 20 || done == total) { lastReport = done; progress?.Invoke(done, total); }
                    }
                    if (done == 0 || end > 0 && done != end) throw new HttpRequestException("The download ended at an unexpected offset.");
                }
                if (end < total)
                {
                    if (++segments > 4096) throw new InvalidDataException("Too many partial download responses.");
                    attempt--;
                    continue;
                }

                if (sha256 is not null && await Sha256Async(part, ct) != sha256)
                {
                    File.Delete(part);
                    if (have > 0 && attempt < 4) continue;
                    throw new InvalidDataException($"SHA-256 mismatch for {Path.GetFileName(dest)}");
                }
                ct.ThrowIfCancellationRequested();
                File.Move(part, dest, true);
                return;
            }
            catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
            {
                if (attempt >= 4) throw new IOException($"The download from {new Uri(url).Host} timed out.", e);
                await Task.Delay(2000 * (attempt + 1), ct);
            }
            catch (HttpRequestException e) when (attempt < 4 && (e.StatusCode is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)e.StatusCode >= 500))
            {
                await Task.Delay(2000 * (attempt + 1), ct);
            }
        }
    }
}
