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
}

/// <summary>Maps the fixture knobs (<see cref="FlowFixture.LimitKeys"/>) onto the options.</summary>
internal static class FlowLimits
{
    /// <summary>The knobs of "M3 ekleri" whose options the product gets with m3-integration.</summary>
    private static readonly HashSet<string> M3Keys = new(StringComparer.Ordinal)
    {
        "maxMentionsPerMessage", "maxReactionsPerMessage", "editWindowSeconds", "everyoneMaxMembers", "userReactionBurst", "userReactionPerSecond",
        "userManageBurst", "userManagePerMinute",
    };

    /// <summary>
    /// Why the M2 host cannot apply <paramref name="limits"/>, or null. The creation bucket has one option
    /// (<see cref="ChatOptions.ConversationCreatesPerMinute"/>, burst equal to the per-minute rate), so
    /// <c>userCreateBurst</c> and <c>userCreatePerMinute</c> map only when they agree and are whole.
    /// </summary>
    public static string? Unsupported(IReadOnlyDictionary<string, double> limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        if (limits.Keys.FirstOrDefault(M3Keys.Contains) is { } m3)
        {
            return $"limit '{m3}' has no option before m3-integration";
        }

        if (CreatesPerMinute(limits) is { } rate && (rate != Math.Floor(rate) || (limits.TryGetValue("userCreateBurst", out double burst) && burst != rate)))
        {
            return "userCreateBurst must equal a whole userCreatePerMinute: ChatOptions has one creation knob (burst = rate) before m3-integration";
        }

        return null;
    }

    private static double? CreatesPerMinute(IReadOnlyDictionary<string, double> limits) =>
        limits.TryGetValue("userCreatePerMinute", out double rate) ? rate
        : limits.TryGetValue("userCreateBurst", out double burst) ? burst
        : null;

    /// <summary>The realtime knobs, applied as the fixture gives them.</summary>
    public static void Apply(IReadOnlyDictionary<string, double> limits, RealtimeOptions options)
    {
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(options);
        foreach ((string key, double value) in limits)
        {
            switch (key)
            {
                case "userSendBurst":
                    options.UserSendBurst = (int)value;
                    break;
                case "userSendPerSecond":
                    options.UserSendPerSecond = value;
                    break;
                case "replayLiveBufferCapacity":
                    options.ReplayLiveBufferCapacity = (int)value;
                    break;
                case "maxFocus":
                    options.MaxFocus = (int)value;
                    break;
                case "maxPresenceSubscriptions":
                    options.MaxPresenceSubscriptions = (int)value;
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
                    options.MaxBodyLength = (int)value;
                    break;
                case "maxGroupMembers":
                    options.MaxGroupMembers = (int)value;
                    break;
            }
        }

        if (CreatesPerMinute(limits) is { } rate)
        {
            options.ConversationCreatesPerMinute = (int)rate;
        }
    }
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
