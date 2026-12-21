using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;

namespace Yanki.WsLoad;

/// <summary>One thing a drill client learned about a call: a <c>callHint</c>, or an entry of a <c>GET /api/v1/calls</c> read.</summary>
/// <param name="Ticks">When it arrived (Stopwatch).</param>
/// <param name="Utc">When it arrived (wall clock; the driver's actions are stamped on it).</param>
/// <param name="CallId">The call.</param>
/// <param name="State">The call's state (wire number).</param>
/// <param name="Own">The recipient's own state (wire number; 0 in a conversation hint).</param>
/// <param name="RemainingMs">The ring's time left; -1 when absent.</param>
/// <param name="SeatRequest">The request that holds the recipient's seat; empty when absent.</param>
/// <param name="FromList">True for an entry of a list read.</param>
/// <param name="Outcome">The call's outcome (wire number; 0 while it lives).</param>
internal sealed record CallSeen(long Ticks, DateTime Utc, Guid CallId, int State, int Own, long RemainingMs, Guid SeatRequest, bool FromList, int Outcome = 0);

/// <summary>A list read (<c>GET /api/v1/calls</c>) and the calls it held.</summary>
internal sealed record ListRead(long Ticks, DateTime Utc, IReadOnlySet<Guid> Calls);

/// <summary>
/// M5 (m5-measure-drill): one device of the drill (<see cref="DrillRunner"/>). It connects as a device does (Hello with
/// its seeded session, Welcome, pings at the announced interval), keeps every call hint it receives, and reads its calls
/// as the protocol's rule 6 says (docs/protocol.md "Arama ipucu"): at once after every Welcome, and after a
/// <c>ResyncRequired</c> with the same [0, 1 s] wait as <c>/sync</c>. Every arrival is stamped on both clocks. A cut is a
/// socket aborted without a close (as a lost network leaves it). No token or media token is written anywhere.
/// </summary>
internal sealed class DrillClient(string label, long ordinal, int device, string token, Uri endpoint, ChatHttp http) : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly List<CallSeen> _seen = [];
    private readonly List<ListRead> _reads = [];
    private readonly List<long> _welcomes = [];
    private readonly List<(long Ticks, Guid Conversation)> _cards = [];
    private readonly SemaphoreSlim _send = new(1, 1);
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ClientWebSocket? _socket;
    private CancellationTokenSource? _connection;

    public string Label { get; } = label;

    public long Ordinal { get; } = ordinal;

    public string Token => token;

    public ChatHttp Http => http;

    public Guid UserId { get; private set; }

    /// <summary>The Stopwatch time of the last Welcome.</summary>
    public long LastWelcome
    {
        get
        {
            lock (_gate)
            {
                return _welcomes.Count == 0 ? 0 : _welcomes[^1];
            }
        }
    }

    /// <summary>Connects and waits for Welcome (30 s).</summary>
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        await socket.ConnectAsync(endpoint, cancellationToken);
        _socket = socket;
        _connection = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var welcome = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        string deviceId = string.Create(CultureInfo.InvariantCulture, $"drill-{Ordinal}-d{device}");
        await SendAsync(socket, FrameCodec.Hello(token, deviceId, []), cancellationToken);
        _ = ReceiveAsync(socket, welcome, _connection.Token);
        int heartbeat = await welcome.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        _ = PingAsync(socket, heartbeat > 0 ? heartbeat : 25_000, _connection.Token);
    }

    /// <summary>Drops the connection without a close handshake.</summary>
    public void Cut()
    {
        _connection?.Cancel();
        _socket?.Abort();
    }

    /// <summary>
    /// The first thing seen at or after index <paramref name="from"/> that matches <paramref name="match"/>, waiting up to
    /// <paramref name="limit"/>; null when none came.
    /// </summary>
    public async Task<CallSeen?> WaitAsync(Func<CallSeen, bool> match, TimeSpan limit, CancellationToken cancellationToken, int from = 0)
    {
        long deadline = Stopwatch.GetTimestamp() + Ticks.Of(limit);
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                for (int i = from; i < _seen.Count; i++)
                {
                    if (match(_seen[i]))
                    {
                        return _seen[i];
                    }
                }

                changed = _changed.Task;
            }

            long left = deadline - Stopwatch.GetTimestamp();
            if (left <= 0)
            {
                return null;
            }

            try
            {
                await changed.WaitAsync(TimeSpan.FromSeconds(left / (double)Stopwatch.Frequency), cancellationToken);
            }
            catch (TimeoutException)
            {
                return null;
            }
        }
    }

    /// <summary>The first list read that ended after <paramref name="after"/>, waiting up to <paramref name="limit"/>.</summary>
    public async Task<ListRead?> WaitReadAsync(long after, TimeSpan limit, CancellationToken cancellationToken)
    {
        long deadline = Stopwatch.GetTimestamp() + Ticks.Of(limit);
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                ListRead? read = _reads.FirstOrDefault(r => r.Ticks > after);
                if (read is not null)
                {
                    return read;
                }

                changed = _changed.Task;
            }

            long left = deadline - Stopwatch.GetTimestamp();
            if (left <= 0)
            {
                return null;
            }

            try
            {
                await changed.WaitAsync(TimeSpan.FromSeconds(left / (double)Stopwatch.Frequency), cancellationToken);
            }
            catch (TimeoutException)
            {
                return null;
            }
        }
    }

    /// <summary>When the first call card in <paramref name="conversation"/> arrived after <paramref name="after"/>; null when none.</summary>
    public long? CardAfter(Guid conversation, long after)
    {
        lock (_gate)
        {
            return _cards.Where(c => c.Conversation == conversation && c.Ticks > after).Select(static c => (long?)c.Ticks).FirstOrDefault();
        }
    }

    /// <summary>Everything seen of <paramref name="callId"/> so far.</summary>
    public List<CallSeen> Of(Guid callId)
    {
        lock (_gate)
        {
            return [.. _seen.Where(s => s.CallId == callId)];
        }
    }

    /// <summary>A call write (start, accept, decline, cancel, leave): the status, the elapsed time and the call's id.</summary>
    public Task<HttpOutcome<Guid>> WriteAsync(string path, string? json, CancellationToken cancellationToken) =>
        http.CallWriteAsync(path, token, json, Stopwatch.GetTimestamp(), cancellationToken);

    /// <summary><c>GET /api/v1/calls/{id}</c>'s <c>call.ringDeadline</c> (UTC), or null.</summary>
    public async Task<DateTime?> RingDeadlineAsync(Guid callId, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(http.BaseAddress, $"api/v1/calls/{callId:D}"));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        using HttpResponseMessage response = await http.Client.SendAsync(request, cancellationToken);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            return null;
        }

        using JsonDocument body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
        return body.RootElement.GetProperty("call").TryGetProperty("ringDeadline", out JsonElement deadline) && deadline.ValueKind == JsonValueKind.String
            ? deadline.GetDateTimeOffset().UtcDateTime
            : null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_socket is { State: WebSocketState.Open } socket)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
            {
                // Closing is best effort.
            }
        }

        Cut();
        _socket?.Dispose();
        _connection?.Dispose();
        _send.Dispose();
    }

    private async Task SendAsync(ClientWebSocket socket, byte[] frame, CancellationToken cancellationToken)
    {
        await _send.WaitAsync(cancellationToken);
        try
        {
            await socket.SendAsync(frame, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);
        }
        finally
        {
            _send.Release();
        }
    }

    private async Task PingAsync(ClientWebSocket socket, int intervalMs, CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(intervalMs));
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                await SendAsync(socket, FrameCodec.Ping(Stopwatch.GetTimestamp()), cancellationToken);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
            // The connection ended.
        }
    }

    private async Task ReceiveAsync(ClientWebSocket socket, TaskCompletionSource<int> welcome, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(1 << 16);
        var view = new ServerFrameView();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int total = 0;
                ValueWebSocketReceiveResult result;
                do
                {
                    if (total == buffer.Length)
                    {
                        byte[] larger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                        buffer.AsSpan(0, total).CopyTo(larger);
                        ArrayPool<byte>.Shared.Return(buffer);
                        buffer = larger;
                    }

                    result = await socket.ReceiveAsync(buffer.AsMemory(total), cancellationToken);
                    total += result.Count;
                }
                while (!result.EndOfMessage && result.MessageType != WebSocketMessageType.Close);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }

                long now = Stopwatch.GetTimestamp();
                DateTime utc = DateTime.UtcNow;
                FrameCodec.Decode(buffer.AsSpan(0, total), view);
                switch (view.Kind)
                {
                    case FrameKind.Welcome:
                        UserId = view.UserId;
                        lock (_gate)
                        {
                            _welcomes.Add(now);
                        }

                        welcome.TrySetResult(view.HeartbeatMs);
                        _ = ReadListAsync(TimeSpan.Zero, cancellationToken);
                        break;
                    case FrameKind.CallHint:
                        Add(new CallSeen(now, utc, view.CallId, view.CallState, view.CallOwnState, view.CallRingRemainingMs, view.CallSeatRequestId, FromList: false, view.CallOutcome));
                        break;
                    case FrameKind.MessageAppended when view.CallCard:
                        lock (_gate)
                        {
                            _cards.Add((now, view.ConversationId));
                        }

                        break;
                    case FrameKind.ResyncRequired:
                        _ = ReadListAsync(TimeSpan.FromMilliseconds(Random.Shared.Next(0, 1_001)), cancellationToken);
                        break;
                    default:
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
            // Cut, closed or the run is over.
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            welcome.TrySetException(new WebSocketException("closed before Welcome"));
        }
    }

    /// <summary>Rule 6's read: each listed call is kept as an entry (its state and the recipient's own row), and the read itself.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A failed read is a read that did not happen; the step that waits for it says so.")]
    private async Task ReadListAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, cancellationToken);
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(http.BaseAddress, "api/v1/calls"));
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            using HttpResponseMessage response = await http.Client.SendAsync(request, cancellationToken);
            byte[] body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            long now = Stopwatch.GetTimestamp();
            DateTime utc = DateTime.UtcNow;
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return;
            }

            var ids = new HashSet<Guid>();
            using (JsonDocument document = JsonDocument.Parse(body))
            {
                DateTime serverTime = document.RootElement.TryGetProperty("serverTime", out JsonElement st) ? st.GetDateTimeOffset().UtcDateTime : utc;
                foreach (JsonElement call in document.RootElement.GetProperty("calls").EnumerateArray())
                {
                    Guid id = call.GetProperty("id").GetGuid();
                    ids.Add(id);
                    int state = Index(FrameCodec.CallStates, call.GetProperty("state").GetString(), "CALL_STATE_");
                    int own = 0;
                    Guid seatRequest = Guid.Empty;
                    if (call.TryGetProperty("seat", out JsonElement seat) && seat.ValueKind == JsonValueKind.Object)
                    {
                        // The reader's own row (docs/protocol.md "Arama ipucu" rule 6: seat is the person's own fields).
                        own = Index(FrameCodec.CallParticipantStates, seat.GetProperty("state").GetString(), "CALL_PARTICIPANT_STATE_");
                        seatRequest = seat.TryGetProperty("requestId", out JsonElement held) && held.ValueKind == JsonValueKind.String ? held.GetGuid() : Guid.Empty;
                    }
                    else if (call.TryGetProperty("participants", out JsonElement people) && people.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement person in people.EnumerateArray())
                        {
                            if (person.GetProperty("userId").GetGuid() == UserId)
                            {
                                own = Index(FrameCodec.CallParticipantStates, person.GetProperty("state").GetString(), "CALL_PARTICIPANT_STATE_");
                            }
                        }
                    }

                    long remaining = call.TryGetProperty("ringDeadline", out JsonElement deadline) && deadline.ValueKind == JsonValueKind.String
                        ? (long)(deadline.GetDateTimeOffset().UtcDateTime - serverTime).TotalMilliseconds
                        : -1;
                    Add(new CallSeen(now, utc, id, state, own, remaining, seatRequest, FromList: true));
                }
            }

            lock (_gate)
            {
                _reads.Add(new ListRead(now, utc, ids));
            }

            Signal();
        }
        catch (Exception)
        {
            // Not read.
        }
    }

    private static int Index(string[] names, string? wire, string prefix)
    {
        string name = wire is not null && wire.StartsWith(prefix, StringComparison.Ordinal) ? wire[prefix.Length..] : wire ?? string.Empty;
        int index = Array.IndexOf(names, name);
        return index < 0 ? 0 : index;
    }

    private void Add(CallSeen seen)
    {
        lock (_gate)
        {
            _seen.Add(seen);
        }

        Signal();
    }

    private void Signal() => Interlocked.Exchange(ref _changed, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
}
