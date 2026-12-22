using System;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Flarial.Runtime.Services;

/// <summary>
/// Abandons a connection that is not established (TCP and TLS) in time and tries again on the host's next address. Nothing has been sent at
/// that point, so this is safe for any method. HttpClient alone waits its full 100 s timeout on a handshake that never gets an answer.
/// </summary>
sealed class ReconnectingHandler : DelegatingHandler
{
    const int Attempts = 5;
    static readonly TimeSpan s_connectTimeout = TimeSpan.FromSeconds(4);

    int _next = -1;

    internal ReconnectingHandler(SocketsHttpHandler handler, TimeSpan? connectTimeout = null) : base(handler)
    {
        handler.ConnectTimeout = connectTimeout ?? s_connectTimeout;
        handler.ConnectCallback = ConnectAsync;
    }

    async ValueTask<System.IO.Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, token);
        var first = (uint)Interlocked.Increment(ref _next);

        for (var index = 0; ; index++)
        {
            var address = addresses[(int)((first + index) % addresses.Length)];
            Socket socket = new(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(address, context.DnsEndPoint.Port, token);
                return new NetworkStream(socket, true);
            }
            catch (SocketException) when (index < addresses.Length - 1) { socket.Dispose(); }
            catch { socket.Dispose(); throw; }
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        for (var attempt = 1; ; attempt++)
        {
            // SocketsHttpHandler reports an expired ConnectTimeout as a cancellation caused by a TimeoutException.
            try { return await base.SendAsync(request, token); }
            catch (OperationCanceledException exception) when (attempt < Attempts && !token.IsCancellationRequested && exception.InnerException is TimeoutException) { }
        }
    }
}
