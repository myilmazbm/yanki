using System.Collections.Concurrent;

namespace Yanki.WsLoad;

/// <summary>What every virtual client of a run shares.</summary>
internal sealed class RunContext(LoadOptions options, RunMetrics metrics, ChatHttp http, HttpMessageInvoker wsInvoker)
{
    private Guid _fanoutConversation;

    public LoadOptions Options { get; } = options;

    public RunMetrics Metrics { get; } = metrics;

    public ChatHttp Http { get; } = http;

    public HttpMessageInvoker WsInvoker { get; } = wsInvoker;

    /// <summary>Clients that are members of the fan-out channel (found from their <c>/sync</c>).</summary>
    public ConcurrentQueue<VirtualClient> FanoutMembers { get; } = new();

    public Guid FanoutConversation => _fanoutConversation;

    /// <summary>The traffic has stopped; uncontrolled closes are no longer reconnected.</summary>
    public CancellationTokenSource Stopping { get; } = new();

    public void FoundFanout(Guid conversation, VirtualClient member)
    {
        _fanoutConversation = conversation;
        FanoutMembers.Enqueue(member);
    }
}
