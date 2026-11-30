using Microsoft.Extensions.Options;
using Yanki.Core.Chat;
using Yanki.Core.Configuration;

namespace Yanki.Core.Teams;

/// <summary>
/// The management bucket of P6 (docs/protocol.md "Sınırlar ve hız (M3)"): one per user and node, shared by every team and
/// channel management write (name, description, topic, archive, roles, member add and remove, join, leave) and the
/// member's own settings. <c>TeamsOptions.ManagementWritesPerMinute</c> (a real number), burst
/// <c>TeamsOptions.ManagementBurst</c>. Team and channel creation draw from M2's creation bucket
/// (<see cref="ChatBudgets.TryTakeCreate"/>) instead. Singleton, thread-safe.
/// </summary>
public sealed class TeamManagementBudget
{
    private readonly TokenBucketSet<Guid> _buckets;
    private readonly double _ratePerSecond;
    private readonly double _burst;

    public TeamManagementBudget(IOptions<TeamsOptions> options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        _buckets = new TokenBucketSet<Guid>(time);
        _ratePerSecond = options.Value.ManagementWritesPerMinute / 60d;
        _burst = Math.Max(1, options.Value.ManagementBurst);
    }

    /// <summary>Takes one write from <paramref name="userId"/>'s bucket; false with the wait when it is empty.</summary>
    public bool TryTake(Guid userId, out TimeSpan retryAfter) => _buckets.TryTake(userId, _ratePerSecond, _burst, out retryAfter);

    /// <summary>
    /// Gives a token back when the write found, under its lock, an answer the protocol orders before the bucket (a race
    /// with another write: the caller left the team or lost the role in the meantime).
    /// </summary>
    public void Refund(Guid userId) => _buckets.Refund(userId, _ratePerSecond, _burst);
}
