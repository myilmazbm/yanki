using Microsoft.AspNetCore.Http;
using Yanki.Core.Sessions;

namespace Yanki.Identity;

/// <summary>Request feature that carries the authenticated <see cref="SessionPrincipal"/>.</summary>
public interface ISessionPrincipalFeature
{
    /// <summary>The principal of the current request.</summary>
    SessionPrincipal Principal { get; }
}

/// <summary>
/// The hand-over of the authenticated principal between the session authentication handler (which
/// sets it) and every endpoint (which reads it), without either depending on claim names.
/// </summary>
public static class SessionPrincipalHttpContextExtensions
{
    /// <summary>The principal the session handler authenticated for this request, or null.</summary>
    public static SessionPrincipal? GetSessionPrincipal(this HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Features.Get<ISessionPrincipalFeature>()?.Principal;
    }

    /// <summary>Attaches <paramref name="principal"/> to the request. Called by the session authentication handler only.</summary>
    public static void SetSessionPrincipal(this HttpContext context, SessionPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(principal);
        context.Features.Set<ISessionPrincipalFeature>(new SessionPrincipalFeature(principal));
    }

    private sealed class SessionPrincipalFeature(SessionPrincipal principal) : ISessionPrincipalFeature
    {
        public SessionPrincipal Principal { get; } = principal;
    }
}
