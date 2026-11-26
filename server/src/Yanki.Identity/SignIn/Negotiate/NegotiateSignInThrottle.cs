using System.Threading.RateLimiting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Identity.SignIn.Ldap;

namespace Yanki.Identity.SignIn.Negotiate;

/// <summary>
/// The node-local limits of the Negotiate endpoint: failed handshakes per client address (sliding
/// window) and handshake legs per client address inside SSPI at the same time. Only failures inside
/// SSPI use up the failure allowance, so many users behind one proxy address still sign in; once it is
/// used up, the address's tokens are refused before SSPI until the window moves on. The concurrency
/// limit closes the gap between a leg entering SSPI and its failure being recorded. Also counts the
/// refused attempts for their audit rows (<see cref="SignInRefusalAuditGate"/>).
/// </summary>
internal sealed class NegotiateSignInThrottle : IDisposable
{
    private readonly PartitionedRateLimiter<string> _failures;
    private readonly PartitionedRateLimiter<string> _inFlight;
    private readonly SignInRefusalAuditGate _refusals;

    public NegotiateSignInThrottle(IOptions<NegotiateSignInOptions> options, TimeProvider timeProvider, ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        NegotiateSignInOptions value = options.Value;
        Window = value.ClientAddressWindow;
        _refusals = new SignInRefusalAuditGate(timeProvider, loggerFactory.CreateLogger<SignInRefusalAuditGate>());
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
        _inFlight = PartitionedRateLimiter.Create<string, string>(key => RateLimitPartition.GetConcurrencyLimiter(
            key,
            _ => new ConcurrencyLimiterOptions
            {
                PermitLimit = value.MaxConcurrentHandshakesPerClientAddress,
                QueueLimit = 0,
            }));
    }

    /// <summary>Window of the failure limit (the <c>Retry-After</c> of its refusal).</summary>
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

    /// <summary>
    /// One leg of <paramref name="addressKey"/> inside SSPI; not acquired when the address already has
    /// its maximum in flight. Held until the leg's failure, if any, is recorded.
    /// </summary>
    public RateLimitLease EnterHandshake(string addressKey) => _inFlight.AttemptAcquire(addressKey);

    /// <inheritdoc cref="SignInRefusalAuditGate.Next"/>
    public SignInRefusalCount? CountRefusal(string partition) => _refusals.Next(partition, Window);

    public void Dispose()
    {
        _failures.Dispose();
        _inFlight.Dispose();
        _refusals.Dispose();
    }
}
