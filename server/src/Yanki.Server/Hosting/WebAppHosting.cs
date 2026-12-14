using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using Yanki.Core.Configuration;
using Yanki.Identity.SignIn.Oidc;

namespace Yanki.Server.Hosting;

/// <summary>
/// Serves the built web application (<c>clients/apps/web</c>) from the node's own origin (plan M3 T13 "Sunum"):
/// static files with long-lived caching for content-hashed assets, <c>index.html</c> revalidated on every use,
/// precompressed variants, the SPA fallback, and the redirect to <c>Yanki:Server:PublicUrl</c>. The security
/// headers of every response come from <see cref="SecurityHeaders"/>, registered here as well.
/// </summary>
/// <remarks>
/// <para>Roles: only an <c>api</c> node serves the application, because only it serves <c>/api</c> and <c>/ws</c>,
/// and the application must share their origin (session cookie, <c>Origin</c> check). On any other node, and on an
/// api node whose folder has no <c>index.html</c>, nothing of this is registered: the node serves the API alone and
/// says so once at startup.</para>
/// <para>The folder is <c>Yanki:Web:RootPath</c>, relative to the content root (the directory of yanki.exe) unless
/// absolute; the default is <c>web</c>, where publishing puts the build output. Its layout is Vite's: content-hashed
/// files under <c>assets/</c> (cached for a year, immutable), everything else (<c>index.html</c>, icons, the manifest)
/// revalidated on every use. A file <c>x.br</c> or <c>x.gz</c> next to <c>x</c> (the web build writes them) is served
/// in its place to a client that accepts that encoding. A source map (<c>*.map</c>) is never served.</para>
/// <para>With <c>PublicUrl</c> set, the node also turns on <see cref="OidcWebSignInPage"/>: a browser whose OIDC
/// return fails is sent to the application's <c>/signin</c> page with a fixed error code.</para>
/// <para>The SPA fallback answers <c>index.html</c> only for a GET or HEAD that no endpoint matched, outside the
/// server's own paths (<c>/api</c>, <c>/ws</c> and the configured realtime path, <c>/healthz</c>, <c>/readyz</c>,
/// <c>/openapi</c>, <c>/media</c>, and any path whose first segment contains a dot, such as gRPC service paths and
/// <c>/.well-known</c>), outside <c>/assets</c>, and only when the last segment has no dot (a missing file stays a
/// 404 and never turns into HTML). Everything it declines falls through to the pipeline's 404 with the API's
/// problem details.</para>
/// </remarks>
internal static class WebAppHosting
{
    /// <summary>Configuration section of the web application settings.</summary>
    public const string SectionName = "Yanki:Web";

    /// <summary>Key of the folder that holds the built application.</summary>
    public const string RootPathKey = SectionName + ":RootPath";

    /// <summary>Default folder, relative to the directory of yanki.exe.</summary>
    public const string DefaultRootPath = "web";

    /// <summary>The application's entry document.</summary>
    public const string IndexFile = "index.html";

    /// <summary>Cache policy of content-hashed files: a new build changes their names, never their content.</summary>
    public const string ImmutableCacheControl = "public, max-age=31536000, immutable";

    /// <summary>Cache policy of everything else, <c>index.html</c> above all: a stale copy is never used unchecked.</summary>
    public const string RevalidateCacheControl = "no-cache";

    /// <summary>Folder of the content-hashed build output (Vite's <c>build.assetsDir</c> default).</summary>
    private static readonly PathString AssetsPath = new("/assets");

    private static readonly PathString IndexPath = new("/" + IndexFile);

    /// <summary>Server paths the fallback never answers for, whatever follows them.</summary>
    /// <remarks>
    /// <c>/media</c> (M5, T7): the signalling proxy's prefix. Its endpoint answers everything under it; listed here as
    /// well so that a <c>/media</c> address never turns into <c>index.html</c> or a <c>PublicUrl</c> redirect, which would
    /// carry the media token of its query out in a <c>Location</c> header.
    /// </remarks>
    private static readonly string[] ServerPrefixes = ["/api", "/ws", "/healthz", "/readyz", "/openapi", "/media"];

    /// <summary>
    /// Registers the security headers on every node, and on an api node with a built application the static files,
    /// the fallback and the <c>PublicUrl</c> redirect. Called once from <c>ConfigureApplication</c>, after forwarded
    /// headers (scheme and host are final) and request logging, before authentication: the application's files are
    /// public and cost no session lookup.
    /// </summary>
    /// <param name="app">The built application.</param>
    public static void Use(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var server = app.Services.GetRequiredService<IOptions<ServerOptions>>().Value;
        var publicOrigin = TryGetPublicOrigin(server.PublicUrl);
        SecurityHeaders.Use(app, publicOrigin);

        var plan = app.Services.GetRequiredService<HostingPlan>();
        if (!plan.ServesClients)
        {
            return;
        }

        var root = ResolveRootPath(app.Configuration, app.Environment.ContentRootPath);
        if (!File.Exists(Path.Combine(root, IndexFile)))
        {
            app.Logger.LogWarning(
                "No web application at {WebRoot} ({IndexFile} not found); this node serves the API only. Set {RootPathKey} to the folder of the build output.",
                root,
                IndexFile,
                RootPathKey);
            return;
        }

        if (app.Logger.IsEnabled(LogLevel.Information))
        {
            app.Logger.LogInformation("Serving the web application from {WebRoot}.", root);
        }

        if (publicOrigin is null)
        {
            // The page loads, but the session cookie is accepted from no origin (OriginAllowList) and OIDC is off:
            // sign-in, the /ws handshake and every cookie write fail. Say so once, where the operator looks first.
            app.Logger.LogWarning(
                "The web application is served but {PublicUrlKey} is not set: browsers can load it but cannot sign in or keep a session (no cookie origin is allowed). Set it to the address users open.",
                "Yanki:Server:PublicUrl");
        }
        else
        {
            // A browser whose OIDC return fails lands on the application's sign-in page, not on a JSON answer.
            app.Services.GetService<OidcWebSignInPage>()?.Enable(publicOrigin);
        }

        var site = new Site(new PhysicalFileProvider(root), ServerPathsOf(app.Configuration), publicOrigin);
        app.UseWhen(site.IsCandidate, branch =>
        {
            branch.Use(site.SelectAsync);
            branch.UseStaticFiles(site.StaticFileOptions);
        });
    }

    /// <summary>The application folder: <c>Yanki:Web:RootPath</c>, relative to the content root unless absolute.</summary>
    /// <param name="configuration">The assembled configuration.</param>
    /// <param name="contentRoot">The content root (the directory of yanki.exe).</param>
    /// <returns>A full path; the folder may not exist.</returns>
    public static string ResolveRootPath(IConfiguration configuration, string contentRoot)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var configured = configuration[RootPathKey];
        var path = string.IsNullOrWhiteSpace(configured) ? DefaultRootPath : configured.Trim();
        return Path.GetFullPath(Path.Combine(contentRoot, path));
    }

    /// <summary>The origin of <c>PublicUrl</c> (path, query and fragment dropped), or null when it is not set or unusable.</summary>
    private static Uri? TryGetPublicOrigin(string? publicUrl)
    {
        if (string.IsNullOrWhiteSpace(publicUrl) ||
            !Uri.TryCreate(publicUrl.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return null;
        }

        return new Uri(uri.GetLeftPart(UriPartial.Authority), UriKind.Absolute);
    }

    private static PathString[] ServerPathsOf(IConfiguration configuration)
    {
        var paths = ServerPrefixes.Select(prefix => new PathString(prefix)).ToList();

        // The realtime path is configurable (Yanki:Realtime:Path, default /ws).
        var realtime = configuration["Yanki:Realtime:Path"];
        if (!string.IsNullOrWhiteSpace(realtime) && realtime.StartsWith('/') && realtime.Length > 1)
        {
            paths.Add(new PathString(realtime.TrimEnd('/')));
        }

        return [.. paths];
    }

    /// <summary>One served application folder and the decisions made per request.</summary>
    private sealed class Site
    {
        private const string BrotliSuffix = ".br";
        private const string GzipSuffix = ".gz";
        private const string SourceMapSuffix = ".map";

        /// <summary>Request item carrying the <see cref="Selection"/> from <see cref="SelectAsync"/> to the static file response.</summary>
        private static readonly object SelectionKey = new();

        private readonly IFileProvider _files;
        private readonly PathString[] _serverPaths;
        private readonly Uri? _publicOrigin;

        public Site(IFileProvider files, PathString[] serverPaths, Uri? publicOrigin)
        {
            _files = files;
            _serverPaths = serverPaths;
            _publicOrigin = publicOrigin;
            StaticFileOptions = new StaticFileOptions
            {
                FileProvider = files,
                ContentTypeProvider = new EncodedContentTypeProvider(),
                ServeUnknownFileTypes = false,
                OnPrepareResponse = PrepareResponse,
            };
        }

        public StaticFileOptions StaticFileOptions { get; }

        /// <summary>
        /// Whether the request may be the application's: a GET or HEAD that no endpoint matched, outside the server's
        /// paths. Everything else never enters the branch.
        /// </summary>
        public bool IsCandidate(HttpContext context)
        {
            var request = context.Request;
            if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
            {
                return false;
            }

            if (context.GetEndpoint() is not null)
            {
                return false;
            }

            var path = request.Path;
            foreach (var serverPath in _serverPaths)
            {
                if (path.StartsWithSegments(serverPath, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            // A dot in the first segment marks a server path: gRPC services (/package.Service/Method), /.well-known.
            var value = path.Value ?? "/";
            var firstEnd = value.IndexOf('/', 1);
            var first = firstEnd < 0 ? value.AsSpan(1) : value.AsSpan(1, firstEnd - 1);
            if (first.Contains('.') && firstEnd >= 0)
            {
                return false;
            }

            // A precompressed variant is reached only through content negotiation, never by its own name. A source map
            // is never served (P17 (d)): it would hand out the application's source; the build keeps maps out of the
            // output and the publish leaves them out, this is the lock behind both.
            return !value.EndsWith(BrotliSuffix, StringComparison.OrdinalIgnoreCase) &&
                   !value.EndsWith(GzipSuffix, StringComparison.OrdinalIgnoreCase) &&
                   !value.EndsWith(SourceMapSuffix, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Redirects to <c>PublicUrl</c> when the request arrived under another origin, then picks the file to send
        /// (the requested one, or <c>index.html</c> for a client-side route) and its encoding, and hands the request to
        /// the static file middleware. A path that is neither a file nor a client-side route falls through untouched.
        /// </summary>
        public async Task SelectAsync(HttpContext context, RequestDelegate next)
        {
            if (_publicOrigin is not null && !IsPublicOrigin(context.Request, _publicOrigin))
            {
                SecurityHeaders.MarkApplicationResponse(context);
                var target = UriHelper.BuildAbsolute(
                    _publicOrigin.Scheme,
                    HostString.FromUriComponent(_publicOrigin),
                    path: context.Request.Path,
                    query: context.Request.QueryString);
                context.Response.Redirect(target, permanent: false, preserveMethod: true);
                return;
            }

            var requested = context.Request.Path;
            PathString file;
            if (IsFile(requested))
            {
                file = requested;
            }
            else if (IsClientRoute(requested))
            {
                file = IndexPath;
            }
            else
            {
                await next(context);
                return;
            }

            var hasBrotli = IsFile(file + BrotliSuffix);
            var hasGzip = IsFile(file + GzipSuffix);
            string? encoding = null;
            if (hasBrotli || hasGzip)
            {
                encoding = ChooseEncoding(context.Request.Headers.AcceptEncoding, hasBrotli, hasGzip);
            }

            var cacheControl = file.StartsWithSegments(AssetsPath, StringComparison.OrdinalIgnoreCase)
                ? ImmutableCacheControl
                : RevalidateCacheControl;
            context.Items[SelectionKey] = new Selection(cacheControl, encoding, hasBrotli || hasGzip);
            SecurityHeaders.MarkApplicationResponse(context);

            context.Request.Path = encoding switch
            {
                "br" => file + BrotliSuffix,
                "gzip" => file + GzipSuffix,
                _ => file,
            };

            try
            {
                await next(context);
            }
            finally
            {
                // Only reached with the file gone between the check and the send; whatever answers next sees the
                // request as the client sent it.
                context.Request.Path = requested;
            }
        }

        private static bool IsPublicOrigin(HttpRequest request, Uri publicOrigin)
        {
            if (!string.Equals(request.Scheme, publicOrigin.Scheme, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(request.Host.Host, publicOrigin.IdnHost, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var port = request.Host.Port ?? (string.Equals(request.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ? 443 : 80);
            return port == publicOrigin.Port;
        }

        /// <summary>A client-side route: not under <c>/assets</c>, and no dot in the last segment.</summary>
        private static bool IsClientRoute(PathString path)
        {
            if (path.StartsWithSegments(AssetsPath, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var value = path.Value ?? "/";
            var lastSegment = value.AsSpan(value.LastIndexOf('/') + 1);
            return !lastSegment.Contains('.');
        }

        /// <summary>br before gzip; an encoding counts when the client lists it with a non-zero quality.</summary>
        private static string? ChooseEncoding(StringValues acceptEncoding, bool hasBrotli, bool hasGzip)
        {
            if (StringValues.IsNullOrEmpty(acceptEncoding) ||
                !StringWithQualityHeaderValue.TryParseList(acceptEncoding, out var values))
            {
                return null;
            }

            var brotli = false;
            var gzip = false;
            foreach (var value in values)
            {
                if (value.Quality is 0)
                {
                    continue;
                }

                brotli |= value.Value.Equals("br", StringComparison.OrdinalIgnoreCase);
                gzip |= value.Value.Equals("gzip", StringComparison.OrdinalIgnoreCase);
            }

            return hasBrotli && brotli ? "br" : hasGzip && gzip ? "gzip" : null;
        }

        private static void PrepareResponse(StaticFileResponseContext context)
        {
            if (context.Context.Items[SelectionKey] is not Selection selection)
            {
                return;
            }

            var headers = context.Context.Response.Headers;
            headers.CacheControl = selection.CacheControl;
            if (selection.Encoding is not null)
            {
                headers.ContentEncoding = selection.Encoding;
            }

            if (selection.HasVariants)
            {
                headers.Vary = HeaderNames.AcceptEncoding;
            }
        }

        private bool IsFile(PathString path)
        {
            var value = path.Value;
            if (string.IsNullOrEmpty(value) || value == "/")
            {
                return false;
            }

            var info = _files.GetFileInfo(value);
            return info.Exists && !info.IsDirectory;
        }

        /// <param name="CacheControl">The cache policy of the logical file.</param>
        /// <param name="Encoding">The content coding sent, or null for the file as is.</param>
        /// <param name="HasVariants">True when the file has a precompressed variant, so caches must vary on the encoding.</param>
        private sealed record Selection(string CacheControl, string? Encoding, bool HasVariants);
    }

    /// <summary>
    /// Content types by extension; a precompressed variant (<c>x.js.br</c>) gets the type of the file it encodes. A few
    /// types the framework's table lacks are added.
    /// </summary>
    private sealed class EncodedContentTypeProvider : IContentTypeProvider
    {
        private readonly FileExtensionContentTypeProvider _inner = CreateInner();

        public bool TryGetContentType(string subpath, [MaybeNullWhen(false)] out string contentType)
        {
            if (subpath.EndsWith(".br", StringComparison.OrdinalIgnoreCase) ||
                subpath.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
            {
                subpath = subpath[..^3];
            }

            return _inner.TryGetContentType(subpath, out contentType);
        }

        private static FileExtensionContentTypeProvider CreateInner()
        {
            var provider = new FileExtensionContentTypeProvider();
            provider.Mappings[".js"] = "text/javascript; charset=utf-8";
            provider.Mappings[".mjs"] = "text/javascript; charset=utf-8";
            provider.Mappings[".css"] = "text/css; charset=utf-8";
            provider.Mappings[".html"] = "text/html; charset=utf-8";
            provider.Mappings[".json"] = "application/json; charset=utf-8";
            provider.Mappings.Remove(".map"); // Never served (P17 (d)); an unknown type is refused as well.
            provider.Mappings[".webmanifest"] = "application/manifest+json; charset=utf-8";
            provider.Mappings[".svg"] = "image/svg+xml";
            provider.Mappings[".woff2"] = "font/woff2";
            provider.Mappings[".wasm"] = "application/wasm";
            return provider;
        }
    }
}
