using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Sessions;
using Yanki.Data.ValueGeneration;

namespace Yanki.Identity.Sessions;

/// <summary>
/// <see cref="ISessionIssuer"/>: a new random token and a new <c>sessions</c> row on every call, so a
/// sign-in never reuses or extends a session (no fixation). The row is inserted only while the user
/// is active, in the same statement.
/// </summary>
internal sealed class SessionIssuer(
    SqlSessionStore store,
    IOptions<SessionOptions> options,
    TimeProvider timeProvider,
    ILogger<SessionIssuer> logger) : ISessionIssuer
{
    /// <summary>Length of <c>sessions.user_agent</c>.</summary>
    internal const int MaxUserAgentLength = 512;

    /// <summary>Length of <c>sessions.ip_address</c>.</summary>
    internal const int MaxAddressLength = 45;

    private readonly SessionOptions _options = options.Value;

    /// <inheritdoc />
    public async ValueTask<IssuedSession> IssueAsync(SessionIssueRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        string token = SessionToken.Create();
        if (!SessionToken.TryHash(token, out TokenHash hash))
        {
            throw new InvalidOperationException("A freshly created session token failed its own shape check.");
        }

        Guid sessionId = SequentialGuid.Next();
        DateTime now = SqlSessionStore.Truncate(timeProvider.GetUtcNow());
        DateTime absolute = now + _options.AbsoluteLifetime;
        DateTime sliding = now + _options.SlidingLifetime;
        DateTime expires = sliding < absolute ? sliding : absolute;

        bool inserted = await store.InsertAsync(
            sessionId,
            hash.ToStoredForm(),
            request.UserId,
            request.DeviceId,
            request.AuthMethod,
            Address(request.RemoteAddress),
            Truncate(request.UserAgent, MaxUserAgentLength),
            now,
            expires,
            cancellationToken);
        if (!inserted)
        {
            throw new InvalidOperationException($"User {request.UserId} does not exist or is not active; no session was issued.");
        }

        SessionsLog.SessionIssued(logger, sessionId, request.UserId, request.AuthMethod);
        return new IssuedSession(sessionId, token, new DateTimeOffset(expires), new DateTimeOffset(absolute));
    }

    private static string? Address(IPAddress? address)
    {
        if (address is null)
        {
            return null;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        else if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && address.ScopeId != 0)
        {
            // Without the zone id an IPv6 text form is at most 39 characters; the caller's instance is left alone.
            address = new IPAddress(address.GetAddressBytes());
        }

        return Truncate(address.ToString(), MaxAddressLength);
    }

    private static string? Truncate(string? value, int maxLength) =>
        value is null ? null : value.Length <= maxLength ? value : value[..maxLength];
}
