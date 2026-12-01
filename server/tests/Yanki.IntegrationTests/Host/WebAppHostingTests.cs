using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Yanki.Server.Hosting;

namespace Yanki.IntegrationTests.Host;

/// <summary>
/// The node serves the built web application from its own origin (plan M3 T13): cache rules, precompressed
/// variants, the SPA fallback that never answers for a server path, the redirect to <c>PublicUrl</c>, the
/// security headers, and an API-only node when the folder is missing or the node has no api role.
/// </summary>
public sealed class WebAppHostingTests : IDisposable
{
    private const string IndexMarker = "<!-- yanki-web-fixture -->";
    private const string Asset = "/assets/app-3f9a1c2b.js";

    private readonly string _dataDirectory =
        Path.Combine(Path.GetTempPath(), "yanki-tests", "web-" + Guid.NewGuid().ToString("N"));

    private readonly string _webRoot;
    private readonly byte[] _assetBytes;
    private readonly byte[] _assetBrotli;

    public WebAppHostingTests()
    {
        _webRoot = Path.Combine(_dataDirectory, "web");
        Directory.CreateDirectory(Path.Combine(_webRoot, "assets"));
        File.WriteAllText(
            Path.Combine(_webRoot, "index.html"),
            $"<!doctype html><html><head><script type=\"module\" src=\"{Asset}\"></script></head><body>{IndexMarker}</body></html>");
        File.WriteAllText(Path.Combine(_webRoot, "favicon.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\"/>");

        _assetBytes = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("export const a = 1;\n", 200)));
        File.WriteAllBytes(Path.Combine(_webRoot, "assets", "app-3f9a1c2b.js"), _assetBytes);
        using (var buffer = new MemoryStream())
        {
            using (var brotli = new BrotliStream(buffer, CompressionLevel.SmallestSize, leaveOpen: true))
            {
                brotli.Write(_assetBytes);
            }

            _assetBrotli = buffer.ToArray();
        }

        File.WriteAllBytes(Path.Combine(_webRoot, "assets", "app-3f9a1c2b.js.br"), _assetBrotli);

        // A source map that reached the folder anyway (P17 (d)): it must never be served.
        File.WriteAllText(Path.Combine(_webRoot, "assets", "app-3f9a1c2b.js.map"), "{\"version\":3,\"sources\":[\"secret.ts\"]}");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dataDirectory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort.
        }
    }

    [Fact]
    public async Task The_application_is_served_with_its_cache_rules_encodings_and_headers()
    {
        await using var app = await StartAsync("api");
        using var client = new HttpClient { BaseAddress = RoleHost.ClientAddress(app) };

        // index.html at the root and as the answer for a client-side route, revalidated on every use.
        foreach (var path in new[] { "/", "/c/0190d7a2-4b1e-7c3d-8e9f-0a1b2c3d4e5f", "/admin/nodes" })
        {
            using var response = await client.GetAsync(new Uri(path, UriKind.Relative));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
            Assert.Contains(IndexMarker, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.Equal(WebAppHosting.RevalidateCacheControl, string.Join(", ", response.Headers.GetValues("Cache-Control")));
            AssertApplicationHeaders(response);
        }

        // A hashed asset: cached for a year; brotli to a client that accepts it, the file as is otherwise.
        using (var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Asset, UriKind.Relative)))
        {
            request.Headers.AcceptEncoding.ParseAdd("gzip, br");
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(["br"], response.Content.Headers.ContentEncoding);
            Assert.Equal("text/javascript", response.Content.Headers.ContentType?.MediaType);
            Assert.Contains("Accept-Encoding", response.Headers.Vary);
            Assert.Equal(WebAppHosting.ImmutableCacheControl, string.Join(", ", response.Headers.GetValues("Cache-Control")));
            Assert.Equal(_assetBrotli, await response.Content.ReadAsByteArrayAsync());
        }

        using (var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Asset, UriKind.Relative)))
        {
            request.Headers.AcceptEncoding.ParseAdd("gzip, br;q=0");
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Empty(response.Content.Headers.ContentEncoding);
            Assert.Equal(_assetBytes, await response.Content.ReadAsByteArrayAsync());
        }

        // A file outside /assets is revalidated like index.html.
        using (var response = await client.GetAsync(new Uri("/favicon.svg", UriKind.Relative)))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(WebAppHosting.RevalidateCacheControl, string.Join(", ", response.Headers.GetValues("Cache-Control")));
        }

        // The API keeps its own answers and gets the policy that allows nothing.
        using (var response = await client.GetAsync(new Uri("/api/v1/ping", UriKind.Relative)))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("default-src 'none'; frame-ancestors 'none'", Single(response, "Content-Security-Policy"));
            Assert.Equal("nosniff", Single(response, "X-Content-Type-Options"));
        }
    }

    [Fact]
    public async Task The_fallback_never_answers_for_a_server_path_or_a_missing_file()
    {
        await using var app = await StartAsync("api");
        using var client = new HttpClient { BaseAddress = RoleHost.ClientAddress(app) };

        string[] paths =
        [
            "/api/v1/does-not-exist", "/api", "/API/v1/x", "/ws/anything", "/healthz/x", "/readyz/x", "/openapi/v1.json",
            "/yanki.cluster.v1.MeshService/Push", "/.well-known/security.txt",
            "/assets/app-00000000.js", "/assets/route-without-dot", "/missing.png", Asset + ".br", Asset + ".map",
            Asset.ToUpperInvariant() + ".MAP",
        ];
        foreach (var path in paths)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await client.SendAsync(request);

            Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{path}: {response.StatusCode}");
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            Assert.DoesNotContain(IndexMarker, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        // Only GET and HEAD reach the application.
        using var post = await client.PostAsync(new Uri("/c/42", UriKind.Relative), content: null);
        Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
    }

    [Fact]
    public async Task A_request_under_another_origin_is_redirected_to_the_public_url_and_the_api_is_not()
    {
        await using var app = await StartAsync("api", "Yanki:Server:PublicUrl=http://yanki.corp.example");
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = RoleHost.ClientAddress(app),
        };

        using (var response = await client.GetAsync(new Uri("/c/42?tab=files", UriKind.Relative)))
        {
            Assert.Equal(HttpStatusCode.TemporaryRedirect, response.StatusCode);
            Assert.Equal(new Uri("http://yanki.corp.example/c/42?tab=files"), response.Headers.Location);
        }

        using (var response = await client.GetAsync(new Uri("/api/v1/ping", UriKind.Relative)))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        // Under the public origin itself the application answers, and its policy names the WebSocket origin.
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/c/42", UriKind.Relative));
        request.Headers.Host = "yanki.corp.example";
        using var atPublicOrigin = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, atPublicOrigin.StatusCode);
        Assert.Contains("connect-src 'self' ws://yanki.corp.example;", Single(atPublicOrigin, "Content-Security-Policy"), StringComparison.Ordinal);

        // A failed OIDC return (here: OIDC is off on this node) lands on the application's sign-in page with a fixed
        // code; nothing of the request travels (P17 (i)).
        using var callback = await client.GetAsync(
            new Uri("/api/v1/auth/oidc/callback?state=x&error=https%3A%2F%2Fevil.example%2F", UriKind.Relative));
        Assert.Equal(HttpStatusCode.SeeOther, callback.StatusCode);
        Assert.Equal(new Uri("http://yanki.corp.example/signin?error=oidc_unavailable"), callback.Headers.Location);
    }

    [Theory]
    [InlineData("api", false)]
    [InlineData("worker", true)]
    public async Task A_node_without_the_application_serves_the_api_alone(string roles, bool withFolder)
    {
        string[] settings = withFolder ? [] : [$"{WebAppHosting.RootPathKey}={Path.Combine(_dataDirectory, "missing")}"];
        await using var app = await StartAsync(roles, ["Yanki:Server:PublicUrl=http://yanki.corp.example", .. settings]);
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = RoleHost.ClientAddress(app),
        };

        using var root = await client.GetAsync(new Uri("/", UriKind.Relative));
        Assert.Equal(HttpStatusCode.NotFound, root.StatusCode);

        using var ping = await client.GetAsync(new Uri("/api/v1/ping", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, ping.StatusCode);

        // No application, no sign-in page to send a browser to: the OIDC callback keeps its problem answer.
        using var callback = await client.GetAsync(new Uri("/api/v1/auth/oidc/callback?state=x", UriKind.Relative));
        Assert.Null(callback.Headers.Location);
        Assert.Equal("application/problem+json", callback.Content.Headers.ContentType?.MediaType);
    }

    private static void AssertApplicationHeaders(HttpResponseMessage response)
    {
        var policy = Single(response, "Content-Security-Policy");

        // Directive by directive, written out here rather than read from the code that builds the header: widening any
        // of them (a source added, a directive dropped) has to change this list too.
        string[] expected =
        [
            "default-src 'self'",
            "script-src 'self'",
            "style-src 'self' 'unsafe-inline'",
            "img-src 'self' blob:",
            "font-src 'self'",
            "connect-src 'self'",
            "media-src 'self' blob:",
            "worker-src 'self'",
            "manifest-src 'self'",
            "object-src 'none'",
            "base-uri 'none'",
            "form-action 'self'",
            "frame-ancestors 'none'",
        ];
        var directives = policy.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(expected, directives);
        var script = policy.Split(';').Select(part => part.Trim()).Single(part => part.StartsWith("script-src ", StringComparison.Ordinal));
        Assert.DoesNotContain("unsafe", script, StringComparison.Ordinal);
        Assert.DoesNotContain("data:", policy, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", policy, StringComparison.Ordinal);
        Assert.Equal("nosniff", Single(response, "X-Content-Type-Options"));
        Assert.Equal("DENY", Single(response, "X-Frame-Options"));
        Assert.Equal("same-origin", Single(response, "Cross-Origin-Opener-Policy"));
    }

    private static string Single(HttpResponseMessage response, string header) =>
        Assert.Single(response.Headers.TryGetValues(header, out var values) ? values : []);

    private async Task<WebApplication> StartAsync(string roles, params string[] settings)
    {
        var app = RoleHost.Build(roles, _dataDirectory, [$"{WebAppHosting.RootPathKey}={_webRoot}", .. settings]);
        await app.StartAsync();
        return app;
    }
}
