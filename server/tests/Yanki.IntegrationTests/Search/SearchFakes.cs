using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Yanki.Core.Data;
using Yanki.Core.Hosting;
using Yanki.Core.Search;
using Yanki.Search.Hosting;

namespace Yanki.IntegrationTests.Search;

/// <summary>
/// For a test host over fakes of the search seams: the node reports the <c>search</c> role (the in-process path is
/// taken) but runs no search node (no index on disk, no feed). The shared test environment gives its hosts no search
/// role at all (<c>YankiTestEnvironment</c>).
/// </summary>
internal static class SearchRoleWithoutNode
{
    public static void Apply(IServiceCollection services)
    {
        ServiceDescriptor node = services.Last(static d => d.ServiceType == typeof(INodeInfo));
        Func<IServiceProvider, object> create = node.ImplementationFactory
            ?? (node.ImplementationInstance is { } instance ? _ => instance : throw new InvalidOperationException("INodeInfo is not registered by a factory or an instance."));
        services.Remove(node);
        services.AddSingleton<INodeInfo>(sp => new WithSearch((INodeInfo)create(sp)));

        // The role-gated search node: its gate would now start it.
        foreach (ServiceDescriptor hosted in services
                     .Where(static d => d.ServiceType == typeof(IHostedService)
                         && d.ImplementationFactory?.Method.ReturnType == typeof(RoleGatedHostedService<SearchIndexHost>))
                     .ToList())
        {
            services.Remove(hosted);
        }
    }

    private sealed class WithSearch(INodeInfo inner) : INodeInfo
    {
        public string NodeId => inner.NodeId;

        public NodeRole Roles => inner.Roles | NodeRole.Search;

        public string Version => inner.Version;

        public string HostName => inner.HostName;

        public DateTimeOffset StartedAt => inner.StartedAt;
    }
}

/// <summary>The authorization read as a table the test fills; every call is counted (the endpoint must read per request).</summary>
internal sealed class FakeScopeReader : ISearchScopeReader
{
    private readonly ConcurrentDictionary<Guid, SearchScopeRead> _byUser = new();
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public Guid? LastIn { get; private set; }

    public void Set(Guid userId, SearchScopeRead read) => _byUser[userId] = read;

    public Task<SearchScopeRead> ReadScopesAsync(Guid userId, Guid? conversationId, int maxScopes, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        LastIn = conversationId;
        SearchScopeRead read = _byUser.TryGetValue(userId, out SearchScopeRead? found) ? found : new SearchScopeRead([], true, false);
        if (conversationId is { } id)
        {
            SearchScope[] one = read.Scopes.Where(s => s.ConversationId == id).ToArray();
            return Task.FromResult(one.Length == 0 ? new SearchScopeRead([], false, false) : new SearchScopeRead(one, true, false));
        }

        return Task.FromResult(read);
    }
}

/// <summary>An index the test controls: what it answers, how long it takes, and the queries it saw.</summary>
internal sealed class FakeSearchIndex : ISearchIndexProvider, ISearchIndexHandle
{
    private readonly ConcurrentQueue<SearchIndexQuery> _queries = new();

    /// <summary>False: the node is not ready (no index).</summary>
    public bool Ready { get; set; } = true;

    /// <summary>Delay before answering (a slow node).</summary>
    public TimeSpan Delay { get; set; }

    /// <summary>What the next queries get.</summary>
    public Func<SearchIndexQuery, SearchIndexPage> Answer { get; set; } =
        static _ => new SearchIndexPage(SearchIndexStatus.Ok, [], ReadOnlyMemory<byte>.Empty);

    /// <summary>Time spent before answering without looking at the token or yielding (a CPU-bound search).</summary>
    public TimeSpan Blocking { get; set; }

    public IReadOnlyCollection<SearchIndexQuery> Queries => _queries;

    public ISearchIndexHandle? Current => Ready ? this : null;

    public string Directory => "fake";

    public long DocumentCount => 0;

    public SearchFeedPosition? CommittedPosition => null;

    public ValueTask ApplyAsync(SearchIndexBatch batch, CancellationToken cancellationToken) => ValueTask.CompletedTask;

    public ValueTask CommitAsync(SearchFeedPosition position, CancellationToken cancellationToken) => ValueTask.CompletedTask;

    public async ValueTask<SearchIndexPage> SearchAsync(SearchIndexQuery query, CancellationToken cancellationToken)
    {
        _queries.Enqueue(query);
        if (Blocking > TimeSpan.Zero)
        {
            Thread.Sleep(Blocking);
        }

        if (Delay > TimeSpan.Zero)
        {
            await Task.Delay(Delay, cancellationToken);
        }

        return Answer(query);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary><c>cluster_nodes</c> in memory.</summary>
internal sealed class FakeClusterRegistry : IClusterNodeRegistry
{
    private readonly ConcurrentDictionary<string, ClusterNodeInfo> _rows = new(StringComparer.Ordinal);

    public Task UpsertHeartbeatAsync(string nodeId, string hostName, int grpcPort, string version, NodeRole roles, CancellationToken cancellationToken = default)
    {
        DateTime now = DateTime.UtcNow;
        _rows.AddOrUpdate(
            nodeId,
            _ => new ClusterNodeInfo(nodeId, hostName, grpcPort, version, roles, now, now),
            (_, old) => old with { HostName = hostName, GrpcPort = grpcPort, Roles = roles, LastSeenAt = now });
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ClusterNodeInfo>> ListAliveAsync(TimeSpan? maxAge = null, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ClusterNodeInfo>>(_rows.Values.OrderBy(static r => r.NodeId, StringComparer.Ordinal).ToArray());

    public Task<bool> RemoveAsync(string nodeId, CancellationToken cancellationToken = default) =>
        Task.FromResult(_rows.TryRemove(nodeId, out _));

    public bool Contains(string nodeId, out ClusterNodeInfo? row) => _rows.TryGetValue(nodeId, out row);
}

/// <summary><c>search_nodes</c> in memory: the ready flag of each node.</summary>
internal sealed class FakeSearchNodeStatusStore : ISearchNodeStatusStore
{
    private readonly ConcurrentDictionary<string, bool> _ready = new(StringComparer.Ordinal);

    public void SetReady(string nodeId, bool ready) => _ready[nodeId] = ready;

    public Task WriteAsync(SearchNodeStatus status, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<IReadOnlyList<SearchNodeStatus>> ReadAllAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<SearchNodeStatus>>(_ready
            .Select(static e => new SearchNodeStatus(e.Key, e.Value, 0, new SearchFeedPosition(null, 0), null, null, null, null, null, DateTime.UtcNow))
            .ToArray());
}
