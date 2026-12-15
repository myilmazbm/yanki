using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit.Abstractions;
using Yanki.Cluster.V1;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Hosting;
using Yanki.Core.Search;
using Yanki.IntegrationTests.Cluster;
using Yanki.Realtime.Cluster;
using CoreSearchScope = Yanki.Core.Search.SearchScope;
using WireSearchScope = Yanki.Cluster.V1.SearchScope;

namespace Yanki.IntegrationTests.Search;

/// <summary>
/// The search request between nodes over real loopback mutual TLS (docs/protocol.md "Mesh (M3)"): search-only nodes
/// register in <c>cluster_nodes</c> with their role and refuse the broadcast stream; the api node finds the ready ones,
/// skips a node that says it is not ready, leaves a slow one within its share of the deadline, and never hangs when none
/// answers. <c>cluster_nodes</c> and <c>search_nodes</c> are in memory (discovery is not what is tested here).
/// </summary>
public sealed class MeshSearchTests(ITestOutputHelper output) : IAsyncLifetime
{
    private const int QueryTimeoutMs = 1_500;

    private readonly FakeClusterRegistry _registry = new();
    private readonly FakeSearchNodeStatusStore _status = new();
    private readonly Dictionary<string, X509Certificate2> _certificates = new(StringComparer.Ordinal);
    private readonly List<SearchNodeHost> _nodes = [];
    private ServiceProvider? _api;

    public Task InitializeAsync()
    {
        foreach (string name in new[] { "api", "s1", "s2", "s3", "stranger" })
        {
            _certificates[name] = MeshTestCluster.CreateCertificate(name);
        }

        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (SearchNodeHost node in _nodes)
        {
            await node.DisposeAsync();
        }

        if (_api is not null)
        {
            await _api.DisposeAsync();
        }

        foreach (X509Certificate2 certificate in _certificates.Values)
        {
            certificate.Dispose();
        }
    }

    [Fact]
    public async Task The_api_node_skips_a_not_ready_and_a_slow_node_and_gets_its_page_from_a_healthy_one()
    {
        SearchNodeHost notReady = await StartSearchNodeAsync("s1");
        SearchNodeHost slow = await StartSearchNodeAsync("s2");
        SearchNodeHost healthy = await StartSearchNodeAsync("s3");
        Guid conversation = Guid.CreateVersion7();
        Guid hitId = Guid.CreateVersion7();
        healthy.Index.Answer = q => new SearchIndexPage(
            SearchIndexStatus.Ok,
            [new SearchHitRecord(hitId, q.Scopes[0].ConversationId, 7, Guid.CreateVersion7(), DateTime.UtcNow, null, "snippet", [])],
            new byte[] { 9 });

        // Search-only nodes are in cluster_nodes with their role and mesh port, from their own heartbeat.
        foreach (SearchNodeHost node in _nodes)
        {
            Assert.True(_registry.Contains(node.NodeId, out ClusterNodeInfo? row));
            Assert.Equal(NodeRole.Search, row!.Roles);
            Assert.Equal(node.Port, row.GrpcPort);
            _status.SetReady(node.NodeId, true);
        }

        ISearchMeshClient client = ApiClient();
        var query = new SearchIndexQuery("a", [new CoreSearchScope(conversation, 1, 9)], [], null, null, 20, ReadOnlyMemory<byte>.Empty);

        // While all three are healthy the api node opens its channel to each (OpenChannelsAsync): what follows is the
        // failover and the deadline's shares, not a first handshake. On a starved runner a cold handshake to the healthy
        // node did not fit in its share (a quarter of the deadline when it came second after the slow one), and the
        // request ended unavailable.
        await OpenChannelsAsync(client, query, _nodes);
        int warmUp = notReady.Index.Queries.Count;
        notReady.Index.Ready = false; // its search_nodes row still says ready: the node itself answers UNAVAILABLE
        slow.Index.Delay = TimeSpan.FromSeconds(30);

        // Every rotation of the start node: the answer comes from the healthy one, within the deadline.
        for (int i = 0; i < 4; i++)
        {
            var watch = Stopwatch.StartNew();
            SearchCallResult result = await client.SearchAsync(query, CancellationToken.None);
            Assert.Equal(SearchCallStatus.Ok, result.Status);
            Assert.Equal(hitId, Assert.Single(result.Hits).MessageId);
            Assert.Equal([9], result.NextCursor.ToArray());
            Assert.True(watch.ElapsedMilliseconds < QueryTimeoutMs + 1_000, $"took {watch.ElapsedMilliseconds} ms");
        }

        Assert.Equal([conversation], healthy.Index.Queries.Last().Scopes.Select(static s => s.ConversationId));
        Assert.Equal(warmUp, notReady.Index.Queries.Count); // none after the warm-up
    }

    [Fact]
    public async Task With_no_node_answering_the_request_ends_unavailable_within_the_deadline()
    {
        SearchNodeHost slow = await StartSearchNodeAsync("s1");
        SearchNodeHost gone = await StartSearchNodeAsync("s2");
        _status.SetReady(slow.NodeId, true);
        _status.SetReady(gone.NodeId, true);
        ISearchMeshClient client = ApiClient();
        var query = new SearchIndexQuery("a", [new CoreSearchScope(Guid.CreateVersion7(), 1, 1)], [], null, null, 20, ReadOnlyMemory<byte>.Empty);

        // Both answer while the channels open (the first request of the run's first test did not fit a cold handshake in
        // its half of the deadline on a starved runner); then the first node turns slow.
        await OpenChannelsAsync(client, query, [slow, gone]);
        slow.Index.Delay = TimeSpan.FromSeconds(30);

        // Killed: its row stays until it ages out; the call is refused at once and the slow node takes the rest.
        await gone.DisposeAsync();
        await _registry.UpsertHeartbeatAsync(gone.NodeId, "127.0.0.1", gone.Port, "0.1.0", NodeRole.Search);
        var watch = Stopwatch.StartNew();
        SearchCallResult result = await client.SearchAsync(query, CancellationToken.None);
        Assert.Equal(SearchCallStatus.Unavailable, result.Status);
        Assert.InRange(watch.ElapsedMilliseconds, QueryTimeoutMs / 2, QueryTimeoutMs + 1_000);
    }

    [Fact]
    public async Task A_search_node_refuses_the_broadcast_stream_and_a_caller_outside_the_allow_list()
    {
        SearchNodeHost node = await StartSearchNodeAsync("s1");

        using (GrpcChannel channel = Channel(_certificates["api"], node.Port))
        {
            var mesh = new MeshService.MeshServiceClient(channel);
            using AsyncDuplexStreamingCall<MeshFrame, MeshFrame> stream = mesh.Stream();
            RpcException refused = await Assert.ThrowsAsync<RpcException>(() => stream.ResponseStream.MoveNext(CancellationToken.None));
            Assert.Equal(StatusCode.Unavailable, refused.StatusCode);

            // The search service itself answers an allowed peer.
            var search = new SearchService.SearchServiceClient(channel);
            SearchResponse response = await search.SearchAsync(new SearchRequest
            {
                RequestId = Guid.CreateVersion7().ToString("D"),
                Query = "a",
                Limit = 5,
                Scopes = { new WireSearchScope { ConversationId = Guid.CreateVersion7().ToString("D"), VisibleFromSeq = 1, LastSeq = 1 } },
            });
            Assert.Empty(response.Hits);

            // Out of bounds: INVALID_ARGUMENT (the api node answers 400 and does not fail over).
            RpcException invalid = await Assert.ThrowsAsync<RpcException>(async () => await search.SearchAsync(new SearchRequest { Query = "a", Limit = 5 }));
            Assert.Equal(StatusCode.InvalidArgument, invalid.StatusCode);
        }

        using (GrpcChannel stranger = Channel(_certificates["stranger"], node.Port))
        {
            RpcException refused = await Assert.ThrowsAsync<RpcException>(async () =>
                await new SearchService.SearchServiceClient(stranger).SearchAsync(new SearchRequest { Query = "a", Limit = 5 }));
            Assert.Equal(StatusCode.Unauthenticated, refused.StatusCode);
        }

    }

    [Fact]
    public async Task An_in_process_search_that_ignores_its_token_is_left_at_its_share_and_another_node_answers()
    {
        SearchNodeHost remote = await StartSearchNodeAsync("s1");
        _status.SetReady(remote.NodeId, true);
        var local = new FakeSearchIndex { Ready = false };
        _api = BuildApi(NodeRole.Api | NodeRole.Search, local);
        ISearchMeshClient client = _api.GetRequiredService<ISearchMeshClient>();
        var query = new SearchIndexQuery("a", [new CoreSearchScope(Guid.CreateVersion7(), 1, 1)], [], null, null, 20, ReadOnlyMemory<byte>.Empty);

        // While the local index is not ready, the requests go to the remote node and open the channel to it: what follows
        // is the local attempt left at its share, not a first handshake in the remote's half (on a starved runner the
        // handshake did not fit in it and the request ended unavailable).
        await OpenChannelsAsync(client, query, [remote]);
        int warmUp = remote.Index.Queries.Count;
        local.Blocking = TimeSpan.FromSeconds(5);
        local.Ready = true;

        var watch = Stopwatch.StartNew();
        SearchCallResult result = await client.SearchAsync(query, CancellationToken.None);
        Assert.Equal(SearchCallStatus.Ok, result.Status);
        Assert.Single(local.Queries); // the local node was asked first and did not answer in time
        Assert.Equal(warmUp + 1, remote.Index.Queries.Count);
        Assert.True(watch.ElapsedMilliseconds < QueryTimeoutMs + 1_000, $"took {watch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task A_query_whose_index_was_disposed_by_a_swap_runs_again_on_the_current_one()
    {
        var current = new FakeSearchIndex();
        var swapped = new SwappedIndex(current);
        await using ServiceProvider services = new ServiceCollection().AddSingleton<ISearchIndexProvider>(swapped).BuildServiceProvider();
        var handler = new SearchRequestHandler(services, Microsoft.Extensions.Logging.Abstractions.NullLogger<SearchRequestHandler>.Instance);
        var query = new SearchIndexQuery("a", [new CoreSearchScope(Guid.CreateVersion7(), 1, 1)], [], null, null, 20, ReadOnlyMemory<byte>.Empty);

        SearchHandlerResult result = await handler.HandleAsync(SearchWire.ToRequest(query, Guid.CreateVersion7()), CancellationToken.None);

        Assert.Equal(StatusCode.OK, result.Status);
        Assert.Single(current.Queries);
    }

    [Fact]
    public void The_first_attempt_keeps_half_of_the_deadline_however_many_search_nodes_there_are()
    {
        var budget = TimeSpan.FromSeconds(2);
        Assert.Equal(budget, SearchMeshClient.Share(budget, 0, 1));
        Assert.Equal(budget / 2, SearchMeshClient.Share(budget, 0, 2));
        Assert.Equal(budget / 2, SearchMeshClient.Share(budget, 0, 5));

        // After it, the rest is split evenly and the last target takes whatever remains.
        Assert.Equal(TimeSpan.FromMilliseconds(250), SearchMeshClient.Share(budget / 2, 1, 5));
        Assert.Equal(budget / 2, SearchMeshClient.Share(budget / 2, 4, 5));
    }

    /// <summary>
    /// The largest request the contract allows (P20 (ec): 20,000 scopes with the largest seqs, 20 senders, the longest
    /// text in three-byte characters, the longest cursor) fits the search service's explicit message size with room: a
    /// higher scope limit without a larger size would fail only at the limit, in production.
    /// </summary>
    [Fact]
    public void The_largest_request_fits_the_message_size_three_times()
    {
        var scopes = new CoreSearchScope[SearchOptions.MaxScopes];
        for (int i = 0; i < scopes.Length; i++)
        {
            scopes[i] = new CoreSearchScope(Guid.CreateVersion7(), long.MaxValue, long.MaxValue);
        }

        var query = new SearchIndexQuery(
            new string('ş', SearchOptions.MaxQueryLength),
            scopes,
            [.. Enumerable.Range(0, SearchOptions.MaxSenders).Select(_ => Guid.CreateVersion7())],
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            SearchOptions.MaxLimit,
            new byte[SearchWire.MaxCursorBytes]);
        int size = SearchWire.ToRequest(query, Guid.CreateVersion7()).CalculateSize();
        Assert.True(3 * size < SearchWire.MaxMessageBytes, string.Create(CultureInfo.InvariantCulture, $"{size:N0} bytes at {SearchOptions.MaxScopes:N0} scopes, limit {SearchWire.MaxMessageBytes:N0}"));
    }

    /// <summary>
    /// The scope-limit request (P10) end to end between two nodes over loopback mutual TLS: build, encode, transfer, the
    /// search node's parse and check, an empty answer. A measurement, not a check (<c>YANKI_SEARCH_MEASURE=1</c>); the
    /// allocation figure counts both sides (one process).
    /// </summary>
    [SearchMeasurementFact]
    public async Task A_request_at_the_scope_limit_over_the_mesh_costs()
    {
        SearchNodeHost node = await StartSearchNodeAsync("s1");
        _status.SetReady(node.NodeId, true);
        _api = BuildApi(NodeRole.Api, localIndex: null, queryTimeoutMs: 60_000);
        ISearchMeshClient client = _api.GetRequiredService<ISearchMeshClient>();
        var scopes = new CoreSearchScope[SearchOptions.MaxScopes];
        for (int i = 0; i < scopes.Length; i++)
        {
            scopes[i] = new CoreSearchScope(Guid.CreateVersion7(), 1 + (i % 500), 1_000 + i);
        }

        var query = new SearchIndexQuery("toplantı notları", scopes, [], null, null, 20, ReadOnlyMemory<byte>.Empty);
        var small = new SearchIndexQuery("toplantı notları", scopes[..1], [], null, null, 20, ReadOnlyMemory<byte>.Empty);
        var runs = new List<double>();
        var smallRuns = new List<double>();
        long allocated = 0;
        for (int i = 0; i < 8; i++)
        {
            long before = GC.GetTotalAllocatedBytes(precise: true);
            var watch = Stopwatch.StartNew();
            Assert.Equal(SearchCallStatus.Ok, (await client.SearchAsync(query, CancellationToken.None)).Status);
            runs.Add(watch.Elapsed.TotalMilliseconds);
            allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

            watch.Restart();
            Assert.Equal(SearchCallStatus.Ok, (await client.SearchAsync(small, CancellationToken.None)).Status);
            smallRuns.Add(watch.Elapsed.TotalMilliseconds);
        }

        Assert.Equal(8, node.Index.Queries.Count(static q => q.Scopes.Count == SearchOptions.MaxScopes));
        List<double> warm = [.. runs.Skip(1).Order()];
        List<double> smallWarm = [.. smallRuns.Skip(1).Order()];
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{SearchOptions.MaxScopes:N0} scopes, api node to search node over loopback mTLS: first {runs[0]:F1} ms, warm median {warm[warm.Count / 2]:F1} ms, warm max {warm[^1]:F1} ms"));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"1 scope, same path: warm median {smallWarm[smallWarm.Count / 2]:F1} ms, warm max {smallWarm[^1]:F1} ms"));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"allocated per request at the limit, both sides: {allocated / 1024.0 / 1024.0:F1} MiB"));
    }

    /// <summary>
    /// Sends <paramref name="query"/> until each of <paramref name="nodes"/> has received one: the api node's channel to
    /// each is open (mutual TLS, HTTP/2), so the timed requests that follow do not carry a first handshake. Waits for that
    /// condition, not for a number of requests (one that timed out in a stall is followed by another); a minute is the
    /// hang guard.
    /// </summary>
    private static async Task OpenChannelsAsync(ISearchMeshClient client, SearchIndexQuery query, IReadOnlyCollection<SearchNodeHost> nodes)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        while (nodes.Any(static node => node.Index.Queries.Count == 0))
        {
            await client.SearchAsync(query, guard.Token);
        }
    }

    private ISearchMeshClient ApiClient()
    {
        _api ??= BuildApi(NodeRole.Api, localIndex: null);
        return _api.GetRequiredService<ISearchMeshClient>();
    }

    private ServiceProvider BuildApi(NodeRole roles, FakeSearchIndex? localIndex, int queryTimeoutMs = QueryTimeoutMs)
    {
        var services = new ServiceCollection();
        IConfiguration configuration = Configuration(port: MeshTestCluster.FreePort(), queryTimeoutMs);

        // The api side's lines (each attempt that failed and why) go to the test's output: a failed run says which
        // target failed how.
        services.AddLogging(logging => logging.AddProvider(new TestOutputLoggerProvider(output, "api")));
        services.AddMetrics();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<INodeInfo>(new TestNodeInfo("api", roles));
        if (localIndex is not null)
        {
            services.AddSingleton<ISearchIndexProvider>(localIndex);
        }

        services.AddSingleton<IClusterNodeRegistry>(_registry);
        services.AddSingleton<ISearchNodeStatusStore>(_status);
        services.AddSingleton<IMeshCertificateProvider>(new FixedCertificate(_certificates["api"]));
        services.AddYankiClusterOptions(configuration);
        services.AddYankiSearchOptions(configuration);
        services.AddRealtimeCluster(configuration);
        return services.BuildServiceProvider();
    }

    private async Task<SearchNodeHost> StartSearchNodeAsync(string name)
    {
        int port = MeshTestCluster.FreePort();
        X509Certificate2 certificate = _certificates[name];
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Logging.ClearProviders();
        builder.Configuration.AddConfiguration(Configuration(port, QueryTimeoutMs));
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, port, listen =>
        {
            listen.Protocols = HttpProtocols.Http2;
            listen.UseHttps(new HttpsConnectionAdapterOptions
            {
                ServerCertificate = certificate,
                ClientCertificateMode = ClientCertificateMode.RequireCertificate,

                // The service applies the allow-list itself (what is tested here), as the mesh stream does.
                ClientCertificateValidation = static (_, _, _) => true,
            });
        }));

        var index = new FakeSearchIndex();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddMetrics();
        builder.Services.AddSingleton<INodeInfo>(new TestNodeInfo(name, NodeRole.Search));
        builder.Services.AddSingleton<IClusterNodeRegistry>(_registry);
        builder.Services.AddSingleton<IMeshCertificateProvider>(new FixedCertificate(certificate));
        builder.Services.AddSingleton<ISearchIndexProvider>(index);
        builder.Services.AddYankiClusterOptions(builder.Configuration);
        builder.Services.AddYankiSearchOptions(builder.Configuration);
        builder.Services.AddRealtimeCluster(builder.Configuration);

        WebApplication app = builder.Build();
        app.MapYankiMesh();
        app.MapYankiSearchService();
        await app.StartAsync();
        var host = new SearchNodeHost(app, name, port, index);
        _nodes.Add(host);
        return host;
    }

    private IConfiguration Configuration(int port, int queryTimeoutMs)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Yanki:Cluster:Enabled"] = "true",
            ["Yanki:Cluster:ClusterId"] = "search-tests",
            ["Yanki:Cluster:MeshPort"] = port.ToString(CultureInfo.InvariantCulture),
            ["Yanki:Cluster:Certificate:Source"] = "Store",
            ["Yanki:Cluster:ConnectTimeoutMs"] = "1000",
            ["Yanki:Search:QueryTimeoutMs"] = queryTimeoutMs.ToString(CultureInfo.InvariantCulture),
        };
        int i = 0;
        foreach (string name in new[] { "api", "s1", "s2", "s3" })
        {
            settings[$"Yanki:Cluster:AllowedPeerThumbprints:{i++}"] = _certificates[name].Thumbprint;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    private GrpcChannel Channel(X509Certificate2 clientCertificate, int port)
    {
        string serverThumbprints = string.Join(',', _certificates.Values.Select(static c => c.Thumbprint));
        var handler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                ClientCertificates = [clientCertificate],
                RemoteCertificateValidationCallback = (_, presented, _, _) =>
                    presented is not null && serverThumbprints.Contains(presented.GetCertHashString(), StringComparison.OrdinalIgnoreCase),
            },
        };
        return GrpcChannel.ForAddress(new Uri($"https://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}"), new GrpcChannelOptions
        {
            HttpHandler = handler,
            DisposeHttpClient = true,
        });
    }

    private sealed class SearchNodeHost(WebApplication app, string nodeId, int port, FakeSearchIndex index) : IAsyncDisposable
    {
        private bool _disposed;

        public string NodeId { get; } = nodeId;

        public int Port { get; } = port;

        public FakeSearchIndex Index { get; } = index;

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            await app.DisposeAsync();
        }
    }

    private sealed class TestNodeInfo(string nodeId, NodeRole roles) : INodeInfo
    {
        public string NodeId { get; } = nodeId;

        public NodeRole Roles { get; } = roles;

        public string Version => "0.1.0";

        public string HostName => "127.0.0.1";

        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
    }

    private sealed class FixedCertificate(X509Certificate2 certificate) : IMeshCertificateProvider
    {
        public X509Certificate2 GetCertificate() => certificate;
    }
}

/// <summary>A provider whose first handle is disposed under the caller (a swap between taking it and searching).</summary>
internal sealed class SwappedIndex(FakeSearchIndex next) : ISearchIndexProvider
{
    private int _taken;

    public ISearchIndexHandle? Current => Interlocked.Increment(ref _taken) == 1 ? new DisposedHandle() : next;

    private sealed class DisposedHandle : ISearchIndexHandle
    {
        public string Directory => "old";

        public long DocumentCount => 0;

        public SearchFeedPosition? CommittedPosition => null;

        public ValueTask ApplyAsync(SearchIndexBatch batch, CancellationToken cancellationToken) => throw new ObjectDisposedException("old");

        public ValueTask CommitAsync(SearchFeedPosition position, CancellationToken cancellationToken) => throw new ObjectDisposedException("old");

        public ValueTask<SearchIndexPage> SearchAsync(SearchIndexQuery query, CancellationToken cancellationToken) => throw new ObjectDisposedException("old");

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
