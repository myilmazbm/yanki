using System.Threading.RateLimiting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Yanki.Identity.SignIn.Ldap;

/// <summary>
/// The node-local limits of the LDAP form: attempts per client address (sliding window) and one attempt
/// at a time per sign-in name, so a burst cannot race past the cluster-wide failure count that
/// <see cref="ISignInAuditLog.CountLdapFailuresAsync"/> reads. Also counts the refused attempts for their
/// audit rows (<see cref="SignInRefusalAuditGate"/>).
/// </summary>
internal sealed class LdapSignInThrottle : IDisposable
{
    private readonly PartitionedRateLimiter<string> _perAddress;
    private readonly PartitionedRateLimiter<string> _perName;
    private readonly SignInRefusalAuditGate _refusals;
    private readonly TimeSpan _addressWindow;

    public LdapSignInThrottle(IOptions<LdapSignInOptions> options, TimeProvider timeProvider, ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        LdapSignInOptions value = options.Value;
        _refusals = new SignInRefusalAuditGate(timeProvider, loggerFactory.CreateLogger<SignInRefusalAuditGate>());
        _addressWindow = value.ClientAddressWindow;

        _perAddress = PartitionedRateLimiter.Create<string, string>(key => RateLimitPartition.GetSlidingWindowLimiter(
            key,
            _ => new SlidingWindowRateLimiterOptions
            {
                PermitLimit = value.MaxAttemptsPerClientAddress,
                Window = value.ClientAddressWindow,
                SegmentsPerWindow = 5,
                QueueLimit = 0,
                AutoReplenishment = true,
            }));

        _perName = PartitionedRateLimiter.Create<string, string>(key => RateLimitPartition.GetConcurrencyLimiter(
            key,
            _ => new ConcurrencyLimiterOptions { PermitLimit = 1, QueueLimit = 0 }));
    }

    /// <summary>Window of the per-address limit (the <c>Retry-After</c> of its refusal).</summary>
    public TimeSpan AddressWindow => _addressWindow;

    /// <summary>Takes one attempt of <paramref name="addressKey"/>; dispose the lease when done.</summary>
    public RateLimitLease AcquireForAddress(string addressKey) => _perAddress.AttemptAcquire(addressKey);

    /// <summary>Takes the one in-flight slot of <paramref name="nameKey"/>; dispose the lease when the attempt ends.</summary>
    public RateLimitLease AcquireForName(string nameKey) => _perName.AttemptAcquire(nameKey);

    /// <inheritdoc cref="SignInRefusalAuditGate.Next"/>
    public SignInRefusalCount? CountRefusal(string partition, TimeSpan window) => _refusals.Next(partition, window);

    public void Dispose()
    {
        _perAddress.Dispose();
        _perName.Dispose();
        _refusals.Dispose();
    }
}
