using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Flarial.Runtime.Linux.Xbox;

/// <summary>Reaches device.auth.xboxlive.com through whichever of its servers answers.</summary>
static class DeviceAuth
{
    // Published A records of device.auth.xboxlive.com. DNS returns only one at a time and keeps returning servers that hang.
    // TLS still verifies the certificate against the real host name.
    static readonly HttpClient[] Servers =
        [.. new[] { "20.201.192.98", "20.201.200.92", "40.90.8.153", "40.90.8.158" }.Select(ip => Pinned(IPAddress.Parse(ip)))];
    const int Rounds = 2;
    static readonly TimeSpan Stagger = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(8);

    static HttpClient Pinned(IPAddress address) => new(new SocketsHttpHandler
    {
        UseProxy = false,
        ConnectCallback = async (context, ct) =>
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try { await socket.ConnectAsync(address, context.DnsEndPoint.Port, ct); return new NetworkStream(socket, true); }
            catch { socket.Dispose(); throw; }
        },
    });

    /// <summary>Asks the server DNS chose, then the others. Throws AggregateException if none answers.</summary>
    public static Task<T> RequestAsync<T>(Func<HttpClient, CancellationToken, Task<T>> request, CancellationToken ct)
    {
        // shuffled so that every player does not move to the same server at once
        var servers = Servers.ToArray();
        Random.Shared.Shuffle(servers);
        var order = Enumerable.Repeat(servers, Rounds).SelectMany(s => s).Prepend(Download.Http);
        return FirstSuccessAsync([.. order.Select(http => (Func<CancellationToken, Task<T>>)(token => request(http, token)))], Stagger, ct);
    }

    /// <summary>Starts another attempt each time the stagger passes without a success, and returns the first success.</summary>
    internal static async Task<T> FirstSuccessAsync<T>(IReadOnlyList<Func<CancellationToken, Task<T>>> attempts, TimeSpan stagger, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        List<Task<T>> running = [];
        List<Exception> failures = [];
        var started = 0;
        var next = Task.CompletedTask;
        try
        {
            while (failures.Count < attempts.Count)
            {
                if (started < attempts.Count && next.IsCompleted)
                {
                    running.Add(attempts[started++](stop.Token));
                    next = Task.Delay(stagger, stop.Token);
                }
                var finished = await Task.WhenAny(started < attempts.Count ? running.Append(next) : running);
                ct.ThrowIfCancellationRequested();
                if (finished is not Task<T> attempt || !running.Remove(attempt)) continue;
                try { return await attempt; }
                catch (Exception e) { failures.Add(e); }
            }
            throw new AggregateException(failures);
        }
        finally
        {
            stop.Cancel();
            foreach (var loser in running) _ = loser.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
    }
}
