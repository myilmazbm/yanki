using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Http;

namespace Yanki.Identity.Sessions;

/// <summary>
/// <c>Yanki:Identity:Sessions</c>: lifetimes, the node-local cache, the end-of-session poll (decision
/// K4), the sparse activity write and the browser cookie. Defaults live here, not in
/// <c>appsettings.json</c>.
/// </summary>
public sealed class SessionOptions
{
    /// <summary>Configuration section.</summary>
    public const string SectionName = IdentityConfigurationSections.Sessions;

    /// <summary>Days without use after which a session expires (sliding window).</summary>
    [Range(1, 365)]
    public int SlidingLifetimeDays { get; set; } = 30;

    /// <summary>Days after issue after which a session expires however much it is used. Never extended.</summary>
    [Range(1, 365)]
    public int AbsoluteLifetimeDays { get; set; } = 90;

    /// <summary>
    /// How often every node reads the sessions that ended (revoked or expired) from SQL and closes
    /// their connections. Decision K4 asks for 250–500 ms so that a revocation closes every
    /// connection within one second.
    /// </summary>
    [Range(50, 500)]
    public int EndPollIntervalMs { get; set; } = 250;

    /// <summary>
    /// How far back each poll looks before the previous poll's database time. Covers revocations
    /// whose timestamp was taken before, but committed after, the previous poll's snapshot.
    /// </summary>
    [Range(500, 60_000)]
    public int EndPollOverlapMs { get; set; } = 2_000;

    /// <summary>
    /// A cached session is used only while the last successful end poll is at most this old. When
    /// polls fail (SQL unreachable) the cache stops answering and every lookup goes to SQL, so a
    /// revocation the node cannot see is not honoured from memory for longer than this.
    /// </summary>
    [Range(100, 10_000)]
    public int CacheTrustWindowMs { get; set; } = 1_000;

    /// <summary>
    /// Longest time a session stays in the node-local cache before it is read from SQL again. Bounds
    /// how long a change to the user row that is not a revocation (display name, admin role) takes to
    /// show; revocations and expiry reach the cache through the end poll.
    /// </summary>
    [Range(1, 3_600)]
    public int CacheEntryLifetimeSeconds { get; set; } = 60;

    /// <summary>Most sessions the node-local cache holds; beyond it new sessions are not cached.</summary>
    [Range(0, 10_000_000)]
    public int MaxCachedSessions { get; set; } = 200_000;

    /// <summary>
    /// A session's <c>last_seen_at</c> (and with it the sliding expiry) is written at most once per
    /// this interval, in the background, never on the request path.
    /// </summary>
    [Range(1, 1_440)]
    public int LastSeenWriteIntervalMinutes { get; set; } = 5;

    /// <summary>Pause between two background activity writes, so many sessions share one statement.</summary>
    [Range(0, 60_000)]
    public int ActivityFlushIntervalMs { get; set; } = 1_000;

    /// <summary>
    /// Upper bound of one session lookup in SQL (connection and query). The realtime Hello timeout does
    /// not cover authentication, so the authenticator bounds itself; on timeout it reports a temporary
    /// failure, never a rejection.
    /// </summary>
    [Range(100, 30_000)]
    public int LookupTimeoutMs { get; set; } = 2_000;

    /// <summary>How often expired and revoked sessions are deleted.</summary>
    [Range(1, 1_440)]
    public int SweepIntervalMinutes { get; set; } = 60;

    /// <summary>
    /// Days an ended (expired or revoked) session is kept for the admin listing before it is deleted.
    /// At least one: a row must outlive every node's end poll window, or a node would never see that
    /// the session ended.
    /// </summary>
    [Range(1, 365)]
    public int EndedSessionRetentionDays { get; set; } = 7;

    /// <summary><c>SameSite</c> of the session cookie. <c>Lax</c> lets the OIDC callback land signed in; <c>Strict</c> is allowed.</summary>
    public SameSiteMode CookieSameSite { get; set; } = SameSiteMode.Lax;

    internal TimeSpan SlidingLifetime => TimeSpan.FromDays(SlidingLifetimeDays);

    internal TimeSpan AbsoluteLifetime => TimeSpan.FromDays(AbsoluteLifetimeDays);

    internal TimeSpan EndPollInterval => TimeSpan.FromMilliseconds(EndPollIntervalMs);

    internal TimeSpan EndPollOverlap => TimeSpan.FromMilliseconds(EndPollOverlapMs);

    internal TimeSpan CacheTrustWindow => TimeSpan.FromMilliseconds(CacheTrustWindowMs);

    internal TimeSpan CacheEntryLifetime => TimeSpan.FromSeconds(CacheEntryLifetimeSeconds);

    internal TimeSpan LastSeenWriteInterval => TimeSpan.FromMinutes(LastSeenWriteIntervalMinutes);

    internal TimeSpan ActivityFlushInterval => TimeSpan.FromMilliseconds(ActivityFlushIntervalMs);

    internal TimeSpan LookupTimeout => TimeSpan.FromMilliseconds(LookupTimeoutMs);

    internal TimeSpan SweepInterval => TimeSpan.FromMinutes(SweepIntervalMinutes);

    internal TimeSpan EndedSessionRetention => TimeSpan.FromDays(EndedSessionRetentionDays);
}
