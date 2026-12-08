using System.Net.WebSockets;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Yanki.Core.Hosting;
using Yanki.Core.Sessions;

namespace Yanki.Testing.Realtime;

/// <summary>Stand-in for the host's node identity.</summary>
internal sealed class TestNodeInfo : INodeInfo
{
    public const string TestNodeId = "test-node-01";

    public const string TestVersion = "0.1.0-test";

    public string NodeId => TestNodeId;

    public NodeRole Roles => NodeRole.Api;

    public string Version => TestVersion;

    public string HostName => "test-host";

    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UnixEpoch;
}

/// <summary>Drain coordinator a test can trigger on demand.</summary>
internal sealed class TestDrainCoordinator : IDrainCoordinator, IDisposable
{
    private readonly CancellationTokenSource _cts = new();

    public bool IsDraining { get; private set; }

    public CancellationToken DrainToken => _cts.Token;

    public Task BeginDrainAsync(TimeSpan grace, CancellationToken cancellationToken = default)
    {
        IsDraining = true;
        return _cts.CancelAsync();
    }

    public void Dispose() => _cts.Dispose();
}

/// <summary>An authenticator that rejects every token; used to test the UNAUTHENTICATED path.</summary>
internal sealed class RejectingSessionAuthenticator : ISessionAuthenticator
{
    public ValueTask<SessionPrincipal?> AuthenticateAsync(SessionCredential credential, CancellationToken cancellationToken) =>
        ValueTask.FromResult<SessionPrincipal?>(null);
}

/// <summary>
/// Captures the <see cref="WebSocketAcceptContext"/> the realtime handler passes to the server, so
/// tests can assert that the protocol keep-alive knobs really are applied.
/// </summary>
internal sealed class WebSocketAcceptCapture
{
    public WebSocketAcceptContext? LastAcceptContext { get; private set; }

    /// <summary>
    /// The valve the server sockets accepted after <see cref="UseSendValve"/> send through: while it is closed, a server
    /// send waits, so a connection's writer loop stops draining its outbound queue (the client's in-memory transport never
    /// pushes back, so without it the writer drains as fast as frames come).
    /// </summary>
    public SendValve Sends { get; } = new();

    /// <summary>Whether sockets accepted from now on send through <see cref="Sends"/> (off by default).</summary>
    public bool UseSendValve { get; set; }

    public void Wrap(HttpContext context)
    {
        if (context.Features.Get<IHttpWebSocketFeature>() is { } inner)
        {
            context.Features.Set<IHttpWebSocketFeature>(new CapturingFeature(inner, this));
        }
    }

    private sealed class CapturingFeature(IHttpWebSocketFeature inner, WebSocketAcceptCapture owner) : IHttpWebSocketFeature
    {
        public bool IsWebSocketRequest => inner.IsWebSocketRequest;

        public async Task<WebSocket> AcceptAsync(WebSocketAcceptContext context)
        {
            owner.LastAcceptContext = context;
            WebSocket socket = await inner.AcceptAsync(context);
            return owner.UseSendValve ? new ValvedWebSocket(socket, owner.Sends) : socket;
        }
    }
}

/// <summary>Open by default; <see cref="Close"/> holds every server send until <see cref="Open"/>.</summary>
internal sealed class SendValve
{
    private readonly Lock _gate = new();
    private TaskCompletionSource _open = CreateOpen();
    private TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Holds sends from now on (a send already past the valve finishes).</summary>
    public void Close()
    {
        lock (_gate)
        {
            if (_open.Task.IsCompleted)
            {
                _open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    /// <summary>Completes once a send waits at the closed valve.</summary>
    public Task WaitUntilHoldingAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return _held.Task.WaitAsync(cancellationToken);
        }
    }

    /// <summary>Lets every held and later send through.</summary>
    public void Open()
    {
        lock (_gate)
        {
            _open.TrySetResult();
        }
    }

    public Task PassAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_open.Task.IsCompleted)
            {
                return Task.CompletedTask;
            }

            _held.TrySetResult();
            return _open.Task.WaitAsync(cancellationToken);
        }
    }

    private static TaskCompletionSource CreateOpen()
    {
        var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        open.SetResult();
        return open;
    }
}

/// <summary>The server's socket with its sends passing a <see cref="SendValve"/>; everything else is the inner socket's.</summary>
internal sealed class ValvedWebSocket(WebSocket inner, SendValve valve) : WebSocket
{
    public override WebSocketCloseStatus? CloseStatus => inner.CloseStatus;

    public override string? CloseStatusDescription => inner.CloseStatusDescription;

    public override WebSocketState State => inner.State;

    public override string? SubProtocol => inner.SubProtocol;

    public override void Abort() => inner.Abort();

    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
        inner.CloseAsync(closeStatus, statusDescription, cancellationToken);

    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
        inner.CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

    public override void Dispose() => inner.Dispose();

    public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
        inner.ReceiveAsync(buffer, cancellationToken);

    public override ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
        inner.ReceiveAsync(buffer, cancellationToken);

    public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
    {
        await valve.PassAsync(cancellationToken);
        await inner.SendAsync(buffer, messageType, endOfMessage, cancellationToken);
    }

    public override async ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
    {
        await valve.PassAsync(cancellationToken);
        await inner.SendAsync(buffer, messageType, endOfMessage, cancellationToken);
    }

    public override async ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, WebSocketMessageFlags messageFlags, CancellationToken cancellationToken)
    {
        await valve.PassAsync(cancellationToken);
        await inner.SendAsync(buffer, messageType, messageFlags, cancellationToken);
    }
}
