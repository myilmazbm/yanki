using System.Net;
using System.Net.WebSockets;
using System.Text;
using Yanki.Core.Media;

namespace Yanki.Media.LiveKit;

/// <summary>
/// <c>yanki doctor</c>: reads a media node's LiveKit version. LiveKit 1.14.0 says its version only in the answer to a
/// join (<c>JoinResponse.server_info.version</c>, and the older <c>server_version</c>), so the probe joins the doctor's
/// own probe room as a hidden participant that may neither publish nor subscribe, reads the first signalling message
/// (protobuf, <c>SignalResponse.join</c>) and leaves at once. The token travels in the address's query, as the
/// client library's does; nothing here logs it.
/// </summary>
public static class LiveKitVersionProbe
{
    /// <summary>The LiveKit release the installation scripts pin (<c>deploy/livekit/Get-LiveKit.ps1</c>) and M5 was built against.</summary>
    public const string PinnedVersion = "1.14.0";

    private const int MaxMessageBytes = 256 * 1024;

    /// <summary>The version the node reports, or null when it could not be read.</summary>
    /// <param name="nodeAddress">The node's configured address.</param>
    /// <param name="key">The node's key.</param>
    /// <param name="roomName">An existing room to join (the doctor's probe room).</param>
    /// <param name="invoker">The HTTP stack (<see cref="LiveKitTransport.Invoker"/>).</param>
    /// <param name="now">The current time.</param>
    /// <param name="timeout">The time the whole probe may take.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public static async Task<string?> ReadAsync(
        Uri nodeAddress, MediaNodeKey key, string roomName, HttpMessageInvoker invoker, DateTimeOffset now, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(nodeAddress);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(invoker);

        string identity = "yanki-doctor";
        string token = LiveKitTokens.Probe(key, roomName, identity, now);
        var builder = new UriBuilder(nodeAddress)
        {
            Scheme = nodeAddress.Scheme == Uri.UriSchemeHttps ? Uri.UriSchemeWss : Uri.UriSchemeWs,
            Path = nodeAddress.AbsolutePath.TrimEnd('/') + "/rtc",
            Query = "access_token=" + Uri.EscapeDataString(token) + "&auto_subscribe=0&protocol=16",
        };

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        using var socket = new ClientWebSocket();
        socket.Options.HttpVersion = HttpVersion.Version11;
        try
        {
            await socket.ConnectAsync(builder.Uri, invoker, limit.Token).ConfigureAwait(false);
            byte[] buffer = new byte[MaxMessageBytes];
            int length = 0;
            while (true)
            {
                ValueWebSocketReceiveResult result = await socket.ReceiveAsync(buffer.AsMemory(length), limit.Token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                length += result.Count;
                if (result.EndOfMessage || length == buffer.Length)
                {
                    break;
                }
            }

            try
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, limit.Token).ConfigureAwait(false);
            }
            catch (WebSocketException)
            {
                // Leaving is best effort; the room is deleted after the probe.
            }

            return VersionOf(buffer.AsSpan(0, length));
        }
        catch (Exception ex) when (ex is WebSocketException or HttpRequestException or IOException or InvalidOperationException or NotSupportedException
                                       || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return null;
        }
    }

    /// <summary>The version in a <c>SignalResponse</c> carrying a join, or null.</summary>
    internal static string? VersionOf(ReadOnlySpan<byte> signalResponse)
    {
        // SignalResponse.join = 1 (JoinResponse); JoinResponse.server_version = 4, server_info = 12 (ServerInfo.version = 2).
        if (!TryField(signalResponse, 1, out ReadOnlySpan<byte> join))
        {
            return null;
        }

        if (TryField(join, 12, out ReadOnlySpan<byte> info) && TryField(info, 2, out ReadOnlySpan<byte> version) && version.Length > 0)
        {
            return Printable(version);
        }

        return TryField(join, 4, out ReadOnlySpan<byte> legacy) && legacy.Length > 0 ? Printable(legacy) : null;
    }

    private static string? Printable(ReadOnlySpan<byte> text)
    {
        if (text.Length > 64)
        {
            return null;
        }

        foreach (byte b in text)
        {
            if (b is < 0x21 or > 0x7E)
            {
                return null;
            }
        }

        return Encoding.ASCII.GetString(text);
    }

    /// <summary>The first length-delimited field <paramref name="number"/> of a protobuf message.</summary>
    private static bool TryField(ReadOnlySpan<byte> message, int number, out ReadOnlySpan<byte> value)
    {
        value = default;
        int position = 0;
        while (position < message.Length)
        {
            if (!TryVarint(message, ref position, out ulong tag))
            {
                return false;
            }

            int field = (int)(tag >> 3);
            int wire = (int)(tag & 7);
            switch (wire)
            {
                case 0:
                    if (!TryVarint(message, ref position, out _))
                    {
                        return false;
                    }

                    break;
                case 1:
                    position += 8;
                    break;
                case 2:
                    if (!TryVarint(message, ref position, out ulong length) || length > (ulong)(message.Length - position))
                    {
                        return false;
                    }

                    if (field == number)
                    {
                        value = message.Slice(position, (int)length);
                        return true;
                    }

                    position += (int)length;
                    break;
                case 5:
                    position += 4;
                    break;
                default:
                    return false;
            }
        }

        return false;
    }

    private static bool TryVarint(ReadOnlySpan<byte> message, ref int position, out ulong value)
    {
        value = 0;
        for (int shift = 0; shift < 64 && position < message.Length; shift += 7)
        {
            byte b = message[position++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return true;
            }
        }

        return false;
    }
}
