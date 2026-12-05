using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Mvc.Testing;
using Yanki.IntegrationTests.Data;
using Yanki.IntegrationTests.Host;

using Xunit.Abstractions;

namespace Yanki.IntegrationTests.Updates;

/// <summary>
/// The package GET with a package of the thin shell's size (15 MB): one SQL read per node and version, and no copy per
/// request. Allocation is a process-wide counter, so this class runs alone (its collection is not parallel); the bound
/// is loose on purpose: a copy per request would allocate at least the package size per download.
/// </summary>
[Collection(Name)]
public sealed class UpdatePackageMemoryTests(YankiDatabaseFixture fixture, ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>, IDisposable
{
    public const string Name = "update-package-memory";

    private const int PackageBytes = 15 * 1024 * 1024;
    private const int Downloads = 10;

    private readonly UpdateKit _kit = new(fixture);

    public void Dispose() => _kit.Dispose();

    [RequiresSqlServerFact]
    public async Task A_15_MB_package_is_read_from_SQL_once_and_served_without_a_copy_per_request()
    {
        await _kit.ResetAsync();
        string package = _kit.Package(PackageBytes, out byte[] bytes);
        Assert.Equal(0, (await _kit.PublishAsync(await _kit.SignAsync(1, "1.0.0", package), package)).Code);
        string expected = Convert.ToHexStringLower(SHA256.HashData(bytes));

        using var factory = new YankiApplicationFactory();
        using WebApplicationFactory<Yanki.Server.Program> host = UpdateRouteTests.WithStore(factory, _kit.Store);
        using HttpClient client = host.CreateClient();
        var path = new Uri("/updates/desktop/packages/1.0.0", UriKind.Relative);

        // Warm the host and the manifest path; then time one manifest request (diagnostic).
        await client.GetStringAsync(new Uri("/updates/desktop/manifest", UriKind.Relative));
        var manifestTimer = Stopwatch.StartNew();
        for (int i = 0; i < 50; i++)
        {
            await client.GetStringAsync(new Uri("/updates/desktop/manifest", UriKind.Relative));
        }

        double manifestMs = manifestTimer.Elapsed.TotalMilliseconds / 50;

        // First download: the node reads the package from SQL into its cache.
        long before = GC.GetTotalAllocatedBytes(precise: true);
        var fillTimer = Stopwatch.StartNew();
        Assert.Equal(expected, await DownloadAsync(client, path));
        double firstMs = fillTimer.Elapsed.TotalMilliseconds;
        long first = GC.GetTotalAllocatedBytes(precise: true) - before;

        // Ten at once: the same buffer for all, no SQL read.
        before = GC.GetTotalAllocatedBytes(precise: true);
        var timer = Stopwatch.StartNew();
        string[] hashes = await Task.WhenAll(Enumerable.Range(0, Downloads).Select(_ => DownloadAsync(client, path)));
        double concurrentMs = timer.Elapsed.TotalMilliseconds;
        long concurrent = GC.GetTotalAllocatedBytes(precise: true) - before;

        Assert.All(hashes, hash => Assert.Equal(expected, hash));
        Assert.Equal(1, _kit.Store.PackageFills);
        Assert.True(concurrent < PackageBytes, $"{Downloads} downloads allocated {concurrent} bytes; a copy per request would be at least {(long)PackageBytes * Downloads}.");

        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"manifest GET: {manifestMs:F2} ms per request (50 sequential, in-process test server, LocalDB)"));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"first package GET (SQL read into the cache + transfer): {firstMs:F0} ms, {first / 1024.0 / 1024.0:F1} MiB allocated in the process"));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{Downloads} concurrent package GETs from the cache: {concurrentMs:F0} ms, {concurrent / 1024.0 / 1024.0:F2} MiB allocated in the process ({concurrent / Downloads / 1024.0:F0} KiB per download)"));
    }

    /// <summary>Reads the body through one reused buffer into an incremental hash (no copy of the package on the client side).</summary>
    private static async Task<string> DownloadAsync(HttpClient client, Uri path)
    {
        using HttpResponseMessage response = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        await using Stream body = await response.Content.ReadAsStreamAsync();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[64 * 1024];
        int read;
        while ((read = await body.ReadAsync(buffer)) > 0)
        {
            hash.AppendData(buffer, 0, read);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}

/// <summary>Runs <see cref="UpdatePackageMemoryTests"/> alone: it reads the process-wide allocation counter.</summary>
[CollectionDefinition(UpdatePackageMemoryTests.Name, DisableParallelization = true)]
public sealed class UpdatePackageMemoryRunsAlone
{
}
