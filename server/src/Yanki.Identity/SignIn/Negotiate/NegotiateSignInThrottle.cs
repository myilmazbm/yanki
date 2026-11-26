using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using Yanki.Identity.SignIn.Ldap;

namespace Yanki.Identity.SignIn.Negotiate;

/// <summary>
/// The node-local limit of the Negotiate endpoint: failed handshakes per client address (sliding
/// window). Only failures use up the allowance, so many users behind one proxy address still sign in;
/// once it is used up, the address's tokens are refused before SSPI until the window moves on. Also
/// counts the refused attempts for their audit rows (<see cref="SignInRefusalAuditGate"/>).
/// </summary>
internal sealed class NegotiateSignInThrottle : IDisposable
{
    private readonly PartitionedRateLimiter<string> _failures;
    private readonly SignInRefusalAuditGate _refusals;

    public NegotiateSignInThrottle(IOptions<NegotiateSignInOptions> options, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        NegotiateSignInOptions value = options.Value;
        Window = value.ClientAddressWindow;
        _refusals = new SignInRefusalAuditGate(timeProvider);
        _failures = PartitionedRateLimiter.Create<string, string>(key => RateLimitPartition.GetSlidingWindowLimiter(
            key,
            _ => new SlidingWindowRateLimiterOptions
            {
                PermitLimit = value.MaxFailuresPerClientAddress,
                Window = value.ClientAddressWindow,
                SegmentsPerWindow = 5,
                QueueLimit = 0,
                AutoReplenishment = true,
            }));
    }

    /// <summary>Window of the limit (the <c>Retry-After</c> of its refusal).</summary>
    public TimeSpan Window { get; }

    /// <summary>True when <paramref name="addressKey"/> has used up its failures; takes nothing.</summary>
    public bool IsBlocked(string addressKey)
    {
        using RateLimitLease lease = _failures.AttemptAcquire(addressKey, permitCount: 0);
        return !lease.IsAcquired;
    }

    /// <summary>Uses up one failure of <paramref name="addressKey"/>.</summary>
    public void RecordFailure(string addressKey)
    {
        using RateLimitLease lease = _failures.AttemptAcquire(addressKey);
    }

    /// <inheritdoc cref="SignInRefusalAuditGate.Next"/>
    public SignInRefusalCount? CountRefusal(string partition) => _refusals.Next(partition, Window);

    public void Dispose()
    {
        _failures.Dispose();
        _refusals.Dispose();
    }
}
