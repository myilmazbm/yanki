using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Data;
using Yanki.Data.Updates;
using Yanki.IntegrationTests.Data;
using Yanki.IntegrationTests.Host;

namespace Yanki.IntegrationTests.Updates;

/// <summary>
/// The two anonymous routes through the real host over real SQL (docs/protocol.md "Güncellemeler (M4; T5, T6)"): the
/// manifest is the stored envelope with the highest sequence, unchanged; the package carries the protocol's headers;
/// a withdrawal changes both on its commit; SQL unreachable is 503.
/// </summary>
public sealed class UpdateRouteTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>, IDisposable
{
    private readonly UpdateKit _kit = new(fixture);

    public void Dispose() => _kit.Dispose();

    [RequiresSqlServerFact]
    public async Task The_routes_serve_what_was_stored_and_follow_a_withdrawal_that_offers_nothing()
    {
        await _kit.ResetAsync();
        using var factory = new YankiApplicationFactory();
        using WebApplicationFactory<Yanki.Server.Program> host = WithStore(factory, _kit.Store);
        using HttpClient client = host.CreateClient();

        using (HttpResponseMessage none = await client.GetAsync(new Uri("/updates/desktop/manifest", UriKind.Relative)))
        {
            Assert.Equal(HttpStatusCode.NotFound, none.StatusCode);
            Assert.Equal("not_found", JsonDocument.Parse(await none.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString());
            Assert.True(none.Headers.CacheControl?.NoCache);
        }

        string package = _kit.Package(70_000, out byte[] bytes);
        string envelope = await _kit.SignAsync(1, "1.0.0", package);
        Assert.Equal(0, (await _kit.PublishAsync(envelope, package)).Code);

        // The manifest: the stored envelope's four fields, the manifest and signature bytes exactly as signed.
        string served;
        using (HttpResponseMessage manifest = await client.GetAsync(new Uri("/updates/desktop/manifest", UriKind.Relative)))
        {
            Assert.Equal(HttpStatusCode.OK, manifest.StatusCode);
            Assert.True(manifest.Headers.CacheControl?.NoCache);
            served = await manifest.Content.ReadAsStringAsync();
        }

        Assert.Equal(Fields(UpdateKit.RouteJson(envelope)), Fields(served));
        var shell = new ReferenceShellVerifier(new Dictionary<string, byte[]> { [_kit.Key.KeyId] = _kit.Key.SubjectPublicKeyInfo }, "0.9.0");
        ShellVerdict verdict = shell.Check(served);
        Assert.Equal(("install", "/updates/desktop/packages/1.0.0"), (verdict.Kind, verdict.Path));

        // The package, as the shell downloads it: whole, with the protocol's headers, a Range header changes nothing.
        using (var request = new HttpRequestMessage(HttpMethod.Get, verdict.Path) { Headers = { Range = new RangeHeaderValue(0, 9) } })
        using (HttpResponseMessage download = await client.SendAsync(request))
        {
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            Assert.Equal("application/octet-stream", download.Content.Headers.ContentType?.ToString());
            Assert.Equal("attachment; filename=\"yanki-desktop-1.0.0.bin\"", string.Join(",", download.Content.Headers.GetValues("Content-Disposition")));
            Assert.Equal($"\"{verdict.Sha256}\"", download.Headers.ETag?.ToString());
            Assert.Equal("public, max-age=31536000, immutable", string.Join(",", download.Headers.GetValues("Cache-Control")));
            Assert.Equal("nosniff", string.Join(",", download.Headers.GetValues("X-Content-Type-Options")));
            Assert.Equal(bytes.Length, download.Content.Headers.ContentLength);
            Assert.Null(download.Content.Headers.ContentRange);
            byte[] body = await download.Content.ReadAsByteArrayAsync();
            Assert.Equal((verdict.Size, verdict.Sha256), (body.LongLength, Convert.ToHexStringLower(SHA256.HashData(body))));
        }

        foreach (string path in new[] { "/updates/desktop/packages/01.0.0", "/updates/desktop/packages/1.0", "/updates/desktop/packages/1.0.0.0", "/updates/desktop/packages/2.0.0" })
        {
            using HttpResponseMessage missing = await client.GetAsync(new Uri(path, UriKind.Relative));
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }

        // A withdrawal that offers nothing: the manifest route serves it; the package is gone; the old envelope is a replay.
        Assert.Equal(0, (await _kit.WithdrawAsync("1.0.0", await _kit.SignAsync(2, version: null, package: null))).Code);
        string after = await client.GetStringAsync(new Uri("/updates/desktop/manifest", UriKind.Relative));
        Assert.Same(ShellVerdict.Nothing, shell.Check(after));
        Assert.Equal("sequence", shell.Check(served).Reason);
        using (HttpResponseMessage withdrawn = await client.GetAsync(new Uri("/updates/desktop/packages/1.0.0", UriKind.Relative)))
        {
            Assert.Equal(HttpStatusCode.NotFound, withdrawn.StatusCode);
        }
    }

    [RequiresSqlServerFact]
    public async Task Only_offered_versions_enter_the_cache_others_stream_behind_a_gate_and_a_failed_check_is_not_read_again()
    {
        await _kit.ResetAsync();
        string package100 = await _kit.ReleaseAsync(1, "1.0.0", size: 30_000);
        await _kit.ReleaseAsync(2, "1.1.0");
        await _kit.ReleaseAsync(3, "1.2.0");
        using var factory = new YankiApplicationFactory();
        using WebApplicationFactory<Yanki.Server.Program> host = WithStore(factory, _kit.Store);
        using HttpClient client = host.CreateClient();

        // 1.0.0 is offered by neither of the two highest envelopes: streamed from SQL, whole, with its length, not cached.
        byte[] expected = await File.ReadAllBytesAsync(package100);
        for (int i = 0; i < 2; i++)
        {
            using HttpResponseMessage old = await client.GetAsync(new Uri("/updates/desktop/packages/1.0.0", UriKind.Relative));
            Assert.Equal(HttpStatusCode.OK, old.StatusCode);
            Assert.Equal(expected.Length, old.Content.Headers.ContentLength);
            Assert.Equal(expected, await old.Content.ReadAsByteArrayAsync());
        }

        Assert.Equal(0, _kit.Store.PackageFills);
        foreach (string version in new[] { "1.2.0", "1.1.0", "1.2.0", "1.1.0" })
        {
            using HttpResponseMessage offered = await client.GetAsync(new Uri("/updates/desktop/packages/" + version, UriKind.Relative));
            Assert.Equal(HttpStatusCode.OK, offered.StatusCode);
        }

        Assert.Equal(2, _kit.Store.PackageFills);

        // The gate: two streams held open fill it; one more is 503 at once; a released slot is usable again.
        Assert.True(DesktopVersion.TryParse("1.0.0", out DesktopVersion v100));
        DesktopPackage first = (await _kit.Store.GetPackageAsync(v100, CancellationToken.None))!;
        DesktopPackage second = (await _kit.Store.GetPackageAsync(v100, CancellationToken.None))!;
        using (HttpResponseMessage busy = await client.GetAsync(new Uri("/updates/desktop/packages/1.0.0", UriKind.Relative)))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, busy.StatusCode);
        }

        await first.Content.DisposeAsync();
        await first.Content.DisposeAsync();
        DesktopPackage third = (await _kit.Store.GetPackageAsync(v100, CancellationToken.None))!;
        Assert.False(third.FromCache);
        await third.Content.DisposeAsync();
        await second.Content.DisposeAsync();

        // A stored package that fails its check: refused, and not read from SQL again on the next request.
        Assert.Equal(1, await _kit.Fixture.ScalarAsync<int>(
            "UPDATE dbo.desktop_releases SET package_sha256 = 0x" + new string('0', 64) + " WHERE version = '1.2.0'; SELECT @@ROWCOUNT;",
            CancellationToken.None));
        Assert.True(DesktopVersion.TryParse("1.2.0", out DesktopVersion v120));
        long fills = _kit.Store.PackageFills;
        await Assert.ThrowsAsync<InvalidDataException>(() => _kit.Store.GetPackageAsync(v120, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => _kit.Store.GetPackageAsync(v120, CancellationToken.None));
        Assert.Equal(fills + 1, _kit.Store.PackageFills);
    }

    [Fact]
    public async Task The_routes_answer_503_when_SQL_cannot_be_reached()
    {
        using var factory = new YankiApplicationFactory();
        using WebApplicationFactory<Yanki.Server.Program> host = WithStore(factory, new UnreachableStore());
        using HttpClient client = host.CreateClient();
        foreach (string path in new[] { "/updates/desktop/manifest", "/updates/desktop/packages/1.0.0" })
        {
            using HttpResponseMessage response = await client.GetAsync(new Uri(path, UriKind.Relative));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal("unavailable", JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString());
        }
    }

    internal static WebApplicationFactory<Yanki.Server.Program> WithStore(YankiApplicationFactory factory, IDesktopUpdateStore store) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDesktopUpdateStore>();
            services.AddSingleton(store);
        }));

    /// <summary>The envelope's fields as values (JSON escaping aside, e.g. <c>+</c> written as <c>+</c>).</summary>
    private static (int, string?, string?, string?, int) Fields(string json)
    {
        using var document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        return (
            root.GetProperty("format").GetInt32(),
            root.GetProperty("keyId").GetString(),
            root.GetProperty("manifest").GetString(),
            root.GetProperty("signature").GetString(),
            root.EnumerateObject().Count());
    }

    private sealed class UnreachableStore : IDesktopUpdateStore
    {
        public Task<StoredUpdateEnvelope?> ReadLatestEnvelopeAsync(CancellationToken cancellationToken) => throw new DataUnavailableException();

        public Task<DesktopPackage?> GetPackageAsync(DesktopVersion version, CancellationToken cancellationToken) => throw new DataUnavailableException();

        public Task<UpdateChange> PublishAsync(NewDesktopRelease release, NewUpdateEnvelope envelope, string actorName, CancellationToken cancellationToken) => throw new DataUnavailableException();

        public Task<UpdateChange> WithdrawAsync(DesktopVersion withdrawn, ReleaseDescription? fallback, NewUpdateEnvelope envelope, string actorName, CancellationToken cancellationToken) => throw new DataUnavailableException();

        public Task<DesktopUpdateListing> ListAsync(CancellationToken cancellationToken) => throw new DataUnavailableException();
    }
}
