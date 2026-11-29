using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Yanki.Core.Ids;
using Yanki.Protocol.V1;

namespace Yanki.LoadTools.Tests;

/// <summary>
/// The smallest server the load generator can run against: one channel with every user, gapless seqs, an Ack
/// and one shared <c>MessageAppended</c> per send, <c>/sync</c> and an empty history page. Frames are parsed and
/// written with the protobuf JSON codec of <c>Yanki.Protocol</c>, so a drift between the generator's hand-written
/// codec and the wire contract fails here. Plain sockets: no URL reservation or administrator right is needed.
/// </summary>
internal sealed class FakeChatServer : IAsyncDisposable
{
    private static readonly JsonParser Parser = new(JsonParser.Settings.Default.WithIgnoreUnknownFields(true));

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly Dictionary<string, Guid> _users;
    private readonly ConcurrentDictionary<WebSocket, SemaphoreSlim> _sockets = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _order = new(1, 1);
    private readonly Task _accept;
    private long _lastSeq;

    public FakeChatServer(IReadOnlyDictionary<string, Guid> users, string channelTitle)
    {
        _users = new Dictionary<string, Guid>(users, StringComparer.Ordinal);
        ChannelTitle = channelTitle;
        _listener.Start();
        _accept = AcceptAsync();
    }

    public Guid Channel { get; } = Guid.NewGuid();

    public string ChannelTitle { get; }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Every stored message: (seq, id).</summary>
    public ConcurrentDictionary<long, Guid> Messages { get; } = new();

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(_stop.Token);
                _ = ServeAsync(client);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // Stopped.
        }
    }

    [SuppressMessage("Security", "CA5350:Do not use weak cryptographic algorithms",
        Justification = "RFC 6455 defines Sec-WebSocket-Accept with SHA-1; it is not a security use.")]
    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            NetworkStream stream = client.GetStream();
            try
            {
                while (true)
                {
                    Dictionary<string, string>? request = await ReadHeadAsync(stream);
                    if (request is null)
                    {
                        return;
                    }

                    if (request.TryGetValue("upgrade", out string? upgrade) && upgrade.Equals("websocket", StringComparison.OrdinalIgnoreCase))
                    {
                        string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(request["sec-websocket-key"] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(
                            $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"));
                        using WebSocket socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.Zero });
                        await WebSocketAsync(socket);
                        return;
                    }

                    await HttpAsync(stream, request);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or WebSocketException or ObjectDisposedException or OperationCanceledException)
            {
                // Client went away.
            }
        }
    }

    private async Task HttpAsync(NetworkStream stream, Dictionary<string, string> request)
    {
        string path = request[":path"];
        string token = request.TryGetValue("authorization", out string? authorization) ? authorization["Bearer ".Length..] : string.Empty;
        string body;
        int status = 200;
        if (!_users.ContainsKey(token))
        {
            status = 401;
            body = "{\"title\":\"Unauthenticated\",\"status\":401,\"code\":\"unauthenticated\"}";
        }
        else if (path.StartsWith("/api/v1/sync", StringComparison.Ordinal))
        {
            long last = Interlocked.Read(ref _lastSeq);
            body = string.Create(
                CultureInfo.InvariantCulture,
                $"{{\"conversations\":[{{\"id\":\"{Channel:D}\",\"type\":\"channel\",\"title\":\"{ChannelTitle}\",\"lastSeq\":\"{last}\",\"lastRev\":\"0\",\"lastReadSeq\":\"{last}\",\"visibleFromSeq\":\"1\",\"membersRev\":\"1\",\"role\":\"member\"}}],\"serverTime\":\"2026-11-29T00:00:00Z\"}}");
        }
        else
        {
            long last = Interlocked.Read(ref _lastSeq);
            body = string.Create(CultureInfo.InvariantCulture, $"{{\"messages\":[],\"rangeFrom\":\"{last + 1}\",\"rangeTo\":\"{last}\",\"hasMore\":false}}");
        }

        byte[] bytes = Encoding.UTF8.GetBytes(body);
        string reason = status == 200 ? "OK" : "Unauthorized";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {reason}\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\n\r\n"));
        await stream.WriteAsync(bytes);
    }

    private async Task WebSocketAsync(WebSocket socket)
    {
        var gate = new SemaphoreSlim(1, 1);
        Guid user = Guid.Empty;
        byte[] buffer = new byte[64 * 1024];
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                int total = 0;
                ValueWebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer.AsMemory(total), _stop.Token);
                    total += result.Count;
                }
                while (!result.EndOfMessage && result.MessageType != WebSocketMessageType.Close);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "peer closed", CancellationToken.None);
                    return;
                }

                ClientFrame frame = Parser.Parse<ClientFrame>(Encoding.UTF8.GetString(buffer, 0, total));
                switch (frame.BodyCase)
                {
                    case ClientFrame.BodyOneofCase.Hello:
                        user = _users.TryGetValue(frame.Hello.Token, out Guid known) ? known : Guid.Empty;
                        var reply = user == Guid.Empty
                            ? new ServerFrame { Error = new Error { Rid = frame.Rid, Code = ErrorCode.Unauthenticated, Message = "no" } }
                            : new ServerFrame { Id = UuidV7.Shared.Next().ToString("D"), Welcome = new Welcome { SessionId = Guid.NewGuid().ToString("D"), UserId = user.ToString("D"), HeartbeatIntervalMs = 25_000 } };
                        await SendAsync(socket, gate, Encode(reply));
                        if (user != Guid.Empty)
                        {
                            _sockets[socket] = gate;
                        }

                        break;

                    case ClientFrame.BodyOneofCase.SendMessage:
                        await AppendAsync(socket, gate, frame, user);
                        break;

                    case ClientFrame.BodyOneofCase.Ping:
                        await SendAsync(socket, gate, Encode(new ServerFrame { Pong = new Pong { Ts = frame.Ping.Ts } }));
                        break;

                    case ClientFrame.BodyOneofCase.Bye:
                        _sockets.TryRemove(socket, out _);
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                        return;

                    default:
                        break;
                }
            }
        }
        finally
        {
            _sockets.TryRemove(socket, out _);
        }
    }

    private async Task AppendAsync(WebSocket socket, SemaphoreSlim gate, ClientFrame frame, Guid sender)
    {
        long seq;
        Guid id;
        byte[] encoded;
        await _order.WaitAsync();
        try
        {
            // Assigned and broadcast under one lock, so every recipient sees seq order (the real server's sequencer, T2).
            seq = ++_lastSeq;
            id = UuidV7.Shared.Next();
            Messages[seq] = id;
            encoded = Encode(new ServerFrame
            {
                Id = UuidV7.Shared.Next().ToString("D"),
                MessageAppended = new MessageAppended
                {
                    Message = new ChatMessage
                    {
                        Id = id.ToString("D"),
                        ConversationId = Channel.ToString("D"),
                        Seq = seq,
                        SenderId = sender.ToString("D"),
                        ClientMsgId = frame.SendMessage.ClientMsgId,
                        Body = frame.SendMessage.Body,
                        Metadata = frame.SendMessage.Metadata,
                        CreatedAt = Timestamp.FromDateTime(DateTime.UtcNow),
                    },
                },
            });
            foreach ((WebSocket recipient, SemaphoreSlim recipientGate) in _sockets)
            {
                await SendAsync(recipient, recipientGate, encoded);
            }
        }
        finally
        {
            _order.Release();
        }

        await SendAsync(socket, gate, Encode(new ServerFrame { Ack = new Ack { Rid = frame.Rid, Id = id.ToString("D"), Seq = seq, CreatedAt = Timestamp.FromDateTime(DateTime.UtcNow) } }));
    }

    private static byte[] Encode(ServerFrame frame) => Encoding.UTF8.GetBytes(JsonFormatter.Default.Format(frame));

    private static async Task SendAsync(WebSocket socket, SemaphoreSlim gate, byte[] payload)
    {
        await gate.WaitAsync();
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                await socket.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or IOException)
        {
            // Recipient gone.
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Reads a request head; header names are lower-cased, the path is under <c>:path</c>.</summary>
    private static async Task<Dictionary<string, string>?> ReadHeadAsync(NetworkStream stream)
    {
        var head = new List<byte>();
        byte[] one = new byte[1];
        while (true)
        {
            int read = await stream.ReadAsync(one);
            if (read == 0)
            {
                return null;
            }

            head.Add(one[0]);
            int n = head.Count;
            if (n >= 4 && head[n - 4] == '\r' && head[n - 3] == '\n' && head[n - 2] == '\r' && head[n - 1] == '\n')
            {
                break;
            }
        }

        string[] lines = Encoding.ASCII.GetString([.. head]).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var headers = new Dictionary<string, string>(StringComparer.Ordinal) { [":path"] = lines[0].Split(' ')[1] };
        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(':', StringComparison.Ordinal);
            headers[line[..colon].Trim().ToLowerInvariant()] = line[(colon + 1)..].Trim();
        }

        return headers;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _accept;
        _stop.Dispose();
        _order.Dispose();
    }
}
