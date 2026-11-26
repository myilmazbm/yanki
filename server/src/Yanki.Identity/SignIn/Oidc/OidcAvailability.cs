using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Identity;
using Yanki.Identity.Secrets;

namespace Yanki.Identity.SignIn.Oidc;

/// <summary>
/// Whether this node may run the OIDC sign-in at all, and if not, why.
/// </summary>
/// <remarks>
/// <para>The sign-in state and the correlation data travel through the browser protected with the
/// cluster's Data Protection key ring, so a sign-in started on one node can finish on any other. On a
/// node that does not use that ring (no protection descriptor outside Development, or DPAPI-NG not
/// available) the framework falls back to a node-local ring: a sign-in would work whenever the load
/// balancer happened to send both legs to the same node and fail silently otherwise. The same holds
/// when the protected ring is refused because it still holds a key stored without encryption. In all
/// these cases the OIDC endpoints answer 503 and the reason is logged at startup and by
/// <c>yanki doctor oidc</c>.</para>
/// <para>The redirect URI given to the provider must be exactly the one registered there; it is built
/// from <c>Yanki:Server:PublicUrl</c> and never from the request's Host header, so a node without a
/// public url cannot run the sign-in either.</para>
/// <para>Nor can a node on which the directory area (<see cref="IDirectoryUserResolver"/>) or the
/// sessions area (<see cref="ISignInCompleter"/>) is not registered.</para>
/// </remarks>
internal sealed class OidcAvailability
{
    /// <summary>Path of the callback below the public url.</summary>
    internal const string CallbackPath = IdentityEndpointRouteBuilderExtensions.AuthRoutePrefix + "/oidc/callback";

    private static readonly TimeSpan RingCheckInterval = TimeSpan.FromMinutes(1);

    private readonly KeyRingState _keyRing;
    private readonly KeyRingInspector _inspector;
    private readonly TimeProvider _timeProvider;
    private volatile RingCheck? _ringResult;

    public OidcAvailability(
        KeyRingState keyRing,
        KeyRingInspector inspector,
        IHostEnvironment environment,
        IOptions<ServerOptions> server,
        IServiceProviderIsService registered,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(registered);
        ArgumentNullException.ThrowIfNull(keyRing);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(server);

        _keyRing = keyRing;
        _inspector = inspector;
        _timeProvider = timeProvider;

        bool insecureAllowed = environment.IsDevelopment() || server.Value.AllowInsecureHttp;
        string? publicUrl = server.Value.PublicUrl?.Trim();
        if (!keyRing.UsesClusterKeyRing)
        {
            StaticProblem =
                "OIDC sign-in is disabled on this node: the shared key ring is not in use, so a sign-in started here " +
                "could not be finished on another node. " + keyRing.Problem;
        }
        else if (string.IsNullOrEmpty(publicUrl) ||
                 !Uri.TryCreate(publicUrl, UriKind.Absolute, out Uri? uri) ||
                 !(uri.Scheme == Uri.UriSchemeHttps || (insecureAllowed && uri.Scheme == Uri.UriSchemeHttp)) ||
                 uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0)
        {
            StaticProblem =
                "OIDC sign-in is disabled on this node: Yanki:Server:PublicUrl is not set to an absolute https url, " +
                "and the redirect URI registered at the provider is built from it.";
        }
        else if (!registered.IsService(typeof(IDirectoryUserResolver)) || !registered.IsService(typeof(ISignInCompleter)))
        {
            // The directory area maps the user, the sessions area issues the session; a node built
            // without either cannot finish a sign-in.
            StaticProblem =
                "OIDC sign-in is disabled on this node: no IDirectoryUserResolver or ISignInCompleter is registered " +
                "(the directory and sessions areas of the identity module).";
        }
        else
        {
            RedirectUri = publicUrl.TrimEnd('/') + CallbackPath;
        }
    }

    /// <summary>The reason known from configuration alone, or null.</summary>
    public string? StaticProblem { get; }

    /// <summary>The exact redirect URI registered at every provider; null when <see cref="StaticProblem"/> is set.</summary>
    public string? RedirectUri { get; }

    /// <summary>
    /// The reason the sign-in cannot run now, or null. Adds to <see cref="StaticProblem"/> the key ring
    /// refusal (an unencrypted key in a protected ring), checked at most once a minute.
    /// </summary>
    public async ValueTask<string?> GetProblemAsync(CancellationToken cancellationToken)
    {
        if (StaticProblem is not null)
        {
            return StaticProblem;
        }

        if (_keyRing.Mode != KeyRingMode.Protected)
        {
            return null;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        if (_ringResult is { } cached && now - cached.CheckedAt < RingCheckInterval)
        {
            return cached.Problem;
        }

        // Concurrent first callers may both query; the result is the same and the query is small.
        int unprotected = await _inspector.CountUnprotectedKeysAsync(cancellationToken);
        string? problem = unprotected > 0
            ? "OIDC sign-in is disabled on this node: the key ring is refused. " + KeyRingInspector.UnprotectedKeysProblem(unprotected)
            : null;
        _ringResult = new RingCheck(now, problem);
        return problem;
    }

    private sealed record RingCheck(DateTimeOffset CheckedAt, string? Problem);
}
