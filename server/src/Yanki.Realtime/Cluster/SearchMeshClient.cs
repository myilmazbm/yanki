using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Security.Cryptography.X509Certificates;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Cluster.V1;
using Yanki.Core.Configuration;
using Yanki.Core.Diagnostics;
using Yanki.Core.Hosting;
using Yanki.Core.Ids;
using Yanki.Core.Search;

namespace Yanki.Realtime.Cluster;

/// <summary>
/// The api node's way to a search node (docs/protocol.md "Mesh (M3)"; T10): the caller hands in a query whose scopes it
/// read from SQL for this request, and gets a page, a refusal of the request, or "no ready search node answered".
/// Implemented by <see cref="SearchMeshClient"/>; tests replace it.
/// </summary>
public interface ISearchMeshClient
{
    /// <summary>
    /// Runs <paramref name="query"/> on a ready search node within <c>Yanki:Search:QueryTimeoutMs</c> from this call,
    /// failover included (the caller's authorization read comes before and is not part of it). Never returns later than
    /// that deadline, in process too, whether or not the index notices its token; throws
    /// <see cref="OperationCanceledException"/> only for <paramref name="cancellationToken"/>.
    /// </summary>
    Task<SearchCallResult> SearchAsync(SearchIndexQuery query, CancellationToken cancellationToken);
}

/// <summary>Outcome of <see cref="ISearchMeshClient.SearchAsync"/>.</summary>
public enum SearchCallStatus
{
    /// <summary>A page (possibly empty).</summary>
    Ok = 0,

    /// <summary>A search node refused the request: its cursor, or a field outside the bounds (HTTP 400).</summary>
    Invalid = 1,

    /// <summary>No ready search node, or none answered in time (HTTP 503).</summary>
    Unavailable = 2,
}

/// <summary>A search node's answer as the api node uses it.</summary>
/// <param name="Status">The outcome.</param>
/// <param name="Hits">The hits in result order (empty unless <see cref="SearchCallStatus.Ok"/>).</param>
/// <param name="NextCursor">The opaque continuation; empty on the last page.</param>
public sealed record SearchCallResult(SearchCallStatus Status, IReadOnlyList<SearchHitRecord> Hits, ReadOnlyMemory<byte> NextCursor)
{
    /// <summary>No ready search node answered.</summary>
    public static SearchCallResult Unavailable { get; } = new(SearchCallStatus.Unavailable, [], ReadOnlyMemory<byte>.Empty);

    /// <summary>The request was refused as invalid.</summary>
    public static SearchCallResult Invalid { get; } = new(SearchCallStatus.Invalid, [], ReadOnlyMemory<byte>.Empty);
}

/// <summary>
/// <see cref="ISearchMeshClient"/> over the mesh <c>SearchService</c> (T10, docs/protocol.md "Mesh (M3)"):
/// <list type="bullet">
/// <item>targets: this node in process when it has the <c>search</c> role (the same messages through
/// <see cref="SearchRequestHandler"/>), then the ready search nodes of <see cref="SearchNodeDirectory"/>, starting at a
/// rotating position so the load spreads; a node that failed in the last <see cref="SuspectPeriod"/> goes last;</item>
/// <item>failover: <c>UNAVAILABLE</c> (not ready, overloaded, unreachable), a timeout or any other failure moves to the
/// next target, at most one attempt per target; <c>INVALID_ARGUMENT</c> ends the request (the cursor or the request is
/// bad wherever it goes);</item>
/// <item>deadline: the whole request has <c>Yanki:Search:QueryTimeoutMs</c>; the first target (a suspect only when
/// every target is one) gets at least half of it, so a heavy legitimate query does not time out on every node in turn
/// as search nodes are added; each later attempt gets an equal share of what is left among the targets still to try,
/// so one slow node can never use up all the time of a healthy one, and the last target gets everything that
/// remains.</item>
/// </list>
/// Calls go over mutual TLS with this node's mesh certificate and the same allow-list as the mesh links. Singleton,
/// thread-safe.
/// </summary>
internal sealed class SearchMeshClient : ISearchMeshClient, IDisposable
{
    /// <summary>How long a node that failed an attempt is tried last.</summary>
    public static readonly TimeSpan SuspectPeriod = TimeSpan.FromSeconds(5);

    private const string LocalTarget = "local";

    private readonly SearchNodeDirectory _directory;
    private readonly SearchRequestHandler _handler;
    private readonly SearchOptions _options;
    private readonly ClusterOptions _cluster;
    private readonly INodeInfo _node;
    private readonly TimeProvider _time;
    private readonly UuidV7 _ids;
    private readonly IServiceProvider _services;
    private readonly ILogger<SearchMeshClient> _logger;
    private readonly Counter<long> _failovers;
    private readonly ConcurrentDictionary<string, Channel> _channels = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _suspects = new(StringComparer.Ordinal);
    private int _rotation;
    private int _noCertificateLogged;

    public SearchMeshClient(
        SearchNodeDirectory directory,
        SearchRequestHandler handler,
        IOptions<SearchOptions> options,
        IOptions<ClusterOptions> cluster,
        INodeInfo node,
        TimeProvider time,
        UuidV7 ids,
        IMeterFactory meters,
        IServiceProvider services,
        ILogger<SearchMeshClient> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(cluster);
        ArgumentNullException.ThrowIfNull(meters);
        _directory = directory;
        _handler = handler;
        _options = options.Value;
        _cluster = cluster.Value;
        _node = node;
        _time = time;
        _ids = ids;
        _services = services;
        _logger = logger;
        _failovers = meters.Create(YankiInstruments.Meters.Search).CreateCounter<long>(
            YankiInstruments.Search.Failovers, "{attempt}", "Search attempts that went on to another search node.");
    }

    /// <inheritdoc />
    public async Task<SearchCallResult> SearchAsync(SearchIndexQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);

        long started = _time.GetTimestamp();
        TimeSpan budget = TimeSpan.FromMilliseconds(_options.QueryTimeoutMs);
        string requestId = _ids.Next().ToString("D");
        SearchRequest request = SearchWire.ToRequest(query, Guid.Parse(requestId));

        List<SearchNodeTarget?> targets = await OrderTargetsAsync(budget, cancellationToken);
        int attempts = 0;
        for (int i = 0; i < targets.Count; i++)
        {
            TimeSpan left = budget - _time.GetElapsedTime(started);
            if (left <= TimeSpan.Zero)
            {
                break;
            }

            SearchNodeTarget? target = targets[i];
            string name = target?.NodeId ?? LocalTarget;
            TimeSpan share = Share(left, i, targets.Count);
            attempts++;

            using var attempt = new CancellationTokenSource(share, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, attempt.Token);
            string reason;
            try
            {
                SearchHandlerResult result = target is null
                    ? await LocalAsync(request, share, attempt, linked.Token, cancellationToken)
                    : await CallAsync(target, request, share, linked.Token);

                if (result.Status == StatusCode.OK && SearchWire.TryReadResponse(result.Response!, out IReadOnlyList<SearchHitRecord> hits))
                {
                    _suspects.TryRemove(name, out _);
                    return new SearchCallResult(SearchCallStatus.Ok, hits, result.Response!.NextCursor.Memory);
                }

                if (result.Status == StatusCode.InvalidArgument)
                {
                    SearchQueryLog.RemoteRefused(_logger, name, result.Status, requestId);
                    return SearchCallResult.Invalid;
                }

                reason = result.Status switch
                {
                    StatusCode.OK => "failed", // a response that does not parse
                    StatusCode.Unavailable => "unavailable",
                    StatusCode.DeadlineExceeded => "timeout",
                    _ => "failed",
                };
                SearchQueryLog.AttemptFailed(_logger, requestId, name, reason, exception: null);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                reason = "timeout";
                SearchQueryLog.AttemptFailed(_logger, requestId, name, reason, ex);
            }
            catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled && cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(null, ex, cancellationToken);
            }
            catch (RpcException ex) when (ex.StatusCode is StatusCode.Cancelled or StatusCode.DeadlineExceeded)
            {
                // The attempt's share ran out (the token and the gRPC deadline are the same length; either fires first).
                reason = "timeout";
                SearchQueryLog.AttemptFailed(_logger, requestId, name, reason, ex);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                reason = "failed";
                SearchQueryLog.AttemptFailed(_logger, requestId, name, reason, ex);
            }

            _suspects[name] = _time.GetTimestamp();
            _failovers.Add(1, new KeyValuePair<string, object?>(YankiInstruments.Tags.Reason, reason));
        }

        SearchQueryLog.NoNodeAnswered(_logger, requestId, attempts, targets.Count);
        return SearchCallResult.Unavailable;
    }

    public void Dispose()
    {
        foreach (Channel channel in _channels.Values)
        {
            channel.Dispose();
        }

        _channels.Clear();
    }

    /// <summary>The time attempt <paramref name="index"/> of <paramref name="count"/> gets out of <paramref name="left"/> (see the class remarks).</summary>
    internal static TimeSpan Share(TimeSpan left, int index, int count) =>
        index == 0 ? left / Math.Min(count, 2) : left / (count - index);

    /// <summary>The targets of one request: in process first, then the remote ready nodes rotated, suspects last. Null = in process.</summary>
    private async Task<List<SearchNodeTarget?>> OrderTargetsAsync(TimeSpan budget, CancellationToken cancellationToken)
    {
        var ordered = new List<SearchNodeTarget?>();
        bool local = _node.HasRole(NodeRole.Search) && _services.GetService<ISearchIndexProvider>()?.Current is not null;
        if (local && !IsSuspect(LocalTarget))
        {
            ordered.Add(null);
        }

        IReadOnlyList<SearchNodeTarget> remote;
        using (var discovery = new CancellationTokenSource(budget, _time))
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, discovery.Token))
        {
            try
            {
                remote = await _directory.GetAsync(linked.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                remote = [];
            }
        }

        RetireChannels(remote);
        var suspects = new List<SearchNodeTarget>();
        if (remote.Count > 0)
        {
            int start = (int)((uint)Interlocked.Increment(ref _rotation) % (uint)remote.Count);
            for (int i = 0; i < remote.Count; i++)
            {
                SearchNodeTarget target = remote[(start + i) % remote.Count];
                if (IsSuspect(target.NodeId))
                {
                    suspects.Add(target);
                }
                else
                {
                    ordered.Add(target);
                }
            }
        }

        if (local && IsSuspect(LocalTarget))
        {
            ordered.Add(null);
        }

        ordered.AddRange(suspects);
        return ordered;
    }

    private bool IsSuspect(string name)
    {
        if (!_suspects.TryGetValue(name, out long since))
        {
            return false;
        }

        if (_time.GetElapsedTime(since) < SuspectPeriod)
        {
            return true;
        }

        _suspects.TryRemove(new KeyValuePair<string, long>(name, since));
        return false;
    }

    /// <summary>
    /// The in-process attempt, bounded like a remote one (whose gRPC deadline lets the call go): the handler runs on the
    /// thread pool, so an index that works before its first await cannot hold this call, and the attempt ends at its
    /// share whether or not the index notices <paramref name="token"/>. On the timeout the attempt's token is cancelled
    /// at once, so the abandoned search stops wherever it does look.
    /// </summary>
    private async Task<SearchHandlerResult> LocalAsync(
        SearchRequest request,
        TimeSpan share,
        CancellationTokenSource attempt,
        CancellationToken token,
        CancellationToken cancellationToken)
    {
        Task<SearchHandlerResult> running = Task.Run(() => _handler.HandleAsync(request, token), token);
        try
        {
            return await running.WaitAsync(share, _time, cancellationToken);
        }
        catch (TimeoutException)
        {
            await attempt.CancelAsync();
            return SearchHandlerResult.Fail(StatusCode.DeadlineExceeded, string.Empty);
        }
    }

    private async Task<SearchHandlerResult> CallAsync(SearchNodeTarget target, SearchRequest request, TimeSpan share, CancellationToken cancellationToken)
    {
        if (GetChannel(target) is not { } channel)
        {
            return SearchHandlerResult.Fail(StatusCode.Unavailable, "No mesh certificate.");
        }

        var client = new SearchService.SearchServiceClient(channel.GrpcChannel);
        DateTime deadline = _time.GetUtcNow().UtcDateTime + share;
        try
        {
            SearchResponse response = await client.SearchAsync(request, new CallOptions(deadline: deadline, cancellationToken: cancellationToken));
            return SearchHandlerResult.Success(response);
        }
        catch (RpcException ex) when (!cancellationToken.IsCancellationRequested)
        {
            return SearchHandlerResult.Fail(ex.StatusCode, string.Empty);
        }
    }

    private Channel? GetChannel(SearchNodeTarget target)
    {
        if (_channels.TryGetValue(target.NodeId, out Channel? existing) && existing.Target == target)
        {
            return existing;
        }

        if (_services.GetService<IMeshCertificateProvider>()?.GetCertificate() is not { } certificate)
        {
            if (Interlocked.Exchange(ref _noCertificateLogged, 1) == 0)
            {
                SearchQueryLog.NoCertificate(_logger);
            }

            return null;
        }

        Channel created = Create(target, certificate);
        Channel? replaced = null;
        Channel result = _channels.AddOrUpdate(
            target.NodeId,
            created,
            (_, old) =>
            {
                if (old.Target == target)
                {
                    return old;
                }

                replaced = old;
                return created;
            });
        if (!ReferenceEquals(result, created))
        {
            created.Dispose();
        }

        replaced?.Dispose();
        return result;
    }

    private Channel Create(SearchNodeTarget target, X509Certificate2 certificate)
    {
        MeshPeerCertificatePolicy policy = _services.GetRequiredService<MeshPeerCertificatePolicy>();
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(Math.Min(_cluster.ConnectTimeoutMs, _options.QueryTimeoutMs)),
            EnableMultipleHttp2Connections = true,
            SslOptions = policy.CreateClientOptions(certificate, _logger),
        };
        var channel = GrpcChannel.ForAddress(new UriBuilder(Uri.UriSchemeHttps, target.HostName, target.Port).Uri, new GrpcChannelOptions
        {
            HttpHandler = handler,
            DisposeHttpClient = true,
            MaxReceiveMessageSize = SearchWire.MaxMessageBytes,
            MaxSendMessageSize = SearchWire.MaxMessageBytes,
        });
        return new Channel(target, channel);
    }

    /// <summary>Closes the channels of nodes no longer listed (a call still running on one fails over).</summary>
    private void RetireChannels(IReadOnlyList<SearchNodeTarget> listed)
    {
        if (_channels.IsEmpty)
        {
            return;
        }

        var keep = new HashSet<string>(listed.Select(static t => t.NodeId), StringComparer.Ordinal);
        foreach (KeyValuePair<string, Channel> entry in _channels)
        {
            if (!keep.Contains(entry.Key) && _channels.TryRemove(entry))
            {
                entry.Value.Dispose();
            }
        }
    }

    private sealed record Channel(SearchNodeTarget Target, GrpcChannel GrpcChannel) : IDisposable
    {
        public void Dispose() => GrpcChannel.Dispose();
    }
}
