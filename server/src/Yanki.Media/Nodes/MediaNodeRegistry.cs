using System.Collections.Frozen;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Calls;
using Yanki.Core.Configuration;
using Yanki.Core.Media;
using Yanki.Media.LiveKit;

namespace Yanki.Media.Nodes;

/// <summary>
/// T6: the configured media nodes (<c>Yanki:Media:Nodes</c>, read once) and their health as this process last saw it.
/// The probe (<see cref="MediaNodeProber"/>, api nodes) writes it; a room service call that finds a node away reports it
/// here too, which wakes the probe at once. A node is healthy after one successful probe and unhealthy after
/// <see cref="FailuresToUnhealthy"/> failures in a row (a single slow answer does not move calls); before its first probe
/// it is not healthy. Thread-safe; reads are snapshots without I/O.
/// </summary>
public sealed class MediaNodeRegistry
{
    /// <summary>Failed probes in a row that make a healthy node unhealthy.</summary>
    public const int FailuresToUnhealthy = 2;

    private readonly FrozenDictionary<string, NodeState> _nodes;
    private readonly TimeProvider _time;
    private readonly ILogger<MediaNodeRegistry> _logger;
    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Reads the nodes from <paramref name="options"/>.</summary>
    public MediaNodeRegistry(IOptions<MediaOptions> options, TimeProvider time, ILogger<MediaNodeRegistry> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _time = time;
        _logger = logger;

        var nodes = new Dictionary<string, NodeState>(StringComparer.Ordinal);
        foreach (MediaNodeOptions? node in options.Value.Nodes ?? [])
        {
            if (node is not null && CallContract.IsMediaNodeName(node.Name) &&
                Uri.TryCreate(node.Url, UriKind.Absolute, out Uri? url) && !nodes.ContainsKey(node.Name))
            {
                nodes.Add(node.Name, new NodeState(node.Name, url));
            }
        }

        _nodes = nodes.ToFrozenDictionary(StringComparer.Ordinal);
        Names = [.. _nodes.Keys.Order(StringComparer.Ordinal)];
    }

    /// <summary>The configured nodes' names, in ordinal order.</summary>
    public IReadOnlyList<string> Names { get; }

    /// <summary>Whether any media node is configured.</summary>
    public bool AnyConfigured => _nodes.Count > 0;

    /// <summary>The address of <paramref name="nodeName"/>, or null when it is not configured.</summary>
    public Uri? AddressOf(string nodeName) =>
        nodeName is not null && _nodes.TryGetValue(nodeName, out NodeState? node) ? node.Address : null;

    /// <summary>Whether <paramref name="nodeName"/> is configured.</summary>
    public bool IsConfigured(string? nodeName) => nodeName is not null && _nodes.ContainsKey(nodeName);

    /// <summary>Whether <paramref name="nodeName"/> is configured and healthy now.</summary>
    public bool IsHealthy(string nodeName) =>
        nodeName is not null && _nodes.TryGetValue(nodeName, out NodeState? node) && node.Healthy;

    /// <summary>The last health of every configured node (<see cref="IMediaRooms.Health"/>).</summary>
    public IReadOnlyList<MediaNodeHealth> Snapshot()
    {
        var list = new MediaNodeHealth[Names.Count];
        for (int i = 0; i < list.Length; i++)
        {
            NodeState node = _nodes[Names[i]];
            lock (node)
            {
                list[i] = new MediaNodeHealth(node.Name, node.Healthy, node.CheckedAt);
            }
        }

        return list;
    }

    /// <summary>The healthy nodes' names, in ordinal order.</summary>
    public IReadOnlyList<string> HealthyNames()
    {
        var healthy = new List<string>(Names.Count);
        foreach (string name in Names)
        {
            if (_nodes[name].Healthy)
            {
                healthy.Add(name);
            }
        }

        return healthy;
    }

    /// <summary>The reason of the last failed probe of <paramref name="nodeName"/>, or null.</summary>
    public MediaNodeFailure? LastFailure(string nodeName) =>
        _nodes.TryGetValue(nodeName, out NodeState? node) ? node.LastFailure : null;

    /// <summary>Records a probe's result (the prober).</summary>
    public void RecordProbe(string nodeName, MediaNodeFailure? failure)
    {
        if (!_nodes.TryGetValue(nodeName, out NodeState? node))
        {
            return;
        }

        bool changed;
        bool healthy;
        lock (node)
        {
            node.CheckedAt = _time.GetUtcNow();
            bool wasHealthy = node.Healthy;
            if (failure is null)
            {
                node.ConsecutiveFailures = 0;
                node.LastFailure = null;
                node.Healthy = true;
            }
            else
            {
                node.ConsecutiveFailures++;
                node.LastFailure = failure;

                // A node never seen healthy is unhealthy at its first failure; a healthy one after FailuresToUnhealthy.
                if (!node.EverProbed || node.ConsecutiveFailures >= FailuresToUnhealthy)
                {
                    node.Healthy = false;
                }
            }

            changed = node.EverProbed ? wasHealthy != node.Healthy : true;
            node.EverProbed = true;
            healthy = node.Healthy;
        }

        if (changed)
        {
            if (healthy)
            {
                LiveKitLog.NodeHealthy(_logger, nodeName);
            }
            else if (_logger.IsEnabled(LogLevel.Warning))
            {
                string reason = LiveKitMetrics.Name(failure ?? MediaNodeFailure.Unreachable);
                LiveKitLog.NodeUnhealthy(_logger, nodeName, reason);
            }
        }
    }

    /// <summary>
    /// A room service call found <paramref name="nodeName"/> away (no connection, a timeout, a 5xx, our key refused):
    /// the probe runs at once instead of at its next period, so a dead node is known within one probe's timeout.
    /// </summary>
    public void ReportFailure(string nodeName)
    {
        if (_nodes.ContainsKey(nodeName))
        {
            Volatile.Read(ref _wake).TrySetResult();
        }
    }

    /// <summary>Waits for <paramref name="period"/> or an earlier <see cref="ReportFailure"/> (the prober).</summary>
    internal async Task WaitAsync(TimeSpan period, CancellationToken cancellationToken)
    {
        TaskCompletionSource wake = Volatile.Read(ref _wake);
        using var delay = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task timer = Task.Delay(period, _time, delay.Token);
        await Task.WhenAny(wake.Task, timer).ConfigureAwait(false);
        await delay.CancelAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (wake.Task.IsCompleted)
        {
            Interlocked.CompareExchange(ref _wake, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), wake);
        }
    }

    private sealed class NodeState(string name, Uri address)
    {
        public string Name { get; } = name;

        public Uri Address { get; } = address;

        public volatile bool Healthy;

        public bool EverProbed;

        public int ConsecutiveFailures;

        public DateTimeOffset? CheckedAt;

        public MediaNodeFailure? LastFailure;
    }
}

/// <summary>Why a media node was found away (a closed set: log lines, the metric's tag and <c>doctor</c>).</summary>
public enum MediaNodeFailure
{
    /// <summary>No connection, or no answer in time.</summary>
    Unreachable,

    /// <summary>The node answered our key with 401 or 403.</summary>
    KeyRefused,

    /// <summary>No key is set for the node, or it cannot be read on this machine.</summary>
    KeyMissing,

    /// <summary>The node answered with a server error.</summary>
    ServerError,

    /// <summary>
    /// The address answered, but not as LiveKit's room service (a 404 without Twirp's <c>not_found</c>, or a success
    /// without a JSON object): a wrong port or path, or another server at the node's address.
    /// </summary>
    NotLiveKit,
}
