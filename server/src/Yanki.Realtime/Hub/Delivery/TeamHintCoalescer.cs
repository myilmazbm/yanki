using Yanki.Core.Conversations;

namespace Yanki.Realtime.Hub.Delivery;

/// <summary>
/// What one <c>TeamUpdated</c> broadcast of a team carries after coalescing: the team's General channel when the team
/// itself changed (its members get the hint, through the channel's member list), and the users whose own membership or
/// role changed. Several changes of one window merge into one broadcast: the routing is the union of their recipients.
/// </summary>
/// <param name="TeamId">The team.</param>
/// <param name="GeneralChannelId">The team's General channel (the routing conversation of a team-scoped change; informational otherwise).</param>
/// <param name="ToTeam">At least one change of the batch was to the team itself (every member gets it).</param>
/// <param name="MembersRev">The highest General <c>members_rev</c> of the team-scoped changes (T4: delivery waits for a member list that new); 0 when none.</param>
/// <param name="UserIds">The users named by user-scoped changes, in first-seen order, without duplicates.</param>
internal sealed record TeamHintBatch(Guid TeamId, Guid GeneralChannelId, bool ToTeam, long MembersRev, IReadOnlyList<Guid> UserIds);

/// <summary>
/// The per-team coalescing of <c>TeamUpdated</c> on this node (docs/protocol.md "İpuçları (M3)", P5): at most one
/// broadcast per team per <c>Yanki:Realtime:TeamUpdatedWindowMs</c>. The first change of a window goes at once; the
/// changes that arrive while the window is open are merged (their recipients united) and go as one broadcast when it
/// closes, which opens the next window. A window that closes with nothing pending ends the team's entry. A window of 0
/// turns coalescing off (the flow runners, docs/protocol.md "M3 ekleri").
/// </summary>
/// <remarks>
/// Not a hot path (team changes are management writes, at most 30 a minute per user, P6): one lock over a dictionary,
/// one timer per team with an open window. The broadcast callback runs outside the lock, on the caller's thread for the
/// first change and on a timer thread for a merged one; it must not throw.
/// </remarks>
internal sealed class TeamHintCoalescer : IDisposable
{
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, Window> _windows = [];
    private readonly TimeProvider _time;
    private readonly TimeSpan _window;
    private readonly Action<TeamHintBatch> _broadcast;
    private bool _disposed;

    public TeamHintCoalescer(TimeProvider time, int windowMs, Action<TeamHintBatch> broadcast)
    {
        _time = time;
        _window = TimeSpan.FromMilliseconds(Math.Max(0, windowMs));
        _broadcast = broadcast;
    }

    /// <summary>Teams with an open window (tests).</summary>
    internal int OpenWindows
    {
        get
        {
            lock (_lock)
            {
                return _windows.Count;
            }
        }
    }

    /// <summary>Accepts one committed <see cref="TeamUpdatedEvent"/>: broadcast now, or merged into the open window.</summary>
    public void Offer(TeamUpdatedEvent change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var batch = new Pending(change.TeamId, change.ConversationId);
        batch.Merge(change);
        if (_window <= TimeSpan.Zero)
        {
            _broadcast(batch.ToBatch());
            return;
        }

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            if (_windows.TryGetValue(change.TeamId, out Window? open))
            {
                (open.Pending ??= new Pending(change.TeamId, change.ConversationId)).Merge(change);
                return;
            }

            var window = new Window();
            window.Timer = _time.CreateTimer(static state => ((WindowState)state!).Owner.OnWindowClosed(((WindowState)state!).TeamId),
                new WindowState(this, change.TeamId), _window, Timeout.InfiniteTimeSpan);
            _windows[change.TeamId] = window;
        }

        _broadcast(batch.ToBatch());
    }

    /// <summary>Drops every open window; nothing pending is broadcast afterwards (host shutdown).</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            foreach (Window window in _windows.Values)
            {
                window.Timer?.Dispose();
            }

            _windows.Clear();
        }
    }

    private void OnWindowClosed(Guid teamId)
    {
        TeamHintBatch batch;
        lock (_lock)
        {
            if (_disposed || !_windows.TryGetValue(teamId, out Window? window))
            {
                return;
            }

            if (window.Pending is not { } pending)
            {
                window.Timer?.Dispose();
                _windows.Remove(teamId);
                return;
            }

            batch = pending.ToBatch();
            window.Pending = null;
            window.Timer?.Change(_window, Timeout.InfiniteTimeSpan);
        }

        _broadcast(batch);
    }

    private sealed class Window
    {
        public ITimer? Timer { get; set; }

        public Pending? Pending { get; set; }
    }

    private sealed record WindowState(TeamHintCoalescer Owner, Guid TeamId);

    /// <summary>The merged recipients of the changes of one window.</summary>
    private sealed class Pending(Guid teamId, Guid generalChannelId)
    {
        private readonly List<Guid> _users = [];
        private HashSet<Guid>? _seen;
        private Guid _general = generalChannelId;
        private bool _toTeam;
        private long _membersRev;

        public void Merge(TeamUpdatedEvent change)
        {
            if (change.Scope == TeamUpdateScope.Team)
            {
                _toTeam = true;
                _general = change.ConversationId;
                _membersRev = Math.Max(_membersRev, change.MembersRev);
                return;
            }

            _seen ??= [];
            foreach (Guid user in change.UserIds)
            {
                if (_seen.Add(user))
                {
                    _users.Add(user);
                }
            }
        }

        public TeamHintBatch ToBatch() => new(teamId, _general, _toTeam, _membersRev, [.. _users]);
    }
}
