using System.Threading.RateLimiting;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Yanki.Identity.SignIn.Ldap;

/// <summary>
/// The node-local limits of the LDAP form: attempts per client address (sliding window) and one attempt
/// at a time per sign-in name, so a burst cannot race past the cluster-wide failure count that
/// <see cref="ISignInAuditLog.CountLdapFailuresAsync"/> reads. Also decides which refused attempts get an
/// audit row: the first refusal of a partition per window does, the rest of a flood does not.
/// </summary>
internal sealed class LdapSignInThrottle : IDisposable
{
    /// <summary>Distinct partitions whose refusal is remembered for audit suppression.</summary>
    private const int SuppressionCapacity = 10_000;

    private readonly PartitionedRateLimiter<string> _perAddress;
    private readonly PartitionedRateLimiter<string> _perName;
    private readonly MemoryCache _audited = new(new MemoryCacheOptions { SizeLimit = SuppressionCapacity });
    private readonly TimeSpan _addressWindow;

    public LdapSignInThrottle(IOptions<LdapSignInOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        LdapSignInOptions value = options.Value;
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

    /// <summary>
    /// True for the first refusal of <paramref name="partition"/> inside <paramref name="window"/>: that one
    /// is audited, the rest of the flood is not (it would only fill <c>audit_logs</c>).
    /// </summary>
    public bool ShouldAuditRefusal(string partition, TimeSpan window)
    {
        if (_audited.TryGetValue(partition, out _))
        {
            return false;
        }

        _audited.Set(partition, true, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = window, Size = 1 });
        return true;
    }

    public void Dispose()
    {
        _perAddress.Dispose();
        _perName.Dispose();
        _audited.Dispose();
    }
}
