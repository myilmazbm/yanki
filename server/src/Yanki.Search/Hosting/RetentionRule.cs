using Yanki.Data.Search;

namespace Yanki.Search.Hosting;

/// <summary>
/// T9: a search node whose cursor is older than <c>message_changes</c>' retention is not ready and rebuilds.
/// </summary>
/// <remarks>
/// The sweep deletes a row only when it is older than the retention and, if any search node still counts, at or below
/// the smallest change cursor of the counting nodes (<see cref="ISearchNodeSql.SweepChangesAsync"/>). A node may not be
/// counted (it was down, its status row is stale, or its process got a new node id), so its safety cannot rest on its row.
/// It rests on two facts the node has itself: (1) <see cref="FeedState.SafeAt"/>, a moment its committed change cursor was
/// caught up: every change it lacks was written after <c>SafeAt − margin</c>, so none of them can be swept before
/// <c>SafeAt − margin + retention</c>; (2) the first unread change row, for a node that runs but lags. Both are tested a
/// guard before the sweep could act.
/// </remarks>
public static class RetentionRule
{
    /// <summary>Reasons (closed set, logged and shown in the node's state).</summary>
    public static class Reasons
    {
        /// <summary>The first unread change row is (almost) as old as the retention.</summary>
        public const string ChangesExpired = "changes_expired";

        /// <summary>The index was last caught up (almost) a retention ago.</summary>
        public const string IndexExpired = "index_expired";

        /// <summary>Nothing records when the index was last caught up.</summary>
        public const string NoSafePoint = "no_safe_point";
    }

    /// <summary>The safety guard: the node gives up this much before the sweep could (a tenth of the retention, at most 10 minutes).</summary>
    public static TimeSpan Guard(TimeSpan retention) => TimeSpan.FromTicks(Math.Min(TimeSpan.FromMinutes(10).Ticks, retention.Ticks / 10));

    /// <summary>Why the node is behind, or null when it is not.</summary>
    /// <param name="state">The SQL facts (clock, first unread change).</param>
    /// <param name="retention">The change table's retention.</param>
    /// <param name="margin">The feed margin.</param>
    /// <param name="safeAt">When the committed change cursor was last caught up (SQL clock); null when unknown.</param>
    public static string? Behind(RetentionState state, TimeSpan retention, TimeSpan margin, DateTime? safeAt)
    {
        ArgumentNullException.ThrowIfNull(state);
        DateTime limit = state.Now - retention + Guard(retention);
        if (state.FirstUnreadChangeAt is { } firstUnread && firstUnread < limit)
        {
            return Reasons.ChangesExpired;
        }

        if (safeAt is not { } safe)
        {
            return Reasons.NoSafePoint;
        }

        return safe - margin < limit ? Reasons.IndexExpired : null;
    }
}
