using System.ComponentModel.DataAnnotations;

namespace Yanki.Realtime.Configuration;

/// <summary>
/// Configuration for the realtime WebSocket front door, bound from the <c>Yanki:Realtime</c>
/// configuration section and validated at startup.
/// </summary>
public sealed class RealtimeOptions
{
    /// <summary>Configuration section these options are bound from.</summary>
    public const string SectionName = "Yanki:Realtime";

    /// <summary>Route the WebSocket endpoint is mapped on. Must start with '/'.</summary>
    [Required]
    [RegularExpression("^/[A-Za-z0-9._~/-]*$", ErrorMessage = "Yanki:Realtime:Path must be an absolute route starting with '/'.")]
    public string Path { get; set; } = "/ws";

    /// <summary>
    /// Interval advertised in <c>Welcome.heartbeatIntervalMs</c> and used for the WebSocket
    /// protocol keep-alive ping. The protocol keep-alive timeout is twice this value.
    /// </summary>
    [Range(1_000, 300_000)]
    public int HeartbeatIntervalMs { get; set; } = 25_000;

    /// <summary>How long a connection may stay unauthenticated before the server closes it.</summary>
    [Range(100, 120_000)]
    public int HelloTimeoutMs { get; set; } = 5_000;

    /// <summary>Largest accepted inbound frame. Larger frames are rejected with close code 1009.</summary>
    [Range(1_024, 4 * 1_024 * 1_024)]
    public int MaxFrameBytes { get; set; } = 65_536;

    /// <summary>Capacity of the per-connection outbound queue.</summary>
    [Range(8, 65_536)]
    public int OutboundQueueCapacity { get; set; } = 256;

    /// <summary>
    /// Enables <see cref="Sessions.DevTokenSessionAuthenticator"/>. Development only; never enable
    /// in production because it accepts any <c>dev:&lt;user&gt;</c> token without verification.
    /// </summary>
    public bool AllowDevTokens { get; set; }

    /// <summary>
    /// Turns on the instrument dump for load and chaos runs (docs/m2-plan.md section 6): when set, the node listens to
    /// every Yanki instrument from start (<see cref="Diagnostics.YankiInstrumentDump"/>) and writes the totals as JSON to
    /// this fully qualified file when it stops. Unset (the default): no listener. Diagnostic only; the dump carries no
    /// ids (tag values come from closed sets).
    /// </summary>
    public string? InstrumentDumpPath { get; set; }

    /// <summary>
    /// Maximum simultaneous authenticated connections per user. When exceeded, the oldest
    /// connection of that user is closed after receiving <c>Reconnect{reason:"too_many_connections"}</c>.
    /// </summary>
    [Range(1, 1_024)]
    public int MaxConnectionsPerUser { get; set; } = 16;

    // ---------------------------------------------------------------------------------------------
    // M2 (frozen by m2-contracts-seams; docs/protocol.md "Sınırlar ve hız", "Resume (M2)", T2, T5, T7, T8).
    // Every budget here is per node: two connections of one user on two nodes use two budgets.
    // Message size limits live in Yanki:Chat (ChatOptions), shared with the HTTP API.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Requests that expect a reply (everything but Ping, Bye and Typing) wait in a per-connection,
    /// strictly ordered queue of this size; a request that finds it full is answered
    /// <c>RATE_LIMITED</c> from the read loop (T7).
    /// </summary>
    [Range(1, 1_024)]
    public int RequestQueueCapacity { get; set; } = 8;

    /// <summary>Per-user send budget (SendMessage and DeleteMessage): tokens per second. Fixture knob <c>userSendPerSecond</c>.</summary>
    [Range(0.01, 10_000)]
    public double UserSendPerSecond { get; set; } = 10;

    /// <summary>Per-user send budget: bucket size (burst). Fixture knob <c>userSendBurst</c>.</summary>
    [Range(1, 100_000)]
    public int UserSendBurst { get; set; } = 30;

    /// <summary>
    /// M3 (T3): per-user reaction budget (<c>AddReaction</c>, <c>RemoveReaction</c>; it does not spend the send budget):
    /// tokens per second, a real number. Announced as <c>Welcome.limits.reactionsPerSecond</c> rounded up to a whole
    /// number, at least 1 (<c>RateAnnouncement.ToWelcome</c>, P15 c). Fixture knob <c>userReactionPerSecond</c>.
    /// </summary>
    [Range(0.001, 10_000)]
    public double UserReactionPerSecond { get; set; } = 5;

    /// <summary>M3 (T3): per-user reaction budget: burst, announced as <c>reactionBurst</c>. Fixture knob <c>userReactionBurst</c>.</summary>
    [Range(1, 100_000)]
    public int UserReactionBurst { get; set; } = 20;

    /// <summary>
    /// M3 (P5): the window in which a node coalesces <c>TeamUpdated</c> per team (milliseconds): the first change of a
    /// window goes at once, the rest of the window's recipients get one broadcast at its end. 0 turns coalescing off
    /// (the flow runners set 0, docs/protocol.md "M3 ekleri").
    /// </summary>
    [Range(0, 60_000)]
    public int TeamUpdatedWindowMs { get; set; } = 2_000;

    /// <summary>Per-user <c>MarkRead</c> budget: tokens per second.</summary>
    [Range(0.01, 10_000)]
    public double UserMarkReadPerSecond { get; set; } = 5;

    /// <summary>Per-user <c>MarkRead</c> budget: burst.</summary>
    [Range(1, 100_000)]
    public int UserMarkReadBurst { get; set; } = 20;

    /// <summary>Per-user <c>Focus</c> budget: tokens per second.</summary>
    [Range(0.01, 10_000)]
    public double UserFocusPerSecond { get; set; } = 2;

    /// <summary>Per-user <c>Focus</c> budget: burst.</summary>
    [Range(1, 100_000)]
    public int UserFocusBurst { get; set; } = 10;

    /// <summary>Per-user <c>PresenceSubscribe</c> budget: tokens per second.</summary>
    [Range(0.01, 10_000)]
    public double UserPresenceSubscribePerSecond { get; set; } = 1;

    /// <summary>Per-user <c>PresenceSubscribe</c> budget: burst.</summary>
    [Range(1, 100_000)]
    public int UserPresenceSubscribeBurst { get; set; } = 5;

    /// <summary>Most conversations in one <c>Focus</c> (<c>Welcome.limits.maxFocus</c>). Fixture knob <c>maxFocus</c>.</summary>
    [Range(1, 100)]
    public int MaxFocus { get; set; } = 5;

    /// <summary>
    /// Accepted <c>Typing</c> frames per connection: at most one per this interval; extra ones are dropped
    /// silently. Only Typings that passed the focus and membership check count.
    /// </summary>
    [Range(100, 60_000)]
    public int TypingMinIntervalMs { get; set; } = 1_000;

    /// <summary>A connection's focus set is re-validated against membership at least this often (and on every membership hint, T5).</summary>
    [Range(1_000, 600_000)]
    public int FocusRevalidateIntervalMs { get; set; } = 60_000;

    /// <summary>
    /// Most users in one <c>PresenceSubscribe</c> (<c>Welcome.limits.maxPresenceSubscriptions</c>). Fixture
    /// knob <c>maxPresenceSubscriptions</c>. K8 decides who may subscribe (anyone signed in), not how many.
    /// </summary>
    [Range(1, 10_000)]
    public int MaxPresenceSubscriptions { get; set; } = 200;

    /// <summary>Most presence subscriptions of all connections of one user on this node together.</summary>
    [Range(1, 100_000)]
    public int MaxPresenceSubscriptionsPerUser { get; set; } = 1_000;

    /// <summary>
    /// Lifetime of a member cache entry (<c>IConversationMembership</c>, T5): the leak window of ephemeral
    /// events and membership hints documented in docs/protocol.md "Abonelik ve teslim". Raising it widens a
    /// documented security bound; the protocol states 30 s.
    /// </summary>
    [Range(1_000, 30_000)]
    public int MemberCacheLifetimeMs { get; set; } = 30_000;

    /// <summary>Most distinct conversations in <c>Hello.since ∪ Hello.sinceRev</c> (<c>maxResumeConversations</c>).</summary>
    [Range(1, 1_000)]
    public int MaxResumeConversations { get; set; } = 50;

    /// <summary>Replay cap per conversation in frames; above it the conversation gets <c>ResyncRequired</c> (T8).</summary>
    [Range(1, 100_000)]
    public int ReplayMaxFramesPerConversation { get; set; } = 500;

    /// <summary>Replay cap per Hello in frames (T8).</summary>
    [Range(1, 1_000_000)]
    public int ReplayMaxFramesPerHello { get; set; } = 2_000;

    /// <summary>
    /// Rows per stream in one replay read (<c>IDeliveryReader.ReadReplayAsync</c> limit). Never below
    /// <see cref="ReplayMaxFramesPerConversation"/> (validated at startup), so every stream of a replay is
    /// read in one page: with the plan read (limit 0) a reconnect stays within the T8 budget of three SQL
    /// round trips from <c>Welcome</c> to <c>ReplayComplete</c> even at the per-conversation cap.
    /// </summary>
    [Range(1, 100_000)]
    public int ReplayPageSize { get; set; } = 500;

    /// <summary>
    /// Live message events buffered per connection while its replay runs, shared by the replayed
    /// conversations; on overflow the overflowing conversation gets <c>ResyncRequired</c>. Fixture knob
    /// <c>replayLiveBufferCapacity</c>.
    /// </summary>
    [Range(1, 100_000)]
    public int ReplayLiveBufferCapacity { get; set; } = 256;

    /// <summary>
    /// M3 (m3-wave): catch-up reads running at once on this node: the resume's SQL reads (a slot is held for one read
    /// only, never while the replay waits for the outbound queue, docs/protocol.md "Akış denetimi"), <c>GET /api/v1/sync</c>
    /// and <c>GET /api/v1/conversations/{id}/changes</c>. The rest wait in arrival order without a connection or a thread
    /// (<see cref="Hub.Inbound.CatchUpAdmission"/>); the write path never passes here. Every node has its own bound and all
    /// of them share one SQL Server: size it against SQL's processors and the number of api nodes (docs/configuration.md).
    /// </summary>
    [Range(1, 1_024)]
    public int CatchUpMaxConcurrentReads { get; set; } = 16;

    /// <summary>
    /// M3 (m3-wave): HTTP catch-up reads (<c>/sync</c>, <c>/changes</c>) that may wait for the admission at once on this
    /// node; one more is answered <c>429</c> with <c>Retry-After</c>. Memory protection, not a rate: a wave's reads wait
    /// rather than reach it. Resume reads are not counted: one connection waits with at most one.
    /// </summary>
    [Range(1, 1_000_000)]
    public int CatchUpMaxQueuedReads { get; set; } = 10_000;

    /// <summary>M3 (m3-wave): <c>retryAfterMs</c> of an HTTP catch-up read refused because the admission's queue is full.</summary>
    public static readonly TimeSpan CatchUpQueueFullRetryAfter = TimeSpan.FromSeconds(1);

    /// <summary>Hello authentications running at once on this node; further Hellos wait (they are only delayed).</summary>
    [Range(1, 4_096)]
    public int HelloMaxConcurrent { get; set; } = 256;

    /// <summary>Per-user budget of Hellos that produce a replay plan: tokens per minute ("Kullanıcı başına oynatma bütçesi").</summary>
    [Range(1, 10_000)]
    public int ReplayHellosPerMinute { get; set; } = 10;

    /// <summary>Per-user replay Hello budget: burst.</summary>
    [Range(1, 10_000)]
    public int ReplayHelloBurst { get; set; } = 10;

    /// <summary>
    /// How long a conversation's sequencer waits for a missing seq from the bus before it fills the gap
    /// from SQL (T2).
    /// </summary>
    [Range(1, 10_000)]
    public int SequencerGapFillDelayMs { get; set; } = 50;

    /// <summary>Out-of-order events a conversation's sequencer holds (T2); when full it fills from SQL at once.</summary>
    [Range(1, 10_000)]
    public int SequencerBufferCapacity { get; set; } = 64;

    /// <summary>Idle time after which a conversation's sequencer is dropped (it is recreated on the next event).</summary>
    [Range(1_000, 3_600_000)]
    public int SequencerIdleTimeoutMs { get; set; } = 60_000;

    /// <summary>Fraction of <see cref="OutboundQueueCapacity"/> a replay may fill before it waits for the queue to drain (T8: half).</summary>
    public const double ReplayQueueFillRatio = 0.5;

    /// <summary>Queue length at or above which a replay waits.</summary>
    public int ReplayQueueThreshold => Math.Max(1, (int)(OutboundQueueCapacity * ReplayQueueFillRatio));

    /// <summary>Member cache entry lifetime.</summary>
    public TimeSpan MemberCacheLifetime => TimeSpan.FromMilliseconds(MemberCacheLifetimeMs);

    /// <summary>Interval advertised to clients and used for protocol keep-alive pings.</summary>
    public TimeSpan HeartbeatInterval => TimeSpan.FromMilliseconds(HeartbeatIntervalMs);

    /// <summary>Protocol keep-alive timeout: twice <see cref="HeartbeatInterval"/> (.NET 9+ WebSocket API).</summary>
    public TimeSpan KeepAliveTimeout => TimeSpan.FromMilliseconds(2L * HeartbeatIntervalMs);

    /// <summary>Deadline for the first <c>Hello</c> frame.</summary>
    public TimeSpan HelloTimeout => TimeSpan.FromMilliseconds(HelloTimeoutMs);

    /// <summary>
    /// Period of the single registry sweep that enforces Hello timeouts and reaps closing
    /// connections. Five seconds at the default <see cref="HelloTimeoutMs"/>; shortened
    /// automatically when a test or deployment configures a tighter Hello timeout so that the
    /// detection latency never exceeds twice the configured timeout.
    /// </summary>
    public TimeSpan SweepInterval => TimeSpan.FromMilliseconds(Math.Clamp(HelloTimeoutMs, 100, 5_000));

    /// <summary>
    /// Grace given to a connection whose close has been requested before the sweep aborts the
    /// underlying socket. Also the delay between the drain <c>Reconnect</c> broadcast and the
    /// 1001 close.
    /// </summary>
    public TimeSpan CloseGrace { get; } = TimeSpan.FromSeconds(2);

    /// <summary>Queue fill ratio at or above which ephemeral frames (typing, presence) are dropped.</summary>
    public const double EphemeralDropRatio = 0.75;

    /// <summary>Number of queued frames at which ephemeral frames start being dropped.</summary>
    public int EphemeralDropThreshold => Math.Max(1, (int)(OutboundQueueCapacity * EphemeralDropRatio));
}
