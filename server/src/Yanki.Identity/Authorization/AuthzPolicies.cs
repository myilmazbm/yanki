using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Yanki.Core.Identity;

namespace Yanki.Identity.Authorization;

/// <summary>Endpoint metadata naming the <see cref="AuthzAction"/> an endpoint requires.</summary>
/// <param name="Action">The action.</param>
public sealed record AuthzActionMetadata(AuthzAction Action);

/// <summary>How an endpoint asks for a role-checked action.</summary>
public static class AuthzEndpointConventionBuilderExtensions
{
    /// <summary>Prefix of the authorization policy of each <see cref="AuthzAction"/>.</summary>
    public const string PolicyPrefix = "yanki.authz.";

    /// <summary>The name of the policy that requires <paramref name="action"/>.</summary>
    public static string PolicyName(AuthzAction action) =>
        PolicyPrefix + ((int)action).ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Requires a valid session (<see cref="IdentityEndpointConventionBuilderExtensions.RequireSession{TBuilder}"/>)
    /// and <see cref="IAuthz"/> to allow <paramref name="action"/>. Both are evaluated by the
    /// authorization middleware, before the request body is bound: a caller without the role gets
    /// 403 whatever it sends, an unauthenticated one 401.
    /// </summary>
    public static TBuilder RequireAuthz<TBuilder>(this TBuilder builder, AuthzAction action)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.RequireSession();
        builder.RequireAuthorization(PolicyName(action));
        builder.WithMetadata(new AuthzActionMetadata(action));
        return builder;
    }
}

/// <summary>The policy requirement behind <see cref="AuthzEndpointConventionBuilderExtensions.RequireAuthz{TBuilder}"/>.</summary>
internal sealed class AuthzRequirement(AuthzAction action) : IAuthorizationRequirement
{
    public AuthzAction Action { get; } = action;
}

/// <summary>Answers <see cref="AuthzRequirement"/> with <see cref="IAuthz"/> for the request's session principal.</summary>
internal sealed class AuthzRequirementHandler(IAuthz authz) : AuthorizationHandler<AuthzRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, AuthzRequirement requirement)
    {
        // Endpoint routing hands the HttpContext as the resource. Anything else, or a request the
        // session handler did not attach a principal to, is left unsatisfied: default deny.
        if (context.Resource is not HttpContext http || http.GetSessionPrincipal() is not { } principal)
        {
            return;
        }

        if (await authz.IsAllowedAsync(principal, requirement.Action, http.RequestAborted))
        {
            context.Succeed(requirement);
        }
    }
}
