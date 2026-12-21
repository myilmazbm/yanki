using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Yanki.Core.Calls;
using Yanki.Core.Diagnostics;
using Yanki.Core.Hosting;
using DomainSeatState = Yanki.Core.Domain.CallParticipantState;

namespace Yanki.Realtime.Hub.Delivery;

/// <summary>What the ring announcer needs of the node's delivery: who is connected here, and the person hint to them.</summary>
internal interface ICallLocalHints
{
    /// <summary>The people with at least one connection on this node.</summary>
    int ConnectedUsers { get; }

    /// <summary>Whether <paramref name="userId"/> has a connection on this node.</summary>
    bool IsConnected(Guid userId);

    /// <summary>
    /// The person hint of <paramref name="seat"/>'s person (their own state; the seat's request when they are seated) to
    /// that person's connections on this node only, nothing to the mesh. Nothing for a call whose room is not placed (P20)
    /// nor for a row that rings past its deadline. Returns the connections it was queued to.
    /// </summary>
    int TellLocal(CallSnapshot snapshot, CallSeat seat, DateTime now);
}

/// <summary>
/// M5 (P70; docs/protocol.md "Arama ipucu (T1)", the server's rule (i)): every <c>api</c> node rings its own connections
/// from SQL. Every <see cref="Interval"/> the node reads the calls with a ringing row (<see cref="ICallStore.ReadRingingPageAsync"/>,
/// paged over the ringing index, every ringing call, not the earliest few) and sends the person hint of each ringing row
/// (the call's version, the ring's present time left) to the connections <b>it</b> holds of that person. No claim, nothing
/// to the mesh: a callee rings while their connection stands, whichever node started the call and whatever the links
/// between the nodes do. As the protocol says: a row past its deadline is not announced, a call whose room is not placed
/// is announced to nobody (P20), seated people are not told again.
/// </summary>
/// <remarks>
/// <para><b>The ring's stop</b> (P70 b). The node remembers the rows it announced (call, person, and the call's place in
/// the index's order). A remembered row that the next pass covers and finds no longer ringing (accepted on another device,
/// declined, cancelled, rung out, the call ended) gets that person's present hint once, read with
/// <see cref="ICallStore.ReadAsync"/>, to this node's connections of that person; then it is forgotten. A row whose person
/// has no connection here any more is forgotten without a read. Only rows this node announced are ever told a stop. A
/// ring that reached a device here through the mesh link (the write's own hint) is announced and remembered by the next
/// pass; when the mesh reports the link lost (uncontrolled, or ended by a gap) before that pass, the node runs a pass at
/// once (<see cref="RequestPass"/>), so a row that rang through the link and still rings at that moment is remembered and
/// its stop is told. Not covered: a ring that came through the link and stopped before this node's next pass or that
/// immediate pass read it, when the stop's own hint was lost too (a link that died silently, noticed only after the
/// mesh's heartbeat time, or a gap that skipped the stop): nothing remembers that row, and its device rings until its
/// own deadline. The window is up to one <see cref="Interval"/> after the ring arrived plus the time the mesh needs to
/// notice the loss. In
/// ordinary operation this repeats what the write's own hint delivered: the client's version rule makes a repeat
/// harmless (rule 1), and a hint older than one the client already holds is ignored (its version is smaller). The memory
/// holds at most the ringing rows of people connected here (plus those whose person left since, until their ring stops)
/// and is cleared whenever the node has no connection or drains.</para>
/// <para><b>Bounds.</b> One pass at a time, every <see cref="Interval"/> from the previous pass's start (at least
/// <see cref="MinRest"/> after its end), on the node's <see cref="TimeProvider"/>. The read stops at the first page
/// boundary past <see cref="Budget"/>; the pass is then counted and logged as an overrun, and the next pass starts right
/// after the last call read (then wraps round to the start), so the calls it missed come first. A read that hangs is
/// cancelled at <see cref="HardLimit"/> (counted and logged the same way). A failing read is logged and counted, and the
/// next pass runs as usual. A hint that fails for one call is logged (5010) and the pass goes on with the next. A node with no connection, a draining node, and a node without the call store do not read.
/// The gap between two announcements of one call on a node is therefore <see cref="Interval"/> plus the difference of
/// the call's place in two passes (at most a pass's duration), within <c>CallContract.MaxReannounceSeconds</c> (5 s)
/// while a pass stays under 2 s; a call missed by an overrun waits one more pass.</para>
/// <para><b>Cost</b> (diagnostic; docs/data-model.md, the call jobs' paragraph): an idle pass is one seek of the empty
/// filtered index (1 statement, 0 reads); a ringing call costs its index row, its call row and its ringing rows on every
/// node that has a connection, every pass (the query does not depend on who is connected there): 300 ringing calls
/// 1 statement, 1,830 logical reads, 0.8 ms SQL CPU, 1.8 ms at p50; about 1,900 calls (half the callees on the node)
/// 4 statements, about 12,550 reads, 7.5 ms SQL CPU, 9.2 ms at p50 (200,000 ended calls in the table, which the read does
/// not touch). The index step was seen both as a seek and as a scan, with the same reads.</para>
/// </remarks>
internal sealed class CallRingAnnouncer
{
    /// <summary>From one pass's start to the next.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(3);

    /// <summary>The least rest after a pass's end (a pass longer than the interval does not run back to back).</summary>
    internal static readonly TimeSpan MinRest = TimeSpan.FromSeconds(1);

    /// <summary>The read stops at the first page boundary past this.</summary>
    internal static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(1_500);

    /// <summary>A pass's reads are cancelled at this.</summary>
    internal static readonly TimeSpan HardLimit = TimeSpan.FromSeconds(5);

    /// <summary>Calls per page of the ringing read.</summary>
    internal const int PageSize = 500;

    private readonly ICallLocalHints _local;
    private readonly Func<ICallStore?> _store;
    private readonly Func<bool> _draining;
    private readonly TimeProvider _time;
    private readonly CallRingMetrics? _metrics;
    private readonly ILogger _logger;

    // The rows this node announced: (call, person) → the call's ring deadline (its place in the index's order).
    private readonly Dictionary<(Guid Call, Guid User), DateTime> _told = [];
    private RingingCursor? _resume;
    private TaskCompletionSource _wake = NewWake();

    /// <summary>The node's announcer (DI): the call store and the drain are optional services of the node.</summary>
    public CallRingAnnouncer(CallHintPublisher hints, IServiceProvider services, TimeProvider time, CallRingMetrics metrics, ILogger<CallRingAnnouncer> logger)
        : this(
            hints,
            Lazy(services.GetService<ICallStore>),
            () => services.GetService<IDrainCoordinator>()?.IsDraining == true,
            time,
            metrics,
            logger)
    {
    }

    /// <summary>An announcer over the given seams (tests).</summary>
    internal CallRingAnnouncer(ICallLocalHints local, Func<ICallStore?> store, Func<bool> draining, TimeProvider time, CallRingMetrics? metrics, ILogger logger)
    {
        _local = local;
        _store = store;
        _draining = draining;
        _time = time;
        _metrics = metrics;
        _logger = logger;
    }

    /// <summary>The rows remembered as announced (tests).</summary>
    internal int Remembered => _told.Count;

    /// <summary>The node's loop: a pass every <see cref="Interval"/> until <paramref name="stopping"/>. Never throws but for that.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A background loop logs and goes on; the clients' read and the next pass restore a lost ring.")]
    public async Task RunAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            long started = _time.GetTimestamp();
            using (var limit = new CancellationTokenSource(HardLimit, _time))
            using (var pass = CancellationTokenSource.CreateLinkedTokenSource(stopping, limit.Token))
            {
                try
                {
                    await PassAsync(pass.Token);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    return;
                }
                catch (OperationCanceledException)
                {
                    _metrics?.Pass("overrun");
                    long limitMs = (long)HardLimit.TotalMilliseconds;
                    CallHintLog.AnnounceCancelled(_logger, limitMs);
                }
                catch (Exception ex)
                {
                    _metrics?.Pass("failed");
                    CallHintLog.AnnounceFailed(_logger, ex);
                }
            }

            TimeSpan rest = Interval - _time.GetElapsedTime(started);
            if (rest < MinRest)
            {
                rest = MinRest;
            }

            // The rest ends early when a pass is requested (a mesh link dropped); a request made during the pass counts.
            TaskCompletionSource wake = Volatile.Read(ref _wake);
            using (var resting = CancellationTokenSource.CreateLinkedTokenSource(stopping))
            {
                Task delay = Task.Delay(rest, _time, resting.Token);
                Task first = await Task.WhenAny(delay, wake.Task);
                await resting.CancelAsync();
                if (stopping.IsCancellationRequested)
                {
                    return;
                }

                if (first == wake.Task)
                {
                    Interlocked.CompareExchange(ref _wake, NewWake(), wake);
                }
            }
        }
    }

    /// <summary>
    /// Runs a pass now instead of at the end of the rest (the loop's next turn): when a mesh link drops
    /// (<see cref="CallLinkRepair"/>), so the rows that rang here through the link just before it went are read and
    /// remembered while they still ring, and their stop is told if they stop while the link is down. Never waits.
    /// </summary>
    internal void RequestPass() => Volatile.Read(ref _wake).TrySetResult();

    private static TaskCompletionSource NewWake() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>One pass: the re-announce to this node's connections, then the stops of the rows that no longer ring.</summary>
    internal async Task<AnnouncePass> PassAsync(CancellationToken cancellationToken)
    {
        if (_store() is not { } store || _draining() || _local.ConnectedUsers == 0)
        {
            // Nothing to tell here. A connection that comes back reads its calls (the client's rule 6).
            _told.Clear();
            _resume = null;
            return AnnouncePass.Idle;
        }

        long started = _time.GetTimestamp();
        RingingCursor? start = _resume;
        RingingCursor? cursor = start;
        RingingCursor? last = null;
        bool wrapped = false;
        bool complete = false;
        int calls = 0;
        int announced = 0;
        var seen = new HashSet<(Guid Call, Guid User)>();
        while (!complete)
        {
            IReadOnlyList<RingingRead> page = await store.ReadRingingPageAsync(cursor, PageSize, cancellationToken);
            DateTime now = _time.GetUtcNow().UtcDateTime;
            foreach (RingingRead read in page)
            {
                if (wrapped && start is not null && RingingCursor.Compare(read.Key.RingDeadline, read.Key.CallId, start) > 0)
                {
                    // Round the index once: this call was read at the start of the pass.
                    complete = true;
                    break;
                }

                calls++;
                last = read.Key;
                announced += Announce(read, now, seen);
            }

            if (complete)
            {
                break;
            }

            if (page.Count < PageSize)
            {
                if (start is null || wrapped)
                {
                    complete = true;
                    break;
                }

                // The end of the index: on from its start up to where this pass began.
                wrapped = true;
                cursor = null;
                continue;
            }

            cursor = page[^1].Key;
            if (_time.GetElapsedTime(started) >= Budget)
            {
                break;
            }
        }

        _resume = complete ? null : last;
        int stops = await TellStopsAsync(store, seen, complete, start, last, wrapped, cancellationToken);
        double elapsedMs = _time.GetElapsedTime(started).TotalMilliseconds;
        if (complete)
        {
            _metrics?.Pass("ok");
        }
        else
        {
            _metrics?.Pass("overrun");
            long budgetMs = (long)Budget.TotalMilliseconds;
            CallHintLog.AnnounceOverran(_logger, budgetMs, calls);
        }

        _metrics?.Action("reannounced", announced);
        _metrics?.Action("ring_stop_told", stops);
        if (_logger.IsEnabled(LogLevel.Debug) && calls + stops > 0)
        {
            CallHintLog.AnnouncePass(_logger, calls, announced, stops, elapsedMs);
        }

        return new AnnouncePass(Read: true, complete, calls, announced, stops);
    }

    /// <summary>The ringing rows of one call to this node's connections; returns the hints sent.</summary>
    private int Announce(RingingRead read, DateTime now, HashSet<(Guid Call, Guid User)> seen)
    {
        CallSnapshot call = read.Call;
        int sent = 0;
        bool placed = CallHintPublisher.Announced(call);
        foreach (CallSeat seat in call.Participants)
        {
            if (seat.State != DomainSeatState.Ringing)
            {
                continue;
            }

            (Guid, Guid) key = (call.CallId, seat.UserId);
            if (_told.ContainsKey(key))
            {
                seen.Add(key);
            }

            // P20: an unplaced call is told to nobody. A row past its deadline is not told (the deadline's write tells
            // its person that the ring was missed; a remembered row then gets its stop).
            if (!placed || CallHintPublisher.RingOver(call, seat, now) || !_local.IsConnected(seat.UserId))
            {
                continue;
            }

            if (TryTellLocal(call, seat, now) > 0)
            {
                sent++;
                _told[key] = read.Key.RingDeadline;
                seen.Add(key);
            }
        }

        return sent;
    }

    /// <summary>
    /// The remembered rows that this pass covered and did not find ringing: each person's present hint once, then forgotten.
    /// </summary>
    private async Task<int> TellStopsAsync(
        ICallStore store,
        HashSet<(Guid Call, Guid User)> seen,
        bool complete,
        RingingCursor? start,
        RingingCursor? last,
        bool wrapped,
        CancellationToken cancellationToken)
    {
        if (_told.Count == seen.Count)
        {
            return 0;
        }

        var stopped = new Dictionary<Guid, List<Guid>>();
        foreach (KeyValuePair<(Guid Call, Guid User), DateTime> row in _told)
        {
            if (!seen.Contains(row.Key) && (complete || Covered(row.Value, row.Key.Call, start, last, wrapped)))
            {
                if (!stopped.TryGetValue(row.Key.Call, out List<Guid>? users))
                {
                    stopped[row.Key.Call] = users = [];
                }

                users.Add(row.Key.User);
            }
        }

        int told = 0;
        foreach ((Guid callId, List<Guid> users) in stopped)
        {
            if (!users.Exists(_local.IsConnected))
            {
                // Nobody of theirs is here any more: nothing to tell.
                users.ForEach(u => _told.Remove((callId, u)));
                continue;
            }

            CallSnapshot? call = await store.ReadAsync(callId, cancellationToken);
            DateTime now = _time.GetUtcNow().UtcDateTime;
            foreach (Guid user in users)
            {
                CallSeat? seat = call?.SeatOf(user);
                if (call is not null && seat is not null && seat.State == DomainSeatState.Ringing && call.IsLive)
                {
                    // Still ringing after all (a row the read raced with, or one past its deadline the deadline's write has
                    // not reached yet): the next pass looks again.
                    continue;
                }

                _told.Remove((callId, user));
                if (call is not null && seat is not null && _local.IsConnected(user) && TryTellLocal(call, seat, now) > 0)
                {
                    told++;
                }
            }
        }

        return told;
    }

    /// <summary>
    /// One person hint to this node's connections. A failure (encoding, queuing) is logged and the hint dropped, as the
    /// write's own hint does: one call that fails every time never stops the pass, its later calls or the stops.
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "One call's failure never stops the pass; the next pass and the clients' read restore a lost hint.")]
    private int TryTellLocal(CallSnapshot call, CallSeat seat, DateTime now)
    {
        try
        {
            return _local.TellLocal(call, seat, now);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            CallHintLog.PublishFailed(_logger, call.CallId, ex);
            return 0;
        }
    }

    /// <summary>Whether a call at (<paramref name="deadline"/>,<paramref name="callId"/>) lies in the part of the index an unfinished pass read.</summary>
    private static bool Covered(DateTime deadline, Guid callId, RingingCursor? start, RingingCursor? last, bool wrapped)
    {
        if (last is null)
        {
            return false;
        }

        bool afterStart = start is null || RingingCursor.Compare(deadline, callId, start) > 0;
        bool upToLast = RingingCursor.Compare(deadline, callId, last) <= 0;
        return wrapped ? afterStart || upToLast : afterStart && upToLast;
    }

    private static Func<ICallStore?> Lazy(Func<ICallStore?> factory)
    {
        var lazy = new Lazy<ICallStore?>(factory);
        return () => lazy.Value;
    }
}

/// <summary>What one pass of <see cref="CallRingAnnouncer"/> did.</summary>
/// <param name="Read">The pass read (false: no connection here, draining, or no call store).</param>
/// <param name="Complete">The pass covered every ringing call (false: it stopped at its budget).</param>
/// <param name="Calls">The calls read.</param>
/// <param name="Announced">The person hints sent (one per ringing row of a person connected here).</param>
/// <param name="Stops">The stops told.</param>
internal sealed record AnnouncePass(bool Read, bool Complete, int Calls, int Announced, int Stops)
{
    /// <summary>A pass that did not read.</summary>
    public static AnnouncePass Idle { get; } = new(false, true, 0, 0, 0);
}

/// <summary>
/// The announcer's counts on the call jobs' meter and instruments (<c>Yanki.Server</c>'s <c>CallJobsMetrics</c>: the same
/// meter name, instrument names, units and descriptions, so the meter factory and the meter hand back the same
/// instruments): <c>yanki.calls.jobs.passes{job=announce}</c> and <c>yanki.calls.jobs.actions{action=reannounced|ring_stop_told}</c>,
/// per node.
/// </summary>
internal sealed class CallRingMetrics
{
    private readonly Counter<long> _passes;
    private readonly Counter<long> _actions;

    public CallRingMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        Meter meter = meterFactory.Create(YankiInstruments.Meters.CallJobs);
        _passes = meter.CreateCounter<long>("yanki.calls.jobs.passes", "{pass}", "Call job passes, by job and result.");
        _actions = meter.CreateCounter<long>("yanki.calls.jobs.actions", "{action}", "What the call job passes did, by action.");
    }

    /// <summary>One pass that read ended (<c>ok</c>, <c>overrun</c>, <c>failed</c>).</summary>
    public void Pass(string result) =>
        _passes.Add(1, new KeyValuePair<string, object?>("job", "announce"), new KeyValuePair<string, object?>("result", result));

    /// <summary>A pass did <paramref name="count"/> of <paramref name="action"/>.</summary>
    public void Action(string action, int count)
    {
        if (count > 0)
        {
            _actions.Add(count, new KeyValuePair<string, object?>("action", action));
        }
    }
}

/// <summary>Runs the node's <see cref="CallRingAnnouncer"/> (<c>api</c> nodes).</summary>
internal sealed class CallRingAnnouncerService(CallRingAnnouncer announcer) : BackgroundService
{
    /// <inheritdoc />
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => announcer.RunAsync(stoppingToken);
}
