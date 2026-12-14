using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace Yanki.Push.Relay;

/// <summary>
/// How the relay reaches the network (T15 c): name resolution, the address judgement, the connect and the push
/// service's certificate. The product registers this class as it is; a test registers a subclass first (the
/// registration is a <c>TryAdd</c>) to point a name at a loopback stand-in of a push service.
/// </summary>
/// <remarks>
/// The gate resolves a name once per new connection, judges every address the answer holds with
/// <see cref="IsPermitted"/>, and connects only to those addresses: a name is never resolved twice for one
/// connection, so an answer that changes between the check and the connect (DNS rebinding) cannot reach inward.
/// </remarks>
public class PushRelayEgress
{
    /// <summary>Resolves <paramref name="host"/> with the machine's resolver (the relay's own, in the DMZ).</summary>
    /// <param name="host">A host name the allow-list matched.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The addresses, possibly empty.</returns>
    public virtual Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) =>
        Dns.GetHostAddressesAsync(host, cancellationToken);

    /// <summary>True when the relay may connect to <paramref name="address"/>: a public unicast address (<see cref="RelayAddressRanges"/>).</summary>
    /// <param name="address">One resolved address.</param>
    public virtual bool IsPermitted(IPAddress address) => RelayAddressRanges.IsPublic(address);

    /// <summary>Opens a TCP connection to <paramref name="address"/> on <paramref name="port"/> (always 443).</summary>
    /// <param name="address">A permitted address.</param>
    /// <param name="port">The port (443).</param>
    /// <param name="cancellationToken">Cancels the connect.</param>
    /// <returns>The connection's stream; TLS is added by the caller.</returns>
    public virtual async ValueTask<Stream> ConnectAsync(IPAddress address, int port, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(address);
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Judges the push service's certificate: the machine's trust store and the request's host name, nothing excused (the
    /// platform's own verdict).
    /// </summary>
    /// <param name="certificate">The certificate the service presented.</param>
    /// <param name="chain">The chain the platform built.</param>
    /// <param name="errors">The platform's verdict.</param>
    /// <returns>True when the connection may carry the request.</returns>
    public virtual bool ValidateServerCertificate(X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors) =>
        errors == SslPolicyErrors.None;
}
