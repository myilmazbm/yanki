namespace Yanki.Core.Diagnostics;

/// <summary>
/// The frozen names of the M2 meters, instruments and tags (plan §4 m2-contracts-seams "ölçü aleti
/// adları", §6), and M3's (docs/m3-plan.md §4 m3-contracts-seams). Each package creates its own instruments in its own folder from these names (several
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

        /// <summary>M3: the search role (index, feed, rebuild) and the api node's search requests (m3-search-index, m3-search-node, m3-search-query).</summary>
        public const string Search = "Yanki.Search";

        /// <summary>M3: minute metrics, client error intake, retention and loss audit (m3-ops).</summary>
        public const string Operations = "Yanki.Operations";

        /// <summary>M4: the files module: the check job and scanner (m4-files-scan), the sweeper (m4-files-sweeper), the upload's stalled parts (m4-upload-stall).</summary>
        public const string Files = "Yanki.Files";

        /// <summary>
        /// M5: the LiveKit integration (room service, tokens, webhook, node probe; m5-livekit) and the signalling proxy
        /// (m5-media-proxy). Tags from closed sets only; never a node's key, a token or a signalling address's query.
        /// </summary>
        public const string Media = "Yanki.Media";

        /// <summary>M5: push: the rule, the sender, the relay's client and the relay (m5-push-core, m5-push-relay). Never an address or a key.</summary>
        public const string Push = "Yanki.Push";

        /// <summary>M5: the call jobs: the ring pass, the reconciliation and the call card (m5-calls-jobs).</summary>
        public const string CallJobs = "Yanki.CallJobs";
    }

    /// <summary>
    /// M4: instruments of <see cref="Meters.Files"/>. Tags: <c>outcome</c> (<c>clean</c>, <c>harmful</c>, <c>failed</c>,
    /// <c>not_scanned</c>), <c>detail</c> (<c>none</c>, <c>part_mismatch</c>, <c>scanner_error</c>, <c>timed_out</c>,
    /// <c>dead_lettered</c>, <c>no_proof</c>, <c>scanning_off</c>), <c>kind</c> (<c>file</c>, <c>thumbnail</c>), <c>mode</c>
    /// (<c>hash</c>, <c>scan</c>); the sweeper's <c>pass</c> and <c>result</c> (docs/operations.md §13.6). No id, key or
    /// file name is ever a tag.
    /// </summary>
    public static class Files
    {
        /// <summary>m4-files-scan: counter, <c>{verdict}</c>: verdicts written. Tags <c>outcome</c>, <c>detail</c>, <c>kind</c>.</summary>
        public const string Verdicts = "yanki.files.verdicts";

        /// <summary>m4-files-scan: histogram, <c>ms</c>: one check's read, hash and (when scanning) scan of a file. Tag <c>mode</c>.</summary>
        public const string CheckDuration = "yanki.files.check_duration";

        /// <summary>m4-files-scan: histogram, <c>ms</c>: the antimalware provider's call for one file.</summary>
        public const string ScanDuration = "yanki.files.scan_duration";

        /// <summary>m4-files-sweeper: counter, <c>{item}</c>: objects a sweeper pass handled. Tags <c>pass</c>, <c>result</c>.</summary>
        public const string SweepItems = "yanki.files.sweep.items";

        /// <summary>m4-files-sweeper: counter, <c>{pass}</c>: sweeper passes ended. Tags <c>pass</c>, <c>result</c> (the pass's outcome).</summary>
        public const string SweepPasses = "yanki.files.sweep.passes";

        /// <summary>
        /// m4-upload-stall: counter, <c>{request}</c>: part requests the node ended because their body brought no byte for
        /// <c>FileContract.PartStallTimeout</c> (event 4012). Tag <c>kind</c> (<c>file</c>, <c>thumbnail</c>).
        /// </summary>
        public const string StalledParts = "yanki.files.upload.stalled_parts";

        /// <summary>
        /// m4-audit-fixes-server: observable gauge, <c>{call}</c>: antimalware provider calls on this worker node still
        /// running past their file's scan deadline (stuck; event 4316). No tags. Back to 0 only when the calls return.
        /// </summary>
        public const string ScanStuckCalls = "yanki.files.scan.stuck_calls";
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

        /// <summary>Histogram, <c>ms</c>: time a Hello waited for the node's concurrency limit (until m3-wave also the replay reads; they are <see cref="CatchUpWait"/> now).</summary>
        public const string ConcurrencyWait = "yanki.realtime.inbound.concurrency_wait";

        /// <summary>
        /// M3 (m3-wave), histogram, <c>ms</c>: time an admitted catch-up read waited for the node's catch-up admission (0 when
        /// it found a free slot). Tag <see cref="Tags.Kind"/>: <c>resume</c>, <c>sync</c>, <c>changes</c>.
        /// </summary>
        public const string CatchUpWait = "yanki.realtime.inbound.catch_up_wait";

        /// <summary>M3 (m3-wave), histogram, <c>{read}</c>: catch-up reads running on the node when one is admitted, itself included.</summary>
        public const string CatchUpInFlight = "yanki.realtime.inbound.catch_up_in_flight";

        /// <summary>M3 (m3-wave), histogram, <c>{read}</c>: catch-up reads waiting when one starts to wait, itself included.</summary>
        public const string CatchUpQueued = "yanki.realtime.inbound.catch_up_queued";

        /// <summary>
        /// M3 (m3-wave), counter, <c>{request}</c>: HTTP catch-up reads answered <c>429</c> because the queue was full or (m3-catchup)
        /// the user already had 16 HTTP catch-up reads waiting or running on the node. Tag <see cref="Tags.Kind"/>: <c>sync</c>, <c>changes</c>.
        /// </summary>
        public const string CatchUpRejected = "yanki.realtime.inbound.catch_up_rejected";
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

        /// <summary>M3 (m3-teams): counter, <c>{team}</c>: teams created.</summary>
        public const string TeamsCreated = "yanki.chat.teams_created";

        /// <summary>M3 (m3-teams): counter, <c>{request}</c>: team and channel management writes answered. Tags <see cref="Tags.Type"/> (<see cref="TagValues.ManagementTypes"/>), <see cref="Tags.Code"/> (<c>ok</c> or the HTTP problem code).</summary>
        public const string ManagementWrites = "yanki.chat.management_writes";

        /// <summary>M3 (m3-users): histogram, <c>ms</c>: one directory request, SQL included. Tags <see cref="Tags.Type"/> (<c>resolve</c>, <c>search</c>), <see cref="Tags.Result"/>.</summary>
        public const string DirectoryDuration = "yanki.chat.directory_duration";
    }

    /// <summary>M3: instruments of <see cref="Meters.Search"/>.</summary>
    public static class Search
    {
        /// <summary>m3-search-query: histogram, <c>ms</c>: one <c>GET /api/v1/search</c> on the api node, authorization read and failover included. Tag <see cref="Tags.Result"/> (<see cref="TagValues.SearchResults"/>).</summary>
        public const string RequestDuration = "yanki.search.request_duration";

        /// <summary>m3-search-query: histogram, <c>{scope}</c>: scopes one search request carried.</summary>
        public const string RequestScopes = "yanki.search.request_scopes";

        /// <summary>m3-search-query: counter, <c>{attempt}</c>: attempts that went to another search node. Tag <see cref="Tags.Reason"/> (<c>unavailable</c>, <c>timeout</c>, <c>failed</c>).</summary>
        public const string Failovers = "yanki.search.failovers";

        /// <summary>m3-search-index: histogram, <c>ms</c>: one query inside the index. Tag <see cref="Tags.Result"/> (<c>ok</c>, <c>invalid_cursor</c>, <c>invalid_query</c>, <c>failed</c>; a caller that went away is not recorded).</summary>
        public const string QueryDuration = "yanki.search.query_duration";

        /// <summary>m3-search-node: counter, <c>{document}</c>: documents applied by the feed. Tag <see cref="Tags.Kind"/> (<c>new</c>, <c>edit</c>, <c>delete</c>, <c>repair</c>).</summary>
        public const string FeedDocuments = "yanki.search.feed_documents";

        /// <summary>m3-search-node: histogram, <c>ms</c>: from a message's id time to applied. Tag <see cref="Tags.Kind"/>: <c>new</c> (the eager read, sampled per caught-up page), <c>recheck</c> and <c>settle</c> (late rows, each; m3-search-followups2).</summary>
        public const string FeedLag = "yanki.search.feed_lag";

        /// <summary>m3-search-followups2: counter, <c>{row}</c>: rows that committed after the eager read passed their id (P20 (et)). Tag <see cref="Tags.Kind"/> (<c>recheck</c>, <c>settle</c>: the read that found them; the start replay is not counted).</summary>
        public const string FeedLateRows = "yanki.search.feed_late_rows";

        /// <summary>m3-search-followups2: counter, <c>{seq}</c>: seqs the repair found no row for, each given a seq placeholder (P20 (es)).</summary>
        public const string FeedSeqPlaceholders = "yanki.search.feed_seq_placeholders";

        /// <summary>m3-search-node: counter, <c>{message}</c>: messages the repair path found missed by the window (T9).</summary>
        public const string FeedRepairs = "yanki.search.feed_repairs";

        /// <summary>m3-search-node: counter, <c>{document}</c>: documents written by a rebuild.</summary>
        public const string RebuildDocuments = "yanki.search.rebuild_documents";

        /// <summary>m3-search-node: observable gauge, <c>{document}</c>: documents in the serving index.</summary>
        public const string IndexDocuments = "yanki.search.index_documents";

        /// <summary>m3-search-node: counter, <c>{row}</c>: <c>message_changes</c> rows swept by retention.</summary>
        public const string ChangesSwept = "yanki.search.changes_swept";
    }

    /// <summary>M3: instruments of <see cref="Meters.Operations"/> (m3-ops).</summary>
    public static class Operations
    {
        /// <summary>Counter, <c>{row}</c>: <c>metrics_1m</c> rows written. Tag <see cref="Tags.Result"/> (<c>ok</c>, <c>failed</c>).</summary>
        public const string MetricRowsWritten = "yanki.ops.metric_rows_written";

        /// <summary>Counter, <c>{report}</c>: client error reports. Tags <see cref="Tags.Kind"/> (<c>ClientErrorKinds</c>), <see cref="Tags.Result"/> (<see cref="TagValues.ClientErrorResults"/>).</summary>
        public const string ClientErrors = "yanki.ops.client_errors";

        /// <summary>Counter, <c>{row}</c>: rows deleted by the retention sweeper. Tag <see cref="Tags.Table"/>.</summary>
        public const string RetentionDeleted = "yanki.ops.retention_deleted";

        /// <summary>Counter, <c>{event}</c>: loss audit recordings. Tags <see cref="Tags.Type"/> (<c>synced</c>, <c>digest</c>, <c>completed</c>), <see cref="Tags.Result"/> (<c>written</c>, <c>coalesced</c>, <c>dropped</c>, <c>failed</c>).</summary>
        public const string LossAuditRecords = "yanki.ops.loss_audit_records";
    }

    /// <summary>
    /// M5: the signalling proxy's instruments of <see cref="Meters.Media"/> that the minute series read (the rest are named
    /// in <c>MediaProxyMetrics</c>).
    /// </summary>
    public static class MediaProxy
    {
        /// <summary>Up-down counter, <c>{connection}</c>: proxied signalling WebSockets open now. No tags.</summary>
        public const string ConnectionsOpen = "yanki.media.proxy.connections_open";

        /// <summary>Counter, <c>{request}</c>: forwarded requests whose upstream failed. Tag <see cref="ErrorTag"/>.</summary>
        public const string UpstreamFailures = "yanki.media.proxy.upstream_failures";

        /// <summary>The tag of <see cref="UpstreamFailures"/> (<c>connect</c>, <c>timed_out</c>, <c>response</c>, <c>upgrade</c>, <c>other</c>).</summary>
        public const string ErrorTag = "error";

        /// <summary><see cref="ErrorTag"/>: the media node could not be reached or refused the connection.</summary>
        public const string ErrorConnect = "connect";

        /// <summary><see cref="ErrorTag"/>: the media node did not answer in time.</summary>
        public const string ErrorTimedOut = "timed_out";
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
        /// <summary>
        /// Event kind: <c>message_appended</c>, <c>message_changed</c>, <c>membership_changed</c>, <c>read_updated</c>,
        /// <c>typing</c>, <c>presence</c>, <c>control</c>; M3 hints <c>own_reactions_updated</c>, <c>conversation_updated</c>,
        /// <c>team_updated</c>. Search feed: <c>new</c>, <c>edit</c>, <c>delete</c>, <c>repair</c>; late rows and their lag:
        /// <c>recheck</c>, <c>settle</c>. Client error: the
        /// <c>ClientErrorKinds</c> values.
        /// </summary>
        public const string Kind = "kind";

        /// <summary>Delivery path: <c>live</c>, <c>gap_fill</c>, <c>catch_up</c>, <c>replay</c>, <c>rebroadcast</c> (the <c>DeliveryPath</c> values).</summary>
        public const string Path = "path";

        /// <summary>Overflow scope: <c>conversation</c>, <c>full</c>.</summary>
        public const string Scope = "scope";

        /// <summary>
        /// ResyncRequired reason: the closed set <see cref="ResyncReasons"/> (P14: one value per send path of the hub);
        /// session cache miss: <c>absent</c>, <c>untrusted</c>; search failover: <c>unavailable</c>, <c>timeout</c>, <c>failed</c>.
        /// </summary>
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

        /// <summary>
        /// Client frame type (the <c>oneof</c> field name, as in <c>yanki.realtime.frames</c>; M3 adds <c>editMessage</c>,
        /// <c>addReaction</c>, <c>removeReaction</c>) or chat command (<c>send</c>, <c>delete</c>, <c>mark_read</c>; M3
        /// <c>edit</c>, <c>add_reaction</c>, <c>remove_reaction</c>, <c>admin_remove</c>); management write
        /// (<see cref="TagValues.ManagementTypes"/>); directory request (<c>resolve</c>, <c>search</c>); loss audit
        /// recording (<c>synced</c>, <c>digest</c>, <c>completed</c>).
        /// </summary>
        public const string Type = "type";

        /// <summary>Reply code: <c>ok</c> or the <c>ErrorCode</c> name.</summary>
        public const string Code = "code";

        /// <summary>
        /// Budget: <c>user_send</c>, <c>conversation_send</c>, <c>request_queue</c>, <c>mark_read</c>, <c>focus</c>,
        /// <c>presence</c>, <c>replay_hello</c>, <c>conversation_create</c>, <c>member_add</c>; M3 <c>user_reaction</c>,
        /// <c>management</c>, <c>reaction_detail</c>, <c>directory</c>, <c>search</c>, <c>loss_audit</c>,
        /// <c>client_error</c> (the HTTP ones are the <c>ChatRateBucket</c> names in snake case).
        /// </summary>
        public const string Budget = "budget";

        /// <summary>Conversation type: <c>dm</c>, <c>group</c>, <c>channel</c>.</summary>
        public const string ConversationType = "conversation_type";

        /// <summary>Data operation: the method name without <c>Async</c>, in snake case (<c>append</c>, <c>read_replay</c>, …; M3 <c>edit</c>, <c>react</c>, <c>read_thread</c>, …).</summary>
        public const string Operation = "operation";

        /// <summary>M3: a table of the retention sweeper: <c>metrics_1m</c>, <c>client_errors</c>, <c>loss_audits</c>, <c>jobs</c>, <c>message_changes</c>.</summary>
        public const string Table = "table";
    }

    /// <summary>
    /// M3 (P14): the closed set of <c>ResyncRequired</c> reasons, one per send path of the hub; m3-hub only emits these
    /// (the tag of <see cref="Delivery.ResyncRequired"/>, counted per resync, never per message).
    /// </summary>
    public static class ResyncReasons
    {
        /// <summary>The outbound queue overflowed (conversation-scoped or full).</summary>
        public const string QueueOverflow = "queue_overflow";

        /// <summary>The resume plan put the conversation over its limit (more conversations or rows than the plan reads).</summary>
        public const string ReplayPlan = "replay_plan";

        /// <summary>The replay gate's live buffer overflowed while the conversation replayed.</summary>
        public const string ReplayBuffer = "replay_buffer";

        /// <summary>The replay of the conversation was abandoned before it completed (its rows would cross a cap).</summary>
        public const string ReplayAbandoned = "replay_abandoned";

        /// <summary>The node's replay budget refused the Hello's replay.</summary>
        public const string ReplayBudget = "replay_budget";

        /// <summary>The inbound frame path answered with <c>ResyncRequired</c> (the Hello or request path of a connection).</summary>
        public const string Inbound = "inbound";

        /// <summary>The sequencer's gap fill from SQL failed.</summary>
        public const string GapFillFailed = "gap_fill_failed";

        /// <summary>The sequencer saw a gap above 1,000 seq (logged at Information, rate-limited).</summary>
        public const string GapTooLarge = "gap_too_large";

        /// <summary>
        /// The member list an event needed could not be read through every retry; the members of the last cached list are
        /// asked to resync the conversation (messages, membership changes, persistent hints; an ephemeral hint never resyncs).
        /// </summary>
        public const string MemberLoadFailed = "member_load_failed";

        /// <summary>Every reason, for tests and the dump.</summary>
        public static IReadOnlyList<string> All { get; } =
            [QueueOverflow, ReplayPlan, ReplayBuffer, ReplayAbandoned, ReplayBudget, Inbound, GapFillFailed, GapTooLarge, MemberLoadFailed];
    }

    /// <summary>M3: closed tag value sets that are not a single enum elsewhere.</summary>
    public static class TagValues
    {
        /// <summary>Team and channel management writes (tag <see cref="Tags.Type"/> of <see cref="Chat.ManagementWrites"/>).</summary>
        public static IReadOnlyList<string> ManagementTypes { get; } =
        [
            "team_update", "team_member_add", "team_member_remove", "team_role", "channel_update", "channel_join",
            "channel_leave", "channel_member_add", "channel_member_remove", "channel_role", "settings",
        ];

        /// <summary>Results of <see cref="Search.RequestDuration"/>: the answer the api node gave.</summary>
        public static IReadOnlyList<string> SearchResults { get; } =
            ["ok", "bad_request", "not_found", "limit_exceeded", "rate_limited", "unavailable"];

        /// <summary>Results of <see cref="Operations.ClientErrors"/>.</summary>
        public static IReadOnlyList<string> ClientErrorResults { get; } = ["stored", "refused", "rate_limited", "dropped"];
    }
}
