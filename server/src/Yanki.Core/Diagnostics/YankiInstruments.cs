namespace Yanki.Core.Diagnostics;

/// <summary>
/// The frozen names of the M2 meters, instruments and tags (plan §4 m2-contracts-seams "ölçü aleti
/// adları", §6). Each package creates its own instruments in its own folder from these names (several
/// <c>Meter</c> objects with one name are one meter to a listener); the in-process listener that dumps
/// them at the end of a run (m2-hub-delivery) and the load tools read the same names.
/// </summary>
/// <remarks>
/// <para>Instruments are diagnostic only (§6): no exit number is read from them. Tag values come from the
/// closed sets below only; ids, user names, conversation ids and error texts are never tag values (§4
/// common rules). Units follow UCUM (<c>ms</c>, <c>{frame}</c>).</para>
/// <para>Existing M0/M1 instruments of <c>Yanki.Realtime</c> keep their names: <c>yanki.realtime.connections</c>,
/// <c>yanki.realtime.frames</c> (direction, type), <c>yanki.realtime.errors</c> (code),
/// <c>yanki.realtime.handshake_duration</c>.</para>
/// </remarks>
public static class YankiInstruments
{
    /// <summary>Meters.</summary>
    public static class Meters
    {
        /// <summary>WebSocket front door, delivery and resume (m2-hub-delivery, m2-hub-inbound).</summary>
        public const string Realtime = "Yanki.Realtime";

        /// <summary>The node-to-node mesh (m2-mesh).</summary>
        public const string Cluster = "Yanki.Cluster";

        /// <summary>Chat use cases and HTTP handlers (m2-chat).</summary>
        public const string Chat = "Yanki.Chat";

        /// <summary>The hot SQL paths (m2-data).</summary>
        public const string Data = "Yanki.Data";

        /// <summary>The session lookup of every Hello and HTTP request (m2-stab).</summary>
        public const string Identity = "Yanki.Identity";
    }

    /// <summary>Instruments of <see cref="Meters.Identity"/>: the SQL session lookup on a cache miss (m2-stab).</summary>
    public static class Identity
    {
        /// <summary>Histogram, <c>ms</c>: one session lookup, queue, connection and statement, under its time limit. Tag <see cref="Tags.Result"/> (<c>found</c>, <c>none</c>, <c>timeout</c>, <c>failed</c>).</summary>
        public const string SessionLookupDuration = "yanki.identity.session_lookup_duration";

        /// <summary>
        /// Histogram, <c>ms</c>: of a lookup batch, the time to get an open connection of the session-check pool (a pooled
        /// one, or a new physical one; SqlClient does not tell the two apart). Recorded once the connection is open.
        /// </summary>
        public const string SessionLookupConnectionWait = "yanki.identity.session_lookup_connection_wait";

        /// <summary>Counter, <c>{lookup}</c>: lookups that did not finish within <c>LookupTimeoutMs</c>. Tag <see cref="Tags.Stage"/> (<c>queue</c>, <c>connection</c>, <c>statement</c>).</summary>
        public const string SessionLookupTimeouts = "yanki.identity.session_lookup_timeouts";

        /// <summary>Histogram, <c>{lookup}</c>: lookups in flight on the node when one starts, itself included.</summary>
        public const string SessionLookupConcurrency = "yanki.identity.session_lookup_concurrency";

        /// <summary>
        /// Counter, <c>{lookup}</c>: lookups that went to SQL, by why the node-local cache did not answer. Tag
        /// <see cref="Tags.Reason"/>: <c>absent</c> (not cached, or expired from the cache) or <c>untrusted</c> (cached
        /// entries are not used because the last successful end poll started more than <c>CacheTrustWindowMs</c> ago).
        /// </summary>
        public const string SessionLookupCacheMisses = "yanki.identity.session_lookup_cache_misses";

        /// <summary>Histogram, <c>ms</c>: one session end poll, connection and statement. Tag <see cref="Tags.Result"/> (<c>ok</c>, <c>failed</c>).</summary>
        public const string SessionEndPollDuration = "yanki.identity.session_end_poll_duration";

        /// <summary>Histogram, <c>{token}</c>: distinct tokens one lookup statement (batch) looked up.</summary>
        public const string SessionLookupBatchSize = "yanki.identity.session_lookup_batch_size";

        /// <summary>Histogram, <c>ms</c>: one lookup batch, connection and statement.</summary>
        public const string SessionLookupBatchDuration = "yanki.identity.session_lookup_batch_duration";
    }

    /// <summary>Instruments of <see cref="Meters.Realtime"/> owned by m2-hub-delivery.</summary>
    public static class Delivery
    {
        /// <summary>Counter, <c>{encode}</c>: event frames encoded (one per event and node when delivery is right). Tag <see cref="Tags.Kind"/>.</summary>
        public const string Encodes = "yanki.realtime.delivery.encodes";

        /// <summary>Counter, <c>{frame}</c>: event frames queued to local connections. Tags <see cref="Tags.Kind"/>, <see cref="Tags.Path"/>.</summary>
        public const string Deliveries = "yanki.realtime.delivery.deliveries";

        /// <summary>Histogram, <c>ms</c>: from accepting an event (sink or bus) to the last local enqueue. Tag <see cref="Tags.Kind"/>.</summary>
        public const string FanOutDuration = "yanki.realtime.delivery.fanout_duration";

        /// <summary>Counter, <c>{overflow}</c>: outbound queue overflows. Tag <see cref="Tags.Scope"/>.</summary>
        public const string QueueOverflows = "yanki.realtime.delivery.queue_overflows";

        /// <summary>Counter, <c>{frame}</c>: <c>ResyncRequired</c> frames sent. Tag <see cref="Tags.Reason"/>.</summary>
        public const string ResyncRequired = "yanki.realtime.delivery.resync_required";

        /// <summary>Counter, <c>{fill}</c>: sequencer gap fills from SQL (T2). Tag <see cref="Tags.Result"/>.</summary>
        public const string GapFills = "yanki.realtime.delivery.gap_fills";

        /// <summary>Counter, <c>{run}</c>: server-side catch-up runs (T3 i). Tag <see cref="Tags.Trigger"/>.</summary>
        public const string CatchUpRuns = "yanki.realtime.delivery.catch_up_runs";

        /// <summary>Counter, <c>{message}</c>: messages read by catch-up.</summary>
        public const string CatchUpMessages = "yanki.realtime.delivery.catch_up_messages";

        /// <summary>Counter, <c>{reload}</c>: member cache loads. Tag <see cref="Tags.Trigger"/> (<c>miss</c>, <c>expired</c>, <c>members_rev</c>, <c>hint</c>).</summary>
        public const string MemberCacheLoads = "yanki.realtime.delivery.member_cache_loads";

        /// <summary>Histogram, <c>ms</c>: one member cache load (the SQL read included). Tag <see cref="Tags.Trigger"/>.</summary>
        public const string MemberLoadDuration = "yanki.realtime.delivery.member_load_duration";
    }

    /// <summary>Instruments of <see cref="Meters.Realtime"/> owned by m2-hub-inbound.</summary>
    public static class Inbound
    {
        /// <summary>Counter, <c>{request}</c>: requests answered. Tags <see cref="Tags.Type"/> (client frame type), <see cref="Tags.Code"/> (<c>ok</c> or the error code).</summary>
        public const string Requests = "yanki.realtime.inbound.requests";

        /// <summary>Histogram, <c>ms</c>: from reading a request off the socket to queueing its reply. Tag <see cref="Tags.Type"/>.</summary>
        public const string RequestDuration = "yanki.realtime.inbound.request_duration";

        /// <summary>Counter, <c>{request}</c>: <c>RATE_LIMITED</c> replies. Tag <see cref="Tags.Budget"/>.</summary>
        public const string RateLimited = "yanki.realtime.inbound.rate_limited";

        /// <summary>Counter, <c>{frame}</c>: replay frames sent. Tag <see cref="Tags.Kind"/>.</summary>
        public const string ReplayFrames = "yanki.realtime.inbound.replay_frames";

        /// <summary>Histogram, <c>ms</c>: from <c>Welcome</c> to <c>ReplayComplete</c>.</summary>
        public const string ReplayDuration = "yanki.realtime.inbound.replay_duration";

        /// <summary>Histogram, <c>{roundtrip}</c>: SQL round trips from Hello to <c>ReplayComplete</c> (T8 budget: 3).</summary>
        public const string ReplayRoundTrips = "yanki.realtime.inbound.replay_round_trips";

        /// <summary>Histogram, <c>ms</c>: time a Hello or a replay page waited for the node's concurrency limit.</summary>
        public const string ConcurrencyWait = "yanki.realtime.inbound.concurrency_wait";
    }

    /// <summary>Instruments of <see cref="Meters.Cluster"/> owned by m2-mesh.</summary>
    public static class Cluster
    {
        /// <summary>UpDownCounter, <c>{link}</c>: established peer links.</summary>
        public const string Links = "yanki.cluster.links";

        /// <summary>Counter, <c>{frame}</c>: frames sent. Tag <see cref="Tags.Kind"/>.</summary>
        public const string FramesSent = "yanki.cluster.frames_sent";

        /// <summary>Counter, <c>{frame}</c>: frames received. Tag <see cref="Tags.Kind"/>.</summary>
        public const string FramesReceived = "yanki.cluster.frames_received";

        /// <summary>Counter, <c>{frame}</c>: frames dropped by peer queue backpressure. Tag <see cref="Tags.Kind"/>.</summary>
        public const string FramesDropped = "yanki.cluster.frames_dropped";

        /// <summary>Counter, <c>{event}</c>: link events that trigger catch-up. Tag <see cref="Tags.Trigger"/>.</summary>
        public const string LinkEvents = "yanki.cluster.link_events";

        /// <summary>Histogram, <c>ms</c>: measured clock skew to peers (absolute value).</summary>
        public const string ClockSkew = "yanki.cluster.clock_skew";

        /// <summary>Histogram, <c>ms</c>: heartbeat round trip.</summary>
        public const string RoundTrip = "yanki.cluster.round_trip";
    }

    /// <summary>Instruments of <see cref="Meters.Chat"/> owned by m2-chat.</summary>
    public static class Chat
    {
        /// <summary>Histogram, <c>ms</c>: a chat command (send, delete, mark read) inside the use case, SQL included. Tags <see cref="Tags.Type"/>, <see cref="Tags.Code"/>.</summary>
        public const string CommandDuration = "yanki.chat.command_duration";

        /// <summary>Counter, <c>{conversation}</c>: conversations created. Tag <see cref="Tags.ConversationType"/>.</summary>
        public const string ConversationsCreated = "yanki.chat.conversations_created";

        /// <summary>Counter, <c>{request}</c>: HTTP requests refused by a chat bucket. Tag <see cref="Tags.Budget"/>.</summary>
        public const string RateLimited = "yanki.chat.rate_limited";
    }

    /// <summary>Instruments of <see cref="Meters.Data"/> owned by m2-data.</summary>
    public static class Data
    {
        /// <summary>Histogram, <c>ms</c>: one data call. Tags <see cref="Tags.Operation"/>, <see cref="Tags.Result"/>.</summary>
        public const string CallDuration = "yanki.data.call_duration";

        /// <summary>Histogram, <c>ms</c>: of one data call, the time to get an open connection. Tag <see cref="Tags.Operation"/> (so far <c>append</c>).</summary>
        public const string ConnectionWait = "yanki.data.connection_wait";

        /// <summary>Histogram, <c>ms</c>: of one data call, its batch on the open connection, reading the result included. Tag <see cref="Tags.Operation"/> (so far <c>append</c>).</summary>
        public const string StatementDuration = "yanki.data.statement_duration";
    }

    /// <summary>Tag keys and their closed value sets.</summary>
    public static class Tags
    {
        /// <summary>Event kind: <c>message_appended</c>, <c>message_changed</c>, <c>membership_changed</c>, <c>read_updated</c>, <c>typing</c>, <c>presence</c>, <c>control</c>.</summary>
        public const string Kind = "kind";

        /// <summary>Delivery path: <c>live</c>, <c>gap_fill</c>, <c>catch_up</c>, <c>replay</c>, <c>rebroadcast</c> (the <c>DeliveryPath</c> values).</summary>
        public const string Path = "path";

        /// <summary>Overflow scope: <c>conversation</c>, <c>full</c>.</summary>
        public const string Scope = "scope";

        /// <summary>ResyncRequired reason: <c>queue_overflow</c>, <c>replay_plan</c>, <c>replay_buffer</c>, <c>replay_budget</c>, <c>resume_limit</c>, <c>gap_fill_failed</c>; session cache miss: <c>absent</c>, <c>untrusted</c>.</summary>
        public const string Reason = "reason";

        /// <summary>Result: <c>ok</c>, <c>failed</c>; session lookup <c>found</c>, <c>none</c>, <c>timeout</c>, <c>failed</c>.</summary>
        public const string Result = "result";

        /// <summary>Where a session lookup was when its time limit came: <c>queue</c> (waiting for a batch), <c>connection</c> (its batch still opening), <c>statement</c>.</summary>
        public const string Stage = "stage";

        /// <summary>
        /// Trigger: catch-up <c>link_established</c>, <c>link_lost</c>, <c>link_gap</c>, <c>link_restored</c>,
        /// <c>peer_unreachable</c>;
        /// member cache <c>miss</c>, <c>expired</c>, <c>members_rev</c>, <c>hint</c>.
        /// </summary>
        public const string Trigger = "trigger";

        /// <summary>Client frame type (the <c>oneof</c> field name, as in <c>yanki.realtime.frames</c>) or chat command (<c>send</c>, <c>delete</c>, <c>mark_read</c>).</summary>
        public const string Type = "type";

        /// <summary>Reply code: <c>ok</c> or the <c>ErrorCode</c> name.</summary>
        public const string Code = "code";

        /// <summary>Budget: <c>user_send</c>, <c>conversation_send</c>, <c>request_queue</c>, <c>mark_read</c>, <c>focus</c>, <c>presence</c>, <c>replay_hello</c>, <c>conversation_create</c>, <c>member_add</c>.</summary>
        public const string Budget = "budget";

        /// <summary>Conversation type: <c>dm</c>, <c>group</c>, <c>channel</c>.</summary>
        public const string ConversationType = "conversation_type";

        /// <summary>Data operation: the method name without <c>Async</c>, in snake case (<c>append</c>, <c>read_replay</c>, …).</summary>
        public const string Operation = "operation";
    }
}
