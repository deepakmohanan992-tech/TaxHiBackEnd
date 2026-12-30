using System.Net;
using System.Net.Sockets;

namespace TaxHi.Infrastructure.Helpers;

/// <summary>
/// Connects to a host's IPv4 addresses before its IPv6 ones. .NET tries addresses one after another in the order DNS gives
/// them, so where IPv6 is broken every call waited out the HTTP timeout and IPv4 was never reached.
/// </summary>
internal static class Ipv4FirstConnector
{
    /// <summary>One address may take this long before the next is tried.</summary>
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(3);

    public static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var addresses = Order(await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken));
        Exception? failure = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attempt.CancelAfter(AttemptTimeout);
            try
            {
                await socket.ConnectAsync(address, context.DnsEndPoint.Port, attempt.Token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                socket.Dispose();
                failure = ex;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw new HttpRequestException($"Could not connect to {context.DnsEndPoint.Host}.", failure);
    }

    internal static IPAddress[] Order(IEnumerable<IPAddress> addresses) =>
        [.. addresses.OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)];
}
