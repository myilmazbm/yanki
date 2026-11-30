using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace Yanki.Server.Hosting;

/// <summary>
/// The security headers of every response on a client port (plan M3 T13 "Güvenlik"; docs/operations.md "Web
/// uygulaması"). The web application's responses get its content security policy and the cross-origin isolation
/// headers; every other response (the API, probes, errors) gets a policy that allows nothing, since none of it is meant
/// to render. A header an endpoint set itself is kept. Mesh traffic (its own port, gRPC) gets nothing.
/// </summary>
internal static class SecurityHeaders
{
    /// <summary>Policy of every response that is not the web application's: nothing loads, nothing frames it.</summary>
    public const string NonDocumentPolicy = "default-src 'none'; frame-ancestors 'none'";

    /// <summary>The browser features the application may use: calls and screen sharing (M5) on its own origin only.</summary>
    public const string PermissionsPolicy =
        "camera=(self), microphone=(self), display-capture=(self), geolocation=(), payment=(), usb=()";

    private const string ReferrerPolicyHeader = "Referrer-Policy";
    private const string PermissionsPolicyHeader = "Permissions-Policy";
    private const string OpenerPolicyHeader = "Cross-Origin-Opener-Policy";
    private const string ResourcePolicyHeader = "Cross-Origin-Resource-Policy";

    /// <summary>Request item set by <see cref="WebAppHosting"/> on the responses that are the application's.</summary>
    private static readonly object ApplicationResponseKey = new();

    /// <summary>
    /// The application's content security policy. Scripts only from the origin (no <c>unsafe-inline</c>, no
    /// <c>unsafe-eval</c>); inline styles allowed, because the component and editor libraries set styles at run time;
    /// no plugins, no <c>&lt;base&gt;</c>, forms post to the origin only, never framed. No <c>data:</c> source anywhere
    /// (P17 (d)): images and fonts come from the origin or, for images the application makes itself, <c>blob:</c>.
    /// <c>connect-src 'self'</c> covers the same-origin WebSocket in current browsers; when <c>PublicUrl</c> is set
    /// its <c>ws(s)</c> origin is named too, for browsers that do not map <c>'self'</c> to WebSocket schemes.
    /// </summary>
    /// <param name="publicOrigin">The origin of <c>Yanki:Server:PublicUrl</c>, or null.</param>
    /// <returns>The header value.</returns>
    public static string ApplicationPolicy(Uri? publicOrigin)
    {
        var connect = "'self'";
        if (publicOrigin is not null)
        {
            var scheme = publicOrigin.Scheme == Uri.UriSchemeHttps ? "wss" : "ws";
            connect += $" {scheme}://{publicOrigin.Authority}";
        }

        return "default-src 'self'; " +
               "script-src 'self'; " +
               "style-src 'self' 'unsafe-inline'; " +
               "img-src 'self' blob:; " +
               "font-src 'self'; " +
               $"connect-src {connect}; " +
               "media-src 'self' blob:; " +
               "worker-src 'self'; " +
               "manifest-src 'self'; " +
               "object-src 'none'; " +
               "base-uri 'none'; " +
               "form-action 'self'; " +
               "frame-ancestors 'none'";
    }

    /// <summary>Adds the headers to every response that starts after this point of the pipeline.</summary>
    /// <param name="app">The application pipeline.</param>
    /// <param name="publicOrigin">The origin of <c>Yanki:Server:PublicUrl</c>, or null.</param>
    public static void Use(IApplicationBuilder app, Uri? publicOrigin)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Built once: the request is passed as the callback's state, so a request allocates nothing here (this runs
        // on every client-port request, /api/v1/sync and history included).
        var applicationPolicy = new StringValues(ApplicationPolicy(publicOrigin));
        Func<object, Task> applyOnStarting = state =>
        {
            Apply((HttpContext)state, applicationPolicy);
            return Task.CompletedTask;
        };

        app.Use((context, next) =>
        {
            if (context.GetEndpoint()?.Metadata.GetMetadata<MeshEndpointMetadata>() is null)
            {
                // At response start, so an error response written by the exception handler (which clears the
                // headers) carries them too.
                context.Response.OnStarting(applyOnStarting, context);
            }

            return next(context);
        });
    }

    /// <summary>Marks the current response as the web application's (its policy instead of the non-document one).</summary>
    /// <param name="context">The request.</param>
    public static void MarkApplicationResponse(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Items[ApplicationResponseKey] = ApplicationResponseKey;
    }

    private static void Apply(HttpContext context, StringValues applicationPolicy)
    {
        var headers = context.Response.Headers;
        headers.TryAdd(HeaderNames.XContentTypeOptions, "nosniff");
        headers.TryAdd(HeaderNames.XFrameOptions, "DENY");
        headers.TryAdd(ReferrerPolicyHeader, "same-origin");

        if (context.Items.ContainsKey(ApplicationResponseKey))
        {
            headers.TryAdd(HeaderNames.ContentSecurityPolicy, applicationPolicy);
            headers.TryAdd(OpenerPolicyHeader, "same-origin");
            headers.TryAdd(ResourcePolicyHeader, "same-origin");
            headers.TryAdd(PermissionsPolicyHeader, PermissionsPolicy);
        }
        else
        {
            headers.TryAdd(HeaderNames.ContentSecurityPolicy, NonDocumentPolicy);
        }
    }
}
