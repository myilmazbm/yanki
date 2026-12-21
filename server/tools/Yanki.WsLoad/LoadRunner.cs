using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Numerics;
using Yanki.Tools.Shared;

namespace Yanki.WsLoad;

/// <summary>
/// One run: ramp the virtual clients up (each connects and reads its <c>/sync</c>), start the open-loop streams,
/// let the warm-up pass, measure the steady state, stop the streams, let deliveries settle, then summarise.
/// </summary>
internal sealed class LoadRunner(LoadOptions options, TextWriter output)
{
    private readonly RunMetrics _metrics = new(options.RunId, TimeSpan.FromMinutes(8) + options.Warmup + options.Duration + options.Settle)
    {
        LagTimeline = new LagTimeline(Stopwatch.GetTimestamp(), TimeSpan.FromMinutes(8) + options.Warmup + options.Duration + options.Settle, options.Thresholds.MaxSchedulerLagP99Ms),
    };
    private readonly Transport _transport = new(options.SourceAddresses, options.SourcePorts);
    private VirtualClient[] _clients = [];
    private volatile string _phase = "ramp";

    public RunMetrics Metrics => _metrics;

    /// <summary>The run's shared context, once <see cref="RunAsync"/> built it.</summary>
    public RunContext? Context { get; private set; }

    public IReadOnlyList<VirtualClient> Clients => _clients;

    public async Task<RunSummary> RunAsync(byte[] secret, CancellationToken cancellationToken)
    {
        using SocketsHttpHandler wsHandler = _transport.CreateHandler(options.Insecure, int.MaxValue);
        using var wsInvoker = new HttpMessageInvoker(wsHandler, disposeHandler: false);
        using SocketsHttpHandler httpHandler = _transport.CreateHandler(options.Insecure, options.HttpConnections);
        using var httpClient = new HttpClient(httpHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(30) };
        ChatHttp[] http = options.HttpFixed
            ? [new ChatHttp(httpClient, options.HttpBase)]
            : [.. options.Endpoints.Select(e => new ChatHttp(httpClient, HttpOrigin(e)))];
        var context = new RunContext(options, _metrics, http, wsInvoker);
        Context = context;
        if (options.HasFiles || options.HasUploads)
        {
            _metrics.Files = new FileMetrics(options);
        }

        await using FileTraffic? files = _metrics.Files is { } fileMetrics ? new FileTraffic(options, context, fileMetrics) : null;
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var statusStop = new CancellationTokenSource();
        Task status = options.StatusPath is { } statusPath
            ? RunEvents.StatusLoopAsync(statusPath, options, _metrics, context, () => _clients, () => _phase, statusStop.Token)
            : Task.CompletedTask;

        // M5 (P39 b): with --devices n, clients n*k .. n*k+n-1 are the n devices of user --user-offset + k.
        _clients = new VirtualClient[options.Users * options.Devices];
        for (int i = 0; i < _clients.Length; i++)
        {
            long ordinal = options.UserOffset + (i / options.Devices);
            int device = i % options.Devices;
            _clients[i] = new VirtualClient(ordinal, LoadSessionTokens.DeriveToken(secret, ordinal, device), context, device);
        }

        // Ramp: open connections at the requested rate; each client is ready once welcomed and synced (or failed).
        var readies = new Task[_clients.Length];
        var workers = new Task[_clients.Length];
        for (int i = 0; i < _clients.Length; i++)
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            readies[i] = ready.Task;
            VirtualClient client = _clients[i];
            workers[i] = Task.Run(() => client.RunAsync(ready, run.Token), CancellationToken.None);
            if ((i + 1) % options.RampPerSecond == 0 && i + 1 < _clients.Length)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            }
        }

        await Task.WhenAny(Task.WhenAll(readies), Task.Delay(TimeSpan.FromMinutes(2), cancellationToken));
        int welcomed = _clients.Count(c => c.Welcomed);
        await output.WriteLineAsync(string.Create(
            CultureInfo.InvariantCulture,
            $"ramp: {welcomed}/{_clients.Length} welcomed, {_clients.Count(c => c.Synced)} synced in {Stopwatch.GetElapsedTime(_metrics.StartedTicks).TotalSeconds:F1} s"));

        if (options.HasUploads
            && UploadSendersRefusal(_clients.Count(static c => c.Welcomed && c.ChatTargets.Length > 0), options.UploadConcurrency) is { } refusal)
        {
            // A configuration that cannot apply the load is not a run: nothing is sent, the clients leave.
            _phase = "refused";
            await context.Stopping.CancelAsync();
            await Task.WhenAll(_clients.Select(c => c.CloseAsync()));
            await run.CancelAsync();
            await Task.WhenAll(workers.Select(w => w.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None).ContinueWith(static _ => { }, TaskScheduler.Default)));
            await statusStop.CancelAsync();
            await Quiet(status);
            throw new RunRefusedException(refusal);
        }

        long freq = Stopwatch.Frequency;
        long trafficStart = Stopwatch.GetTimestamp() + freq;
        long steadyStart = trafficStart + (long)(options.Warmup.TotalSeconds * freq);
        long steadyEnd = steadyStart + (long)(options.Duration.TotalSeconds * freq);
        _metrics.TrafficStartTicks = trafficStart;
        _metrics.TrafficStartUtc = _metrics.ToUtc(trafficStart);
        _metrics.SetSteady(steadyStart, steadyEnd);
        if (options.HasRev && options.ReactBurstAt is { } burst)
        {
            long from = steadyStart + Ticks.Of(burst);
            _metrics.Rev.SetBurst(from, from + Ticks.Of(options.ReactBurstWindow + RevPhase.BurstTail));
        }

        if (options.HasUploads && options.UploadAt is { } uploadAt)
        {
            _metrics.Files!.SetPhase(steadyStart + Ticks.Of(uploadAt), steadyStart + Ticks.Of(uploadAt + options.UploadDuration));
        }

        if (options.ReconnectAt is { } splitAt)
        {
            long from = steadyStart + Ticks.Of(splitAt);
            Interlocked.Exchange(ref _metrics.WaveSplitFrom, from);
            Interlocked.Exchange(ref _metrics.WaveSplitTo, from + Ticks.Of(RevPhase.WaveSpan));
        }

        if (options.HasRev && options.ReconnectAt is { } waveAt)
        {
            long from = steadyStart + Ticks.Of(waveAt);
            _metrics.Rev.SetWave(from, from + Ticks.Of(RevPhase.WaveSpan));
        }

        CallTraffic? calls = null;
        if (options.HasCalls)
        {
            calls = new CallTraffic(options, context);
            calls.Start(_clients);
            context.Calls = calls;
            await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"calls: {calls.Pairs} DM pairs of connected clients"));
        }

        var connections = new ConnectionSampler();
        using var background = CancellationTokenSource.CreateLinkedTokenSource(run.Token);
        Task sampler = SampleAsync(connections, steadyStart, steadyEnd, background.Token);
        Task sweeper = SweepAsync(background.Token);
        Task<(TimeSpan Cpu, double Wall)> cpu = MeasureCpuAsync(steadyStart, steadyEnd, cancellationToken);
        Task wave = options.ReconnectAt is { } at
            ? WaveAsync(steadyStart + (long)(at.TotalSeconds * freq), cancellationToken)
            : Task.CompletedTask;
        Task control = options.ControlPath is { } controlPath ? ControlAsync(controlPath, background.Token) : Task.CompletedTask;
        Task callSampler = calls?.SampleAsync(background.Token) ?? Task.CompletedTask;

        var schedule = new TrafficSchedule(options, context, _clients, trafficStart, steadyEnd, files);
        _phase = "traffic";
        bool highResolution = await schedule.RunAsync(cancellationToken);
        if (files is not null)
        {
            // File messages still uploading and the upload phase's last uploads finish before the settle (each judged).
            await files.DrainAsync(TimeSpan.FromMinutes(2), cancellationToken);
        }

        if (calls is not null)
        {
            // M5: the calls still running finish (an unanswered ring lasts the server's ringSeconds); then the settle.
            await calls.DrainAsync(TimeSpan.FromSeconds(75), cancellationToken);
        }

        _phase = "settle";
        await output.WriteLineAsync("traffic stopped; settling.");
        await wave;
        (TimeSpan cpuTime, double wall) = await cpu;
        await Task.Delay(options.Settle, cancellationToken);
        await ExpireLastSendsAsync(steadyEnd, cancellationToken);

        _phase = "closing";
        await context.Stopping.CancelAsync();
        await Task.WhenAll(_clients.Select(c => c.CloseAsync()));
        await run.CancelAsync();
        await background.CancelAsync();
        await Task.WhenAll(workers.Select(w => w.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None).ContinueWith(static _ => { }, TaskScheduler.Default)));
        await Quiet(sampler);
        await Quiet(sweeper);
        await Quiet(control);
        await Quiet(callSampler);
        _phase = "done";
        await statusStop.CancelAsync();
        await Quiet(status);
        if (options.StatusPath is { } finalStatus)
        {
            RunEvents.WriteStatus(finalStatus, options, _metrics, context, _clients, _phase);
        }

        int cores = options.AllottedCores ?? AllottedCores();
        double cpuPercent = wall > 0 ? 100.0 * cpuTime.TotalSeconds / (wall * cores) : double.NaN;
        return RunSummary.From(options, _metrics, _transport, _clients, connections, cpuPercent, cores, highResolution, context.FanoutConversation) with { Calls = calls };
    }

    /// <summary>
    /// The start check of the upload phase (the lead's second decisions of 2026-12-06, 2): a slot takes a welcomed chat
    /// sender that is free, so with fewer than twice as many welcomed chat senders as slots the generator's own pool could
    /// leave a slot idle; the run refuses to start. Null when the configuration can apply the load.
    /// </summary>
    internal static string? UploadSendersRefusal(int welcomedChatSenders, int concurrency) =>
        welcomedChatSenders >= 2L * concurrency
            ? null
            : string.Create(
                CultureInfo.InvariantCulture,
                $"Refused before the traffic: {welcomedChatSenders} welcomed chat senders at the start are fewer than twice --upload-concurrency ({2L * concurrency}); a configuration that cannot apply the load is not a run.");

    /// <summary>The HTTP origin of a WebSocket endpoint (ws → http, wss → https).</summary>
    internal static Uri HttpOrigin(Uri endpoint) =>
        new UriBuilder(endpoint) { Scheme = endpoint.Scheme == "wss" ? "https" : "http", Path = "/", Query = string.Empty }.Uri;

    private async Task SampleAsync(ConnectionSampler sampler, long steadyStart, long steadyEnd, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            long now = Stopwatch.GetTimestamp();
            int open = 0;
            foreach (VirtualClient client in _clients)
            {
                if (client.Welcomed)
                {
                    open++;
                }

                client.ExpirePending(now);
            }

            if (now >= steadyStart && now < steadyEnd)
            {
                sampler.Add(open);
            }
        }
    }

    /// <summary>
    /// Every send is judged before the clients close: waits (past <c>--settle</c>) while some send is unanswered,
    /// at most until its 15 s request timeout has run out for the last send of the window, then counts the rest.
    /// </summary>
    private async Task ExpireLastSendsAsync(long steadyEnd, CancellationToken cancellationToken)
    {
        long deadline = steadyEnd + (long)((VirtualClient.RequestTimeout.TotalSeconds + 0.5) * Stopwatch.Frequency);
        while (Stopwatch.GetTimestamp() < deadline && _clients.Any(c => c.HasPending))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
        }

        long now = Stopwatch.GetTimestamp();
        foreach (VirtualClient client in _clients)
        {
            client.ExpirePending(now, all: now >= deadline);
        }
    }

    private async Task SweepAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            long now = Stopwatch.GetTimestamp();
            foreach (VirtualClient client in _clients)
            {
                if (client.MayHaveHoles)
                {
                    _ = client.FillOldHolesAsync(now, cancellationToken);
                }
            }
        }
    }

    /// <summary>
    /// Reads the chaos driver's control file (<c>yanki-wsload-control/1</c>) every 250 ms. A new <c>rehome</c> number
    /// spreads a rehome of every client connected away from its first endpoint uniformly over <c>spreadMs</c>
    /// (docs/load-tools.md, "yuvaya dönüş"); the status file reports the number once applied.
    /// </summary>
    private async Task ControlAsync(string path, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            if (RunEvents.ReadControl(path) is not { } request || request.Rehome <= Volatile.Read(ref _metrics.RehomeSeq))
            {
                continue;
            }

            int scheduled = 0;
            foreach (VirtualClient client in _clients)
            {
                if (client.ScheduleRehome(TimeSpan.FromMilliseconds(Random.Shared.NextDouble() * request.SpreadMs)))
                {
                    scheduled++;
                }
            }

            Volatile.Write(ref _metrics.RehomeSeq, request.Rehome);
            await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"rehome {request.Rehome}: {scheduled} clients over {request.SpreadMs / 1000.0:F1} s"));
        }
    }

    private async Task WaveAsync(long at, CancellationToken cancellationToken)
    {
        await DelayUntilAsync(at, cancellationToken);
        VirtualClient[] connected = [.. _clients.Where(c => c.Welcomed)];
        Random.Shared.Shuffle(connected);
        int count = (int)Math.Round(connected.Length * options.ReconnectFraction);
        for (int i = 0; i < count; i++)
        {
            connected[i].Abort();
        }

        await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"reconnect wave: {count} connections aborted"));
    }

    private static async Task<(TimeSpan, double)> MeasureCpuAsync(long steadyStart, long steadyEnd, CancellationToken cancellationToken)
    {
        await DelayUntilAsync(steadyStart, cancellationToken);
        using Process self = Process.GetCurrentProcess();
        TimeSpan first = self.TotalProcessorTime;
        long t0 = Stopwatch.GetTimestamp();
        await DelayUntilAsync(steadyEnd, cancellationToken);
        self.Refresh();
        return (self.TotalProcessorTime - first, (Stopwatch.GetTimestamp() - t0) / (double)Stopwatch.Frequency);
    }

    internal static async Task DelayUntilAsync(long ticks, CancellationToken cancellationToken)
    {
        long remaining = ticks - Stopwatch.GetTimestamp();
        if (remaining > 0)
        {
            await Task.Delay(TimeSpan.FromSeconds(remaining / (double)Stopwatch.Frequency), cancellationToken);
        }
    }

    private static int AllottedCores()
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
        {
            using Process self = Process.GetCurrentProcess();
            return Math.Max(1, BitOperations.PopCount((ulong)self.ProcessorAffinity));
        }

        return Environment.ProcessorCount;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Background loops end with cancellation; nothing to report.")]
    private static async Task Quiet(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception)
        {
            // Cancelled.
        }
    }
}

/// <summary>Connections that are welcomed and open, sampled every second in the steady state.</summary>
internal sealed class ConnectionSampler
{
    private readonly Lock _gate = new();
    private long _sum;

    public int Min { get; private set; } = int.MaxValue;

    public int Max { get; private set; }

    public int Samples { get; private set; }

    public double Average => Samples == 0 ? 0 : _sum / (double)Samples;

    public void Add(int value)
    {
        lock (_gate)
        {
            Min = Math.Min(Min, value);
            Max = Math.Max(Max, value);
            _sum += value;
            Samples++;
        }
    }
}

/// <summary>
/// The open-loop schedule: every stream has fixed intended times <c>start + k / rate</c>; a dedicated thread waits
/// for the earliest one with <see cref="Pacer"/> and hands the send to its client's queue without waiting for
/// anything. A send's scheduler lag (actual socket write − intended time) is recorded by the client's writer.
/// </summary>
internal sealed class TrafficSchedule(LoadOptions options, RunContext context, VirtualClient[] clients, long start, long end, FileTraffic? files = null)
{
    private VirtualClient[] _fanoutSenders = [];
    private VirtualClient[] _chatSenders = [];
    private VirtualClient[] _members = [];
    private VirtualClient[] _burstOrder = [];
    private (VirtualClient Client, Guid Conversation, long LastSeq)[] _distinct = [];
    private int _distinctNext = -1;
    private long _sequence;

    public Task<bool> RunAsync(CancellationToken cancellationToken)
    {
        _fanoutSenders = [.. context.FanoutMembers.Where(c => c.Welcomed).Take(options.FanoutSenders)];
        context.FanoutSenders = _fanoutSenders;
        _chatSenders = [.. clients.Where(c => c.Welcomed && c.ChatTargets.Length > 0)];
        if (options.HasHttp && options.HttpDistinct)
        {
            _distinct = DistinctTargets();
        }

        var streams = new List<Lane>();
        if (options.HasFanout && _fanoutSenders.Length > 0 && context.FanoutConversation != Guid.Empty)
        {
            streams.Add(new Lane(options.FanoutRate, start, (intended, k) => SendFanout(intended, k)));
        }

        if (options.HasChat && _chatSenders.Length > 0)
        {
            streams.Add(new Lane(options.ChatRate, start, (intended, _) => SendChat(intended)));
        }

        if (options.HasRev && _fanoutSenders.Length > 0 && context.FanoutConversation != Guid.Empty)
        {
            _members = [.. context.FanoutMembers];
            if (options.ReactionRate > 0)
            {
                streams.Add(new Lane(options.ReactionRate, start, (intended, _) => SendReaction(intended)));
            }

            if (options.EditRate > 0)
            {
                streams.Add(new Lane(options.EditRate, start, (intended, _) => SendEdit(intended)));
            }

            if (options.ReactBurstAt is { } at)
            {
                // Every member of the channel reacts once, at a uniformly random moment of the window.
                long from = context.Metrics.SteadyStart + Ticks.Of(at);
                long window = Ticks.Of(options.ReactBurstWindow);
                long[] times = [.. Enumerable.Range(0, _members.Length).Select(_ => from + Random.Shared.NextInt64(window)).Order()];
                _burstOrder = [.. _members];
                Random.Shared.Shuffle(_burstOrder);
                streams.Add(new Lane(times, (intended, k) => SendBurst(intended, k)));
            }
        }

        if (context.Calls is { } calls)
        {
            streams.Add(new Lane(options.CallRate, start, (intended, _) => calls.Issue(intended)));
        }

        if (files is not null)
        {
            // M4: the file messages share the base streams' senders; the upload phase starts at its own moment.
            files.Start(_fanoutSenders, _chatSenders);
            if (options.HasFiles)
            {
                streams.Add(new Lane(options.FileRate, start, (intended, k) => files.Issue(intended, k)));
            }
        }

        if (options.HasHttp && clients.Length > 0)
        {
            streams.Add(new Lane(options.HttpRate, start, (intended, _) => ThreadPool.UnsafeQueueUserWorkItem(
                StartHttp,
                (Self: this, Intended: intended, Token: cancellationToken),
                preferLocal: false)));
        }

        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var pacer = new Pacer();
            try
            {
                Loop(pacer, streams, cancellationToken);
                done.TrySetResult(pacer.HighResolution);
            }
            catch (OperationCanceledException)
            {
                done.TrySetCanceled(cancellationToken);
            }
        })
        {
            IsBackground = true,
            Name = "wsload-pacer",
            Priority = ThreadPriority.AboveNormal,
        };
        thread.Start();
        return done.Task;
    }

    private void Loop(Pacer pacer, List<Lane> streams, CancellationToken cancellationToken)
    {
        if (streams.Count == 0)
        {
            pacer.WaitUntil(end);
            return;
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Lane next = streams[0];
            foreach (Lane stream in streams)
            {
                if (stream.Next < next.Next)
                {
                    next = stream;
                }
            }

            if (next.Next >= end)
            {
                pacer.WaitUntil(end);
                return;
            }

            pacer.WaitUntil(next.Next);
            next.Issue(next.Next, next.K);
            next.Advance();
        }
    }

    private void SendFanout(long intended, long k)
    {
        VirtualClient sender = _fanoutSenders[(int)(k % _fanoutSenders.Length)];
        Count(StreamKind.Fanout, intended, sender.TrySend(StreamKind.Fanout, context.FanoutConversation, intended, Interlocked.Increment(ref _sequence)));
    }

    private void SendChat(long intended)
    {
        VirtualClient sender = _chatSenders[Random.Shared.Next(_chatSenders.Length)];
        Guid[] targets = sender.ChatTargets;
        Guid target = targets[Random.Shared.Next(targets.Length)];
        Count(StreamKind.Chat, intended, sender.TrySend(StreamKind.Chat, target, intended, Interlocked.Increment(ref _sequence)));
    }

    private void SendReaction(long intended)
    {
        if (context.Hot.Random() is not { } target)
        {
            return;
        }

        VirtualClient reactor = _members[Random.Shared.Next(_members.Length)];
        int emoji = Random.Shared.Next(ReactionState.Emojis.Length);
        bool add = context.Reactions.Toggle(reactor.Ordinal, target.Message, emoji);
        bool sent = reactor.TryChange(StreamKind.Reaction, context.FanoutConversation, target.Message, intended, ReactionState.Emojis[emoji], add);
        if (!sent)
        {
            // Not sent: the state goes back.
            context.Reactions.Toggle(reactor.Ordinal, target.Message, emoji);
        }

        Count(StreamKind.Reaction, intended, sent);
    }

    private void SendEdit(long intended)
    {
        if (context.Hot.Random() is not { } target)
        {
            return;
        }

        Count(StreamKind.Edit, intended, target.Sender.TryChange(StreamKind.Edit, context.FanoutConversation, target.Message, intended, null, add: false));
    }

    private void SendBurst(long intended, long k)
    {
        if (k == 0)
        {
            context.Metrics.Rev.BurstMessage = context.Hot.Newest()?.Message ?? Guid.Empty;
        }

        Guid message = context.Metrics.Rev.BurstMessage;
        if (message == Guid.Empty)
        {
            return;
        }

        Interlocked.Increment(ref context.Metrics.Rev.BurstScheduled);
        VirtualClient reactor = _burstOrder[(int)k];
        Count(StreamKind.Reaction, intended, reactor.TryChange(StreamKind.Reaction, context.FanoutConversation, message, intended, ReactionState.BurstEmoji, add: true));
    }

    private void Count(StreamKind kind, long intended, bool sent)
    {
        RunMetrics metrics = context.Metrics;
        if (!metrics.InSteady(intended))
        {
            return;
        }

        StreamMetrics stream = metrics.Streams[(int)kind];
        Interlocked.Increment(ref stream.Scheduled);
        if (!sent)
        {
            Interlocked.Increment(ref stream.SkippedDisconnected);
        }
    }

    private static void StartHttp((TrafficSchedule Self, long Intended, CancellationToken Token) state) =>
        _ = state.Self.HttpAsync(state.Intended, state.Token);

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A failed request is counted, never fatal to the run.")]
    private async Task HttpAsync(long intended, CancellationToken cancellationToken)
    {
        RunMetrics metrics = context.Metrics;
        bool steady = metrics.InSteady(intended);
        if (steady)
        {
            long lag = Stopwatch.GetTimestamp() - intended;
            metrics.SchedulerLag.RecordTicks(lag);
            metrics.LagTimeline?.Add(intended, lag);
            Interlocked.Increment(ref metrics.HttpScheduled);
        }

        try
        {
            bool history = Random.Shared.NextDouble() < options.HttpHistoryShare;
            HttpStatusCode status;
            if (history)
            {
                (VirtualClient client, Guid conversation, long lastSeq) = HistoryTarget();
                if (conversation == Guid.Empty)
                {
                    return;
                }

                long? before = lastSeq >= 2 && Random.Shared.NextDouble() < options.HttpBeforeShare ? Random.Shared.NextInt64(2, lastSeq + 1) : null;
                HttpOutcome<MessagePage> result = await context.HttpFor(client.Endpoint).MessagesAsync(client.Token, conversation, null, before, 50, intended, cancellationToken);
                status = result.Status;
                if (steady && result.Ok)
                {
                    metrics.HttpHistory.RecordTicks(result.ElapsedTicks);
                }
            }
            else
            {
                VirtualClient client = clients[Random.Shared.Next(clients.Length)];
                HttpOutcome<List<SyncRow>> result = await context.HttpFor(client.Endpoint).SyncAsync(client.Token, intended, cancellationToken);
                status = result.Status;
                if (steady && result.Ok)
                {
                    metrics.HttpSync.RecordTicks(result.ElapsedTicks);
                    metrics.SyncSamples.Enqueue((result.ElapsedTicks, result.Body!.Count));
                }
            }

            metrics.HttpStatuses.AddOrUpdate((int)status, 1, static (_, n) => n + 1);
            if (status == HttpStatusCode.TooManyRequests)
            {
                Interlocked.Increment(ref metrics.HttpRateLimited);
            }
            else if (steady && status == HttpStatusCode.OK)
            {
                Interlocked.Increment(ref metrics.HttpOk);
            }
            else if (steady)
            {
                Interlocked.Increment(ref metrics.HttpErrors);
            }
        }
        catch (Exception)
        {
            if (steady)
            {
                Interlocked.Increment(ref metrics.HttpErrors);
            }

            metrics.HttpStatuses.AddOrUpdate(0, 1, static (_, n) => n + 1);
        }
    }

    private (VirtualClient, Guid, long) HistoryTarget()
    {
        if (options.HttpDistinct)
        {
            int index = Interlocked.Increment(ref _distinctNext);
            return index < _distinct.Length ? _distinct[index] : (clients[0], Guid.Empty, 0);
        }

        VirtualClient client = clients[Random.Shared.Next(clients.Length)];
        (Guid id, long lastSeq) = client.RandomConversation();
        return (client, id, lastSeq);
    }

    /// <summary>One (client, conversation) per history request of the run, no conversation twice (cold cache).</summary>
    private (VirtualClient, Guid, long)[] DistinctTargets()
    {
        double seconds = (end - start) / (double)Stopwatch.Frequency;
        int needed = (int)Math.Ceiling(options.HttpRate * options.HttpHistoryShare * seconds * 1.1) + 100;
        var seen = new HashSet<Guid>();
        var list = new List<(VirtualClient, Guid, long)>(needed);
        for (int round = 0; list.Count < needed && round < 100_000; round++)
        {
            bool any = false;
            foreach (VirtualClient client in clients)
            {
                if (client.ConversationAt(round) is { } target)
                {
                    any = true;
                    if (seen.Add(target.Id))
                    {
                        list.Add((client, target.Id, target.LastSeq));
                        if (list.Count >= needed)
                        {
                            break;
                        }
                    }
                }
            }

            if (!any)
            {
                break;
            }
        }

        return [.. list];
    }

    private sealed class Lane
    {
        private readonly double _period;
        private readonly long _origin;
        private readonly long[]? _times;

        /// <summary>A stream at a fixed rate from <paramref name="origin"/>.</summary>
        public Lane(double rate, long origin, Action<long, long> issue)
        {
            _period = Stopwatch.Frequency / rate;
            _origin = origin;
            Next = origin;
            Issue = issue;
        }

        /// <summary>A stream at the given (ascending) intended times.</summary>
        public Lane(long[] times, Action<long, long> issue)
        {
            _times = times;
            Next = times.Length > 0 ? times[0] : long.MaxValue;
            Issue = issue;
        }

        public long K { get; private set; }

        public long Next { get; private set; }

        public Action<long, long> Issue { get; }

        public void Advance()
        {
            K++;
            Next = _times is { } times
                ? K < times.Length ? times[K] : long.MaxValue
                : _origin + (long)(K * _period);
        }
    }
}

/// <summary>The run did not start its traffic: its configuration cannot apply the load (the message says why).</summary>
internal sealed class RunRefusedException(string message) : Exception(message);
