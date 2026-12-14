using Yanki.Core.Configuration;
using Yanki.Realtime.Configuration;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Hub.Inbound;
using Yanki.Testing.Realtime;

namespace Yanki.ContractTests.Flows.Runner;

/// <summary>
/// The ids a seeded flow refers to (docs/protocol.md "Tohum": "Kimlikleri koşucu seçer"): users and
/// conversations by logical name, seeded messages by (conversation, seq), and one session token per actor.
/// </summary>
internal sealed class FlowWorld
{
    public Dictionary<string, Guid> Users { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, Guid> Conversations { get; } = new(StringComparer.Ordinal);

    public Dictionary<(string Conversation, long Seq), Guid> Messages { get; } = [];

    /// <summary>Actor → session token (each actor its own session).</summary>
    public Dictionary<string, string> Tokens { get; } = new(StringComparer.Ordinal);

    /// <summary>Teams by logical name (<c>{{team:x}}</c>).</summary>
    public Dictionary<string, Guid> Teams { get; } = new(StringComparer.Ordinal);

    /// <summary>The seed these ids were made for; <c>{{audit:…}}</c> derives its value from it.</summary>
    public FlowSeed Seed { get; set; } = FlowSeed.Empty;
}

/// <summary>
/// What the flow runner needs from a server under test. One host runs one flow: the limits of the flow
/// are applied when the host is built (<see cref="FlowLimits"/>).
/// </summary>
internal interface IFlowHost : IAsyncDisposable
{
    /// <summary>The pause points the replay of this host consults (registered as <see cref="IReplayPausePoints"/>).</summary>
    FlowReplayPauses Pauses { get; }

    /// <summary>The <c>unavailable-next</c> and <c>lose-next-live</c> hooks (<see cref="FlowFaults.Installed"/> when this host has them).</summary>
    FlowFaults Faults { get; }

    /// <summary>Applies the seed and issues a session per actor.</summary>
    Task<FlowWorld> PrepareAsync(FlowFixture fixture, CancellationToken cancellationToken);

    /// <summary>Opens a WebSocket to the realtime endpoint.</summary>
    Task<RealtimeTestClient> ConnectAsync(CancellationToken cancellationToken);

    /// <summary>An HTTP client for the same server.</summary>
    HttpClient CreateHttpClient();

    /// <summary>The <c>drain</c> server action.</summary>
    Task DrainAsync(CancellationToken cancellationToken);

    /// <summary>The <c>revoke-session</c> server action for the connection that received <c>Welcome.sessionId = connectionId</c>.</summary>
    Task RevokeSessionAsync(Guid connectionId, CancellationToken cancellationToken);

    /// <summary>The <c>index-sync</c> server action: returns once every search index of the host has applied every change committed before the call.</summary>
    Task IndexSyncAsync(CancellationToken cancellationToken);

    /// <summary>
    /// M4: the <c>scan-settle</c> server action (docs/protocol.md "M4 ekleri"): every completed upload without a result
    /// gets <paramref name="verdict"/> (<c>clean</c>, <c>harmful</c>, <c>failed</c>, <c>not-scanned</c>) and the call
    /// returns once the results and their revs are committed. Implemented by m4-files-scan with the fake scanner.
    /// </summary>
    Task ScanSettleAsync(string verdict, CancellationToken cancellationToken);

    /// <summary>
    /// M4: the <c>file-policy</c> server action (docs/protocol.md "M4 ekleri"): the file policy's "unscanned downloads
    /// allowed" value becomes <paramref name="allowed"/>, and every later step of the flow (a download, a preview, a
    /// <c>Welcome</c>) meets the new value: no cache of the host stands between.
    /// </summary>
    Task SetUnscannedDownloadAllowedAsync(bool allowed, CancellationToken cancellationToken);

    /// <summary>
    /// M5: the <c>ring-expire</c> server action (docs/protocol.md "M5 ekleri"): the ring of <paramref name="callId"/> (every
    /// ringing call when null) reaches its deadline now, as if its ring length had passed, and the call returns once the
    /// deadline's transitions, their hints and the call card are committed and published. Behind the hook
    /// <see cref="FlowCalls.RingExpireAsync"/> (m5-calls-jobs).
    /// </summary>
    Task RingExpireAsync(Guid? callId, CancellationToken cancellationToken);

    /// <summary>
    /// M5: the <c>media-event</c> server action (docs/protocol.md "M5 ekleri"): the call's media node reports
    /// <paramref name="mediaEvent"/> (<c>participant-joined</c>, <c>participant-left</c> for <paramref name="userId"/>'s
    /// current seat, <c>room-finished</c>) for the call's own node and room, as the webhook would; the call returns once the
    /// event's transitions and hints are committed and published. Behind the hook <see cref="FlowCalls.MediaEventAsync"/>
    /// (m5-livekit's fake media node, m5-calls' handling).
    /// </summary>
    Task MediaEventAsync(string mediaEvent, Guid callId, Guid? userId, CancellationToken cancellationToken);
}

/// <summary>
/// Maps the fixture knobs (<see cref="FlowFixture.LimitKeys"/>) onto the options. Rates are real numbers and map as
/// written (P15 c), with the fixture's own value (every rate option validates down to the smallest rate a fixture
/// writes, 0.001); bursts are whole numbers.
/// </summary>
internal static class FlowLimits
{
    /// <summary>The realtime knobs.</summary>
    public static void Apply(IReadOnlyDictionary<string, double> limits, RealtimeOptions options)
    {
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(options);
        foreach ((string key, double value) in limits)
        {
            switch (key)
            {
                case "userSendBurst":
                    options.UserSendBurst = Whole(key, value);
                    break;
                case "userSendPerSecond":
                    options.UserSendPerSecond = value;
                    break;
                case "userReactionBurst":
                    options.UserReactionBurst = Whole(key, value);
                    break;
                case "userReactionPerSecond":
                    options.UserReactionPerSecond = value;
                    break;
                case "replayLiveBufferCapacity":
                    options.ReplayLiveBufferCapacity = Whole(key, value);
                    break;
                case "maxFocus":
                    options.MaxFocus = Whole(key, value);
                    break;
                case "maxPresenceSubscriptions":
                    options.MaxPresenceSubscriptions = Whole(key, value);
                    break;
            }
        }
    }

    /// <summary>The chat knobs.</summary>
    public static void Apply(IReadOnlyDictionary<string, double> limits, ChatOptions options)
    {
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(options);
        foreach ((string key, double value) in limits)
        {
            switch (key)
            {
                case "maxBodyLength":
                    options.MaxBodyLength = Whole(key, value);
                    break;
                case "maxGroupMembers":
                    options.MaxGroupMembers = Whole(key, value);
                    break;
                case "maxMentionsPerMessage":
                    options.MaxMentionsPerMessage = Whole(key, value);
                    break;
                case "maxReactionsPerMessage":
                    options.MaxReactionsPerMessage = Whole(key, value);
                    break;
                case "editWindowSeconds":
                    options.EditWindowSeconds = Whole(key, value);
                    break;
                case "everyoneMaxMembers":
                    options.EveryoneMaxMembers = Whole(key, value);
                    break;
                case "userCreatePerMinute":
                    options.ConversationCreatesPerMinute = value;
                    break;
                case "userCreateBurst":
                    options.ConversationCreateBurst = Whole(key, value);
                    break;
            }
        }
    }

    /// <summary>The management bucket's knobs (P6).</summary>
    public static void Apply(IReadOnlyDictionary<string, double> limits, TeamsOptions options)
    {
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(options);
        foreach ((string key, double value) in limits)
        {
            switch (key)
            {
                case "userManagePerMinute":
                    options.ManagementWritesPerMinute = value;
                    break;
                case "userManageBurst":
                    options.ManagementBurst = Whole(key, value);
                    break;
            }
        }
    }

    /// <summary>A count knob: the parser already refused a burst that is not whole; a count is never fractional either.</summary>
    private static int Whole(string key, double value) =>
        value == Math.Floor(value) && value <= int.MaxValue
            ? (int)value
            : throw new NotSupportedException($"limit '{key}' must be a whole number, not {value}");
}

/// <summary>
/// The <c>pause-replay</c>, <c>pause-replay-after-bound</c> and <c>resume-replay</c> server actions: armed
/// per user for that user's next Hello, released by <c>resume-replay</c>.
/// </summary>
internal sealed class FlowReplayPauses : IReplayPausePoints
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Pause> _armed = [];
    private readonly Dictionary<Guid, Pause> _running = [];

    public void Arm(Guid userId, bool afterBound)
    {
        lock (_gate)
        {
            _armed[userId] = new Pause(afterBound);
        }
    }

    public void Resume(Guid userId)
    {
        lock (_gate)
        {
            if (_armed.Remove(userId, out Pause? armed))
            {
                armed.Release();
            }

            if (_running.Remove(userId, out Pause? running))
            {
                running.Release();
            }
        }
    }

    /// <summary>
    /// Waits until the replay paused for <paramref name="userId"/> stands at its pause point (a <c>barrier</c> of that
    /// actor): the Pong of a barrier only says the read loop is past the Hello, while the replay runs detached and may not
    /// have made its reads yet. Returns at once when no pause is armed or running for the user, and after
    /// <paramref name="limit"/> if the replay never gets there (the fixture's next expectations then fail on their own).
    /// </summary>
    public async Task WaitAtPausePointAsync(Guid userId, TimeSpan limit, CancellationToken cancellationToken)
    {
        Pause? pause;
        lock (_gate)
        {
            if (!_running.TryGetValue(userId, out pause) && !_armed.TryGetValue(userId, out pause))
            {
                return;
            }
        }

        try
        {
            await pause.Reached.WaitAsync(limit, cancellationToken);
        }
        catch (TimeoutException)
        {
            // No replay reached the point (a Hello without a resume set, say); the fixture's expectations decide.
        }
    }

    public IReplayPause? OnReplayStarting(IRealtimeConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        lock (_gate)
        {
            if (connection.UserId is not { } user || !_armed.Remove(user, out Pause? pause))
            {
                return null;
            }

            _running[user] = pause;
            return pause;
        }
    }

    private sealed class Pause(bool afterBound) : IReplayPause
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes when the replay stands at this pause's point.</summary>
        public Task Reached => _reached.Task;

        public void Release()
        {
            _reached.TrySetResult();
            _released.TrySetResult();
        }

        public async ValueTask BeforeFirstReadAsync(CancellationToken cancellationToken)
        {
            if (!afterBound)
            {
                _reached.TrySetResult();
                await _released.Task.WaitAsync(cancellationToken);
            }
        }

        public async ValueTask AfterFirstBoundsAsync(CancellationToken cancellationToken)
        {
            if (afterBound)
            {
                _reached.TrySetResult();
                await _released.Task.WaitAsync(cancellationToken);
            }
        }
    }
}
