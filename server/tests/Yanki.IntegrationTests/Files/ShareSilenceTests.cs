using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Data;
using Yanki.Core.Files;
using Yanki.Core.Hosting;
using Yanki.Core.Sessions;
using Yanki.Data.Modeling;
using Yanki.Files;
using Yanki.Files.Scanning;
using Yanki.IntegrationTests.Data;
using Yanki.IntegrationTests.Files.Uploads;
using Yanki.IntegrationTests.Host;
using Yanki.Protocol.V1;
using Yanki.Server;
using Yanki.Server.Hosting;
using Yanki.Testing.Realtime;
using Xunit.Abstractions;
using SessionAuthMethod = Yanki.Core.Domain.SessionAuthMethod;

namespace Yanki.IntegrationTests.Files;

/// <summary>
/// M4 (m4-share-silence; docs/m4-measurements.md 12.2): a file server that goes silent while many file requests touch it
/// (downloads opening, uploads opening, parts in flight), on one node of the real composition root (real Kestrel, real
/// WebSockets, real SQL, a local folder as the share made silent at the store's own file system calls,
/// <see cref="SilentShare"/>). Chat (send to ack, arrival at another member), <c>/readyz</c> and <c>/healthz</c> and the
/// thread pool are sampled before, during and after the silence; every file request's answer is timed.
/// </summary>
public sealed class ShareSilenceTests(YankiDatabaseFixture fixture, ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>, IDisposable
{
    private static readonly byte[] Marker = Encoding.ASCII.GetBytes("YANKI-FAKE-HARMFUL-MARKER");

    private readonly string _share = Path.Combine(Path.GetTempPath(), "yanki-tests", "silence-share-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => RoleHost.DeleteDataDirectory(_share);

    /// <summary>
    /// The numbers of the task's parts 1 and 3 for 2, 50 and 200 requests entering a silence as long as the laboratory's
    /// window before the node noticed (20 s), with the shipped share check (every 15 s, 5 s limit). Runs only with
    /// <c>YANKI_FILES_MEASURE=1</c>; <c>YANKI_SILENCE_REQUESTS</c> picks the counts (default <c>2,50,200</c>).
    /// </summary>
    [RequiresSqlServerFact]
    public async Task Measure_file_requests_entering_a_silent_share()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("YANKI_FILES_MEASURE"), "1", StringComparison.Ordinal))
        {
            return;
        }

        string counts = Environment.GetEnvironmentVariable("YANKI_SILENCE_REQUESTS") ?? "2,50,200";
        foreach (int requests in counts.Split(',').Select(static c => int.Parse(c, CultureInfo.InvariantCulture)))
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(6));
            SilenceRun run = await RunAsync(requests, TimeSpan.FromSeconds(20), [], answerLate: false, cts.Token);
            output.WriteLine(run.Describe());
        }
    }

    /// <summary>
    /// The healthy path's cost (part 3), three runs: opening and closing an existing object through the store (a local
    /// folder), and a 100 MiB upload (open, 13 parts, complete) and download through a node. Runs only with
    /// <c>YANKI_FILES_MEASURE=1</c>.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task Measure_the_healthy_path()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("YANKI_FILES_MEASURE"), "1", StringComparison.Ordinal))
        {
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        CancellationToken ct = cts.Token;
        Directory.CreateDirectory(_share);

        // The store alone: open and close one existing object, 20,000 times after 2,000 to warm up.
        var alone = new ShareBlobStore(_share);
        string key = BlobKeys.Temporary(Guid.CreateVersion7());
        await alone.CreateTemporaryAsync(key, ct);
        for (int run = 1; run <= 3; run++)
        {
            for (int i = 0; i < 2_000; i++)
            {
                await (await alone.OpenReadAsync(key, ct)).DisposeAsync();
            }

            const int Calls = 20_000;
            long started = Stopwatch.GetTimestamp();
            for (int i = 0; i < Calls; i++)
            {
                await (await alone.OpenReadAsync(key, ct)).DisposeAsync();
            }

            TimeSpan took = Stopwatch.GetElapsedTime(started);
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"run {run}: open+close {took.TotalMicroseconds / Calls:0.0} us per call ({Calls} calls, {took.TotalMilliseconds:0} ms)"));

            // Many at once: 200 opens and closes started together, until the last is done.
            const int Burst = 200;
            started = Stopwatch.GetTimestamp();
            await Task.WhenAll(Enumerable.Range(0, Burst).Select(_ => Task.Run(
                async () => await (await alone.OpenReadAsync(key, ct)).DisposeAsync(), ct)));
            took = Stopwatch.GetElapsedTime(started);
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"run {run}: {Burst} open+close at once: the last done after {took.TotalMilliseconds:0.0} ms"));

            // One read and one write of 1 MiB on an open handle (m4-share-writes): writes that extend a fresh object (256 MiB),
            // writes over its first MiB, reads of its first and second MiB in turn (from the file cache: the per-call cost is
            // what changed; never from the reader's own window, which holds only the last read).
            string io = BlobKeys.Temporary(Guid.CreateVersion7());
            await alone.CreateTemporaryAsync(io, ct);
            byte[] mib = UploadClient.Content(1024 * 1024, seed: run);
            const int Extending = 256;
            const int Over = 1_000;
            await using (IBlobWriter writer = await alone.OpenWriterAsync(io, ct))
            {
                started = Stopwatch.GetTimestamp();
                for (int i = 0; i < Extending; i++)
                {
                    await writer.WriteAsync((long)i * mib.Length, mib, ct);
                }

                TimeSpan extending = Stopwatch.GetElapsedTime(started);
                for (int i = 0; i < 100; i++)
                {
                    await writer.WriteAsync(0, mib, ct);
                }

                started = Stopwatch.GetTimestamp();
                for (int i = 0; i < Over; i++)
                {
                    await writer.WriteAsync(0, mib, ct);
                }

                TimeSpan over = Stopwatch.GetElapsedTime(started);
                output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"run {run}: 1 MiB write extending {extending.TotalMicroseconds / Extending:0} us per call ({Extending} calls); over existing bytes {over.TotalMicroseconds / Over:0} us per call ({Over} calls)"));
            }

            byte[] into = new byte[mib.Length];
            await using (Stream reader = await alone.OpenReadAsync(io, ct))
            {
                for (int i = 0; i < 100; i++)
                {
                    reader.Position = (i % 2) * (long)mib.Length;
                    await reader.ReadExactlyAsync(into, ct);
                }

                started = Stopwatch.GetTimestamp();
                for (int i = 0; i < Over; i++)
                {
                    reader.Position = (i % 2) * (long)mib.Length;
                    await reader.ReadExactlyAsync(into, ct);
                }

                took = Stopwatch.GetElapsedTime(started);
                output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"run {run}: 1 MiB read {took.TotalMicroseconds / Over:0} us per call ({Over} calls)"));
            }

            Assert.True(await alone.DeleteAsync(io, ct));
        }

        // Through a node: a 100 MiB file up and down.
        await using Node node = await Node.StartAsync(fixture, _share, [], ct);
        Guid[] users = await fixture.CreateUsersAsync(2, $"cost-{Guid.NewGuid().ToString("N")[..6]}-", ct);
        GroupCreateResult created = await fixture.Resolve<IConversationWriter>().CreateGroupAsync(
            new GroupCreateRequest(users[0], Guid.NewGuid(), users[1..], "dosyalar"), ct);
        Guid conversation = created.Conversation!.Id;
        using HttpClient http = await node.HttpAsync(users[0], ct);
        await using Chat chat = await node.ChatAsync(users[0], ct);
        byte[] content = UploadClient.Content(100 * 1024 * 1024, seed: 7);
        int parts = (content.Length + FileContract.PartBytes - 1) / FileContract.PartBytes;
        for (int run = 1; run <= 3; run++)
        {
            long started = Stopwatch.GetTimestamp();
            Guid file = await UploadClient.OpenFileAsync(http, conversation, content.Length, "b.bin", "application/octet-stream");
            for (int part = 1; part <= parts; part++)
            {
                Assert.Equal(204, (await UploadClient.PutPartAsync(http, file, part, UploadClient.Part(content, part), cancellationToken: ct)).Status);
            }

            Assert.Equal(200, (await UploadClient.CompleteAsync(http, file)).Status);
            TimeSpan upload = Stopwatch.GetElapsedTime(started);

            await chat.SendAsync(conversation, string.Empty, [file], ct);
            await WaitAsync(
                async () => await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM attachments WHERE id = @a AND scan_status = 1", ct, Id("@a", file)) == 1,
                ct);
            started = Stopwatch.GetTimestamp();
            using HttpResponseMessage response = await http.GetAsync(
                new Uri($"/api/v1/conversations/{conversation:D}/attachments/{file:D}", UriKind.Relative), HttpCompletionOption.ResponseHeadersRead, ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            long received = 0;
            await using (Stream body = await response.Content.ReadAsStreamAsync(ct))
            {
                byte[] buffer = new byte[256 * 1024];
                int read;
                while ((read = await body.ReadAsync(buffer, ct)) > 0)
                {
                    received += read;
                }
            }

            TimeSpan download = Stopwatch.GetElapsedTime(started);
            Assert.Equal(content.Length, received);
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"run {run}: 100 MiB upload (open, {parts} parts, complete) {upload.TotalMilliseconds:0} ms; download {download.TotalMilliseconds:0} ms"));
        }
    }

    /// <summary>
    /// Part 3's check: 200 file requests enter a silence of 10 s on a node whose share check runs every 5 s with a 2 s limit
    /// (so a call's limit is 2 s). Chat and the readiness answers stay where a healthy share has them (every ack, arrival
    /// and readiness answer within 1 s: two orders of magnitude above their median of 1-2 ms, and an order below what the
    /// build before m4-share-silence showed with 50 and 200 waiting requests, 7-16 s); no thread-pool thread ever waits in
    /// the share, and the store holds at most its request workers and its I/O lane (the default bound each) plus the share
    /// check's own lane; every
    /// file request has its 503 within twice the limit
    /// (a worker, then the call) plus 2 s for the machine; the node comes back by itself. The silence ends with the
    /// blocked calls answering late, so the handles they open must be closed by the store (counted to zero).
    /// </summary>
    [RequiresSqlServerFact]
    public async Task Two_hundred_file_requests_in_a_silent_share_leave_chat_and_readiness_alone()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        SilenceRun run = await RunAsync(
            200,
            TimeSpan.FromSeconds(10),
            ["Yanki:Files:ShareProbeIntervalSeconds=5", "Yanki:Files:ShareProbeTimeoutSeconds=2"],
            answerLate: true,
            cts.Token);
        output.WriteLine(run.Describe());
        AssertTheSilenceStayedInTheStore(run);
    }

    /// <summary>
    /// The same with the door forced open (m4-share-writes): in the silence a read or write on an open handle blocks the
    /// thread that issues it, as a write that extends its file does when Windows completes it synchronously (whether the
    /// SMB client does so toward a silent server was never measured). The parts in flight meet the silence in their writes,
    /// so the issuing calls really block (counted), on the I/O lane; the same bounds hold: no thread-pool thread waits in the
    /// share, the store holds at most twice its bound plus the check's lane, every file request has its 503 in time, the
    /// node recovers.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task Two_hundred_file_requests_in_a_silent_share_whose_writes_block_their_thread_leave_chat_and_readiness_alone()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        SilenceRun run = await RunAsync(
            200,
            TimeSpan.FromSeconds(10),
            ["Yanki:Files:ShareProbeIntervalSeconds=5", "Yanki:Files:ShareProbeTimeoutSeconds=2"],
            answerLate: true,
            cts.Token,
            blockIo: true);
        output.WriteLine(run.Describe());
        Assert.True(run.IoBlocked >= 1, "no write blocked the thread that issued it");

        // The blocked issues held threads of the I/O lane, and the gauge showed them there (lane=io): an issue routed back
        // to the request workers would stay inside the bound above and pass everything else.
        Assert.True(run.IoLaneThreadsMax >= 1, "no thread of the I/O lane was held by a blocked issue");
        Assert.True(
            run.Samples.Pool.Where(p => run.Samples.Phase(p.At) == "silence").Max(p => p.IoWorkers) >= 1,
            "the gauge never showed the I/O lane in use during the silence");
        AssertTheSilenceStayedInTheStore(run);
    }

    private static void AssertTheSilenceStayedInTheStore(SilenceRun run)
    {
        var limit = TimeSpan.FromSeconds(2);
        var bound = TimeSpan.FromSeconds(1);
        Assert.All(run.Answers, a => Assert.Equal(503, a.Status));
        Assert.All(run.Answers, a => Assert.True(a.Took <= (2 * limit) + TimeSpan.FromSeconds(2), $"a {a.Kind} answered after {a.Took.TotalMilliseconds:0} ms"));
        ChatSample[] chat = run.ChatIn("silence").ToArray();
        Assert.True(chat.Length >= 20, $"only {chat.Length} chat messages in the silence");
        Assert.All(chat, c => Assert.True(c.Ack <= bound && c.Arrival is { } arrival && arrival <= bound, $"chat ack {c.Ack.TotalMilliseconds:0} ms, arrival {c.Arrival?.TotalMilliseconds:0} ms"));
        foreach (ConcurrentBag<ProbeSample> probe in new[] { run.Samples.Ready, run.Samples.Health })
        {
            ProbeSample[] during = run.ProbesIn(probe, "silence").ToArray();
            Assert.True(during.Length >= 20, $"only {during.Length} readiness answers in the silence");
            Assert.All(during, p => Assert.True(p.Status == 200 && p.Took <= bound, $"readiness {p.Status} after {p.Took.TotalMilliseconds:0} ms"));
        }

        // The silent store holds at most the request workers' bound (the default) and as many on the I/O lane, plus the
        // share check's own lane.
        int workers = new Core.Configuration.FilesOptions().ShareCallWorkers;
        Assert.Equal(0, run.PoolThreadsBlocked);
        Assert.InRange(run.MaxBlocked, 1, (2 * workers) + ShareBlobStore.CheckLaneWorkers);
        Assert.InRange(run.WorkerThreadsMax, 1, workers);
        Assert.InRange(run.IoLaneThreadsMax, 0, workers);
        Assert.InRange(run.CheckLaneThreadsMax, 0, ShareBlobStore.CheckLaneWorkers);

        // The laboratory reads the store's workers in use from the node's own meter (D4): the gauge the host builds shows the
        // silent share holding the request workers, the I/O lane at most its bound, and the check's lane at most its one worker.
        PoolSample[] silent = run.Samples.Pool.Where(p => run.Samples.Phase(p.At) == "silence").ToArray();
        Assert.InRange(silent.Max(p => p.RequestWorkers), 1, workers);
        Assert.InRange(silent.Max(p => p.IoWorkers), 0, workers);
        Assert.InRange(silent.Max(p => p.CheckWorkers), 0, ShareBlobStore.CheckLaneWorkers);
        Assert.Equal((HttpStatusCode.OK, 201), (run.DownloadAfter, run.OpenAfter));
    }

    private async Task<SilenceRun> RunAsync(int requests, TimeSpan silenceLength, string[] settings, bool answerLate, CancellationToken ct, bool blockIo = false)
    {
        using var silence = new SilentShare();
        await using Node node = await Node.StartAsync(fixture, _share, settings, ct);
        var store = (ShareBlobStore)node.App.Services.GetRequiredService<IBlobStore>();
        store.Hook = silence;
        IFileShareStatus status = node.App.Services.GetRequiredService<IFileShareStatus>();

        int downloads = (requests + 2) / 3;
        int opens = (requests + 1) / 3;
        int parts = requests / 3;

        // Alice sends chat, Bob reads it and downloads; three uploaders hold the opens and the parts (100 unbound each).
        Guid[] users = await fixture.CreateUsersAsync(5, $"silence-{requests}-{Guid.NewGuid().ToString("N")[..6]}-", ct);
        GroupCreateResult created = await fixture.Resolve<IConversationWriter>().CreateGroupAsync(
            new GroupCreateRequest(users[0], Guid.NewGuid(), users[1..], "dosyalar"), ct);
        Guid conversation = created.Conversation!.Id;
        var http = new List<HttpClient>();
        try
        {
            foreach (Guid user in users)
            {
                http.Add(await node.HttpAsync(user, ct));
            }

            HttpClient bobHttp = http[1];
            HttpClient[] uploaders = [http[2], http[3], http[4]];
            await using Chat alice = await node.ChatAsync(users[0], ct);
            await using Chat bob = await node.ChatAsync(users[1], ct);

            // A clean file to download in the silence.
            byte[] content = UploadClient.Content(64 * 1024, seed: 1);
            Guid file = await OpenUploadAsync(status, http[0], conversation, content.Length, "a.bin", ct);
            Assert.Equal(204, (await OnHealthyShareAsync(status, () => UploadClient.PutPartAsync(http[0], file, 1, content, cancellationToken: ct), ct)).Status);
            Assert.Equal(200, (await OnHealthyShareAsync(status, () => UploadClient.CompleteAsync(http[0], file), ct)).Status);
            await alice.SendAsync(conversation, "dosya", [file], ct);
            await WaitAsync(
                async () => await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM attachments WHERE id = @a AND scan_status = 1", ct, Id("@a", file)) == 1,
                ct);
            string download = $"/api/v1/conversations/{conversation:D}/attachments/{file:D}";
            Assert.Equal(200, (await OnHealthyShareAsync(status, () => UploadClient.SendAsync(bobHttp, "GET", download), ct)).Status);

            // The uploads whose parts will be in flight.
            var uploads = new List<(HttpClient Http, Guid Id, byte[] Part)>();
            for (int i = 0; i < parts; i++)
            {
                HttpClient uploader = uploaders[i % uploaders.Length];
                byte[] part = UploadClient.Content(1024 * 1024, seed: 100 + i);
                uploads.Add((uploader, await OpenUploadAsync(status, uploader, conversation, part.Length, "p.bin", ct), part));
            }

            var clock = Stopwatch.StartNew();
            var samples = new Samples(clock);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var anonymous = new HttpClient { BaseAddress = RoleHost.ClientAddress(node.App), Timeout = TimeSpan.FromSeconds(60) };
            Task pumps = Task.WhenAll(alice.PumpAsync(stop.Token), bob.PumpAsync(stop.Token));
            Task chat = ChatLoopAsync(alice, bob, conversation, samples, stop.Token);
            Task ready = ProbeLoopAsync(anonymous, "/readyz", samples.Ready, samples, stop.Token);
            Task health = ProbeLoopAsync(anonymous, "/healthz", samples.Health, samples, stop.Token);
            using var gauge = new WorkersGauge(node.App.Services.GetRequiredService<IMeterFactory>());
            var sampler = new Thread(() => samples.SamplePool(silence, gauge, stop.Token)) { IsBackground = true, Name = "silence-sampler" };
            sampler.Start();

            // Before: three seconds of a healthy share.
            await Task.Delay(TimeSpan.FromSeconds(3), ct);

            // The parts in flight: each upload's writer is open and its body waits, so its write meets the silence. Last before
            // the silence: Kestrel cuts a body that brings nothing for about 5 s.
            HeldParts held = await HoldPartsAsync(silence, store, status, uploads, ct);

            // The silence: the parts' bodies go on, and the downloads and the upload opens arrive at once.
            samples.SilenceStarted = clock.Elapsed;
            silence.Begin(blockIo);
            held.Bodies.SetResult();
            var answers = new List<Task<FileAnswer>>(held.Answers);
            for (int i = 0; i < downloads; i++)
            {
                answers.Add(TimeAsync("download", () => bobHttp.GetAsync(new Uri(download, UriKind.Relative), ct)));
            }

            for (int i = 0; i < opens; i++)
            {
                HttpClient uploader = uploaders[i % uploaders.Length];
                answers.Add(TimeAsync("open", () => uploader.PostAsync(
                    new Uri("/api/v1/uploads", UriKind.Relative),
                    new StringContent($$"""{"conversationId":"{{conversation:D}}","name":"o.bin","mediaType":"application/octet-stream","size":"1000"}""", Encoding.UTF8, "application/json"),
                    ct)));
            }

            await Task.Delay(silenceLength, ct);
            silence.End(answerLate);
            samples.SilenceEnded = clock.Elapsed;
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
            await stop.CancelAsync();
            await IgnoreCancellation(Task.WhenAll(pumps, chat, ready, health));
            sampler.Join();

            FileAnswer[] answered = await Task.WhenAll(answers).WaitAsync(TimeSpan.FromMinutes(2), ct);

            // The node comes back by itself: a check passes, a download and an open succeed.
            await WaitAsync(() => Task.FromResult(status.IsAvailable && status.State == FileShareState.Available), ct);
            var after = (HttpStatusCode)(await OnHealthyShareAsync(status, () => UploadClient.SendAsync(bobHttp, "GET", download), ct)).Status;
            UploadClient.Answer reopened = await OnHealthyShareAsync(
                status,
                () => UploadClient.OpenAsync(uploaders[0], new { conversationId = conversation, name = "r.bin", mediaType = "application/octet-stream", size = "1000" }),
                ct);

            // Every handle the store opened is closed again, also those of calls that answered after their callers left.
            await WaitAsync(() => Task.FromResult(store.OpenHandles == 0 && store.Workers.Busy == 0), ct);

            return new SilenceRun(
                requests, silenceLength, samples, answered, silence.MaxBlocked, silence.PoolThreadsBlocked, after, reopened.Status, store.Workers.MaxThreads, store.IoLane.MaxThreads, store.CheckLane.MaxThreads, silence.IoBlocked);
        }
        finally
        {
            foreach (HttpClient client in http)
            {
                client.Dispose();
            }
        }
    }

    /// <summary>
    /// A file request outside the silence. The node's 2 s limit runs on the real clock, so one store call or check that a slow
    /// machine holds longer closes the door until the next check: a 503 is then tried again once the node says the share is
    /// available, at most <see cref="HealthyShareAttempts"/> times in all, each retry written to stderr. The last answer is
    /// returned whatever it is, so a node that keeps answering 503 fails its assertion.
    /// </summary>
    private static async Task<UploadClient.Answer> OnHealthyShareAsync(IFileShareStatus status, Func<Task<UploadClient.Answer>> send, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            UploadClient.Answer answer;
            try
            {
                answer = await send();
            }
            catch (HttpRequestException) when (!status.IsAvailable)
            {
                // A read over the limit after the answer's headers cuts the body.
                answer = new UploadClient.Answer(503, string.Empty);
            }

            if (answer.Status != 503 || attempt == HealthyShareAttempts)
            {
                return answer;
            }

            await NoteRetryAsync("a file request answered 503", attempt);
            await WaitAsync(() => Task.FromResult(status.IsAvailable), ct);
        }
    }

    private const int HealthyShareAttempts = 3;

    private static Task NoteRetryAsync(string what, int attempt) => Console.Error.WriteLineAsync(string.Create(
        CultureInfo.InvariantCulture,
        $"{DateTime.UtcNow:O} WARNING: ShareSilenceTests, outside the silence: {what} (attempt {attempt} of at most {HealthyShareAttempts}), tried again"));

    private static async Task<Guid> OpenUploadAsync(IFileShareStatus status, HttpClient http, Guid conversation, int size, string name, CancellationToken ct)
    {
        UploadClient.Answer answer = await OnHealthyShareAsync(
            status,
            () => UploadClient.OpenAsync(http, new { conversationId = conversation, name, mediaType = "application/octet-stream", size = size.ToString(CultureInfo.InvariantCulture) }),
            ct);
        Assert.True(answer.Status == 201, $"open: {answer.Status} {answer.Body}");
        return answer.Upload.GetProperty("id").GetGuid();
    }

    /// <summary>
    /// Sends the parts whose bodies wait, and returns when every writer is open on the node and the share is still available. A
    /// part refused with 503 on a slow machine (<see cref="OnHealthyShareAsync"/>) never opens its writer, and its client reads
    /// no answer before its body has gone: when that is not so within 3 s, the parts are cancelled and all of them are sent again.
    /// </summary>
    private static async Task<HeldParts> HoldPartsAsync(
        SilentShare silence, ShareBlobStore store, IFileShareStatus status, List<(HttpClient Http, Guid Id, byte[] Part)> uploads, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            await WaitAsync(() => Task.FromResult(status.IsAvailable && store.OpenHandles == 0 && store.Workers.Busy == 0), ct);
            var bodies = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            int writersBefore = silence.WritersOpened;
            List<Task<FileAnswer>> answers = uploads.ConvertAll(u => PutHeldAsync(u.Http, u.Id, u.Part, bodies.Task, cancel.Token));
            long started = Stopwatch.GetTimestamp();
            int opened;
            while ((opened = silence.WritersOpened - writersBefore) < uploads.Count && Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(3))
            {
                await Task.Delay(20, ct);
            }

            if (opened >= uploads.Count && status.IsAvailable)
            {
                return new HeldParts(bodies, answers);
            }

            string found = $"{opened} of {uploads.Count} parts had their writer open, the share {status.State}";
            Assert.True(attempt < HealthyShareAttempts, $"{found}, after {attempt} attempts");
            await NoteRetryAsync(found, attempt);
            await cancel.CancelAsync();
            bodies.SetResult();
            foreach (Task<FileAnswer> answer in answers)
            {
                await IgnoreCancellation(answer);
            }
        }
    }

    private static async Task IgnoreCancellation(Task task)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
        }
        catch (WebSocketException)
        {
        }
    }

    private static async Task<FileAnswer> TimeAsync(string kind, Func<Task<HttpResponseMessage>> send)
    {
        long started = Stopwatch.GetTimestamp();
        using HttpResponseMessage response = await send();
        return new FileAnswer(kind, (int)response.StatusCode, Stopwatch.GetElapsedTime(started));
    }

    /// <summary>A part whose headers go now and whose body waits for <paramref name="go"/>; timed from the release.</summary>
    private static async Task<FileAnswer> PutHeldAsync(HttpClient http, Guid upload, byte[] part, Task go, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, new Uri($"/api/v1/uploads/{upload:D}/parts/1", UriKind.Relative))
        {
            Content = new HeldContent(part, go),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.TryAddWithoutValidation("Content-Digest", UploadClient.Digest(part));
        Task<HttpResponseMessage> sending = http.SendAsync(request, ct);
        await go;
        long started = Stopwatch.GetTimestamp();
        using HttpResponseMessage response = await sending;
        return new FileAnswer("part", (int)response.StatusCode, Stopwatch.GetElapsedTime(started));
    }

    /// <summary>Alice sends a text message every 200 ms and waits for its ack; Bob's arrival is read from his pump.</summary>
    private static async Task ChatLoopAsync(Chat alice, Chat bob, Guid conversation, Samples samples, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TimeSpan at = samples.Clock.Elapsed;
            long started = Stopwatch.GetTimestamp();
            Ack ack;
            try
            {
                ack = await alice.SendAsync(conversation, "m", [], ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            TimeSpan acked = Stopwatch.GetElapsedTime(started);
            TimeSpan? arrived = null;
            try
            {
                long arrival = await bob.ArrivalAsync(ack.Id, ct).WaitAsync(TimeSpan.FromSeconds(60), ct);
                arrived = Stopwatch.GetElapsedTime(started, arrival);
            }
            catch (OperationCanceledException)
            {
            }

            samples.Chat.Add(new ChatSample(at, acked, arrived));
            await IgnoreCancellation(Task.Delay(200, ct));
        }
    }

    private static async Task ProbeLoopAsync(HttpClient http, string path, ConcurrentBag<ProbeSample> into, Samples samples, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TimeSpan at = samples.Clock.Elapsed;
            long started = Stopwatch.GetTimestamp();
            try
            {
                using HttpResponseMessage response = await http.GetAsync(new Uri(path, UriKind.Relative), ct);
                into.Add(new ProbeSample(at, Stopwatch.GetElapsedTime(started), (int)response.StatusCode));
            }
            catch (OperationCanceledException)
            {
                return;
            }

            await IgnoreCancellation(Task.Delay(200, ct));
        }
    }

    private static async Task WaitAsync(Func<Task<bool>> condition, CancellationToken ct)
    {
        while (!await condition())
        {
            await Task.Delay(100, ct);
        }
    }

    private static SqlParameter Id(string name, Guid id) => new(name, System.Data.SqlDbType.Binary, 16) { Value = MessageIdStorage.ToBytes(id) };

    /// <summary>A file request's answer.</summary>
    private sealed record FileAnswer(string Kind, int Status, TimeSpan Took);

    /// <summary>The parts in flight: <paramref name="Bodies"/> lets their bodies go.</summary>
    private sealed record HeldParts(TaskCompletionSource Bodies, List<Task<FileAnswer>> Answers);

    private sealed record ChatSample(TimeSpan At, TimeSpan Ack, TimeSpan? Arrival);

    private sealed record ProbeSample(TimeSpan At, TimeSpan Took, int Status);

    /// <summary>Reads <see cref="ShareBlobStore.WorkersInUseInstrument"/> of one node (its own meter factory), by lane.</summary>
    private sealed class WorkersGauge : IDisposable
    {
        private readonly MeterListener _listener = new();
        private int _requests = -1;
        private int _io = -1;
        private int _check = -1;

        public WorkersGauge(IMeterFactory node)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Scope == node && instrument.Name == ShareBlobStore.WorkersInUseInstrument)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<int>((_, value, tags, _) =>
            {
                foreach (KeyValuePair<string, object?> tag in tags)
                {
                    if (tag.Key == "lane")
                    {
                        if ((string?)tag.Value == "requests")
                        {
                            _requests = value;
                        }
                        else if ((string?)tag.Value == "io")
                        {
                            _io = value;
                        }
                        else
                        {
                            _check = value;
                        }
                    }
                }
            });
            _listener.Start();
        }

        /// <summary>The gauge now; -1 for a lane it did not report.</summary>
        public (int Requests, int Io, int Check) Read()
        {
            _requests = -1;
            _io = -1;
            _check = -1;
            _listener.RecordObservableInstruments();
            return (_requests, _io, _check);
        }

        public void Dispose() => _listener.Dispose();
    }

    private sealed record PoolSample(TimeSpan At, int Threads, long Queue, int ProcessThreads, int Blocked, int RequestWorkers, int IoWorkers, int CheckWorkers);

    /// <summary>Everything sampled in one run, on one clock.</summary>
    private sealed class Samples(Stopwatch clock)
    {
        public Stopwatch Clock => clock;

        public TimeSpan SilenceStarted { get; set; } = TimeSpan.MaxValue;

        public TimeSpan SilenceEnded { get; set; } = TimeSpan.MaxValue;

        public ConcurrentBag<ChatSample> Chat { get; } = [];

        public ConcurrentBag<ProbeSample> Ready { get; } = [];

        public ConcurrentBag<ProbeSample> Health { get; } = [];

        public ConcurrentBag<PoolSample> Pool { get; } = [];

        /// <summary>On its own thread (not the pool's): the pool, the process's threads and the share's blocked threads every 100 ms.</summary>
        public void SamplePool(SilentShare silence, WorkersGauge gauge, CancellationToken ct)
        {
            using var process = Process.GetCurrentProcess();
            while (!ct.IsCancellationRequested)
            {
                process.Refresh();
                (int requestWorkers, int ioWorkers, int checkWorkers) = gauge.Read();
                Pool.Add(new PoolSample(clock.Elapsed, ThreadPool.ThreadCount, ThreadPool.PendingWorkItemCount, process.Threads.Count, silence.Blocked, requestWorkers, ioWorkers, checkWorkers));
                ct.WaitHandle.WaitOne(100);
            }
        }

        public string Phase(TimeSpan at) => at < SilenceStarted ? "before" : at < SilenceEnded ? "silence" : "after";
    }

    private sealed record SilenceRun(
        int Requests,
        TimeSpan SilenceLength,
        Samples Samples,
        FileAnswer[] Answers,
        int MaxBlocked,
        int PoolThreadsBlocked,
        HttpStatusCode DownloadAfter,
        int OpenAfter,
        int WorkerThreadsMax,
        int IoLaneThreadsMax,
        int CheckLaneThreadsMax,
        int IoBlocked)
    {
        public IEnumerable<ChatSample> ChatIn(string phase) => Samples.Chat.Where(c => Samples.Phase(c.At) == phase);

        public IEnumerable<ProbeSample> ProbesIn(ConcurrentBag<ProbeSample> bag, string phase) => bag.Where(p => Samples.Phase(p.At) == phase);

        public string Describe()
        {
            var text = new StringBuilder();
            text.Append(CultureInfo.InvariantCulture, $"== {Requests} file requests, silence {SilenceLength.TotalSeconds:0} s, {Environment.ProcessorCount} logical processors ==\n");
            foreach (string phase in new[] { "before", "silence", "after" })
            {
                ChatSample[] chat = ChatIn(phase).ToArray();
                text.Append(CultureInfo.InvariantCulture, $"{phase,-8} chat n={chat.Length} ack {Stats(chat.Select(c => c.Ack))} arrival {Stats(chat.Where(c => c.Arrival is not null).Select(c => c.Arrival!.Value))} lost={chat.Count(c => c.Arrival is null)}\n");
                text.Append(CultureInfo.InvariantCulture, $"{phase,-8} readyz {Probe(ProbesIn(Samples.Ready, phase))} healthz {Probe(ProbesIn(Samples.Health, phase))}\n");
                PoolSample[] pool = Samples.Pool.Where(p => Samples.Phase(p.At) == phase).ToArray();
                if (pool.Length > 0)
                {
                    text.Append(CultureInfo.InvariantCulture, $"{phase,-8} pool threads max {pool.Max(p => p.Threads)} (first {pool.MinBy(p => p.At)!.Threads}), queue max {pool.Max(p => p.Queue)}, process threads max {pool.Max(p => p.ProcessThreads)}, share-blocked threads max {pool.Max(p => p.Blocked)}, store workers in use (gauge) max {pool.Max(p => p.RequestWorkers)} requests, {pool.Max(p => p.IoWorkers)} io and {pool.Max(p => p.CheckWorkers)} check\n");
                }
            }

            foreach (IGrouping<string, FileAnswer> kind in Answers.GroupBy(a => a.Kind))
            {
                string statuses = string.Join(' ', kind.GroupBy(a => a.Status).OrderBy(g => g.Key).Select(g => $"{g.Key}x{g.Count()}"));
                text.Append(CultureInfo.InvariantCulture, $"file {kind.Key,-8} n={kind.Count()} {statuses} answer {Stats(kind.Select(a => a.Took))}\n");
            }

            text.Append(CultureInfo.InvariantCulture, $"share: threads blocked at once max {MaxBlocked}, of the blocked calls on pool threads {PoolThreadsBlocked}, store worker threads max {WorkerThreadsMax} (requests), {IoLaneThreadsMax} (the I/O lane) and {CheckLaneThreadsMax} (the check's lane), reads and writes that blocked their issuing thread {IoBlocked}; after: download {(int)DownloadAfter}, open {OpenAfter}\n");
            return text.ToString();
        }

        private static string Probe(IEnumerable<ProbeSample> samples)
        {
            ProbeSample[] all = samples.ToArray();
            return $"n={all.Length} non-200={all.Count(p => p.Status != 200)} {Stats(all.Select(p => p.Took))}";
        }

        internal static string Stats(IEnumerable<TimeSpan> values)
        {
            double[] ms = values.Select(v => v.TotalMilliseconds).Order().ToArray();
            if (ms.Length == 0)
            {
                return "-";
            }

            double At(double q) => ms[Math.Min(ms.Length - 1, (int)Math.Ceiling(q * ms.Length) - 1)];
            return string.Create(CultureInfo.InvariantCulture, $"median {At(0.5):0.0} p95 {At(0.95):0.0} max {ms[^1]:0.0} ms");
        }
    }

    /// <summary>A body whose headers leave at once and whose bytes wait for a signal.</summary>
    private sealed class HeldContent(byte[] bytes, Task go) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.FlushAsync();
            await go;
            await stream.WriteAsync(bytes);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = bytes.Length;
            return true;
        }
    }

    /// <summary>One chat connection: a pump keeps acks by request id and arrivals by message id, with their times.</summary>
    private sealed class Chat(RealtimeTestClient client) : IAsyncDisposable
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource<Ack>> _acks = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, TaskCompletionSource<long>> _arrivals = new(StringComparer.Ordinal);
        private bool _pumping;

        public async Task<Ack> SendAsync(Guid conversation, string body, Guid[] attachments, CancellationToken ct)
        {
            string rid = Guid.NewGuid().ToString("D");
            var send = new SendMessage { ConversationId = conversation.ToString("D"), ClientMsgId = Guid.NewGuid().ToString("D"), Body = body };
            send.AttachmentIds.AddRange(attachments.Select(static a => a.ToString("D")));
            TaskCompletionSource<Ack> answer = _acks.GetOrAdd(rid, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
            await client.SendAsync(new ClientFrame { Rid = rid, SendMessage = send }, ct);
            if (!_pumping)
            {
                // Before the pump runs: read until this answer.
                while (!answer.Task.IsCompleted)
                {
                    Route(await client.ExpectFrameAsync(ct));
                }
            }

            return await answer.Task.WaitAsync(TimeSpan.FromSeconds(60), ct);
        }

        public Task<long> ArrivalAsync(string messageId, CancellationToken ct) =>
            _arrivals.GetOrAdd(messageId, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task.WaitAsync(ct);

        public async Task PumpAsync(CancellationToken ct)
        {
            _pumping = true;
            while (!ct.IsCancellationRequested)
            {
                Route(await client.ExpectFrameAsync(ct));
            }
        }

        public ValueTask DisposeAsync() => client.DisposeAsync();

        private void Route(ServerFrame frame)
        {
            long now = Stopwatch.GetTimestamp();
            switch (frame.BodyCase)
            {
                case ServerFrame.BodyOneofCase.Ack:
                    _acks.GetOrAdd(frame.Ack.Rid, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult(frame.Ack);
                    break;
                case ServerFrame.BodyOneofCase.Error:
                    _acks.GetOrAdd(frame.Error.Rid, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously))
                        .TrySetException(new InvalidOperationException($"error {frame.Error.Code}"));
                    break;
                case ServerFrame.BodyOneofCase.MessageAppended:
                    _arrivals.GetOrAdd(frame.MessageAppended.Message.Id, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult(now);
                    break;
            }
        }
    }

    /// <summary>The fake scanner: "harmful" when the buffer holds <see cref="Marker"/>, otherwise no detection.</summary>
    private sealed class FakeScanner : IMalwareScanner
    {
        public static readonly ScannerProvider Provider = new("{00000000-0000-0000-0000-0000000000AB} Fake provider", "1.0.0.0 fake.dll");

        public ScannerProvider? ReadProvider() => Provider;

        public ScanResult Scan(ScanBuffer buffer, string contentName)
        {
            byte[] block = new byte[1 << 20];
            long overlap = Marker.Length - 1;
            for (long offset = 0; offset < buffer.Length; offset += block.Length - overlap)
            {
                int count = (int)Math.Min(block.Length, buffer.Length - offset);
                buffer.Read(offset, block, 0, count);
                if (block.AsSpan(0, count).IndexOf(Marker) >= 0)
                {
                    return new ScanResult(ScanVerdict.Malware, 0, AmsiResults.Detected);
                }

                if (offset + count >= buffer.Length)
                {
                    break;
                }
            }

            return new ScanResult(ScanVerdict.NoDetection, 0, AmsiResults.NotDetected);
        }
    }

    private sealed class FakeSample : IScannerTestSample
    {
        public byte[] CreateBytes() => (byte[])Marker.Clone();
    }

    /// <summary>One node (api, worker) of the real composition root on the fixture's database and the test's share.</summary>
    private sealed class Node : IAsyncDisposable
    {
        private readonly string _directory;

        private Node(WebApplication app, string directory)
        {
            App = app;
            _directory = directory;
        }

        public WebApplication App { get; }

        public static async Task<Node> StartAsync(YankiDatabaseFixture fixture, string share, string[] settings, CancellationToken ct)
        {
            Directory.CreateDirectory(share);
            string directory = Path.Combine(Path.GetTempPath(), "yanki-tests", "silence-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var arguments = new HostStartupArguments(
                ConfigFile: null,
                Roles: "api,worker",
                Urls: ["http://127.0.0.1:0"],
                Settings:
                [
                    $"Yanki:Database:ConnectionString={fixture.ConnectionString}",
                    "Yanki:Database:MigrateOnStartup=false",
                    "Yanki:Database:CommandTimeoutSeconds=30",
                    $"Yanki:Node:Id=silence-{Guid.NewGuid().ToString("N")[..8]}",
                    $"Yanki:Files:ShareUnc={share}",
                    "Yanki:Server:AllowInsecureHttp=true",
                    "Yanki:Server:Certificate:Source=DevCert",
                    "Yanki:Server:DrainSeconds=0",
                    "Yanki:Realtime:AllowDevTokens=false",
                    "Yanki:Logging:Console=false",
                    "Yanki:Logging:EventLog=false",
                    "Yanki:Logging:MinimumLevel=Warning",
                    $"Yanki:Logging:Directory={Path.Combine(directory, "logs")}",
                    $"Yanki:Search:IndexDirectory={Path.Combine(directory, "search")}",
                    .. settings,
                ],
                HostSettings: ["--environment", "Production"])
            {
                DataDirectory = directory,
            };

            WebApplicationBuilder builder = YankiHostFactory.CreateBuilder(arguments);
            builder.Services.AddSingleton<IMalwareScanner, FakeScanner>();
            builder.Services.AddSingleton<IScannerTestSample, FakeSample>();
            Modules.AddModules(builder);
            FeatureLevelTestHost.UseFeatureLevel(builder.Services, NodeFeatureLevel.M4);
            builder.Services.AddHostedService<DrainHostedService>();

            WebApplication app = builder.Build();
            YankiHostFactory.ValidateStartup(app);
            YankiHostFactory.ConfigureApplication(app);
            Modules.MapModules(app);
            try
            {
                ProofAttempt attempt = await app.Services.GetRequiredService<ScannerProofAction>().RunAsync(ct);
                Assert.True(attempt.Detected, attempt.Message);
                await app.StartAsync(ct);
            }
            catch
            {
                await app.DisposeAsync();
                RoleHost.DeleteDataDirectory(directory);
                throw;
            }

            return new Node(app, directory);
        }

        public async Task<string> TokenAsync(Guid userId, CancellationToken ct) =>
            (await App.Services.GetRequiredService<ISessionIssuer>().IssueAsync(
                new SessionIssueRequest(userId, SessionAuthMethod.LdapBind, DeviceId: null, RemoteAddress: null, UserAgent: null), ct)).Token;

        public async Task<HttpClient> HttpAsync(Guid userId, CancellationToken ct)
        {
            var client = new HttpClient { BaseAddress = RoleHost.ClientAddress(App), Timeout = TimeSpan.FromSeconds(120) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(userId, ct));
            return client;
        }

        public async Task<Chat> ChatAsync(Guid userId, CancellationToken ct)
        {
            string token = await TokenAsync(userId, ct);
            var socket = new ClientWebSocket();
            await socket.ConnectAsync(new UriBuilder(RoleHost.ClientAddress(App)) { Scheme = "ws", Path = "/ws" }.Uri, ct);
            var client = new RealtimeTestClient(socket);
            await client.HandshakeAsync(token, ct);
            return new Chat(client);
        }

        public async ValueTask DisposeAsync()
        {
            await App.StopAsync(CancellationToken.None);
            await App.DisposeAsync();
            RoleHost.DeleteDataDirectory(_directory);
        }
    }
}
