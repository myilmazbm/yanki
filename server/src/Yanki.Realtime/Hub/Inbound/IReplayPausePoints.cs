using Yanki.Realtime.Contracts;

namespace Yanki.Realtime.Hub.Inbound;

/// <summary>
/// Test hook of the fixture server actions <c>pause-replay</c> and <c>pause-replay-after-bound</c>
/// (docs/protocol.md "Altın fixture biçimi v2", "Adımlar"). Not registered in production; a test host
/// registers one. Consulted once per replay, synchronously, when the connection's Hello is answered.
/// </summary>
internal interface IReplayPausePoints
{
    /// <summary>The pause for the replay of <paramref name="connection"/>'s Hello, or null to run it straight through.</summary>
    IReplayPause? OnReplayStarting(IRealtimeConnection connection);
}

/// <summary>The two places a replay can be held.</summary>
internal interface IReplayPause
{
    /// <summary>After the plan and the plan's <c>ResyncRequired</c>, before the first replay read (<c>pause-replay</c>).</summary>
    ValueTask BeforeFirstReadAsync(CancellationToken cancellationToken);

    /// <summary>After the bounds of the first planned conversation are read, before its first replay frame (<c>pause-replay-after-bound</c>).</summary>
    ValueTask AfterFirstBoundsAsync(CancellationToken cancellationToken);
}
