using System.Net;
using System.Net.Sockets;

namespace Yanki.Push.Relay;

/// <summary>
/// The addresses the relay never connects to (T15 c): a push service lives on the public internet, so an allowed name
/// that resolves to anything else is a name that points inward (a planted DNS record, a split-horizon zone, a rebinding
/// answer) and is refused before a socket is opened. Pure; no I/O.
/// </summary>
/// <remarks>
/// <para>Refused IPv4 ranges: <c>0.0.0.0/8</c> (this network), <c>10.0.0.0/8</c>, <c>172.16.0.0/12</c>,
/// <c>192.168.0.0/16</c> (RFC 1918), <c>100.64.0.0/10</c> (shared address space, RFC 6598), <c>127.0.0.0/8</c>
/// (loopback), <c>169.254.0.0/16</c> (link-local), <c>192.0.0.0/24</c> (IETF protocol assignments),
/// <c>192.0.2.0/24</c>, <c>198.51.100.0/24</c>, <c>203.0.113.0/24</c> (documentation), <c>198.18.0.0/15</c>
/// (benchmarking), <c>224.0.0.0/4</c> (multicast), <c>240.0.0.0/4</c> (reserved, the broadcast address included).</para>
/// <para>Refused IPv6 ranges: <c>::/128</c>, <c>::1/128</c>, <c>fc00::/7</c> (unique local), <c>fe80::/10</c>
/// (link-local), <c>fec0::/10</c> (old site-local), <c>ff00::/8</c> (multicast), <c>2001:db8::/32</c> (documentation),
/// <c>100::/64</c> (discard). An address that carries an IPv4 address (<c>::ffff:0:0/96</c> mapped,
/// <c>::/96</c> compatible, <c>64:ff9b::/96</c> NAT64, <c>2002::/16</c> 6to4) is judged by the IPv4 address it
/// carries.</para>
/// </remarks>
public static class RelayAddressRanges
{
    /// <summary>True when <paramref name="address"/> is a public unicast address the relay may connect to.</summary>
    /// <param name="address">A resolved address.</param>
    public static bool IsPublic(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);

        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork => IsPublicV4(address.GetAddressBytes()),
            AddressFamily.InterNetworkV6 => IsPublicV6(address.GetAddressBytes()),
            _ => false,
        };
    }

    private static bool IsPublicV4(ReadOnlySpan<byte> b) =>
        !(b[0] == 0
          || b[0] == 10
          || b[0] == 127
          || (b[0] == 100 && (b[1] & 0xC0) == 64)
          || (b[0] == 169 && b[1] == 254)
          || (b[0] == 172 && (b[1] & 0xF0) == 16)
          || (b[0] == 192 && b[1] == 168)
          || (b[0] == 192 && b[1] == 0 && b[2] == 0)
          || (b[0] == 192 && b[1] == 0 && b[2] == 2)
          || (b[0] == 198 && (b[1] & 0xFE) == 18)
          || (b[0] == 198 && b[1] == 51 && b[2] == 100)
          || (b[0] == 203 && b[1] == 0 && b[2] == 113)
          || b[0] >= 224);

    private static bool IsPublicV6(ReadOnlySpan<byte> b)
    {
        bool zeroTo80 = b[..10].IndexOfAnyExcept((byte)0) < 0;

        // ::ffff:a.b.c.d (mapped) and ::a.b.c.d (compatible, deprecated; :: and ::1 are judged by their IPv4 reading
        // 0.0.0.0 and 0.0.0.1, both refused).
        if (zeroTo80 && ((b[10] == 0xFF && b[11] == 0xFF) || (b[10] == 0 && b[11] == 0)))
        {
            return IsPublicV4(b[12..]);
        }

        // 64:ff9b::a.b.c.d (NAT64, RFC 6052).
        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B && b[4..12].IndexOfAnyExcept((byte)0) < 0)
        {
            return IsPublicV4(b[12..]);
        }

        // 2002:a.b.c.d::/48 (6to4).
        if (b[0] == 0x20 && b[1] == 0x02)
        {
            return IsPublicV4(b[2..6]);
        }

        return !((b[0] & 0xFE) == 0xFC                                   // fc00::/7
                 || (b[0] == 0xFE && (b[1] & 0xC0) == 0x80)              // fe80::/10
                 || (b[0] == 0xFE && (b[1] & 0xC0) == 0xC0)              // fec0::/10
                 || b[0] == 0xFF                                         // ff00::/8
                 || (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8) // 2001:db8::/32
                 || (b[0] == 0x01 && b[1] == 0x00 && b[2..8].IndexOfAnyExcept((byte)0) < 0)); // 100::/64
    }
}
