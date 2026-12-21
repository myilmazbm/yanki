using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;

namespace Yanki.WsLoad;

/// <summary>
/// One seeded user with one connection at a time, behaving like a client of docs/protocol.md where it matters for
/// the numbers: the first <c>/sync</c> sets the watermarks, events are counted per conversation by their delivery
/// path, a hole older than one second is filled over HTTP, <c>ResyncRequired</c> leads to a jittered <c>/sync</c>
/// and HTTP fill, and an uncontrolled close reconnects to the next endpoint after <c>[0, 2 s]</c> with
/// <c>since</c> for the 50 most recently active conversations, then <c>/sync</c> after <c>[0, 8 s]</c>.
/// </summary>
/// <remarks>
/// Not done (generator, not client): an outbox (open loop never retries; a send without an ack is counted as a
/// timeout, a rejected one as an error), the rev watermark (load conversations have no changes; <c>sinceRev</c>
/// repeats the <c>/sync</c> value), local storage. The token lives only in memory and is never written anywhere.
/// </remarks>
internal sealed class VirtualClient(long ordinal, string token, RunContext context, int device = 0)
{
    private const int MaxResume = 50;
    /// <summary>A send without a reply after this long is a timeout (docs/protocol.md: the client times the request out).</summary>
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, (long Seq, long Rev)> _sync = [];
    private readonly Dictionary<Guid, ConversationLedger> _ledgers = [];
    private readonly HashSet<Guid> _replaying = [];
    private readonly HashSet<Guid> _filling = [];
    private readonly Dictionary<Guid, PendingSend> _pending = [];
    private readonly HashSet<(Guid Conversation, long Seq)> _httpFirst = [];
    private readonly ReplayRepeats _repeats = new();
    private readonly ServerFrameView _view = new();
    private Guid[] _recentBySync = [];
    private Guid[] _syncIds = [];
    private Outbox? _out;
    private ClientWebSocket? _socket;
    private int _endpoint = -1;
    private volatile bool _welcomed;
    private volatile bool _closedForGood;
    private long _kill;
    private long _lastKill;
    private bool _awaitingReplay;
    private int _serverReconnectDelayMs = -1;
    private bool _evicted;
    private bool _unauthenticated;
    private volatile bool _helloRefused;
    private int _helloResume;
    private ConnectionRecord? _current;
    private readonly List<ConnectionRecord> _connections = [];

    // Rehome (chaos driver, docs/load-tools.md "yuvaya dönüş"): the first endpoint is the client's home; a rehome
    // closes the connection gracefully once nothing it sent is unanswered and reconnects to the home with resume.
    // _rehomeState: 0 none; 1 scheduled, the connection not closed yet (owned by the scheduled task); 2 closed with
    // Bye, reconnecting home (cleared at the next Welcome). _rehomeClosing stops new sends from the moment the task
    // starts; _rehomeBye marks the close as a rehome only once the Bye is on its way (a drop before that is not one).
    // _moving: from the schedule until the recovery after the move is done (the moved clients' arrivals, R3).
    private int _home = -1;
    private int _generation;
    private int _rehomeState;
    private volatile bool _rehomeClosing;
    private volatile bool _rehomeBye;
    private volatile bool _moving;
    private bool _rehomeNext;

    // What the chaos verdict classifies by time (events file): every send that ended in an error, a rate limit or a
    // timeout, and every recovery /sync that did not return 200. Guarded by _gate.
    private readonly List<(long Intended, long Resolved, int Endpoint, int Kind)> _sendFailures = [];
    private readonly List<(long At, int Status, int Kind)> _syncFailures = [];
    private readonly List<(long At, int Endpoint, int Conversations)> _resyncs = [];

    // Rev scenario: revs received above the contiguous rev watermark (the watermark is _sync's Rev).
    private readonly Dictionary<Guid, SortedSet<long>> _revAbove = [];

    // Scope of the 10 s rule (docs/load-tools.md, §1.3 item 4): after an uncontrolled close, the conversations
    // outside the reconnecting Hello's resume set are bound by the /sync reconciliation, not by 10 s, until the
    // recovery /sync (and the fill of what it showed behind) is done for them. Guarded by _gate.
    private bool _exemptActive;
    private HashSet<Guid> _exemptExcept = [];
    private readonly HashSet<Guid> _exemptDone = [];

    public long Ordinal { get; } = ordinal;

    /// <summary>M5 (P39 b): which of the person's devices this client is (0 with one device per person).</summary>
    public int Device { get; } = device;

    /// <summary>M5: the client's DM conversations from its first <c>/sync</c> (the call load pairs callers from them).</summary>
    public Guid[] DmIds { get; private set; } = [];

    /// <summary>M5 (<see cref="CallTraffic"/>): 1 while this client is a party of a call of the load.</summary>
    internal int CallBusy;

    /// <summary>Index of the endpoint of the current (or last) connection; -1 before the first attempt.</summary>
    public int Endpoint => Volatile.Read(ref _endpoint);

    /// <summary>True from an uncontrolled close until the recovery <c>/sync</c> and its fills are done.</summary>
    public bool Recovering
    {
        get
        {
            lock (_gate)
            {
                return _exemptActive;
            }
        }
    }

    /// <summary>Every welcomed connection of the run, in order (events file).</summary>
    public IReadOnlyList<ConnectionRecord> Connections
    {
        get
        {
            lock (_gate)
            {
                return [.. _connections];
            }
        }
    }

    public Guid UserId { get; private set; }

    public bool Welcomed => _welcomed;

    public bool EverWelcomed { get; private set; }

    /// <summary>
    /// Why the last attempt of a client never welcomed failed (the chaos verdict tells the client's own causes from the
    /// server's, lead decision 2 of the third block); <see cref="NotWelcomedCause.None"/> once welcomed or before an attempt.
    /// </summary>
    public NotWelcomedCause NeverWelcomedCause { get; private set; }

    public bool Synced { get; private set; }

    public int Memberships { get; private set; }

    public Guid[] ChatTargets { get; private set; } = [];

    /// <summary>Set by the hole sweeper's cheap scan; cleared when no hole is left.</summary>
    public volatile bool MayHaveHoles;

    /// <summary>True while a reconnect measured from <see cref="Abort"/> or a detected close is pending.</summary>
    public bool ReconnectPending => Interlocked.Read(ref _kill) != 0;

    /// <summary>True from a scheduled rehome until the next connection is welcomed.</summary>
    public bool Rehoming => Volatile.Read(ref _rehomeState) != 0;

    /// <summary>True from a scheduled rehome until the generator closes the connection (a stuck one is the tool's).</summary>
    public bool RehomeUnclosed => Volatile.Read(ref _rehomeState) == 1;

    /// <summary>Index of the first endpoint (the client's home); -1 before the first attempt.</summary>
    public int Home => Volatile.Read(ref _home);

    /// <summary>Failed sends: intended and resolution ticks, endpoint of the connection it was sent on, kind (0 error, 1 timeout, 2 rate limited).</summary>
    public List<(long Intended, long Resolved, int Endpoint, int Kind)> SendFailures
    {
        get
        {
            lock (_gate)
            {
                return [.. _sendFailures];
            }
        }
    }

    /// <summary>
    /// Every <c>ResyncRequired</c> this client received (P14 (b)): tick of arrival, endpoint of the connection, and the
    /// number of conversations it named (0: full).
    /// </summary>
    public List<(long At, int Endpoint, int Conversations)> Resyncs
    {
        get
        {
            lock (_gate)
            {
                return [.. _resyncs];
            }
        }
    }

    /// <summary>Recovery <c>/sync</c> calls that did not return 200: tick, status (0: no response), kind (0 after a reconnect, 1 after ResyncRequired).</summary>
    public List<(long At, int Status, int Kind)> SyncFailures
    {
        get
        {
            lock (_gate)
            {
                return [.. _syncFailures];
            }
        }
    }

    public string Token => token;

    /// <summary>Connects (and reconnects) until the run stops.</summary>
    public async Task RunAsync(TaskCompletionSource ready, CancellationToken cancellationToken)
    {
        int attempt = 0;
        bool first = true;
        TimeSpan delay = TimeSpan.Zero;
        try
        {
            while (!cancellationToken.IsCancellationRequested && !_closedForGood)
            {
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellationToken);
                }

                Uri endpoint = NextEndpoint(first);
                CloseKind kind = await ConnectOnceAsync(endpoint, first ? [] : ResumeSet(), ready, cancellationToken);
                first = false;
                switch (kind)
                {
                    case CloseKind.Stopped:
                        return;
                    case CloseKind.Unauthenticated or CloseKind.Evicted:
                        _closedForGood = true;
                        return;
                    case CloseKind.Uncontrolled:
                        attempt = 0;
                        delay = TimeSpan.FromMilliseconds(Random.Shared.Next(0, (int)context.Options.ReconnectDelayMax.TotalMilliseconds + 1));
                        break;
                    case CloseKind.Rehome:
                        // The driver spread the rehomes over its interval; the reconnect itself goes at once, home.
                        attempt = 0;
                        delay = TimeSpan.Zero;
                        _rehomeNext = true;
                        Interlocked.CompareExchange(ref _rehomeState, 2, 1);
                        _rehomeBye = false;
                        _rehomeClosing = false;
                        break;
                    case CloseKind.Draining:
                        attempt = 0;
                        delay = TimeSpan.FromMilliseconds(Random.Shared.Next(0, Math.Max(0, _serverReconnectDelayMs) + 1));
                        break;
                    default:
                        attempt++;
                        double backoff = Math.Min(30_000, 500 * Math.Pow(2, attempt - 1));
                        delay = TimeSpan.FromMilliseconds(backoff * (0.8 + (0.4 * Random.Shared.NextDouble())));
                        break;
                }

                if (context.Stopping.IsCancellationRequested)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Run over.
        }
        finally
        {
            ready.TrySetResult();
        }
    }

    /// <summary>The reconnect wave aborted this client (the wave split of the report).</summary>
    public bool WaveAborted { get; private set; }

    /// <summary>Drops the connection without a close handshake (reconnect wave); the reconnect is timed from here.</summary>
    public void Abort()
    {
        WaveAborted = true;
        Interlocked.CompareExchange(ref _kill, Stopwatch.GetTimestamp(), 0);
        _socket?.Abort();
    }

    /// <summary>
    /// Schedules a rehome after <paramref name="delay"/> when the client is connected away from its home; false when
    /// there is nothing to do.
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Any fault of the rehome task is counted and reported (it makes the chaos run invalid); it never leaves the client marked as rehoming.")]
    public bool ScheduleRehome(TimeSpan delay)
    {
        if (!_welcomed || Endpoint == Home || context.Stopping.IsCancellationRequested
            || Interlocked.CompareExchange(ref _rehomeState, 1, 0) != 0)
        {
            return false;
        }

        _moving = true;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, context.Stopping.Token);
                await RehomeAsync();
            }
            catch (Exception) when (context.Stopping.IsCancellationRequested)
            {
                // Run over.
                AbandonRehome();
            }
            catch (Exception ex)
            {
                // A tool fault, not the product's (lead decision R2): counted, reported, and the client released.
                Interlocked.Increment(ref context.Metrics.RehomeFaults);
                context.Metrics.CountError("rehomeFault:" + ex.GetType().Name);
                AbandonRehome();
            }
        });
        return true;
    }

    /// <summary>The scheduled rehome ends without its close: the client is free again (a close already made stays).</summary>
    private void AbandonRehome()
    {
        if (!_rehomeBye)
        {
            _rehomeClosing = false;
        }

        if (Interlocked.CompareExchange(ref _rehomeState, 0, 1) == 1)
        {
            _moving = false;
        }
    }

    /// <summary>
    /// The graceful half of a rehome: no new send from here on (counted as skipped: the sender is not connected), the
    /// sends of this connection answered or timed out (none lost or hidden), then <c>Bye</c> and the close handshake.
    /// The connect loop sees <see cref="CloseKind.Rehome"/> and reconnects to the home with resume.
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A close that fails ends the connection anyway; the connect loop reports it.")]
    private async Task RehomeAsync()
    {
        ClientWebSocket? socket = _socket;
        Outbox? outbox = _out;
        int generation = Volatile.Read(ref _generation);
        if (!_welcomed || socket is null || outbox is null || Endpoint == Home || context.Stopping.IsCancellationRequested)
        {
            AbandonRehome();
            return;
        }

        _moving = true;
        _rehomeClosing = true;

        // A send that passed TrySend's check just before the flag was set registers its pending entry before it
        // queues the frame: one short beat later it is visible to the wait below, which waits for every send of this
        // connection to be answered (the writer has put it on the wire by then, or the answer could not have come).
        await Task.Delay(20, context.Stopping.Token);
        long limit = Stopwatch.GetTimestamp() + (long)((RequestTimeout.TotalSeconds + 1) * Stopwatch.Frequency);
        while (Stopwatch.GetTimestamp() < limit && HasPendingOn(generation) && Connected(generation, socket))
        {
            await Task.Delay(10, context.Stopping.Token);
        }

        if (!Connected(generation, socket))
        {
            // The connection ended during the wait without our Bye (the server dropped or evicted it): that close
            // is classified on its own (uncontrolled, evicted, ...), not as a rehome (review finding R5).
            AbandonRehome();
            return;
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            _rehomeBye = true;
            outbox.Enqueue(new Outgoing(FrameCodec.Bye(), 0, null));
            await Task.Delay(50, timeout.Token);
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "client-rehome", timeout.Token);
        }
        catch (Exception)
        {
            socket.Abort();
        }
    }

    private bool Connected(int generation, ClientWebSocket socket) =>
        _welcomed && Volatile.Read(ref _generation) == generation && ReferenceEquals(_socket, socket);

    private bool HasPendingOn(int generation)
    {
        lock (_gate)
        {
            foreach (PendingSend pending in _pending.Values)
            {
                if (pending.Generation == generation)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// One open-loop send, written at once by the caller when the connection is idle and queued otherwise
    /// (<see cref="Outbox.Post"/>); false when the client is not connected at its intended time.
    /// </summary>
    public bool TrySend(StreamKind stream, Guid conversation, long intended, long sequence)
    {
        Outbox? outbox = _out;
        if (!_welcomed || _rehomeClosing || outbox is null)
        {
            return false;
        }

        Guid rid = Yanki.Core.Ids.UuidV7.Shared.Next();
        string metadata = FrameCodec.Metadata(context.Metrics.RunId, intended, sequence);
        byte[] payload = FrameCodec.SendMessage(rid, conversation, Yanki.Core.Ids.UuidV7.Shared.Next(), BodyText.Next(), metadata);
        StrongBox<long>? written = context.Options.HasRev ? new StrongBox<long>() : null;
        lock (_gate)
        {
            _pending[rid] = new PendingSend(intended, stream, conversation, Endpoint, Volatile.Read(ref _generation), Written: written, Sequence: sequence);
        }

        return outbox.Post(new Outgoing(payload, intended, stream, written));
    }

    /// <summary>
    /// M4: a file message binding <paramref name="attachments"/> (completed uploads of this client in
    /// <paramref name="conversation"/>), posted like <see cref="TrySend"/>; <paramref name="intended"/> is the moment the
    /// uploads were done (the client sends then), the ack and the deliveries are timed from it. <paramref name="done"/>
    /// completes with the outcome (true on the ack; false on an error, a rate limit or a timeout). False when the client
    /// is not connected.
    /// </summary>
    public bool TrySendFile(StreamKind stream, Guid conversation, long intended, long sequence, IReadOnlyList<Guid> attachments, TaskCompletionSource<bool>? done)
    {
        Outbox? outbox = _out;
        if (!_welcomed || _rehomeClosing || outbox is null)
        {
            return false;
        }

        Guid rid = Yanki.Core.Ids.UuidV7.Shared.Next();
        string metadata = FrameCodec.FileMetadata(context.Metrics.RunId, intended, sequence, upload: stream == StreamKind.Upload);
        byte[] payload = FrameCodec.SendFileMessage(rid, conversation, Yanki.Core.Ids.UuidV7.Shared.Next(), BodyText.Next(), metadata, attachments);
        lock (_gate)
        {
            _pending[rid] = new PendingSend(intended, stream, conversation, Endpoint, Volatile.Read(ref _generation), Done: done);
        }

        return outbox.Post(new Outgoing(payload, intended, stream));
    }

    /// <summary>
    /// One open-loop change of the rev scenario (an edit of this client's own message, or a reaction toggled on or off),
    /// posted like <see cref="TrySend"/>; false when the client is not connected at its intended time.
    /// </summary>
    public bool TryChange(StreamKind stream, Guid conversation, Guid message, long intended, string? emoji, bool add)
    {
        Outbox? outbox = _out;
        if (!_welcomed || _rehomeClosing || outbox is null)
        {
            return false;
        }

        Guid rid = Yanki.Core.Ids.UuidV7.Shared.Next();
        byte[] payload = stream == StreamKind.Edit
            ? FrameCodec.EditMessage(rid, conversation, message, BodyText.Next())
            : FrameCodec.Reaction(rid, conversation, message, emoji!, add);
        lock (_gate)
        {
            _pending[rid] = new PendingSend(intended, stream, conversation, Endpoint, Volatile.Read(ref _generation), message);
        }

        return outbox.Post(new Outgoing(payload, intended, stream));
    }

    /// <summary>True while a send is still waiting for its ack or error.</summary>
    public bool HasPending
    {
        get
        {
            lock (_gate)
            {
                return _pending.Count > 0;
            }
        }
    }

    /// <summary>
    /// Drops sends that got no reply in 15 s (docs/protocol.md: the client times the request out); with
    /// <paramref name="all"/>, every send still unanswered (the end of the run).
    /// </summary>
    public void ExpirePending(long now, bool all = false)
    {
        long limit = (long)(RequestTimeout.TotalSeconds * Stopwatch.Frequency);
        List<PendingSend>? expired = null;
        lock (_gate)
        {
            foreach ((Guid rid, PendingSend pending) in _pending)
            {
                if (all || now - pending.Intended > limit)
                {
                    (expired ??= []).Add(pending);
                    _pending.Remove(rid);
                    _sendFailures.Add((pending.Intended, now, pending.Endpoint, 1));
                }
            }
        }

        int generation = Volatile.Read(ref _generation);
        foreach (PendingSend pending in expired ?? [])
        {
            pending.Done?.TrySetResult(false);
            if (context.Metrics.InSteady(pending.Intended))
            {
                Interlocked.Increment(ref context.Metrics.Streams[(int)pending.Stream].Timeouts);

                // m5-measure-load: which send it was (its metadata sequence, findable in SQL) and whether the connection it
                // was written on ended before its answer could come (a wave's abort, a kill).
                if (context.Metrics.TimedOutSends.Count < 1_000)
                {
                    context.Metrics.TimedOutSends.Enqueue((pending.Stream, pending.Intended, pending.Sequence, pending.Generation != generation || !_welcomed));
                }
            }
        }
    }

    /// <summary>Fills every hole older than one second over HTTP (docs/protocol.md, watermark rule 4).</summary>
    public async Task FillOldHolesAsync(long now, CancellationToken cancellationToken)
    {
        List<Guid>? due = null;
        lock (_gate)
        {
            bool any = false;
            foreach ((Guid conversation, ConversationLedger ledger) in _ledgers)
            {
                if (!ledger.HasHole)
                {
                    continue;
                }

                any = true;
                if (now - ledger.HoleSince > Stopwatch.Frequency && !_filling.Contains(conversation))
                {
                    (due ??= []).Add(conversation);
                }
            }

            MayHaveHoles = any;
        }

        foreach (Guid conversation in due ?? [])
        {
            await FillAsync(conversation, cancellationToken);
        }
    }

    /// <summary>A random conversation of the first <c>/sync</c> with its last seq then (HTTP history stream).</summary>
    public (Guid Id, long LastSeq) RandomConversation()
    {
        lock (_gate)
        {
            if (_syncIds.Length == 0)
            {
                return (Guid.Empty, 0);
            }

            Guid id = _syncIds[Random.Shared.Next(_syncIds.Length)];
            return (id, _sync[id].Seq);
        }
    }

    /// <summary>The conversation at <paramref name="index"/> of the first <c>/sync</c>, or null past its end.</summary>
    public (Guid Id, long LastSeq)? ConversationAt(int index)
    {
        lock (_gate)
        {
            if (index >= _syncIds.Length)
            {
                return null;
            }

            Guid id = _syncIds[index];
            return (id, _sync[id].Seq);
        }
    }

    /// <summary>The received sets for the ledger file.</summary>
    public List<(Guid Conversation, long W0, long Contig, long[] Above)> Snapshot()
    {
        lock (_gate)
        {
            return [.. _ledgers.Select(pair => (pair.Key, pair.Value.W0, pair.Value.Contig, pair.Value.Above is { } above ? above.Order().ToArray() : []))];
        }
    }

    private Uri NextEndpoint(bool first)
    {
        IReadOnlyList<Uri> endpoints = context.Options.Endpoints;
        int next = first
            ? context.Options.SpreadEndpoints ? (int)(Ordinal % endpoints.Count) : Random.Shared.Next(endpoints.Count)
            : _rehomeNext ? _home
            : (_endpoint + 1) % endpoints.Count;
        _rehomeNext = false;
        if (first)
        {
            Volatile.Write(ref _home, next);
        }

        Volatile.Write(ref _endpoint, next);
        return endpoints[next];
    }

    private List<(Guid, long, long)> ResumeSet()
    {
        lock (_gate)
        {
            var set = new List<(Guid, long, long)>(MaxResume);
            var taken = new HashSet<Guid>();
            foreach ((Guid conversation, ConversationLedger ledger) in _ledgers
                .OrderByDescending(pair => pair.Value.LastReceipt)
                .ThenBy(pair => pair.Key.ToString("D"), StringComparer.Ordinal)
                .Take(MaxResume))
            {
                long rev = _sync.TryGetValue(conversation, out (long Seq, long Rev) known) ? known.Rev : 0;
                set.Add((conversation, ledger.ProtocolWatermark, rev));
                taken.Add(conversation);
            }

            foreach (Guid conversation in _recentBySync)
            {
                if (set.Count >= MaxResume)
                {
                    break;
                }

                if (taken.Add(conversation) && _sync.TryGetValue(conversation, out (long Seq, long Rev) known))
                {
                    set.Add((conversation, known.Seq, known.Rev));
                }
            }

            _replaying.Clear();
            foreach ((Guid conversation, _, _) in set)
            {
                _replaying.Add(conversation);
            }

            _awaitingReplay = set.Count > 0;
            if (_exemptActive)
            {
                _exemptExcept = [.. taken];
                _exemptDone.Clear();
            }

            return set;
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A load generator survives every per-connection failure and counts it.")]
    private async Task<CloseKind> ConnectOnceAsync(Uri endpoint, List<(Guid, long, long)> resume, TaskCompletionSource ready, CancellationToken cancellationToken)
    {
        RunMetrics metrics = context.Metrics;
        using var socket = new ClientWebSocket();
        using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connectTimeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await socket.ConnectAsync(endpoint, context.WsInvoker, connectTimeout.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return CloseKind.Stopped;
        }
        catch (Exception)
        {
            Interlocked.Increment(ref metrics.ConnectFailures);
            if (!EverWelcomed)
            {
                NeverWelcomedCause = NotWelcomedCause.Connect;
            }

            return CloseKind.ConnectFailed;
        }

        _socket = socket;
        _evicted = false;
        _unauthenticated = false;
        _helloRefused = false;
        _serverReconnectDelayMs = -1;
        var welcome = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var outbox = new Outbox(
            (frame, ct) => socket.SendAsync(frame, WebSocketMessageType.Text, endOfMessage: true, ct),
            Taken,
            connection.Token);
        Task writer = outbox.RunAsync();
        Volatile.Write(ref _helloResume, resume.Count);
        string deviceId = Device == 0
            ? $"wsload-{Ordinal.ToString(CultureInfo.InvariantCulture)}"
            : $"wsload-{Ordinal.ToString(CultureInfo.InvariantCulture)}-d{Device.ToString(CultureInfo.InvariantCulture)}";
        outbox.Enqueue(new Outgoing(FrameCodec.Hello(token, deviceId, resume), 0, null));
        Task receiver = ReceiveLoopAsync(socket, welcome);

        bool welcomed;
        bool unanswered = false;
        try
        {
            welcomed = await welcome.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        }
        catch (TimeoutException)
        {
            welcomed = false;
            unanswered = true;
        }
        catch (OperationCanceledException)
        {
            welcomed = false;
        }

        CloseKind kind;
        if (!welcomed)
        {
            Interlocked.Increment(ref _unauthenticated ? ref metrics.AuthFailures : ref metrics.HelloFailures);
            socket.Abort();
            kind = _unauthenticated ? CloseKind.Unauthenticated : cancellationToken.IsCancellationRequested ? CloseKind.Stopped : CloseKind.HelloFailed;
            if (!EverWelcomed && kind != CloseKind.Stopped)
            {
                // The server's answer (an error frame, or no Welcome within 30 s on an open socket) or the client's own
                // transport (the socket closed before any answer: cannot be told).
                NeverWelcomedCause = _unauthenticated ? NotWelcomedCause.Auth
                    : _helloRefused ? NotWelcomedCause.HelloRefused
                    : unanswered ? NotWelcomedCause.HelloUnanswered
                    : NotWelcomedCause.HelloClosed;
            }
        }
        else
        {
            ConnectionRecord record;
            lock (_gate)
            {
                record = _current!;
            }

            Interlocked.Increment(ref _generation);
            _out = outbox;
            _welcomed = true;
            Interlocked.CompareExchange(ref _rehomeState, 0, 2);
            long kill = Interlocked.Exchange(ref _kill, 0);
            if (kill != 0)
            {
                metrics.ReconnectWelcome.RecordTicks(Stopwatch.GetTimestamp() - kill);
                Interlocked.Increment(ref metrics.ReconnectEvents);
                if (resume.Count > 0)
                {
                    Interlocked.Increment(ref metrics.ReconnectsWithResume);
                }

                _ = ReconcileAfterReconnectAsync(kill, record, cancellationToken);
                if (context.Options.CallsRead == "http")
                {
                    // M5 (T1's measurement): the calls read right after Welcome, without the /sync's delay (rule 6).
                    _ = ReadCallsAfterReconnectAsync(kill, cancellationToken);
                }
            }

            if (!EverWelcomed)
            {
                EverWelcomed = true;
                NeverWelcomedCause = NotWelcomedCause.None;
                await InitialSyncAsync(cancellationToken);
                ready.TrySetResult();
            }

            Task ping = PingLoopAsync(outbox, _view.HeartbeatMs > 0 ? _view.HeartbeatMs : 25_000, connection.Token);
            await receiver;
            _welcomed = false;
            _out = null;
            long closedAt = Stopwatch.GetTimestamp();
            await connection.CancelAsync();
            await Quietly(ping);

            kind = cancellationToken.IsCancellationRequested || context.Stopping.IsCancellationRequested ? CloseKind.Stopped
                : _rehomeBye ? CloseKind.Rehome
                : _unauthenticated ? CloseKind.Unauthenticated
                : _evicted ? CloseKind.Evicted
                : _serverReconnectDelayMs >= 0 ? CloseKind.Draining
                : CloseKind.Uncontrolled;
            record.Closed(closedAt, (int)kind);
            if (kind is CloseKind.Uncontrolled or CloseKind.Rehome)
            {
                // A rehoming client counts like a reconnecting one (§1.3 item 4): resume set, /sync, fills.
                Interlocked.Increment(ref kind == CloseKind.Rehome ? ref metrics.Rehomes : ref metrics.UncontrolledCloses);
                Interlocked.CompareExchange(ref _kill, closedAt, 0);
                lock (_gate)
                {
                    _exemptActive = true;
                    _exemptExcept = [];
                    _exemptDone.Clear();
                }
            }
            else if (kind == CloseKind.Draining)
            {
                Interlocked.Increment(ref metrics.ServerReconnects);
            }
        }

        outbox.Complete();
        await connection.CancelAsync();
        await Quietly(writer);
        await Quietly(receiver.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None));
        _socket = null;
        return kind;
    }

    /// <summary>Graceful end of the run: <c>Bye</c>, then the close handshake.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A best-effort close must never fail the run.")]
    public async Task CloseAsync()
    {
        ClientWebSocket? socket = _socket;
        if (socket is null || socket.State != WebSocketState.Open)
        {
            return;
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            _out?.Enqueue(new Outgoing(FrameCodec.Bye(), 0, null));
            await Task.Delay(50, timeout.Token);
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "client-close", timeout.Token);
        }
        catch (Exception)
        {
            socket.Abort();
        }
    }

    private async Task InitialSyncAsync(CancellationToken cancellationToken)
    {
        long start = Stopwatch.GetTimestamp();
        HttpOutcome<List<SyncRow>> result = await SafeSyncAsync(start, cancellationToken);
        if (result.Status == HttpStatusCode.TooManyRequests)
        {
            Interlocked.Increment(ref context.Metrics.HttpRateLimited);
        }

        if (!result.Ok)
        {
            // "timeout": no answer within the HTTP client's 30 s (the server's); "0": the transport failed (cannot be told).
            context.Metrics.CountError("initialSync:" + (result.TimedOut ? "timeout" : ((int)result.Status).ToString(CultureInfo.InvariantCulture)));
            return;
        }

        context.Metrics.InitialSync.RecordTicks(result.ElapsedTicks);
        List<SyncRow> rows = result.Body!;
        lock (_gate)
        {
            foreach (SyncRow row in rows)
            {
                _sync[row.Id] = (row.LastSeq, row.LastRev);
            }

            Memberships = rows.Count;
            _syncIds = [.. rows.Select(r => r.Id)];
            _recentBySync = [.. rows.OrderByDescending(r => r.LastMessageAt ?? DateTimeOffset.MinValue).Take(MaxResume).Select(r => r.Id)];
            DmIds = [.. rows.Where(static r => r.Type == "dm").Select(static r => r.Id)];
            ChatTargets = [.. rows
                .Where(r => r.Type is "dm" or "group")
                .OrderByDescending(r => r.LastMessageAt ?? DateTimeOffset.MinValue)
                .Take(context.Options.ChatTargets)
                .Select(r => r.Id)];
        }

        if (context.Options.FanoutChannel is { } title && rows.FirstOrDefault(r => r.Type == "channel" && r.Title == title) is { Id: var id } && id != Guid.Empty)
        {
            context.FoundFanout(id, this);
        }

        Synced = true;
    }

    private async Task ReconcileAfterReconnectAsync(long kill, ConnectionRecord record, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Random.Shared.Next(0, 8_001), cancellationToken);
            await ReconcileAsync(null, kill, cancellationToken, record);
        }
        catch (OperationCanceledException)
        {
            // Run over.
        }
        finally
        {
            lock (_gate)
            {
                // Recovered (or failed, which the run counts as a recovery sync failure): the 10 s rule applies again.
                if (ReferenceEquals(_current, record))
                {
                    _exemptActive = false;
                    if (Volatile.Read(ref _rehomeState) == 0)
                    {
                        _moving = false;
                    }
                }
            }
        }
    }

    /// <summary>
    /// <c>/sync</c>, then HTTP fill of every listed (null: every) conversation that is behind. A <c>429</c> of the
    /// <c>/sync</c> or of a <c>/changes</c> page (the node's catch-up admission, docs/protocol.md "Akış denetimi") is
    /// retried after its <c>retryAfterMs</c> and counted in <see cref="RunMetrics.CatchUpRetried"/> while the retry still
    /// starts inside the reconcile window (<see cref="Thresholds.ReconnectSyncMaxMs"/>, <c>--reconnect-sync-max-ms</c>, from
    /// the kill, or from the start of a <c>ResyncRequired</c>'s reconcile); one that would start later is a failure as before
    /// (and <see cref="RunMetrics.HttpRateLimited"/>). The reconnect's <c>/sync</c> time still runs from the kill.
    /// </summary>
    private async Task ReconcileAsync(HashSet<Guid>? only, long kill, CancellationToken cancellationToken, ConnectionRecord? record = null)
    {
        long deadline = (kill != 0 ? kill : Stopwatch.GetTimestamp()) + (long)(context.Options.Thresholds.ReconnectSyncMaxMs * Stopwatch.Frequency / 1_000);
        HttpOutcome<List<SyncRow>> result;
        while (true)
        {
            result = await SafeSyncAsync(Stopwatch.GetTimestamp(), cancellationToken);
            if (result.Status != HttpStatusCode.TooManyRequests)
            {
                break;
            }

            if (!await RetryAfterAsync(result.RetryAfterMs, deadline, cancellationToken))
            {
                Interlocked.Increment(ref context.Metrics.HttpRateLimited);
                break;
            }
        }

        long synced = Stopwatch.GetTimestamp();
        if (kill != 0 && result.Ok)
        {
            context.Metrics.ReconnectSync.RecordTicks(synced - kill);
        }

        record?.Synced(synced, (int)result.Status);

        if (!result.Ok)
        {
            // Counted here, or the 15 s criterion would be judged on the clients that succeeded only.
            lock (_gate)
            {
                _syncFailures.Add((synced, (int)result.Status, kill != 0 ? 0 : 1));
            }

            Interlocked.Increment(ref context.Metrics.RecoverySyncFailures);
            context.Metrics.CountError((kill != 0 ? "reconnectSync:" : "resyncSync:") + ((int)result.Status).ToString(CultureInfo.InvariantCulture));
            return;
        }

        var behind = new List<Guid>();
        long now = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            foreach (SyncRow row in result.Body!)
            {
                if (only is not null && !only.Contains(row.Id))
                {
                    continue;
                }

                if (!_ledgers.TryGetValue(row.Id, out ConversationLedger? ledger))
                {
                    if (!_sync.TryGetValue(row.Id, out (long Seq, long Rev) known))
                    {
                        // Unknown at the first /sync (created during the run): its history is history.
                        _sync[row.Id] = (row.LastSeq, row.LastRev);
                        continue;
                    }

                    if (row.LastSeq <= known.Seq)
                    {
                        continue;
                    }

                    ledger = new ConversationLedger(known.Seq);
                    _ledgers[row.Id] = ledger;
                }

                ledger.Known(row.LastSeq, now);
                if (ledger.HasHole)
                {
                    behind.Add(row.Id);
                }
                else if (record is not null)
                {
                    _exemptDone.Add(row.Id);
                }
            }
        }

        foreach (Guid conversation in behind)
        {
            await FillAsync(conversation, cancellationToken);
            if (record is not null)
            {
                lock (_gate)
                {
                    _exemptDone.Add(conversation);
                }
            }
        }

        if (context.Options.HasRev)
        {
            await FillChangesAsync(result.Body!.Where(r => only is null || only.Contains(r.Id)), deadline, cancellationToken);
        }

        record?.Recovered(Stopwatch.GetTimestamp());
    }

    /// <summary>M5 (<c>--calls http</c>): <c>GET /api/v1/calls</c> after a reconnect's Welcome, timed from the kill.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A failed calls read is counted, never fatal.")]
    private async Task ReadCallsAfterReconnectAsync(long kill, CancellationToken cancellationToken)
    {
        try
        {
            HttpOutcome<int> result = await context.HttpFor(Endpoint).CallsAsync(token, kill, cancellationToken);
            if (result.Status == HttpStatusCode.OK)
            {
                context.Metrics.ReconnectCalls.RecordTicks(result.ElapsedTicks);
                return;
            }

            context.Metrics.CountError("reconnectCalls:" + ((int)result.Status).ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            context.Metrics.CountError("reconnectCalls:0");
        }

        Interlocked.Increment(ref context.Metrics.CallsReadFailures);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "An HTTP failure during recovery is counted, never fatal.")]
    private async Task<HttpOutcome<List<SyncRow>>> SafeSyncAsync(long start, CancellationToken cancellationToken)
    {
        try
        {
            // A 429 is counted by the caller: the initial sync as rate limited, a recovery sync as retried or given up.
            return await context.HttpFor(Endpoint).SyncAsync(token, start, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Interlocked.Increment(ref context.Metrics.HttpFillErrors);

            // HttpClient.Timeout ends the request with a TaskCanceledException around a TimeoutException.
            return new HttpOutcome<List<SyncRow>>(0, 0, null, 0) { TimedOut = ex is TaskCanceledException { InnerException: TimeoutException } };
        }
    }

    /// <summary>
    /// Waits for a recovery read's <c>429</c> to pass (<paramref name="retryAfterMs"/>, 1 s when the answer named none) and
    /// counts the retry; false, without waiting, when the retry would start after <paramref name="deadline"/>. Every
    /// wait is at least 1 ms and the deadline is fixed, so the retries of one reconcile end.
    /// </summary>
    private async Task<bool> RetryAfterAsync(int retryAfterMs, long deadline, CancellationToken cancellationToken)
    {
        int delayMs = CatchUpRetryDelayMs(retryAfterMs, Stopwatch.GetTimestamp(), deadline, Stopwatch.Frequency);
        if (delayMs < 0)
        {
            return false;
        }

        Interlocked.Increment(ref context.Metrics.CatchUpRetried);
        await Task.Delay(delayMs, cancellationToken);
        return true;
    }

    /// <summary>The wait before retrying a recovery read's <c>429</c>, or -1 when it would end after <paramref name="deadline"/>.</summary>
    internal static int CatchUpRetryDelayMs(int retryAfterMs, long now, long deadline, long frequency)
    {
        int delayMs = retryAfterMs > 0 ? retryAfterMs : 1_000;
        return now + (delayMs * frequency / 1_000) > deadline ? -1 : delayMs;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "An HTTP failure during a fill is counted, never fatal.")]
    private async Task FillAsync(Guid conversation, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_filling.Add(conversation))
            {
                return;
            }
        }

        try
        {
            for (int page = 0; page < 50; page++)
            {
                long from;
                lock (_gate)
                {
                    ConversationLedger ledger = _ledgers[conversation];
                    if (!ledger.HasHole)
                    {
                        return;
                    }

                    from = ledger.ProtocolWatermark;
                }

                Interlocked.Increment(ref context.Metrics.HttpFillRequests);
                HttpOutcome<MessagePage> result = await context.HttpFor(Endpoint).MessagesAsync(token, conversation, from, null, 100, Stopwatch.GetTimestamp(), cancellationToken);
                if (!result.Ok)
                {
                    Interlocked.Increment(ref result.Status == HttpStatusCode.TooManyRequests ? ref context.Metrics.HttpRateLimited : ref context.Metrics.HttpFillErrors);
                    return;
                }

                long now = Stopwatch.GetTimestamp();
                foreach (PageMessage message in result.Body!.Messages)
                {
                    Deliver(conversation, message.Seq, message.Id, message.Metadata, DeliveryPaths.Http, now);
                }

                lock (_gate)
                {
                    _ledgers[conversation].Authoritative(result.Body.RangeFrom, result.Body.RangeTo, now);
                }

                if (!result.Body.HasMore)
                {
                    return;
                }
            }

            Interlocked.Increment(ref context.Metrics.HttpFillTruncated);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Interlocked.Increment(ref context.Metrics.HttpFillErrors);
        }
        finally
        {
            lock (_gate)
            {
                _filling.Remove(conversation);
            }
        }
    }

    /// <summary>
    /// A frame is taken for writing (by the pacer thread inline, or by the connection's write loop). One timestamp serves
    /// the lag and the rev report's ack from the write: the moment the generator itself got to the send. The mark is the
    /// send's own cell (no lock, no lookup), set before the frame leaves so the ack always finds it.
    /// </summary>
    private void Taken(Outgoing item)
    {
        if (item.Intended == 0)
        {
            return;
        }

        RunMetrics metrics = context.Metrics;
        long now = Stopwatch.GetTimestamp();
        if (item.Written is { } mark)
        {
            Volatile.Write(ref mark.Value, now);
        }

        if (metrics.InSteady(item.Intended))
        {
            long lag = now - item.Intended;
            metrics.SchedulerLag.RecordTicks(lag);
            metrics.LagTimeline?.Add(item.Intended, lag);
            if (context.Options.HasRev)
            {
                metrics.Rev.SchedulerLag[metrics.Rev.PhaseOf(item.Intended)].RecordTicks(lag);
            }

            Interlocked.Increment(ref metrics.Streams[(int)item.Stream!.Value].Sent);
        }
    }

    private static async Task PingLoopAsync(Outbox outbox, int intervalMs, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(intervalMs));
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            outbox.Enqueue(new Outgoing(FrameCodec.Ping(Stopwatch.GetTimestamp()), 0, null));
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "The receive loop ends on any transport fault; the client reconnects or the run counts it.")]
    private async Task ReceiveLoopAsync(ClientWebSocket socket, TaskCompletionSource<bool> welcome)
    {
        // 8 KB holds every frame of the load (the largest, a ReplayComplete with 50 cursors, is about 4 KB); a larger one
        // grows the buffer below. It was 64 KB: the pool keeps only a few per core, so every connection held its own and
        // every reconnect of the wave allocated a fresh one (m3-wave3: the generator's heap 1.9-2.0 -> 1.1 GB, its growth
        // in the wave 600-650 -> 340-420 MB).
        byte[] buffer = ArrayPool<byte>.Shared.Rent(8 * 1024);
        try
        {
            int total = 0;
            while (socket.State is WebSocketState.Open or WebSocketState.CloseSent)
            {
                if (total == buffer.Length)
                {
                    byte[] larger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                    buffer.AsSpan(0, total).CopyTo(larger);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                }

                ValueWebSocketReceiveResult result = await socket.ReceiveAsync(buffer.AsMemory(total), CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                total += result.Count;
                if (!result.EndOfMessage)
                {
                    continue;
                }

                FrameCodec.Decode(buffer.AsSpan(0, total), _view);
                long now = Stopwatch.GetTimestamp();
                total = 0;
                Handle(_view, now, welcome);
            }
        }
        catch (Exception)
        {
            // Transport gone (abort, reset, malformed frame).
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            welcome.TrySetResult(false);

            // A repeat still waiting for this connection's ReplayComplete had none to allow it.
            var decided = new List<DecidedRepeat>();
            lock (_gate)
            {
                _repeats.End(decided);
            }

            CountRepeats(decided);
        }
    }

    private void Handle(ServerFrameView frame, long now, TaskCompletionSource<bool> welcome)
    {
        RunMetrics metrics = context.Metrics;
        switch (frame.Kind)
        {
            case FrameKind.MessageAppended:
                int path = DeliveryPaths.FromWire(frame.Path);
                if (path == DeliveryPaths.Unknown)
                {
                    metrics.CountError("path:" + frame.Path);
                }

                Deliver(frame.ConversationId, frame.Seq, frame.MessageId, frame.Metadata, path, now);
                if (frame.CallCard && context.Calls is { } cards)
                {
                    cards.OnCard(this, frame.ConversationId, now);
                }

                break;

            case FrameKind.CallHint:
                context.Calls?.OnHint(this, frame, now);
                break;

            case FrameKind.Ack:
                OnAck(frame, now);
                break;

            case FrameKind.Welcome:
                // Read here, before any replay frame of this connection is handled (ConnectOnceAsync resumes later).
                _lastKill = Interlocked.Read(ref _kill);
                lock (_gate)
                {
                    // Created here, in the receive loop, so a replay frame of this connection can never land on the last one.
                    _current = new ConnectionRecord(Volatile.Read(ref _endpoint), now, Volatile.Read(ref _helloResume));
                    _connections.Add(_current);
                    _repeats.Welcome(_current.Resume > 0);
                }

                UserId = frame.UserId;
                welcome.TrySetResult(true);
                break;

            case FrameKind.Error:
                OnError(frame, welcome);
                break;

            case FrameKind.MessageChanged:
                Interlocked.Increment(ref metrics.ChangeEvents);
                OnChanged(frame, now);
                break;

            case FrameKind.ResyncRequired:
                OnResync(frame);
                break;

            case FrameKind.ReplayComplete:
                OnReplayComplete(frame, now);
                break;

            case FrameKind.Reconnect:
                if (frame.ReconnectReason == "too_many_connections")
                {
                    _evicted = true;
                    Interlocked.Increment(ref metrics.Evicted);
                }
                else
                {
                    _serverReconnectDelayMs = frame.ReconnectDelayMs;
                }

                break;

            default:
                break;
        }
    }

    private void Deliver(Guid conversation, long seq, Guid id, string? metadata, int path, long now)
    {
        RunMetrics metrics = context.Metrics;
        MessageRecord record = metrics.Registry.GetOrAdd((conversation, seq), static (_, messageId) => new MessageRecord(messageId), id);
        if (record.Id != id)
        {
            Interlocked.Increment(ref metrics.IdMismatches);
        }

        bool first;
        bool serverDuplicate = false;
        RepeatVerdict verdict = RepeatVerdict.Failure;
        bool exempt;
        lock (_gate)
        {
            exempt = _exemptActive && !_exemptExcept.Contains(conversation) && !_exemptDone.Contains(conversation);
            if (path == DeliveryPaths.Live && _replaying.Contains(conversation))
            {
                path = DeliveryPaths.LiveDuringReplay;
            }
            else if (path == DeliveryPaths.Replay)
            {
                _repeats.Replayed(conversation, seq);
            }

            if (!_ledgers.TryGetValue(conversation, out ConversationLedger? ledger))
            {
                long w0 = _sync.TryGetValue(conversation, out (long Seq, long Rev) known) ? known.Seq : seq - 1;
                ledger = new ConversationLedger(w0);
                _ledgers[conversation] = ledger;
            }

            first = ledger.Arrive(seq, now);
            if (first && path == DeliveryPaths.Http)
            {
                _httpFirst.Add((conversation, seq));
            }
            else if (!first && path != DeliveryPaths.Http)
            {
                // A WebSocket copy of a seq the client fetched itself is the client's overlap, not the server's.
                serverDuplicate = !_httpFirst.Contains((conversation, seq));
                if (serverDuplicate)
                {
                    verdict = _repeats.Repeat(conversation, seq, path, now, _replaying.Contains(conversation));
                }
            }

            if (ledger.HasHole)
            {
                MayHaveHoles = true;
            }
        }

        if (!first)
        {
            Interlocked.Increment(ref metrics.Duplicates[path]);
            if (serverDuplicate && verdict != RepeatVerdict.Pending)
            {
                metrics.Repeat(path, now, verdict);
            }

            return;
        }

        Interlocked.Increment(ref metrics.FirstArrivals[path]);
        metrics.Timeline.Add(path, now);
        if (!_moving)
        {
            metrics.UnmovedTimeline.Add(path, now);
        }

        record.FirstArrival(path, now, exempt);
        if (FrameCodec.TryReadMetadata(metadata, out string? run, out long intended, out int fileKind) && run == metrics.RunId)
        {
            if (record.Intended == 0)
            {
                record.Intended = intended;
                record.Steady = metrics.InSteady(intended);
            }

            if (metrics.InSteady(intended))
            {
                long latency = now - intended;
                metrics.DeliveryByPath[path].RecordTicks(latency);
                if (path == DeliveryPaths.Live)
                {
                    bool fanout = conversation == context.FanoutConversation;
                    if (fileKind != 0)
                    {
                        // M4: a file message's delivery is its own flow, never part of the base streams' numbers.
                        StreamKind fileStream = fileKind == 2 ? StreamKind.Upload : fanout ? StreamKind.FileFanout : StreamKind.FileChat;
                        metrics.Streams[(int)fileStream].LiveDelivery.RecordTicks(latency);
                    }
                    else
                    {
                        StreamKind stream = fanout ? StreamKind.Fanout : StreamKind.Chat;
                        metrics.Streams[(int)stream].LiveDelivery.RecordTicks(latency);
                        record.LiveLatency(latency);
                        if (context.Options.HasRev)
                        {
                            int phase = metrics.Rev.PhaseOf(intended);
                            (stream == StreamKind.Fanout ? metrics.Rev.FanoutLive : metrics.Rev.ChatLive)[phase].RecordTicks(latency);
                        }

                        metrics.Files?.LiveDelivery(stream, intended, latency);
                    }
                }
            }
        }
    }

    private void OnAck(ServerFrameView frame, long now)
    {
        if (frame.Rid is null || !Guid.TryParse(frame.Rid, out Guid rid))
        {
            return;
        }

        PendingSend pending;
        lock (_gate)
        {
            if (!_pending.Remove(rid, out pending))
            {
                return;
            }
        }

        pending.Done?.TrySetResult(true);
        RunMetrics metrics = context.Metrics;
        if (pending.Stream is StreamKind.Reaction or StreamKind.Edit)
        {
            OnChangeAck(pending, frame, now);
            return;
        }

        if (pending.Stream == StreamKind.Fanout && context.Options.HasRev)
        {
            context.Hot.Add(frame.AckId, this);
        }

        if (context.Options.HasRev && metrics.InSteady(pending.Intended))
        {
            int phase = metrics.Rev.PhaseOf(pending.Intended);
            metrics.Rev.Ack[phase][(int)pending.Stream].RecordTicks(now - pending.Intended);
            long written = pending.Written is { } mark ? Volatile.Read(ref mark.Value) : 0;
            if (written != 0)
            {
                metrics.Rev.AckFromWrite[phase][(int)pending.Stream].RecordTicks(now - written);
            }

            Interlocked.Increment(ref metrics.Rev.SendsAcked[phase]);
        }

        MessageRecord record = metrics.Registry.GetOrAdd((pending.Conversation, frame.AckSeq), static (_, messageId) => new MessageRecord(messageId), frame.AckId);
        if (record.Id != frame.AckId)
        {
            Interlocked.Increment(ref metrics.IdMismatches);
        }

        if (record.Intended == 0)
        {
            record.Intended = pending.Intended;
            record.Steady = metrics.InSteady(pending.Intended);
        }

        StreamMetrics stream = metrics.Streams[(int)pending.Stream];
        if (metrics.InSteady(pending.Intended))
        {
            stream.AckLatency.RecordTicks(now - pending.Intended);
            Interlocked.Increment(ref stream.Acked);
            if (pending.Stream is StreamKind.Fanout or StreamKind.Chat)
            {
                metrics.Files?.Ack(pending.Stream, pending.Intended, now - pending.Intended);
            }
        }

        if (pending.Stream is StreamKind.Fanout or StreamKind.Chat
            && pending.Intended >= Interlocked.Read(ref metrics.WaveSplitFrom) && pending.Intended < Interlocked.Read(ref metrics.WaveSplitTo))
        {
            metrics.WaveSplit[pending.Stream == StreamKind.Fanout ? 0 : 1][WaveAborted ? 1 : 0].RecordTicks(now - pending.Intended);
        }

        // Warm-up and steady state alike: a slow acknowledgement is placed in time (finding 3).
        stream.SlowAcks.Add(pending.Intended, now - pending.Intended);
    }

    /// <summary>The ack of an edit or reaction: its latency, and the (message, rev) its deliveries are matched by.</summary>
    private void OnChangeAck(PendingSend pending, ServerFrameView frame, long now)
    {
        RunMetrics metrics = context.Metrics;
        StreamMetrics stream = metrics.Streams[(int)pending.Stream];
        if (metrics.InSteady(pending.Intended))
        {
            stream.AckLatency.RecordTicks(now - pending.Intended);
            Interlocked.Increment(ref stream.Acked);
            int phase = metrics.Rev.PhaseOf(pending.Intended);
            metrics.Rev.Ack[phase][(int)pending.Stream].RecordTicks(now - pending.Intended);
            Interlocked.Increment(ref metrics.Rev.ChangesAcked[phase]);
        }

        stream.SlowAcks.Add(pending.Intended, now - pending.Intended);
        if (frame.AckRev > 0)
        {
            ChangeRecord change = metrics.Rev.Changes.GetOrAdd((pending.Message, frame.AckRev), static _ => new ChangeRecord());
            if (!change.SetIntended(pending.Intended, metrics.Rev, metrics))
            {
                Interlocked.Increment(ref metrics.Rev.RepeatAcks);
            }
        }
    }

    /// <summary>
    /// A MessageChanged frame: advances the conversation's contiguous rev watermark (what the next Hello's
    /// <c>sinceRev</c> carries) and, on the live path, times this run's change at this recipient.
    /// </summary>
    private void OnChanged(ServerFrameView frame, long now)
    {
        if (!context.Options.HasRev || frame.Rev <= 0)
        {
            return;
        }

        RunMetrics metrics = context.Metrics;
        Interlocked.Increment(ref metrics.Rev.ChangeFrames);
        AdvanceRev(frame.ConversationId, frame.Rev, frame.Rev);
        if (frame.Path is null)
        {
            metrics.Rev.Changes.GetOrAdd((frame.MessageId, frame.Rev), static _ => new ChangeRecord()).Arrive(now, metrics.Rev, metrics);
        }
    }

    /// <summary>
    /// Records revs [<paramref name="from"/>, <paramref name="to"/>] of a conversation as applied (a frame: one rev;
    /// a /changes page: its authoritative range) and moves the contiguous watermark over them.
    /// </summary>
    private void AdvanceRev(Guid conversation, long from, long to)
    {
        lock (_gate)
        {
            if (!_sync.TryGetValue(conversation, out (long Seq, long Rev) known))
            {
                return;
            }

            long rev = known.Rev;
            if (from <= rev + 1)
            {
                rev = Math.Max(rev, to);
            }
            else
            {
                if (!_revAbove.TryGetValue(conversation, out SortedSet<long>? above))
                {
                    above = [];
                    _revAbove[conversation] = above;
                }

                for (long r = from; r <= to && above.Count < 100_000; r++)
                {
                    above.Add(r);
                }
            }

            if (_revAbove.TryGetValue(conversation, out SortedSet<long>? pending))
            {
                while (pending.Count > 0 && pending.Min <= rev + 1)
                {
                    rev = Math.Max(rev, pending.Min);
                    pending.Remove(pending.Min);
                }

                if (pending.Count == 0)
                {
                    _revAbove.Remove(conversation);
                }
            }

            _sync[conversation] = (known.Seq, rev);
        }
    }

    /// <summary>
    /// After a reconnect or a <c>ResyncRequired</c> (rev scenario): every conversation whose <c>/sync</c> row has a
    /// newer <c>lastRev</c> than the watermark is read with <c>/changes</c> pages from the watermark (docs/protocol.md),
    /// as a client keeps its message states current; each page is counted and timed (the "/changes load" of §6).
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "An HTTP failure during recovery is counted, never fatal.")]
    private async Task FillChangesAsync(IEnumerable<SyncRow> rows, long deadline, CancellationToken cancellationToken)
    {
        RunMetrics metrics = context.Metrics;
        foreach (SyncRow row in rows)
        {
            for (int page = 0; page < 50; page++)
            {
                long since;
                lock (_gate)
                {
                    if (!_sync.TryGetValue(row.Id, out (long Seq, long Rev) known) || known.Rev >= row.LastRev)
                    {
                        break;
                    }

                    since = known.Rev;
                }

                Interlocked.Increment(ref metrics.Rev.ChangesRequests);
                try
                {
                    HttpOutcome<ChangesPage> result = await context.HttpFor(Endpoint).ChangesAsync(token, row.Id, since, 100, Stopwatch.GetTimestamp(), cancellationToken);
                    if (result.Status == HttpStatusCode.TooManyRequests && await RetryAfterAsync(result.RetryAfterMs, deadline, cancellationToken))
                    {
                        // The catch-up admission refused the page: the same page again (each attempt is a request).
                        page--;
                        continue;
                    }

                    if (!result.Ok)
                    {
                        Interlocked.Increment(ref result.Status == HttpStatusCode.TooManyRequests ? ref metrics.HttpRateLimited : ref metrics.Rev.ChangesErrors);
                        break;
                    }

                    metrics.Rev.ChangesHttp.RecordTicks(result.ElapsedTicks);
                    Interlocked.Add(ref metrics.Rev.ChangesMessages, result.Body!.Count);
                    AdvanceRev(row.Id, result.Body.RangeFromRev, result.Body.RangeToRev);
                    if (!result.Body.HasMore)
                    {
                        break;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    Interlocked.Increment(ref metrics.Rev.ChangesErrors);
                    break;
                }
            }
        }
    }

    private void OnError(ServerFrameView frame, TaskCompletionSource<bool> welcome)
    {
        RunMetrics metrics = context.Metrics;
        string code = frame.ErrorCode ?? "ERROR_CODE_UNSPECIFIED";
        if (code == "ERROR_CODE_UNAUTHENTICATED")
        {
            _unauthenticated = true;
        }

        if (!_welcomed)
        {
            _helloRefused = true;
            metrics.CountError("hello:" + code);
            welcome.TrySetResult(false);
            return;
        }

        if (frame.Rid is not null && Guid.TryParse(frame.Rid, out Guid rid))
        {
            PendingSend pending;
            bool found;
            lock (_gate)
            {
                found = _pending.Remove(rid, out pending);
            }

            if (found)
            {
                lock (_gate)
                {
                    _sendFailures.Add((pending.Intended, Stopwatch.GetTimestamp(), pending.Endpoint, code == "ERROR_CODE_RATE_LIMITED" ? 2 : 0));
                }

                pending.Done?.TrySetResult(false);

                // M4: the bind of a file message or an upload refused as unavailable (counted with the uploads' 503s).
                if (code == "ERROR_CODE_UNAVAILABLE" && pending.Stream is StreamKind.FileFanout or StreamKind.FileChat or StreamKind.Upload)
                {
                    metrics.Files?.CountUnavailable("bind");
                }
            }

            if (found && metrics.InSteady(pending.Intended))
            {
                StreamMetrics stream = metrics.Streams[(int)pending.Stream];
                Interlocked.Increment(ref code == "ERROR_CODE_RATE_LIMITED" ? ref stream.RateLimited : ref stream.Errors);
            }

            // P20 (hi) decision 1: a refusal of a send or change intended in the burst phase is counted by kind; only a
            // refusal the tool can place there by its own request is (one without a known rid stays outside and fails).
            if (context.Options.HasRev && context.Options.ReactBurstAt is not null && metrics.Rev.IsBurstRefusal(found, code, pending.Intended))
            {
                Interlocked.Increment(ref metrics.Rev.BurstRateLimited[(int)pending.Stream]);
            }
        }

        if (code == "ERROR_CODE_RATE_LIMITED")
        {
            Interlocked.Increment(ref metrics.WsRateLimited);
        }
        else
        {
            metrics.CountError(code);
        }
    }

    private void OnResync(ServerFrameView frame)
    {
        RunMetrics metrics = context.Metrics;
        long arrived = Stopwatch.GetTimestamp();
        HashSet<Guid>? only = null;
        if (frame.ResyncFull || frame.ConversationIds.Count == 0)
        {
            Interlocked.Increment(ref metrics.ResyncFull);
        }
        else
        {
            Interlocked.Increment(ref metrics.ResyncScoped);
            Interlocked.Add(ref metrics.ResyncConversations, frame.ConversationIds.Count);
            only = [.. frame.ConversationIds];
        }

        lock (_gate)
        {
            _resyncs.Add((arrived, Volatile.Read(ref _endpoint), only?.Count ?? 0));
            if (context.Options.HasRev)
            {
                Interlocked.Increment(ref metrics.Rev.Resyncs[metrics.Rev.PhaseOf(arrived)]);
            }

            if (only is null)
            {
                _replaying.Clear();
            }
            else
            {
                _replaying.ExceptWith(only);
            }
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(Random.Shared.Next(0, 1_001), context.Stopping.Token);
                await ReconcileAsync(only, 0, context.Stopping.Token);
            }
            catch (OperationCanceledException)
            {
                // Run over.
            }
        });
    }

    private void OnReplayComplete(ServerFrameView frame, long now)
    {
        var decided = new List<DecidedRepeat>();
        lock (_gate)
        {
            foreach ((Guid conversation, long? through) in frame.Cursors)
            {
                if (through is { } value && _ledgers.TryGetValue(conversation, out ConversationLedger? ledger))
                {
                    ledger.Authoritative(ledger.ProtocolWatermark + 1, value, now);
                }
            }

            // The bounds of the conversations whose cursor the client applies: still replaying (no ResyncRequired named them).
            _repeats.ReplayComplete(frame.Cursors, _replaying.Contains, decided);
            _replaying.Clear();
        }

        CountRepeats(decided);

        lock (_gate)
        {
            _current?.ReplayCompleted(now);
        }

        if (_awaitingReplay && _lastKill != 0)
        {
            context.Metrics.ReconnectReplay.RecordTicks(now - _lastKill);
        }

        _awaitingReplay = false;
    }

    private void CountRepeats(List<DecidedRepeat> decided)
    {
        foreach (DecidedRepeat repeat in decided)
        {
            context.Metrics.Repeat(repeat.Path, repeat.At, repeat.Verdict);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Background loops of a closed connection end quietly.")]
    private static async Task Quietly(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception)
        {
            // Already counted where it happened.
        }
    }

    /// <summary>
    /// One welcomed connection (events file, chaos driver): endpoint index, Welcome, close and its kind, the size of
    /// the Hello's resume set, <c>ReplayComplete</c>, and for a reconnect the recovery <c>/sync</c> (time of its last
    /// byte, status) and the end of its fills. Stopwatch ticks; 0 = did not happen.
    /// </summary>
    internal sealed class ConnectionRecord(int endpoint, long welcome, int resume)
    {
        private long _close;
        private int _closeKind = -1;
        private long _replay;
        private long _sync;
        private int _syncStatus;
        private long _recovered;

        public int Endpoint { get; } = endpoint;

        public long Welcome { get; } = welcome;

        public int Resume { get; } = resume;

        public long Close => Interlocked.Read(ref _close);

        public int CloseKind => Volatile.Read(ref _closeKind);

        public long Replay => Interlocked.Read(ref _replay);

        public long Sync => Interlocked.Read(ref _sync);

        public int SyncStatus => Volatile.Read(ref _syncStatus);

        public long RecoveredAt => Interlocked.Read(ref _recovered);

        public void Closed(long at, int kind)
        {
            Interlocked.Exchange(ref _close, at);
            Volatile.Write(ref _closeKind, kind);
        }

        public void ReplayCompleted(long at) => Interlocked.CompareExchange(ref _replay, at, 0);

        public void Synced(long at, int status)
        {
            Volatile.Write(ref _syncStatus, status);
            Interlocked.CompareExchange(ref _sync, at, 0);
        }

        public void Recovered(long at) => Interlocked.CompareExchange(ref _recovered, at, 0);
    }

    // Written (rev fan-out and chat sends only): the cell set when the frame is taken for writing (0 until then), for
    // the rev report's ack from the write. Outgoing carries the same cell.
    private readonly record struct PendingSend(long Intended, StreamKind Stream, Guid Conversation, int Endpoint, int Generation, Guid Message = default, StrongBox<long>? Written = null, TaskCompletionSource<bool>? Done = null, long Sequence = 0);

    /// <summary>Why a client that was never welcomed failed its last attempt (report <c>connections.neverWelcomedBy</c>).</summary>
    internal enum NotWelcomedCause
    {
        None,

        /// <summary>The WebSocket did not connect (the client's ports or transport, or no listener).</summary>
        Connect,

        /// <summary>The server answered the Hello with an error frame (not UNAUTHENTICATED).</summary>
        HelloRefused,

        /// <summary>No answer to the Hello within 30 s on an open socket.</summary>
        HelloUnanswered,

        /// <summary>The socket closed before any answer to the Hello (client transport or server: cannot be told).</summary>
        HelloClosed,

        /// <summary>The server answered UNAUTHENTICATED (the tool's token or the server's session check).</summary>
        Auth,
    }

    internal enum CloseKind
    {
        Stopped,
        ConnectFailed,
        HelloFailed,
        Uncontrolled,
        Draining,
        Evicted,
        Unauthenticated,

        /// <summary>Closed gracefully by a rehome (the chaos driver); reconnects to the home endpoint at once.</summary>
        Rehome,
    }
}
