using System.Collections.Concurrent;

namespace Yanki.WsLoad;

/// <summary>What every virtual client of a run shares.</summary>
internal sealed class RunContext(LoadOptions options, RunMetrics metrics, IReadOnlyList<ChatHttp> http, HttpMessageInvoker wsInvoker)
{
    private Guid _fanoutConversation;

    public LoadOptions Options { get; } = options;

    public RunMetrics Metrics { get; } = metrics;

    /// <summary>
    /// The HTTP API a client on endpoint <paramref name="endpoint"/> calls: the origin of that endpoint (no load
    /// balancer; docs/load-tools.md), or the one <c>--http</c> base for every client.
    /// </summary>
    public ChatHttp HttpFor(int endpoint) => http.Count == 1 ? http[0] : http[Math.Clamp(endpoint, 0, http.Count - 1)];

    public HttpMessageInvoker WsInvoker { get; } = wsInvoker;

    /// <summary>Clients that are members of the fan-out channel (found from their <c>/sync</c>).</summary>
    public ConcurrentQueue<VirtualClient> FanoutMembers { get; } = new();

    /// <summary>The clients that send to the fan-out channel, once the traffic started.</summary>
    public IReadOnlyList<VirtualClient> FanoutSenders { get; set; } = [];

    public Guid FanoutConversation => _fanoutConversation;

    /// <summary>The newest acked fan-out messages (rev scenario targets).</summary>
    public HotMessages Hot { get; } = new();

    /// <summary>Reactions this process's clients hold (rev scenario).</summary>
    public ReactionState Reactions { get; } = new();

    /// <summary>M5: the call load of the run (null without <c>--call-rate</c>).</summary>
    public CallTraffic? Calls { get; set; }

    /// <summary>The traffic has stopped; uncontrolled closes are no longer reconnected.</summary>
    public CancellationTokenSource Stopping { get; } = new();

    public void FoundFanout(Guid conversation, VirtualClient member)
    {
        _fanoutConversation = conversation;
        FanoutMembers.Enqueue(member);
    }
}
