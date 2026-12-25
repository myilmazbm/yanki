using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Cluster.V1;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Hosting;
using Yanki.Core.Ids;
using Yanki.Realtime.Contracts;

namespace Yanki.Realtime.Cluster;

/// <summary>
/// The gRPC full mesh as <see cref="IClusterBus"/> (plan T9, T3 i; docs/protocol.md "Mesh (M2)"; docs/cluster.md).
/// It keeps one stream per peer pair (the lower node id dials), numbers durable frames per peer with
/// <c>link_seq</c>, sends through a bounded per-peer queue that never blocks the publisher, measures clock skew,
/// carries presence, and turns every link incident into a <see cref="ClusterLinkEvent"/> with the catch-up window
/// the protocol defines. Peers come from <c>cluster_nodes</c> (<see cref="UpdateMembership"/>); identity comes from
/// mutual TLS only (<see cref="MeshPeerCertificatePolicy"/>, both directions).
/// </summary>
/// <remarks>
/// Concurrency: <see cref="Publish"/> reads a copy-on-write peer array and takes each peer's lock for the
/// numbering and the enqueue only; link events are raised outside every lock. Lock order: the peer table, then a
/// peer.
/// </remarks>
internal sealed class MeshNode : IClusterBus, IDisposable
{
    /// <summary>Largest mesh message (a presence snapshot of every user of a large node fits).</summary>
    public const int MaxMessageBytes = 16 * 1024 * 1024;

    /// <summary>Reads of the local lists for one presence snapshot before it is queued as read or put off.</summary>
    internal const int SnapshotReads = 9;

    /// <summary>How long a snapshot no read of which stayed clear of a delta waits before it is read again.</summary>
    internal const long SnapshotRetryMs = 1_000;

    /// <summary>The leave grace (docs/cluster.md "Kontrollü ayrılma"): the web server stays up this long after the leave.</summary>
    internal const int LeaveGraceMs = 500;

    private readonly ClusterOptions _options;
    private readonly INodeInfo _node;

    // M3 (P1): the level announced in NodeHello and the floor a peer's must reach; 0 where no level is registered.
    private readonly int _featureLevel;
    private readonly TimeProvider _time;
    private readonly MeshPeerCertificatePolicy _policy;
    private readonly ILogger<MeshNode> _logger;
    private readonly IServiceProvider _services;
    private readonly Lock _peersGate = new();
    private readonly Dictionary<string, MeshPeer> _peers = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource _subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly long _ownStartMs;
    private readonly LogRateGate _maintenanceGate;
    private MeshPeer[] _peerArray = [];
    private IClusterReceiver? _handler;
    private volatile bool _started;
    private volatile bool _stopping;
    private volatile bool _killed;
    private int _disposed;
    private int _byeSaid;
    private int _acceptedEndsSent;
    private int _graceHeld;

    public MeshNode(
        IOptions<ClusterOptions> options,
        INodeInfo node,
        TimeProvider timeProvider,
        MeshPeerCertificatePolicy policy,
        MeshMetrics metrics,
        ILogger<MeshNode> logger,
        IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        _node = node;
        _featureLevel = (services.GetService(typeof(NodeFeatureLevel)) as NodeFeatureLevel)?.Level ?? 0;
        _time = timeProvider;
        _maintenanceGate = new LogRateGate(TimeSpan.FromMinutes(1), timeProvider);
        _policy = policy;
        Metrics = metrics;
        _logger = logger;
        _services = services;

        // Chosen at process start from the process's one monotonic id source: every id this process makes later
        // (message ids, event ids) is later than it, which is what the peers' Established bound rests on.
        Incarnation = UuidV7.Shared.Next().ToString("D");
        long incarnationMs = UuidV7.TimeOf(Guid.Parse(Incarnation)).ToUnixTimeMilliseconds();
        _ownStartMs = Math.Min(node.StartedAt.ToUnixTimeMilliseconds(), incarnationMs);
    }

    /// <summary>This process's incarnation (<c>NodeHello.incarnation</c>).</summary>
    public string Incarnation { get; }

    public MeshMetrics Metrics { get; }

    /// <summary>Fault injection for tests; null in production.</summary>
    public MeshFaults? Faults { get; set; }

    /// <summary>The process died without leaving (tests): no NodeBye, no registry removal.</summary>
    public bool IsKilled => _killed;

    /// <summary>The leave started (<see cref="LeaveAsync"/>): no new link, no registry heartbeat.</summary>
    public bool IsStopping => _stopping;

    /// <summary>Unnumbered frames (heartbeats, their answers) fit while the queue is not full.</summary>
    public int ControlLimit => _options.PeerQueueCapacity;

    /// <summary>Ephemeral frames are dropped once three quarters of the queue are taken, so durable frames keep room.</summary>
    private int EphemeralLimit => _options.PeerQueueCapacity - (_options.PeerQueueCapacity / 4);

    public long NowMs() => _time.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>The clock of the links' own waits.</summary>
    internal TimeProvider Time => _time;

    /// <inheritdoc />
    public IDisposable Subscribe(IClusterReceiver handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (Interlocked.CompareExchange(ref _handler, handler, null) is not null)
        {
            throw new InvalidOperationException("The cluster bus already has a subscriber.");
        }

        _subscribed.TrySetResult();
        return new Subscription(this, handler);
    }

    /// <inheritdoc />
    public void Publish(ClusterEvent clusterEvent)
    {
        if (clusterEvent is null)
        {
            return;
        }

        MeshPeer[] peers = Volatile.Read(ref _peerArray);
        Publish? publish = null;
        string kind = MeshMetrics.KindTag(clusterEvent);
        foreach (MeshPeer peer in peers)
        {
            if (Volatile.Read(ref peer.Link) is null)
            {
                continue;
            }

            publish ??= ToPublish(clusterEvent);
            Enqueue(peer, new MeshFrame { Publish = publish }, clusterEvent.Ephemeral, kind);
        }
    }

    /// <inheritdoc />
    public void CatchUpRunStarted(ClusterLinkEvent linkEvent, DateTime startedUtc)
    {
        ArgumentNullException.ThrowIfNull(linkEvent);
        MeshPeer? peer;
        lock (_peersGate)
        {
            _peers.TryGetValue(linkEvent.PeerNodeId, out peer);
        }

        if (peer is null)
        {
            return;
        }

        long startedMs = new DateTimeOffset(DateTime.SpecifyKind(startedUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        lock (peer.Gate)
        {
            // Only the run whose bound is still the next periodic run's base; a later event replaced an older one.
            if (ReferenceEquals(peer.RunAwaitingStart, linkEvent))
            {
                peer.RunAwaitingStart = null;
                if (peer.LastRunUpperMs is { } upper && startedMs > upper)
                {
                    peer.LastRunUpperMs = startedMs;
                }
            }
        }
    }

    /// <inheritdoc />
    public void PublishPresence(ClusterPresence presence)
    {
        if (presence is null || presence.IsEmpty)
        {
            return;
        }

        MeshPeer[] peers = Volatile.Read(ref _peerArray);
        NodePresence? frame = null;
        foreach (MeshPeer peer in peers)
        {
            if (Volatile.Read(ref peer.Link) is null)
            {
                continue;
            }

            frame ??= PresenceFrame(snapshot: false, presence);
            Enqueue(peer, new MeshFrame { Presence = frame }, ephemeral: false, "presence", presenceDelta: true);
        }
    }

    /// <summary>Allows links (the hosted service calls it once the mesh is configured).</summary>
    public void Start() => _started = true;

    /// <summary>
    /// The accepting side of a stream (<see cref="MeshStreamService"/>). Refuses before reading anything when the
    /// transport identity is not on the allow-list; nothing an unauthenticated peer sends is ever read.
    /// </summary>
    public async Task AcceptAsync(IAsyncStreamReader<MeshFrame> requestStream, IServerStreamWriter<MeshFrame> responseStream, ServerCallContext context)
    {
        HttpContext http = context.GetHttpContext();
        // The listener's TLS callback applies the same policy; this check makes the stream itself never depend on it.
        if (!_policy.Accept(http.Connection.ClientCertificate, chain: null, SslPolicyErrors.None, MeshCertificatePurpose.Client, _logger))
        {
            throw new RpcException(new Status(StatusCode.Unauthenticated, "The peer is not authenticated."));
        }

        if (!_started || _stopping || _killed || Volatile.Read(ref _byeSaid) != 0 || !_subscribed.Task.IsCompleted)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "The mesh is not accepting links."));
        }

        NodeHello hello;
        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken))
        {
            connectCts.CancelAfter(_options.ConnectTimeoutMs);
            if (!await requestStream.MoveNext(connectCts.Token))
            {
                return;
            }

            if (requestStream.Current.BodyCase != MeshFrame.BodyOneofCase.Hello)
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "NodeHello expected."));
            }

            hello = requestStream.Current.Hello;
        }

        string? reason = MeshHandshake.Validate(hello, _node, _featureLevel, _options.ClusterId, expectedNodeId: null, out Guid incarnation);
        if (reason is null && !MeshHandshake.IsDialer(hello.NodeId, _node.NodeId))
        {
            reason = "direction";
        }

        if (reason is null && Faults?.IsPartitioned(hello.NodeId) == true)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "Partitioned."));
        }

        if (reason is not null)
        {
            MeshLog.HandshakeRefused(_logger, hello.NodeId, reason);
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "The handshake was refused."));
        }

        MeshPeer peer = GetOrAddPeer(hello.NodeId);
        MeshLink? link = await AttachAsync(
            peer,
            hello,
            incarnation,
            dialer: false,
            requestStream,
            responseStream,
            completeWrites: null,
            abortTransport: http.Abort,
            context.CancellationToken);
        if (link is null)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "The link was not attached."));
        }

        await link.Completion;
    }

    /// <summary>
    /// Applies a membership refresh (<c>cluster_nodes</c>, alive by the database clock): new peers are dialed (when
    /// this node is the dialer of the pair); a peer that left the list and has no link is no longer dialed and its
    /// incarnation is reported gone. A peer whose incarnation is known stays in the table, not alive: if the same
    /// process comes back (a host outage longer than the alive window), its link is <c>Restored</c> from the bound of
    /// the drop, not <c>Established</c> from the process start. A peer never linked is forgotten.
    /// </summary>
    public void UpdateMembership(IReadOnlyList<ClusterNodeInfo> nodes)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        long now = NowMs();
        var alive = new HashSet<string>(StringComparer.Ordinal);
        var toDial = new List<MeshPeer>();
        var gone = new List<(MeshPeer Peer, string Incarnation)>();

        lock (_peersGate)
        {
            foreach (ClusterNodeInfo node in nodes)
            {
                // Peers are the other api nodes that run the mesh listener: a row with port 0 is a node without it (the
                // mesh is off there; NodeRecordService), which is neither dialed nor waited for.
                if (string.Equals(node.NodeId, _node.NodeId, StringComparison.Ordinal) || (node.Roles & NodeRole.Api) == 0
                    || node.GrpcPort <= 0)
                {
                    continue;
                }

                alive.Add(node.NodeId);
                MeshPeer peer = GetOrAddPeerLocked(node.NodeId);
                lock (peer.Gate)
                {
                    if (!peer.Alive && peer.FirstSeenMs != 0 && node.StartedAt != peer.RowStartedAt)
                    {
                        // A kept peer is back under a new row (a new process): its periodic catch-up starts now, its
                        // first link brings the window of its start (Established).
                        peer.FirstSeenMs = now;
                        peer.LastRunUpperMs = null;
                        peer.RunAwaitingStart = null;
                    }

                    peer.Alive = true;
                    peer.HostName = node.HostName;
                    peer.Port = node.GrpcPort;
                    if (peer.Departed && peer.DepartedRowLastSeenAt is null && node.StartedAt == peer.DepartedRowStartedAt)
                    {
                        // The first refresh after NodeBye: the departed process heartbeats no more, so its row stands still.
                        peer.DepartedRowLastSeenAt = node.LastSeenAt;
                    }
                    else if (peer.Departed && (node.StartedAt != peer.DepartedRowStartedAt || node.LastSeenAt > peer.DepartedRowLastSeenAt))
                    {
                        // A new process registered under the same node id after the old one said NodeBye (a new row, or
                        // the old row heartbeating again when the old process could not remove it).
                        peer.Departed = false;
                        peer.FirstSeenMs = now;
                        peer.LastRunUpperMs = null;
                        peer.RunAwaitingStart = null;
                    }

                    peer.RowStartedAt = node.StartedAt;
                    if (peer.FirstSeenMs == 0)
                    {
                        peer.FirstSeenMs = now;
                    }

                    if (peer.IsDialer && peer.DialCts is null && !_stopping && !_killed)
                    {
                        peer.DialCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                        toDial.Add(peer);
                    }
                }
            }

            foreach (MeshPeer peer in _peers.Values.ToArray())
            {
                if (alive.Contains(peer.NodeId))
                {
                    continue;
                }

                lock (peer.Gate)
                {
                    peer.Alive = false;
                    if (peer.Link is not null)
                    {
                        // Its link is up, so it is alive whatever its row says; it is judged again when the link ends.
                        continue;
                    }

                    if (peer.Incarnation is not null && !peer.GoneRaised)
                    {
                        peer.GoneRaised = true;
                        gone.Add((peer, peer.Incarnation));
                    }

                    StopDialLocked(peer);
                    if (peer.Incarnation is not null)
                    {
                        // Kept for a return of the same process (Restored from the drop's bound, see the summary).
                        continue;
                    }
                }

                _peers.Remove(peer.NodeId);
            }

            Volatile.Write(ref _peerArray, [.. _peers.Values]);
        }

        foreach (MeshPeer peer in toDial)
        {
            CancellationToken token = peer.DialCts!.Token;
            _ = Task.Run(() => DialLoopAsync(peer, token), CancellationToken.None);
        }

        foreach ((MeshPeer peer, string incarnation) in gone)
        {
            MeshLog.PeerGone(_logger, peer.NodeId, "not_alive");
            RaisePeerGone(incarnation);
        }
    }

    /// <summary>Whether <paramref name="nodeId"/> is in the peer table (tests).</summary>
    internal bool HasPeer(string nodeId)
    {
        lock (_peersGate)
        {
            return _peers.ContainsKey(nodeId);
        }
    }

    /// <summary>
    /// The periodic work: heartbeats into every link queue, link timeouts, and the catch-up tick for peers alive in
    /// <c>cluster_nodes</c> but unreachable. One peer's failure is logged and the others get their turn.
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "One peer's failure must not cost the other links their heartbeats and time limits; it is logged.")]
    public void Maintain()
    {
        if (!_started || _stopping || _killed)
        {
            return;
        }

        long now = NowMs();
        bool subscribed = _subscribed.Task.IsCompleted;
        foreach (MeshPeer peer in Volatile.Read(ref _peerArray))
        {
            try
            {
                MaintainPeer(peer, now, subscribed);
            }
            catch (Exception ex)
            {
                MaintenanceFailed(peer.NodeId, ex);
            }
        }
    }

    /// <summary>
    /// Logs a failed piece of the periodic work (<paramref name="peerNodeId"/>, or "(all)" for the whole tick), at most
    /// once a minute for the node: the work runs several times a second.
    /// </summary>
    internal void MaintenanceFailed(string peerNodeId, Exception exception)
    {
        if (_maintenanceGate.TryEnter(out long suppressed))
        {
            MeshLog.MaintenanceFailed(_logger, peerNodeId, suppressed, exception);
        }
    }

    private void MaintainPeer(MeshPeer peer, long now, bool subscribed)
    {
        MeshLink? timedOut = null;
        MeshLink? partitioned = null;
        MeshLink? snapshotDue = null;
        ClusterLinkEvent? tick = null;
        lock (peer.Gate)
        {
            MeshLink? link = peer.Link;
            if (link is not null)
            {
                if (Faults?.IsPartitioned(peer.NodeId) == true)
                {
                    partitioned = link;
                }
                else if (now - link.LastReceiveMs > _options.LinkTimeoutMs)
                {
                    timedOut = link;
                }
                else if (now - link.LastHeartbeatSentMs >= _options.HeartbeatIntervalMs)
                {
                    link.SendHeartbeat(now, peer.LastLinkSeq, ControlLimit);
                }

                if (link.SnapshotRetryAtMs is { } retryAt && now >= retryAt && partitioned is null && timedOut is null)
                {
                    // Read outside the locks (QueuePresenceSnapshot), which sets the mark again if this read is not clear either.
                    // Until then the mark stands, so a read that fails is tried again.
                    link.SnapshotRetryAtMs = now + SnapshotRetryMs;
                    snapshotDue = link;
                }
            }
            else if (subscribed && peer.Alive && !peer.Departed)
            {
                // A peer never reached is first given the time of one dial attempt (a cluster that starts would
                // otherwise run a catch-up for every peer before the first links are up).
                long since = peer.LastRunUpperMs ?? peer.FirstSeenMs;
                long due = peer.LastRunUpperMs is null
                    ? Math.Max(_options.UnreachableCatchUpIntervalMs, _options.ConnectTimeoutMs)
                    : _options.UnreachableCatchUpIntervalMs;
                if (since > 0 && now - since >= due)
                {
                    tick = new ClusterLinkEvent(peer.NodeId, peer.Incarnation ?? string.Empty, ClusterLinkEventKind.Unreachable,
                        new CatchUpWindow(ToUtc(since - EffectiveMarginMs(peer))));

                    // Provisional: the run records its start as its upper bound (CatchUpRunStarted).
                    peer.LastRunUpperMs = now;
                    peer.RunAwaitingStart = tick;
                }
            }
        }

        partitioned?.Terminate(MeshLinkEndReason.Transport);
        timedOut?.Terminate(MeshLinkEndReason.Timeout);
        if (snapshotDue is not null)
        {
            QueuePresenceSnapshot(peer, snapshotDue, retry: true);
        }
        if (tick is not null)
        {
            MeshLog.Unreachable(_logger, peer.NodeId, tick.CatchUp!.Value.FromUtc);
            RaiseLinkEvent(tick);
        }
    }

    /// <summary>
    /// Announces the leave (drain start, or the start of the stop): <c>NodeBye</c> goes into every link queue behind
    /// what is already queued. The links keep carrying events after it, so what connections still publish during the
    /// drain reaches the peers live; no new link is attached from now on. Idempotent.
    /// </summary>
    public void SayBye()
    {
        if (_killed || Interlocked.Exchange(ref _byeSaid, 1) != 0)
        {
            return;
        }

        foreach (MeshPeer peer in Volatile.Read(ref _peerArray))
        {
            lock (peer.Gate)
            {
                peer.Link?.QueueBye(_node.NodeId);
            }
        }
    }

    /// <summary>
    /// Leaves the cluster (the host is stopping): after <see cref="SayBye"/>, every link stops taking frames, its writer
    /// drains the queue and ends this side of the stream cleanly, then the link closes. A peer raises no catch-up for a
    /// link that ends cleanly after <c>NodeBye</c>. A link that cannot flush within <paramref name="flushTimeout"/> is
    /// reset, and that peer catches up.
    /// </summary>
    public async Task LeaveAsync(TimeSpan flushTimeout)
    {
        if (_killed || _stopping)
        {
            return;
        }

        SayBye();
        _stopping = true;
        await _lifetime.CancelAsync();

        var links = new List<MeshLink>();
        foreach (MeshPeer peer in Volatile.Read(ref _peerArray))
        {
            lock (peer.Gate)
            {
                StopDialLocked(peer);
                if (peer.Link is { } link)
                {
                    link.CloseWrites();
                    links.Add(link);
                }
            }
        }

        long started = _time.GetTimestamp();
        try
        {
            await Task.WhenAll(links.Select(static l => l.WriteCompletion)).WaitAsync(flushTimeout, _time);
        }
        catch (TimeoutException)
        {
            // A slow peer: its link is reset below and it catches up.
        }

        // A dialed link's call is disposed when the link ends, which resets the stream: wait (within the same timeout)
        // until the peer has read the end of the stream and answered with its own, so it sees the clean end.
        Task[] dialed = [.. links.Where(static l => l.Dialer && l.WriteCompletion.IsCompletedSuccessfully).Select(static l => l.Completion)];
        TimeSpan left = flushTimeout - _time.GetElapsedTime(started);
        if (dialed.Length > 0 && left > TimeSpan.Zero)
        {
            try
            {
                await Task.WhenAll(dialed).WaitAsync(left, _time);
            }
            catch (TimeoutException)
            {
                // The link is ended below.
            }
        }

        // Links this node accepted whose clean end went out: their dialers read that end over this node's web server.
        Volatile.Write(ref _acceptedEndsSent, links.Count(static l => !l.Dialer && l.WriteCompletion.IsCompletedSuccessfully));
        foreach (MeshLink link in links)
        {
            link.Terminate(MeshLinkEndReason.Leave);
        }

        MeshLog.Left(_logger, links.Count);
        Faults?.AfterLeave?.Invoke();
    }

    /// <summary>
    /// After <see cref="LeaveAsync"/>: keeps the host's stop (and so this node's web server) waiting for
    /// <see cref="LeaveGraceMs"/>, so that a peer that dialed this node reads the <c>NodeBye</c> and the clean end it was
    /// sent before the web server closes the connection (a stream whose connection closed is unreadable to the dialer,
    /// and its end then counts as uncontrolled: docs/protocol.md "Mesh (M2)"). Nothing to wait for, and no wait, when
    /// the leave ended no accepted link cleanly, when the leave did not run or the node was killed; once per process;
    /// ends at once when <paramref name="cancellationToken"/> (the host's forced stop) fires.
    /// </summary>
    public async Task HoldListenerAfterLeaveAsync(CancellationToken cancellationToken)
    {
        if (!_stopping || _killed || Volatile.Read(ref _acceptedEndsSent) == 0 || Interlocked.Exchange(ref _graceHeld, 1) != 0)
        {
            return;
        }

        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(LeaveGraceMs), _time, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // The stop is forced: the web server closes now, and a peer that has not read the end catches up.
        }
    }

    /// <summary>Simulates the death of this node's process (tests): links reset, nothing said, nothing removed.</summary>
    public void Kill()
    {
        _killed = true;
        _lifetime.Cancel();
        foreach (MeshPeer peer in Volatile.Read(ref _peerArray))
        {
            MeshLink? link;
            lock (peer.Gate)
            {
                StopDialLocked(peer);
                link = peer.Link;
            }

            link?.Terminate(MeshLinkEndReason.Kill);
        }
    }

    /// <summary>Ends the link with the peer now (tests: a transport failure).</summary>
    public void DropLink(string peerNodeId)
    {
        MeshLink? link = null;
        lock (_peersGate)
        {
            if (_peers.TryGetValue(peerNodeId, out MeshPeer? peer))
            {
                link = Volatile.Read(ref peer.Link);
            }
        }

        link?.Terminate(MeshLinkEndReason.Transport);
    }

    public void Dispose()
    {
        // Registered as itself and as IClusterBus: the container may dispose it twice.
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _lifetime.Cancel();
            _lifetime.Dispose();
        }
    }

    // ---- called by links ----

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Called from the mesh loops; a failure of the receiver must not end a link or the loop, so it is logged.")]
    internal void DeliverEvent(MeshLink link, ClusterEvent clusterEvent)
    {
        IClusterReceiver? handler = Volatile.Read(ref _handler);
        if (handler is null)
        {
            return;
        }

        try
        {
            handler.OnPeerEvent(link.Peer.NodeId, clusterEvent);
        }
        catch (Exception ex)
        {
            MeshLog.ReceiverFailed(_logger, ex);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Called from the mesh loops; a failure of the receiver must not end a link or the loop, so it is logged.")]
    internal void DeliverPresence(MeshLink link, NodePresence presence)
    {
        IClusterReceiver? handler = Volatile.Read(ref _handler);
        if (handler is null)
        {
            return;
        }

        if (!TryParseIds(presence.OnlineUserIds, out Guid[] online) || !TryParseIds(presence.OfflineUserIds, out Guid[] offline)
            || !TryParseSessionIds(presence.ConnectedSessionIds, out Guid[] connected)
            || !TryParseSessionIds(presence.DisconnectedSessionIds, out Guid[] disconnected))
        {
            link.Terminate(MeshLinkEndReason.Protocol);
            return;
        }

        try
        {
            handler.OnPeerPresence(link.PeerIncarnation, presence.Snapshot, new ClusterPresence(online, offline, connected, disconnected));
            if (presence.Snapshot && IncarnationGone(link))
            {
                // A snapshot read from a link whose incarnation was reported gone while it was being delivered (the link
                // ends without waiting for its reader): the receiver keeps lists per incarnation, so it would hold them for
                // good. Reported gone again; the flag is set before the first report, so one of the two comes last.
                handler.OnPeerGone(link.PeerIncarnation);
            }
        }
        catch (Exception ex)
        {
            MeshLog.ReceiverFailed(_logger, ex);
        }
    }

    /// <summary>Whether the incarnation of <paramref name="link"/> was replaced by a newer one or reported gone.</summary>
    private static bool IncarnationGone(MeshLink link)
    {
        MeshPeer peer = link.Peer;
        lock (peer.Gate)
        {
            return peer.GoneRaised || !string.Equals(peer.Incarnation, link.PeerIncarnation, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Raises the accepting side's deferred <c>Established</c>/<c>Restored</c> event of <paramref name="link"/> (its
    /// first frame after the handshake arrived, or it ended); nothing when none is pending or this node leaves.
    /// </summary>
    internal void RaiseDeferredLinkEvent(MeshLink link)
    {
        if (link.TakeDeferredLinkEvent() is not { } deferred || _killed || _stopping)
        {
            return;
        }

        RaiseLinkEvent(link.Peer.NodeId, link.PeerIncarnation, deferred.Kind, deferred.BoundMs);
    }

    internal void LinkFailed(MeshLink link, string loop, Exception exception) =>
        MeshLog.LinkFailed(_logger, link.Peer.NodeId, loop, exception);

    internal void OnHeartbeatAck(MeshLink link, HeartbeatAck ack, long nowMs)
    {
        // t0 = ack.Ts (ours, at enqueue), t1 = ack.PeerTs (theirs), t2 = now (ours). Error at most half the round trip.
        long roundTrip = nowMs - ack.Ts;
        if (roundTrip < 0)
        {
            return;
        }

        long skew = Math.Abs(ack.PeerTs - ((ack.Ts + nowMs) / 2));
        Metrics.RoundTrip(roundTrip);
        Metrics.ClockSkew(skew);

        MeshPeer peer = link.Peer;
        bool exceeded = skew > _options.MaxClockSkewMs;
        bool changed;
        lock (peer.Gate)
        {
            peer.AbsSkewMs = skew;
            changed = peer.SkewExceeded != exceeded;
            peer.SkewExceeded = exceeded;
        }

        if (changed && exceeded)
        {
            MeshLog.ClockSkewExceeded(_logger, peer.NodeId, skew, _options.MaxClockSkewMs);
        }
        else if (changed)
        {
            MeshLog.ClockSkewRecovered(_logger, peer.NodeId, skew);
        }
    }

    internal void OnLinkEnded(MeshLink link, MeshLinkEndReason reason, bool controlled)
    {
        MeshPeer peer = link.Peer;
        long now = NowMs();
        ClusterLinkEventKind? kind = null;
        long? bound = null;
        ClusterLinkEvent? linkEvent = null;
        bool gone = false;
        bool local = reason is MeshLinkEndReason.Leave or MeshLinkEndReason.Kill || _killed || _stopping;

        lock (peer.Gate)
        {
            if (ReferenceEquals(peer.Link, link))
            {
                peer.Link = null;
            }

            bool current = string.Equals(peer.Incarnation, link.PeerIncarnation, StringComparison.Ordinal);
            if (local)
            {
                // This node leaves or dies; its own receiver needs nothing.
            }
            else if (controlled)
            {
                kind = ClusterLinkEventKind.ClosedGracefully;
                if (current)
                {
                    peer.IncarnationSaidBye = true;
                    peer.Departed = true;
                    peer.DepartedRowStartedAt = peer.RowStartedAt;
                    peer.DepartedRowLastSeenAt = null;
                    peer.LastRunUpperMs = null;
                    peer.RunAwaitingStart = null;
                    peer.RestoreBoundMs = null;
                    if (!peer.GoneRaised)
                    {
                        peer.GoneRaised = true;
                        gone = true;
                    }
                }
            }
            else
            {
                bound = link.ComputeBoundMs(_options.CatchUpMarginMs, EffectiveMarginMs(peer), _options.MaxClockSkewMs);
                kind = reason == MeshLinkEndReason.Gap ? ClusterLinkEventKind.Gap : ClusterLinkEventKind.LostUncontrolled;
                linkEvent = new ClusterLinkEvent(peer.NodeId, link.PeerIncarnation, kind.Value, new CatchUpWindow(ToUtc(bound.Value)));
                if (current)
                {
                    peer.RestoreBoundMs = peer.RestoreBoundMs is { } earlier ? Math.Min(earlier, bound.Value) : bound;

                    // Provisional: the run records its start as its upper bound (CatchUpRunStarted).
                    peer.LastRunUpperMs = now;
                    peer.RunAwaitingStart = linkEvent;
                }
            }
        }

        Metrics.LinkDown();
        if (kind == ClusterLinkEventKind.ClosedGracefully)
        {
            MeshLog.LinkClosedGracefully(_logger, peer.NodeId);
        }
        else if (kind == ClusterLinkEventKind.Gap)
        {
            MeshLog.LinkGap(_logger, peer.NodeId, ToUtc(bound!.Value));
        }
        else if (kind is not null)
        {
            MeshLog.LinkLost(_logger, peer.NodeId, reason, ToUtc(bound!.Value));
        }

        if (linkEvent is not null)
        {
            RaiseLinkEvent(linkEvent);
        }
        else if (kind is { } k)
        {
            RaiseLinkEvent(peer.NodeId, link.PeerIncarnation, k, bound);
        }

        if (gone)
        {
            MeshLog.PeerGone(_logger, peer.NodeId, "node_bye");
            RaisePeerGone(link.PeerIncarnation);
        }
    }

    // ---- links ----

    private async Task<MeshLink?> AttachAsync(
        MeshPeer peer,
        NodeHello hello,
        Guid incarnation,
        bool dialer,
        IAsyncStreamReader<MeshFrame> reader,
        IAsyncStreamWriter<MeshFrame> writer,
        Func<Task>? completeWrites,
        Action abortTransport,
        CancellationToken callToken)
    {
        await peer.AttachLock.WaitAsync(callToken);
        try
        {
            // A stream that still looks up (half-open, or an old incarnation's) ends first as an uncontrolled drop,
            // with its own catch-up, unless its incarnation said NodeBye.
            Volatile.Read(ref peer.Link)?.Terminate(MeshLinkEndReason.Replaced);

            MeshLink link;
            ClusterLinkEventKind kind;
            long bound;
            string? goneIncarnation = null;
            ulong ownLast;
            lock (_peersGate)
            {
                if (!_peers.TryGetValue(peer.NodeId, out MeshPeer? registered))
                {
                    _peers[peer.NodeId] = peer;
                    Volatile.Write(ref _peerArray, [.. _peers.Values]);
                }
                else if (!ReferenceEquals(registered, peer))
                {
                    return null;
                }

                lock (peer.Gate)
                {
                    if (_stopping || _killed || Volatile.Read(ref _byeSaid) != 0)
                    {
                        return null;
                    }

                    if (string.Equals(peer.Incarnation, hello.Incarnation, StringComparison.Ordinal))
                    {
                        if (peer.IncarnationSaidBye)
                        {
                            return null;
                        }

                        kind = ClusterLinkEventKind.Restored;
                        bound = peer.RestoreBoundMs
                            ?? (peer.LastRunUpperMs is { } lastRun ? lastRun - EffectiveMarginMs(peer) : EstablishedBoundMs(peer, incarnation));

                        // Its presence may have been removed while it was out of cluster_nodes; the snapshot restores it.
                        peer.GoneRaised = false;
                    }
                    else
                    {
                        if (peer.Incarnation is not null && !peer.GoneRaised)
                        {
                            goneIncarnation = peer.Incarnation;
                        }

                        peer.Incarnation = hello.Incarnation;
                        peer.IncarnationSaidBye = false;
                        peer.GoneRaised = false;
                        kind = ClusterLinkEventKind.Established;
                        bound = EstablishedBoundMs(peer, incarnation);
                    }

                    peer.RestoreBoundMs = null;
                    peer.LastRunUpperMs = null;
                    peer.RunAwaitingStart = null;
                    peer.Departed = false;

                    link = new MeshLink(
                        this, peer, hello.Incarnation, dialer, hello.LastLinkSeq, reader, writer, completeWrites, abortTransport, NowMs(), callToken);
                    ownLast = peer.LastLinkSeq;
                    if (!dialer)
                    {
                        // The accepting side answers with its NodeHello as the first frame of the queue, and raises its
                        // catch-up only once the dialler's link is up too (the dialler's first frame, MeshLink.DeferLinkEvent).
                        link.TryEnqueue(MeshHandshake.Hello(_node, _featureLevel, _options.ClusterId, Incarnation, peer.LastLinkSeq), int.MaxValue);
                        link.DeferLinkEvent(kind, bound);
                    }

                    Volatile.Write(ref peer.Link, link);
                }
            }

            QueuePresenceSnapshot(peer, link);

            Metrics.LinkUp();
            MeshLog.LinkUp(_logger, peer.NodeId, kind, dialer);
            MeshLog.LinkSequences(_logger, peer.NodeId, hello.LastLinkSeq, ownLast);
            if (goneIncarnation is not null)
            {
                MeshLog.PeerGone(_logger, peer.NodeId, "new_incarnation");
                RaisePeerGone(goneIncarnation);
            }

            if (dialer)
            {
                // The accepting peer queued its NodeHello together with attaching its link: everything it published
                // before is committed by now, everything after is on the link.
                RaiseLinkEvent(peer.NodeId, hello.Incarnation, kind, bound);
            }

            link.Start();
            return link;
        }
        finally
        {
            peer.AttachLock.Release();
        }
    }

    private async Task DialLoopAsync(MeshPeer peer, CancellationToken ct)
    {
        try
        {
            await _subscribed.Task.WaitAsync(ct);
            int failures = 0;
            while (!ct.IsCancellationRequested)
            {
                MeshLink? link = null;
                if (_started && Faults?.IsPartitioned(peer.NodeId) != true)
                {
                    try
                    {
                        link = await DialOnceAsync(peer, ct);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        MeshLog.DialFailed(_logger, peer.NodeId, ex);
                    }
                }

                int delayMs;
                if (link is not null)
                {
                    failures = 0;
                    await link.Completion.WaitAsync(ct);
                    delayMs = Random.Shared.Next(0, 100);
                }
                else
                {
                    failures++;
                    int ceiling = (int)Math.Min(_options.ReconnectDelayMaxMs, 100L << Math.Min(failures, 12));
                    delayMs = Random.Shared.Next(ceiling / 2, ceiling + 1);
                }

                await Task.Delay(TimeSpan.FromMilliseconds(delayMs), _time, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopped.
        }
    }

    private async Task<MeshLink?> DialOnceAsync(MeshPeer peer, CancellationToken ct)
    {
        string? host;
        int port;
        lock (peer.Gate)
        {
            host = peer.HostName;
            port = peer.Port;
        }

        if (host is null)
        {
            return null;
        }

        X509Certificate2 certificate = (_services.GetService(typeof(IMeshCertificateProvider)) as IMeshCertificateProvider)?.GetCertificate()
            ?? throw new InvalidOperationException("No mesh certificate provider is registered.");

        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(_options.ConnectTimeoutMs),
            EnableMultipleHttp2Connections = false,
            PooledConnectionIdleTimeout = Timeout.InfiniteTimeSpan,
            SslOptions = _policy.CreateClientOptions(certificate, _logger),
        };
        var channel = GrpcChannel.ForAddress(new UriBuilder(Uri.UriSchemeHttps, host, port).Uri, new GrpcChannelOptions
        {
            HttpHandler = handler,
            DisposeHttpClient = true,
            MaxReceiveMessageSize = MaxMessageBytes,
            MaxSendMessageSize = MaxMessageBytes,
        });
        // The call outlives the dial loop's token: leaving cancels the dial loops but lets the links send NodeBye.
        var callCts = new CancellationTokenSource();
        AsyncDuplexStreamingCall<MeshFrame, MeshFrame>? call = null;
        bool handedOver = false;
        try
        {
            call = new MeshService.MeshServiceClient(channel).Stream(cancellationToken: callCts.Token);
            NodeHello peerHello;
            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(callCts.Token, ct))
            {
                connectCts.CancelAfter(_options.ConnectTimeoutMs);
                ulong ownLast;
                lock (peer.Gate)
                {
                    // No link is up, so nothing is numbered until the attach below.
                    ownLast = peer.LastLinkSeq;
                }

                await call.RequestStream.WriteAsync(MeshHandshake.Hello(_node, _featureLevel, _options.ClusterId, Incarnation, ownLast), connectCts.Token);
                if (!await call.ResponseStream.MoveNext(connectCts.Token) ||
                    call.ResponseStream.Current.BodyCase != MeshFrame.BodyOneofCase.Hello)
                {
                    return null;
                }

                peerHello = call.ResponseStream.Current.Hello;
            }

            string? reason = MeshHandshake.Validate(peerHello, _node, _featureLevel, _options.ClusterId, peer.NodeId, out Guid incarnation);
            if (reason is not null)
            {
                MeshLog.HandshakeRefused(_logger, peer.NodeId, reason);
                return null;
            }

            if (Faults?.BeforeAttach is { } beforeAttach)
            {
                await beforeAttach(peer.NodeId, ct);
            }

            AsyncDuplexStreamingCall<MeshFrame, MeshFrame> attached = call;
            MeshLink? link = await AttachAsync(
                peer,
                peerHello,
                incarnation,
                dialer: true,
                attached.ResponseStream,
                attached.RequestStream,
                () => attached.RequestStream.CompleteAsync(),
                () => callCts.Cancel(),
                callCts.Token);
            if (link is null)
            {
                return null;
            }

            handedOver = true;
            _ = link.Completion.ContinueWith(
                _ =>
                {
                    attached.Dispose();
                    callCts.Dispose();
                    channel.Dispose();
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return link;
        }
        finally
        {
            if (!handedOver)
            {
                call?.Dispose();
                callCts.Dispose();
                channel.Dispose();
            }
        }
    }

    private void Enqueue(MeshPeer peer, MeshFrame frame, bool ephemeral, string kind, bool presenceDelta = false)
    {
        MeshLink? overflow = null;
        lock (peer.Gate)
        {
            MeshLink? link = peer.Link;
            if (link is null)
            {
                // Nothing is queued or numbered for a peer whose link is down.
                return;
            }

            if (ephemeral)
            {
                if (!link.TryEnqueue(frame, EphemeralLimit))
                {
                    Metrics.FrameDropped(kind);
                }

                return;
            }

            if (presenceDelta)
            {
                link.PresenceDeltas++;
            }

            switch (link.TryEnqueueNumbered(frame, ref peer.LastLinkSeq, _options.PeerQueueCapacity))
            {
                case MeshLink.EnqueueResult.Full:
                    // Nothing more is numbered on this link; it ends off the publisher's thread (below).
                    if (link.Refuse())
                    {
                        overflow = link;
                    }
                    else
                    {
                        Metrics.FrameDropped(kind);
                    }

                    break;
                case MeshLink.EnqueueResult.Closed:
                    Metrics.FrameDropped(kind);
                    break;
            }
        }

        if (overflow is not null)
        {
            Metrics.FrameDropped(kind);
            MeshLog.QueueOverflow(_logger, peer.NodeId, _options.PeerQueueCapacity);

            // Terminate aborts the transport and raises the link event into the receiver: never inside the caller's
            // Publish (the hub may hold its own lock there), and never at the publisher's cost.
            ThreadPool.UnsafeQueueUserWorkItem(static l => l.Terminate(MeshLinkEndReason.Overflow), overflow, preferLocal: false);
        }
    }

    // ---- bounds ----

    /// <summary>The margin for bounds on this node's clock: grown by the measured skew when it exceeds the allowed one.</summary>
    private long EffectiveMarginMs(MeshPeer peer) =>
        _options.CatchUpMarginMs + (peer.AbsSkewMs > _options.MaxClockSkewMs ? peer.AbsSkewMs : 0);

    /// <summary>
    /// The first link with an incarnation: the later of (the time inside the peer's incarnation minus the margin) and
    /// (this node's process start minus the margin in effect plus the allowed skew).
    /// </summary>
    private long EstablishedBoundMs(MeshPeer peer, Guid incarnation)
    {
        long fromPeer = UuidV7.TimeOf(incarnation).ToUnixTimeMilliseconds() - _options.CatchUpMarginMs;
        long fromSelf = _ownStartMs - (EffectiveMarginMs(peer) + _options.MaxClockSkewMs);
        return Math.Max(fromPeer, fromSelf);
    }

    private static DateTime ToUtc(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;

    // ---- receiver ----

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Called from the mesh loops; a failure of the receiver must not end a link or the loop, so it is logged.")]
    private void RaiseLinkEvent(string peerNodeId, string incarnation, ClusterLinkEventKind kind, long? fromMs) =>
        RaiseLinkEvent(new ClusterLinkEvent(peerNodeId, incarnation, kind, fromMs is { } ms ? new CatchUpWindow(ToUtc(ms)) : null));

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Called from the mesh loops; a failure of the receiver must not end a link or the loop, so it is logged.")]
    private void RaiseLinkEvent(ClusterLinkEvent linkEvent)
    {
        Metrics.LinkEvent(linkEvent.Kind);
        IClusterReceiver? handler = Volatile.Read(ref _handler);
        if (handler is null)
        {
            return;
        }

        try
        {
            handler.OnLinkEvent(linkEvent);
        }
        catch (Exception ex)
        {
            MeshLog.ReceiverFailed(_logger, ex);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Called from the mesh loops; a failure of the receiver must not end a link or the loop, so it is logged.")]
    private void RaisePeerGone(string incarnation)
    {
        IClusterReceiver? handler = Volatile.Read(ref _handler);
        if (handler is null)
        {
            return;
        }

        try
        {
            handler.OnPeerGone(incarnation);
        }
        catch (Exception ex)
        {
            MeshLog.ReceiverFailed(_logger, ex);
        }
    }

    /// <summary>
    /// The presence snapshot that follows every NodeHello exchange, numbered like any durable frame. The receiver is
    /// never called under a mesh lock (it may hold its own lock while it publishes), so the list is read after the link
    /// is up and outside the locks; if a presence delta was queued on the link meanwhile, the list is read again, so the
    /// snapshot never overtakes a newer transition. Deltas queued before it are older than the list it carries.
    /// </summary>
    /// <remarks>
    /// The reads are bounded (<see cref="SnapshotReads"/>). When none stays clear of a delta (a reconnect wave while the
    /// link comes up), the link's first snapshot is queued as read, because without one the receiver drops the link's
    /// deltas; but it may hide a transition whose delta went ahead of it (the receiver applies that delta, then the
    /// older list replaces it), and only that session's next transition on this node would repair it. So the link is
    /// marked, and <see cref="Maintain"/> reads the snapshot again after <see cref="SnapshotRetryMs"/>, until one read
    /// stays clear; a snapshot replaces the lists whole, so a later one is always safe. A retry that is not clear queues
    /// nothing.
    /// </remarks>
    private void QueuePresenceSnapshot(MeshPeer peer, MeshLink link, bool retry = false)
    {
        for (int attempt = 1; ; attempt++)
        {
            long deltas = Volatile.Read(ref link.PresenceDeltas);
            MeshFrame snapshot = SnapshotFrame();
            Faults?.AfterSnapshotRead?.Invoke(peer.NodeId);
            lock (peer.Gate)
            {
                if (!ReferenceEquals(peer.Link, link))
                {
                    // Replaced or ended: the next link sends its own.
                    return;
                }

                bool clear = link.PresenceDeltas == deltas;
                if (clear || attempt >= SnapshotReads)
                {
                    if (clear || !retry)
                    {
                        link.TryEnqueueNumbered(snapshot, ref peer.LastLinkSeq, int.MaxValue);
                    }

                    link.SnapshotRetryAtMs = clear ? null : NowMs() + SnapshotRetryMs;
                    return;
                }
            }
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Called from the mesh loops; a failure of the receiver must not end a link or the loop, so it is logged.")]
    private MeshFrame SnapshotFrame()
    {
        ClusterPresence local = ClusterPresence.Empty;
        IClusterReceiver? handler = Volatile.Read(ref _handler);
        if (handler is not null)
        {
            try
            {
                local = handler.GetLocalPresence();
            }
            catch (Exception ex)
            {
                MeshLog.ReceiverFailed(_logger, ex);
            }
        }

        return new MeshFrame { Presence = PresenceFrame(snapshot: true, local) };
    }

    /// <summary>
    /// A <c>NodePresence</c>: users as canonical text (M2), sessions (M5, P22) as their 16 bytes in network order, the
    /// smaller form where a large node's snapshot carries tens of thousands of them.
    /// </summary>
    internal static NodePresence PresenceFrame(bool snapshot, ClusterPresence presence)
    {
        var frame = new NodePresence { Snapshot = snapshot };
        foreach (Guid id in presence.OnlineUserIds)
        {
            frame.OnlineUserIds.Add(id.ToString("D"));
        }

        foreach (Guid id in presence.OfflineUserIds)
        {
            frame.OfflineUserIds.Add(id.ToString("D"));
        }

        foreach (Guid id in presence.ConnectedSessionIds)
        {
            frame.ConnectedSessionIds.Add(SessionBytes(id));
        }

        foreach (Guid id in presence.DisconnectedSessionIds)
        {
            frame.DisconnectedSessionIds.Add(SessionBytes(id));
        }

        return frame;
    }

    private static ByteString SessionBytes(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes, bigEndian: true, out _);
        return ByteString.CopyFrom(bytes);
    }

    // ---- helpers ----

    private MeshPeer GetOrAddPeer(string nodeId)
    {
        lock (_peersGate)
        {
            MeshPeer peer = GetOrAddPeerLocked(nodeId);
            return peer;
        }
    }

    private MeshPeer GetOrAddPeerLocked(string nodeId)
    {
        if (!_peers.TryGetValue(nodeId, out MeshPeer? peer))
        {
            peer = new MeshPeer(nodeId, MeshHandshake.IsDialer(_node.NodeId, nodeId));
            _peers[nodeId] = peer;
            Volatile.Write(ref _peerArray, [.. _peers.Values]);
        }

        return peer;
    }

    private static void StopDialLocked(MeshPeer peer)
    {
        if (peer.DialCts is { } cts)
        {
            peer.DialCts = null;
            cts.Cancel();
            cts.Dispose();
        }
    }

    private static Publish ToPublish(ClusterEvent clusterEvent)
    {
        var publish = new Publish
        {
            EventId = clusterEvent.EventId.ToString("D"),
            Payload = MeshBytes.Wrap(clusterEvent.Frame),
            Ephemeral = clusterEvent.Ephemeral,
            Kind = clusterEvent.Kind,
            ConversationId = clusterEvent.ConversationId.ToString("D"),
            Seq = clusterEvent.Seq,
            Rev = clusterEvent.Rev,
            MembersRev = clusterEvent.MembersRev,
            SenderUserId = clusterEvent.SenderUserId?.ToString("D") ?? string.Empty,
        };
        foreach (Guid userId in clusterEvent.UserIds)
        {
            publish.UserIds.Add(userId.ToString("D"));
        }

        return publish;
    }

    private static bool TryParseIds(Google.Protobuf.Collections.RepeatedField<string> values, out Guid[] ids)
    {
        ids = values.Count == 0 ? [] : new Guid[values.Count];
        for (int i = 0; i < ids.Length; i++)
        {
            if (!Guid.TryParse(values[i], out ids[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Session ids as <see cref="PresenceFrame"/> writes them: exactly 16 bytes each, network order.</summary>
    internal static bool TryParseSessionIds(Google.Protobuf.Collections.RepeatedField<ByteString> values, out Guid[] ids)
    {
        ids = values.Count == 0 ? [] : new Guid[values.Count];
        for (int i = 0; i < ids.Length; i++)
        {
            if (values[i].Length != 16)
            {
                return false;
            }

            ids[i] = new Guid(values[i].Span, bigEndian: true);
        }

        return true;
    }

    private sealed class Subscription(MeshNode node, IClusterReceiver handler) : IDisposable
    {
        public void Dispose() => Interlocked.CompareExchange(ref node._handler, null, handler);
    }
}
