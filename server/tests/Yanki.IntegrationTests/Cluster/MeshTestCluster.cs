using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit.Abstractions;
using Yanki.Cluster.V1;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Hosting;
using Yanki.Core.Ids;
using Yanki.Realtime.Cluster;
using Yanki.Realtime.Configuration;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Diagnostics;
using Yanki.Realtime.Hub.Delivery;

namespace Yanki.IntegrationTests.Cluster;

/// <summary>
/// Two or three mesh nodes in one test process: each a real Kestrel listener on loopback with mutual TLS (self-signed
/// certificates pinned by thumbprint), the real <see cref="MeshNode"/> and hosted service, and the real
/// <c>cluster_nodes</c> registry in the class's LocalDB database. What the nodes "commit" goes to a shared
/// <see cref="TruthLog"/> (the stand-in for <c>messages</c>); each node's <see cref="MeshTestReceiver"/> plays the
/// local clients: it records what arrives live and, on a link event with a window, reads the truth log like
/// <c>IDeliveryReader.ReadRecentAsync</c> would (at the earliest possible moment, which is the strict case).
/// </summary>
internal sealed class MeshTestCluster : IAsyncDisposable
{
    public const int MarginMs = 1_000;
    public const int MaxSkewMs = 200;
    public const int HeartbeatMs = 250;
    public const int UnreachableIntervalMs = 500;
    public const int AliveWindowMs = 3_000;

    private readonly List<MeshTestNode> _nodes = [];
    private readonly Dictionary<string, X509Certificate2> _certificates = new(StringComparer.Ordinal);

    public MeshTestCluster(IClusterNodeRegistry registry, ITestOutputHelper? output, params string[] nodeNames)
    {
        Registry = registry;
        Output = output;

        // Random node ids per test: rows of earlier tests in the same database are never mistaken for these nodes.
        string prefix = Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant();
        foreach (string name in nodeNames)
        {
            string nodeId = $"{name}-{prefix}";
            NodeIds[name] = nodeId;
            _certificates[nodeId] = CreateCertificate(nodeId);
        }
    }

    public IClusterNodeRegistry Registry { get; }

    public ITestOutputHelper? Output { get; }

    public TruthLog Truth { get; } = new();

    /// <summary>Test name to node id (sorted names dial: "a" dials "b").</summary>
    public Dictionary<string, string> NodeIds { get; } = new(StringComparer.Ordinal);

    public IReadOnlyCollection<string> Thumbprints => _certificates.Values.Select(static c => c.Thumbprint).ToArray();

    public X509Certificate2 CertificateOf(string nodeId) => _certificates[nodeId];

    public async Task<MeshTestNode> StartAsync(
        string name,
        int? port = null,
        Action<Dictionary<string, string?>>? configure = null,
        ClientCertificateMode clientCertificateMode = ClientCertificateMode.RequireCertificate,
        IEnumerable<Guid>? onlineUsers = null,
        TimeSpan? drain = null)
    {
        string nodeId = NodeIds[name];
        var node = await MeshTestNode.StartAsync(this, name, nodeId, port ?? FreePort(), configure, clientCertificateMode, onlineUsers, drain);
        _nodes.Add(node);
        return node;
    }

    public async ValueTask DisposeAsync()
    {
        var failures = new List<Exception>();
        foreach (MeshTestNode node in _nodes)
        {
            try
            {
                await node.DisposeAsync();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                failures.Add(ex);
            }
        }

        foreach (X509Certificate2 certificate in _certificates.Values)
        {
            certificate.Dispose();
        }

        if (failures.Count > 0)
        {
            throw new AggregateException(failures);
        }
    }

    public static X509Certificate2 CreateCertificate(string commonName)
    {
        using RSA rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN={commonName}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1"), new Oid("1.3.6.1.5.5.7.3.2")], critical: false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());

        DateTimeOffset now = DateTimeOffset.UtcNow;
        using X509Certificate2 created = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));

        // Schannel needs a key that is not ephemeral: round-trip through PKCS#12.
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), password: null);
    }

    public static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>Polls <paramref name="condition"/> until it holds or <paramref name="timeout"/> passes.</summary>
    public static async Task<bool> EventuallyAsync(Func<bool> condition, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(20);
        }

        return condition();
    }
}

/// <summary>One in-process mesh node.</summary>
internal sealed class MeshTestNode : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly IDisposable _subscription;
    private bool _stopped;
    private long _seq;

    private MeshTestNode(WebApplication app, MeshNode mesh, MeshTestReceiver receiver, IDisposable subscription, string name, string nodeId, int port, Guid conversationId)
    {
        _app = app;
        Mesh = mesh;
        Receiver = receiver;
        _subscription = subscription;
        Name = name;
        NodeId = nodeId;
        Port = port;
        ConversationId = conversationId;
    }

    public MeshNode Mesh { get; }

    public MeshTestReceiver Receiver { get; }

    public MeshFaults Faults => Mesh.Faults!;

    public string Name { get; }

    public string NodeId { get; }

    public int Port { get; }

    public string Incarnation => Mesh.Incarnation;

    /// <summary>The conversation this node writes to (so (conversation, seq) is unique cluster-wide).</summary>
    public Guid ConversationId { get; }

    public DateTimeOffset StartedAt { get; private set; }

    public static async Task<MeshTestNode> StartAsync(
        MeshTestCluster cluster,
        string name,
        string nodeId,
        int port,
        Action<Dictionary<string, string?>>? configure,
        ClientCertificateMode clientCertificateMode,
        IEnumerable<Guid>? onlineUsers,
        TimeSpan? drain)
    {
        const string S = ClusterOptions.SectionName;
        var settings = new Dictionary<string, string?>
        {
            [$"{S}:Enabled"] = "true",
            [$"{S}:ClusterId"] = "mesh-tests",
            [$"{S}:MeshPort"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [$"{S}:Certificate:Source"] = "Store",
            [$"{S}:HeartbeatIntervalMs"] = MeshTestCluster.HeartbeatMs.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [$"{S}:LinkTimeoutMs"] = "1500",
            [$"{S}:NodeHeartbeatIntervalMs"] = "1000",
            [$"{S}:NodeAliveWindowMs"] = MeshTestCluster.AliveWindowMs.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [$"{S}:CatchUpMarginMs"] = MeshTestCluster.MarginMs.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [$"{S}:MaxClockSkewMs"] = MeshTestCluster.MaxSkewMs.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [$"{S}:UnreachableCatchUpIntervalMs"] = MeshTestCluster.UnreachableIntervalMs.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [$"{S}:ConnectTimeoutMs"] = "3000",
            [$"{S}:ReconnectDelayMaxMs"] = "500",
        };
        int i = 0;
        foreach (string thumbprint in cluster.Thumbprints)
        {
            settings[$"{S}:AllowedPeerThumbprints:{i++}"] = thumbprint;
        }

        configure?.Invoke(settings);

        X509Certificate2 certificate = cluster.CertificateOf(nodeId);
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Logging.ClearProviders();
        if (cluster.Output is { } output)
        {
            builder.Logging.AddProvider(new TestOutputLoggerProvider(output, name));
            builder.Logging.SetMinimumLevel(LogLevel.Warning);
            builder.Logging.AddFilter("Yanki", LogLevel.Debug);
        }

        builder.Configuration.AddInMemoryCollection(settings);
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, port, listen =>
        {
            listen.Protocols = HttpProtocols.Http2;
            listen.UseHttps(new HttpsConnectionAdapterOptions
            {
                ServerCertificate = certificate,
                ClientCertificateMode = clientCertificateMode,

                // The mesh applies the allow-list itself, before it reads a frame (what is tested here).
                ClientCertificateValidation = static (_, _, _) => true,
            });
        }));

        var nodeInfo = new MeshTestNodeInfo(nodeId);
        builder.Services.AddSingleton<INodeInfo>(nodeInfo);
        builder.Services.AddSingleton(cluster.Registry);
        builder.Services.AddSingleton<IMeshCertificateProvider>(new FixedCertificateProvider(certificate));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddMetrics();
        builder.Services.AddYankiClusterOptions(builder.Configuration);
        builder.Services.AddRealtimeCluster(builder.Configuration);
        if (drain is { } grace)
        {
            // As the host does it: the coordinator, and the drain in StoppingAsync registered after the modules.
            builder.Services.AddSingleton<IDrainCoordinator>(sp => new DrainCoordinator(TimeProvider.System, sp.GetRequiredService<ILogger<DrainCoordinator>>()));
            builder.Services.AddHostedService(sp => new TestDrainService(sp.GetRequiredService<IDrainCoordinator>(), grace));
        }

        WebApplication app = builder.Build();
        app.MapYankiMesh();

        var mesh = (MeshNode)app.Services.GetRequiredService<IClusterBus>();
        mesh.Faults = new MeshFaults();
        // M5 (P22): the node's real presence directory, publishing through this mesh, so that tests can ask a node
        // whether a session connected to another node is connected.
        var directory = new PresenceDirectory(
            mesh,
            new DeliveryMetrics(app.Services.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>()),
            Microsoft.Extensions.Options.Options.Create(new RealtimeOptions()));
        var receiver = new MeshTestReceiver(cluster.Truth, nodeId, onlineUsers ?? [], directory);
        IDisposable subscription = mesh.Subscribe(receiver);
        var node = new MeshTestNode(app, mesh, receiver, subscription, name, nodeId, port, Guid.NewGuid());
        await app.StartAsync();
        node.StartedAt = nodeInfo.StartedAt;
        return node;
    }

    /// <summary>"Commits" the next message of this node's conversation, then publishes its event (commit before publish).</summary>
    public TruthMessage Send()
    {
        ClusterEvent clusterEvent = NewEvent();
        Mesh.Publish(clusterEvent);
        return Receiver.Truth.Last(NodeId);
    }

    /// <summary>"Commits" the next message and returns its event, unpublished.</summary>
    public ClusterEvent NewEvent()
    {
        Guid messageId = UuidV7.Shared.Next();
        long seq = Interlocked.Increment(ref _seq);
        Receiver.Truth.Add(new TruthMessage(messageId, ConversationId, seq, NodeId));
        return new ClusterEvent(
            EventKind.MessageAppended,
            UuidV7.Shared.Next(),
            ConversationId,
            seq,
            Rev: 0,
            MembersRev: 1,
            UserIds: [],
            SenderUserId: null,
            EncodedFrame.FromUtf8(Payload, "messageAppended", ephemeral: false));
    }

    /// <summary>Sends every <paramref name="intervalMs"/> until cancelled.</summary>
    public async Task SendLoopAsync(int intervalMs, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                Send();
                await Task.Delay(intervalMs, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Done.
        }
    }

    /// <summary>The process dies: links reset, no NodeBye, the row stays until it ages out.</summary>
    public async Task KillAsync()
    {
        Mesh.Kill();
        await StopCoreAsync();
    }

    /// <summary>A controlled leave: NodeBye on every link, then the row is removed.</summary>
    public Task StopAsync() => StopCoreAsync();

    /// <summary>
    /// A controlled leave the way a service stop or Ctrl+C runs it: the lifetime's stop first (ApplicationStopping
    /// fires before the drain), then the host's stop.
    /// </summary>
    public Task StopAsServiceAsync()
    {
        _app.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        return StopCoreAsync();
    }

    public bool IsDraining => _app.Services.GetService<IDrainCoordinator>()?.IsDraining == true;

    public async ValueTask DisposeAsync()
    {
        await StopCoreAsync();
        await _app.DisposeAsync();
    }

    private static ReadOnlyMemory<byte> Payload { get; } = "{\"id\":\"x\",\"messageAppended\":{}}"u8.ToArray();

    private async Task StopCoreAsync()
    {
        if (_stopped)
        {
            return;
        }

        _stopped = true;
        await _app.StopAsync();
        _subscription.Dispose();
    }

    private sealed class FixedCertificateProvider(X509Certificate2 certificate) : IMeshCertificateProvider
    {
        public X509Certificate2 GetCertificate() => certificate;
    }

    /// <summary>The host's drain service in small: the drain runs in StoppingAsync.</summary>
    private sealed class TestDrainService(IDrainCoordinator drain, TimeSpan grace) : IHostedLifecycleService
    {
        public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StoppingAsync(CancellationToken cancellationToken) => drain.BeginDrainAsync(grace, cancellationToken);

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}

internal sealed class MeshTestNodeInfo(string nodeId) : INodeInfo
{
    public string NodeId { get; } = nodeId;

    public NodeRole Roles => NodeRole.Api;

    public string Version => "0.1.0";

    public string HostName => "127.0.0.1";

    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
}

/// <summary>A committed message (the stand-in for a <c>messages</c> row).</summary>
internal sealed record TruthMessage(Guid Id, Guid ConversationId, long Seq, string OriginNodeId)
{
    public DateTimeOffset IdTime => UuidV7.TimeOf(Id);
}

/// <summary>Every message the nodes committed, in commit order.</summary>
internal sealed class TruthLog
{
    private readonly Lock _gate = new();
    private readonly List<TruthMessage> _messages = [];

    public void Add(TruthMessage message)
    {
        lock (_gate)
        {
            _messages.Add(message);
        }
    }

    public TruthMessage Last(string originNodeId)
    {
        lock (_gate)
        {
            return _messages.FindLast(m => m.OriginNodeId == originNodeId)!;
        }
    }

    public TruthMessage[] Snapshot()
    {
        lock (_gate)
        {
            return [.. _messages];
        }
    }
}

/// <summary>A node's receiver: what its local clients got, by which path, and every link event.</summary>
internal sealed class MeshTestReceiver(TruthLog truth, string nodeId, IEnumerable<Guid> onlineUsers, PresenceDirectory directory) : IClusterReceiver
{
    /// <summary>The node's real presence directory (M5, P22): peers' users and sessions as the push rule's node holds them.</summary>
    public PresenceDirectory Directory { get; } = directory;

    private readonly Lock _gate = new();
    private readonly HashSet<Guid> _localOnline = [.. onlineUsers];
    private readonly Dictionary<string, HashSet<Guid>> _presence = new(StringComparer.Ordinal);

    public TruthLog Truth { get; } = truth;

    public string NodeId { get; } = nodeId;

    /// <summary>(conversation, seq) → "live" or "catch_up".</summary>
    public ConcurrentDictionary<(Guid, long), string> Delivered { get; } = new();

    public ConcurrentQueue<(DateTimeOffset At, ClusterLinkEvent Event)> LinkEvents { get; } = new();

    public ConcurrentQueue<string> Gone { get; } = new();

    /// <summary>Called for every live event (measurements).</summary>
    public Action<ClusterEvent>? OnLive { get; set; }

    public void OnPeerEvent(string peerNodeId, ClusterEvent clusterEvent)
    {
        Delivered.TryAdd((clusterEvent.ConversationId, clusterEvent.Seq), "live");
        OnLive?.Invoke(clusterEvent);
    }

    public void OnLinkEvent(ClusterLinkEvent linkEvent)
    {
        LinkEvents.Enqueue((DateTimeOffset.UtcNow, linkEvent));
        if (linkEvent.CatchUp is { } window)
        {
            foreach (TruthMessage message in Truth.Snapshot())
            {
                if (message.IdTime.UtcDateTime >= window.FromUtc)
                {
                    Delivered.TryAdd((message.ConversationId, message.Seq), "catch_up");
                }
            }
        }
    }

    public void OnPeerPresence(string peerIncarnation, bool snapshot, ClusterPresence presence)
    {
        lock (_gate)
        {
            if (snapshot || !_presence.TryGetValue(peerIncarnation, out HashSet<Guid>? set))
            {
                set = [];
                _presence[peerIncarnation] = set;
            }

            set.UnionWith(presence.OnlineUserIds);
            set.ExceptWith(presence.OfflineUserIds);
        }

        Directory.OnPeerPresence(peerIncarnation, snapshot, presence);
    }

    public void OnPeerGone(string peerIncarnation)
    {
        lock (_gate)
        {
            _presence.Remove(peerIncarnation);
        }

        Directory.OnPeerGone(peerIncarnation);
        Gone.Enqueue(peerIncarnation);
    }

    public ClusterPresence GetLocalPresence()
    {
        ClusterPresence local = Directory.GetLocalPresence();
        lock (_gate)
        {
            return new ClusterPresence([.. _localOnline.Union(local.OnlineUserIds)], [], local.ConnectedSessionIds, []);
        }
    }

    public Guid[] PresenceOf(string incarnation)
    {
        lock (_gate)
        {
            return _presence.TryGetValue(incarnation, out HashSet<Guid>? set) ? [.. set] : [];
        }
    }

    public ClusterLinkEvent[] EventsFrom(string peerNodeId) =>
        LinkEvents.Where(e => e.Event.PeerNodeId == peerNodeId).Select(static e => e.Event).ToArray();

    /// <summary>Messages committed by other nodes of <paramref name="origins"/> (from <paramref name="since"/>) that never arrived here.</summary>
    public TruthMessage[] Missing(IReadOnlyCollection<string> origins, DateTimeOffset? since = null) =>
        Truth.Snapshot()
            .Where(m => m.OriginNodeId != NodeId && origins.Contains(m.OriginNodeId) && (since is null || m.IdTime >= since))
            .Where(m => !Delivered.ContainsKey((m.ConversationId, m.Seq)))
            .ToArray();
}

/// <summary>Writes mesh logs to the test output (diagnosis of a failed run).</summary>
internal sealed class TestOutputLoggerProvider(ITestOutputHelper output, string name) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new Logger(output, name);

    public void Dispose()
    {
    }

    private sealed class Logger(ITestOutputHelper output, string name) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            try
            {
                output.WriteLine($"{DateTime.UtcNow:HH:mm:ss.fff} [{name}] {logLevel}: {formatter(state, exception)}{(exception is null ? string.Empty : " " + exception)}");
            }
            catch (InvalidOperationException)
            {
                // The test already finished.
            }
        }
    }
}
