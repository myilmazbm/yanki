using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Yanki.Identity.Sessions;

/// <summary>
/// The sessions part of an <c>api</c> node's readiness (<c>/readyz</c>, tag <c>ready</c>; registered only on a node with
/// that role, the role the end poll runs on). Unhealthy until the node's first end poll has succeeded: before it,
/// <see cref="SessionAuthenticator"/> accepts no session from SQL and every signed-in request is answered "temporarily
/// unavailable", so a load balancer must not send people here yet. Healthy from that first success on, for the rest of
/// the node's life: what a later failing poll means for a running node is decision K4's rule (after
/// <see cref="SessionOptions.CacheTrustWindow"/> the cache is no longer trusted and every lookup goes to SQL), not a
/// readiness question; a node whose SQL is gone is unready by the <c>sql</c> check.
/// </summary>
/// <remarks>It reads one flag: no SQL, nothing on a request path but the probe's. Its two answers are cached; the only
/// allocation is the check object itself, which the registration's factory makes once per probe.</remarks>
internal sealed class SessionEndPollHealthCheck(SessionCache cache) : IHealthCheck
{
    /// <summary>Name of the check in the readiness answer.</summary>
    public const string Name = "sessions";

    private static readonly Task<HealthCheckResult> Ready = Task.FromResult(HealthCheckResult.Healthy(
        "The session end poll has succeeded since the node started: signed-in requests are served."));

    private static readonly Task<HealthCheckResult> NotYet = Task.FromResult(HealthCheckResult.Unhealthy(
        "The session end poll has not succeeded yet since the node started: signed-in requests are refused until it " +
        "has (it reads SQL at the start and then at every poll interval)."));

    /// <inheritdoc />
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        cache.PollSucceededOnce ? Ready : NotYet;
}
