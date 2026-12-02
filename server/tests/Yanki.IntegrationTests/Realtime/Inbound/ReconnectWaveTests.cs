using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit.Abstractions;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Hosting;
using Yanki.Core.Sessions;
using Yanki.IntegrationTests.Data;
using Yanki.Protocol.V1;
using Yanki.Realtime.Configuration;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Diagnostics;
using Yanki.Realtime.Hub.Inbound;
using Yanki.Testing.Realtime;

namespace Yanki.IntegrationTests.Realtime.Inbound;

/// <summary>
/// The reconnect wave of plan T8 in process: N connections resume against one SQL Server through the real
/// inbound pipeline (Hello limit, plan read, page read, flow control, the node's catch-up admission) and the
/// product's replay reader on the product schema; each reconnect also makes the two HTTP catch-up reads (<c>/sync</c>
/// and <c>/changes</c>) through the same admission, as the routes do. Measures the SQL round trips per reconnect
/// from Welcome to <c>ReplayComplete</c> (the T8 budget is three, Hello authentication included), the wave's duration
/// and per-connection latency, and the most catch-up reads (each one SQL connection) open at once, which never exceeds
/// the admission's bound (m3-wave). While the admission is full and the whole wave waits, sends go through the
/// product's writer at once: the write path is not behind the queue.
/// </summary>
/// <remarks>
/// Knobs: <c>YANKI_WAVE_CONNECTIONS</c> (default 500), <c>YANKI_WAVE_READS</c> (the catch-up admission's bound, default the
/// option's), <c>YANKI_WAVE_POOL</c> (SQL pool size, default 100), <c>YANKI_WAVE_CONVERSATIONS</c> (resume set
/// per reconnect, default 20), <c>YANKI_WAVE_BEHIND</c> (of those, how many are behind, default all),
/// <c>YANKI_WAVE_MISSED</c> (messages behind, default 10), <c>YANKI_WAVE_JITTER_MS</c> (each reconnect starts
/// after a uniform delay in [0, jitter], default 0: all at once). The client side reads instantly and delivery
/// is a pass-through gate, so the numbers are the server's SQL and pipeline cost only; the Hello authentication
/// (one session lookup on a cache miss) is not simulated. CI asserts the round-trip budget only.
/// </remarks>
public sealed class ReconnectWaveTests(ITestOutputHelper output)
{
    private const int MembersPerConversation = 50;
    private const int MessagesPerConversation = 50;

    [RequiresSqlServerFact]
    public async Task AReconnectWaveReplaysEveryConnectionWithinTheRoundTripBudget()
    {
        int connections = Knob("YANKI_WAVE_CONNECTIONS", 500);
        int maxReads = Knob("YANKI_WAVE_READS", new RealtimeOptions().CatchUpMaxConcurrentReads);
        int pool = Knob("YANKI_WAVE_POOL", 100);
        int perUser = Math.Min(Knob("YANKI_WAVE_CONVERSATIONS", 20), new RealtimeOptions().MaxResumeConversations);
        int behind = Math.Min(Knob("YANKI_WAVE_BEHIND", perUser, allowZero: true), perUser);
        int missed = Math.Min(Knob("YANKI_WAVE_MISSED", 10), MessagesPerConversation);
        int jitterMs = Knob("YANKI_WAVE_JITTER_MS", 0);
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));

        await using WaveDatabase database = await WaveDatabase.CreateAsync(pool);
        Guid[] users = [.. Enumerable.Range(0, connections + 1).Select(_ => Guid.CreateVersion7())];
        int conversationCount = Math.Max(perUser, users.Length * perUser / MembersPerConversation);
        Guid[] conversations = [.. Enumerable.Range(0, conversationCount).Select(_ => Guid.CreateVersion7())];

        // The sends of the test go to a conversation that is in no resume set, so they change no replay.
        Guid sendTarget = Guid.CreateVersion7();
        var memberships = new Dictionary<Guid, Guid[]>();
        var rows = new List<(Guid, Guid)>();
        for (int u = 0; u < users.Length; u++)
        {
            Guid[] mine = [.. Enumerable.Range(0, perUser).Select(j => conversations[((u * perUser) + j) % conversationCount])];
            memberships[users[u]] = mine;
            rows.AddRange(mine.Select(c => (c, users[u])));
        }

        rows.Add((sendTarget, users[0]));
        var seedClock = Stopwatch.StartNew();
        await database.SeedAsync(users, [.. conversations, sendTarget], rows, MessagesPerConversation, cts.Token);
        output.WriteLine($"seeded {conversationCount} conversations, {rows.Count} memberships, {conversationCount * MessagesPerConversation} messages in {seedClock.Elapsed.TotalSeconds:F1} s");

        WaveReplayReader reader = database.Reader;
        await using ServiceProvider services = BuildServices(reader, maxReads);
        var handler = services.GetRequiredService<IInboundFrameHandler>();
        var admission = services.GetRequiredService<CatchUpAdmission>();

        // Warm-up: plans, pool and JIT, outside the measurement.
        WaveConnection warm = await ConnectAsync(handler, users[^1], memberships[users[^1]], behind, missed);
        await warm.Completed.WaitAsync(cts.Token);
        await HttpCatchUpAsync(admission, reader, users[^1], memberships[users[^1]][0], cts.Token);
        await database.Writer.AppendAsync(new ChatAppendRequest(sendTarget, users[0], Guid.CreateVersion7(), "warm", null), cts.Token);
        long warmTrips = reader.RoundTrips;
        int warmHttp = reader.SyncReads + reader.ChangesReads;

        // The admission is full before the wave starts: every catch-up read of the wave queues behind it.
        IDisposable?[] held = await Task.WhenAll(Enumerable.Range(0, maxReads).Select(_ => admission.EnterResumeAsync(started: false, cts.Token).AsTask()));
        var wave = Stopwatch.StartNew();
        Task<WaveConnection>[] reconnecting = [.. users.Take(connections).Select(u => Task.Run(async () =>
        {
            if (jitterMs > 0)
            {
                await Task.Delay(Random.Shared.Next(jitterMs + 1), cts.Token);
            }

            WaveConnection connection = await ConnectAsync(handler, u, memberships[u], behind, missed);
            await HttpCatchUpAsync(admission, reader, u, memberships[u][0], cts.Token);
            return connection;
        }))];

        // Sends while the whole wave waits: they never pass the admission, so they finish while it is still full.
        await WaitUntilAsync(() => admission.Queued >= connections, cts.Token);
        var sends = Stopwatch.StartNew();
        for (int i = 0; i < 20; i++)
        {
            AppendResult sent = await database.Writer.AppendAsync(new ChatAppendRequest(sendTarget, users[0], Guid.CreateVersion7(), "wave", null), cts.Token);
            Assert.Equal(AppendStatus.Appended, sent.Status);
        }

        sends.Stop();
        Assert.True(admission.Queued >= connections, "the sends waited for the catch-up queue");
        Assert.Equal((warmTrips, warmHttp), (reader.RoundTrips, reader.SyncReads + reader.ChangesReads));
        foreach (IDisposable? slot in held)
        {
            slot!.Dispose();
        }

        WaveConnection[] clients = await Task.WhenAll(reconnecting).WaitAsync(cts.Token);
        await Task.WhenAll(clients.Select(c => c.Completed)).WaitAsync(cts.Token);
        wave.Stop();

        double[] latencies = [.. clients.Select(c => c.LatencyMs).Order()];
        long trips = reader.RoundTrips - warmTrips;
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"wave: {connections} reconnects ({perUser} conversations, {behind} of them {missed} behind, jitter {jitterMs} ms), read limit {maxReads}, pool {pool}: {wave.Elapsed.TotalMilliseconds:F0} ms total, " +
            $"Welcome→ReplayComplete p50 {Percentile(latencies, 0.50):F0} ms, p99 {Percentile(latencies, 0.99):F0} ms, max {latencies[^1]:F0} ms; " +
            $"{(double)trips / connections:F2} replay round trips per reconnect; peak {reader.PeakOpenConnections} SQL connections; " +
            $"{clients.Sum(c => c.ReplayFrames)} replay frames; {reader.Failures} failed reads; {clients.Sum(c => c.Resyncs)} resyncs; " +
            $"20 sends during the full admission in {sends.Elapsed.TotalMilliseconds:F0} ms"));

        Assert.All(clients, c => Assert.Equal(behind * missed, c.ReplayFrames));
        Assert.Equal(0, clients.Sum(c => c.Resyncs));
        Assert.Equal(0, reader.Failures);

        // The plan read, then a page read only when a conversation is behind; every reconnect's /sync and /changes.
        Assert.Equal((behind > 0 ? 2L : 1L) * connections, trips);
        Assert.Equal(2 * connections, reader.SyncReads + reader.ChangesReads - warmHttp);

        // Never more catch-up reads at once than the bound, the three kinds together.
        Assert.True(reader.PeakOpenConnections <= maxReads, $"peak {reader.PeakOpenConnections} > {maxReads}");
        Assert.Equal((0, 0), (admission.InFlight, admission.Queued));
    }

    /// <summary>A reconnecting client's two HTTP catch-up reads, admitted as the routes admit them.</summary>
    private static async Task HttpCatchUpAsync(CatchUpAdmission admission, WaveReplayReader reader, Guid user, Guid conversation, CancellationToken cancellationToken)
    {
        using (IDisposable? slot = await admission.EnterHttpAsync(CatchUpKind.Sync, user, cancellationToken))
        {
            Assert.NotNull(slot);
            Assert.NotEmpty(await reader.ReadSyncAsync(user, cancellationToken));
        }

        using (IDisposable? slot = await admission.EnterHttpAsync(CatchUpKind.Changes, user, cancellationToken))
        {
            Assert.NotNull(slot);
            Assert.NotNull(await reader.ReadChangesAsync(conversation, user, 0, cancellationToken));
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition())
        {
            await Task.Delay(10, cancellationToken);
        }
    }

    private static Task<WaveConnection> ConnectAsync(IInboundFrameHandler handler, Guid user, Guid[] conversations, int behind, int missed)
    {
        var hello = new Hello { ProtoVersion = 1 };
        for (int i = 0; i < conversations.Length; i++)
        {
            hello.Since[conversations[i].ToString("D")] = MessagesPerConversation - (i < behind ? missed : 0);
        }

        return ConnectAsync(handler, user, hello);
    }

    private static async Task<WaveConnection> ConnectAsync(IInboundFrameHandler handler, Guid user, Hello hello)
    {
        var connection = new WaveConnection(user);
        using (await handler.EnterHandshakeAsync(CancellationToken.None))
        {
            connection.Started = Stopwatch.GetTimestamp();
            await handler.OnAuthenticatedAsync(connection, hello, CancellationToken.None);
        }

        return connection;
    }

    private static ServiceProvider BuildServices(IDeliveryReader reader, int maxReads)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));
        services.AddMetrics();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<INodeInfo>(new TestNodeInfo());
        services.AddOptions<RealtimeOptions>().Configure(o => o.CatchUpMaxConcurrentReads = maxReads);
        services.AddOptions<ChatOptions>();
        services.AddSingleton<RealtimeMetrics>();
        services.AddSingleton<InboundMetrics>();
        services.AddSingleton(sp => new CatchUpAdmission(sp.GetRequiredService<IOptions<RealtimeOptions>>().Value, sp.GetRequiredService<InboundMetrics>()));
        services.AddSingleton(reader);
        services.AddSingleton<IHubDelivery, PassThroughDelivery>();
        services.AddSingleton<IInboundFrameHandler, InboundFrameHandler>();
        return services.BuildServiceProvider();
    }

    private static int Knob(string name, int fallback, bool allowZero = false) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.None, CultureInfo.InvariantCulture, out int value) && (value > 0 || allowZero)
            ? value
            : fallback;

    private static double Percentile(double[] sorted, double p) => sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(p * sorted.Length) - 1)];

    /// <summary>A client that reads every frame at once and records when its replay completed.</summary>
    private sealed class WaveConnection(Guid userId) : IRealtimeConnection
    {
        private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _replayFrames;
        private int _resyncs;

        public Guid ConnectionId { get; } = Guid.CreateVersion7();

        public SessionPrincipal? Principal { get; } = new(Guid.CreateVersion7(), userId, "corp.example", null, "wave", false);

        public Guid? UserId => userId;

        public string DeviceId => string.Empty;

        public string Platform => string.Empty;

        public string? RemoteAddress => null;

        public DateTimeOffset ConnectedAt => DateTimeOffset.UtcNow;

        public bool IsClosing => false;

        public int QueuedFrames => 0;

        public long Started { get; set; }

        public double LatencyMs { get; private set; }

        public int ReplayFrames => Volatile.Read(ref _replayFrames);

        public int Resyncs => Volatile.Read(ref _resyncs);

        public Task Completed => _completed.Task;

        public bool Enqueue(ServerFrame frame, bool ephemeral = false)
        {
            switch (frame.BodyCase)
            {
                case ServerFrame.BodyOneofCase.MessageAppended or ServerFrame.BodyOneofCase.MessageChanged:
                    Interlocked.Increment(ref _replayFrames);
                    break;
                case ServerFrame.BodyOneofCase.ResyncRequired:
                    Interlocked.Increment(ref _resyncs);
                    break;
                case ServerFrame.BodyOneofCase.ReplayComplete:
                    LatencyMs = Stopwatch.GetElapsedTime(Started).TotalMilliseconds;
                    _completed.TrySetResult();
                    break;
            }

            return true;
        }
    }

    /// <summary>Delivery with nothing live: the gate passes replay frames straight to the connection.</summary>
    private sealed class PassThroughDelivery : IHubDelivery
    {
        public IReplayGate? ActivateLive(IRealtimeConnection connection, IReadOnlyCollection<Guid> gatedConversationIds) =>
            gatedConversationIds.Count == 0 ? null : new OpenGate(connection);

        public void SetFocus(IRealtimeConnection connection, IReadOnlyCollection<Guid> conversationIds)
        {
        }

        public bool IsFocused(IRealtimeConnection connection, Guid conversationId) => false;

        public void PublishTyping(IRealtimeConnection connection, Guid conversationId)
        {
        }

        private sealed class OpenGate(IRealtimeConnection connection) : IReplayGate
        {
            public ValueTask<bool> WaitForRoomAsync(CancellationToken cancellationToken) => ValueTask.FromResult(true);

            public bool TryEnqueueReplay(Guid conversationId, ServerFrame frame) => connection.Enqueue(frame);

            public bool Complete(Guid conversationId, long? throughSeq, long? throughRev) => true;

            public void Abandon(Guid conversationId) =>
                connection.Enqueue(Yanki.Realtime.Protocol.ServerFrames.ResyncRequired(false, [conversationId.ToString("D")]));

            public void Dispose()
            {
            }
        }
    }
}
