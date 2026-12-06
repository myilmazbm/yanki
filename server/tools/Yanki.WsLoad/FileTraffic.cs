using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Yanki.WsLoad;

/// <summary>
/// M4 line 8's file traffic (docs/load-tools.md "M4 eklemeleri"; docs/m4-plan.md, wave 3): the file messages of the
/// steady window and the upload phase. Both do what a client does on the wire (docs/protocol.md "Yükleme (T8)"): open an
/// upload, send every part of the announced size with its SHA-256 in <c>Content-Digest</c>, complete, and bind the upload
/// with a <c>SendMessage</c> carrying <c>attachmentIds</c>; a part that failed in transit is sent again only after the
/// upload's state said it is missing. The upload phase's bytes are paced on the wire: each slot is a byte clock of
/// <see cref="LoadOptions.UploadBytesPerSecond"/>, and a 64 KiB block is written only at its due moment, released by a
/// dedicated high-resolution clock thread (<see cref="ReleaseClock"/>).
/// </summary>
internal sealed class FileTraffic : IAsyncDisposable
{
    /// <summary>The block a paced part is written in.</summary>
    public const int BlockBytes = 64 * 1024;

    /// <summary>
    /// How long a slot waits after a failed upload before its next open (an open that fails at once, e.g. 503 while the
    /// share is unavailable, would otherwise loop at loopback speed against the measured node).
    /// </summary>
    public static readonly TimeSpan FailurePause = TimeSpan.FromSeconds(1);

    private const string Placeholder = "LEHV6nWB2yk8pyo0adR*.7kCMdnj";

    private readonly LoadOptions _options;
    private readonly RunContext _context;
    private readonly FileMetrics _metrics;
    private readonly ReleaseClock _clock;
    private readonly ThreadPoolProbe _pool;
    private readonly ConcurrentDictionary<long, byte> _busy = new();
    private readonly CancellationTokenSource _stop = new();
    private VirtualClient[] _fanoutSenders = [];
    private VirtualClient[] _chatSenders = [];
    private Task _phase = Task.CompletedTask;
    private long _inFlightFileMessages;
    private long _sequence;
    private int _uploaderCursor;

    public FileTraffic(LoadOptions options, RunContext context, FileMetrics metrics)
    {
        _options = options;
        _context = context;
        _metrics = metrics;
        _clock = new ReleaseClock(at => metrics.PhaseOf(at) == FileMetrics.InPhase);
        metrics.PacerLateness = _clock.Lateness;
        metrics.ClockTickLateness = _clock.TickLateness;
        metrics.ClockStalls = _clock.StallsSnapshot;
        _pool = new ThreadPoolProbe(counts: at => metrics.PhaseOf(at) == FileMetrics.InPhase);
        metrics.ThreadPoolLateness = _pool.Lateness;
        metrics.ThreadPoolStalls = _pool.StallsSnapshot;
    }

    /// <summary>The share of file messages that go to the fan-out channel (the base streams' proportion).</summary>
    public static double FanoutShare(LoadOptions options)
    {
        double fanout = options.HasFanout ? options.FanoutRate : 0;
        double chat = options.HasChat ? options.ChatRate : 0;
        return fanout + chat <= 0 ? 0 : fanout / (fanout + chat);
    }

    /// <summary>
    /// Whether the <paramref name="k"/>-th file message goes to the fan-out channel: an even spread of the share
    /// (exactly <c>⌊n · share⌋</c> of the first n), not a random draw.
    /// </summary>
    public static bool IsFanout(long k, double share) => Math.Floor((k + 1) * share) > Math.Floor(k * share);

    /// <summary>Starts with the traffic: the senders the base streams use, and the upload phase at its moment.</summary>
    public void Start(VirtualClient[] fanoutSenders, VirtualClient[] chatSenders)
    {
        _fanoutSenders = fanoutSenders;
        _chatSenders = chatSenders;
        if (_metrics.HasPhase)
        {
            // The thread-pool probe runs for the whole traffic (until the file traffic is disposed); its stalls are
            // cut by the phase's window in the report.
            _pool.Start();
            _phase = Task.Run(() => PhaseAsync(_stop.Token));
        }
    }

    /// <summary>One file message of the open-loop lane (on the pacer thread: hands the work to the thread pool).</summary>
    public void Issue(long intended, long k)
    {
        bool fanout = _fanoutSenders.Length > 0 && _context.FanoutConversation != Guid.Empty && IsFanout(k, FanoutShare(_options));
        StreamKind stream = fanout ? StreamKind.FileFanout : StreamKind.FileChat;
        VirtualClient? sender;
        Guid conversation;
        if (fanout)
        {
            sender = _fanoutSenders[(int)(k % _fanoutSenders.Length)];
            conversation = _context.FanoutConversation;
        }
        else if (_chatSenders.Length > 0)
        {
            sender = _chatSenders[Random.Shared.Next(_chatSenders.Length)];
            Guid[] targets = sender.ChatTargets;
            conversation = targets[Random.Shared.Next(targets.Length)];
        }
        else
        {
            return;
        }

        bool connected = sender.Welcomed;
        RunMetrics metrics = _context.Metrics;
        if (metrics.InSteady(intended))
        {
            StreamMetrics counters = metrics.Streams[(int)stream];
            Interlocked.Increment(ref counters.Scheduled);
            if (!connected)
            {
                Interlocked.Increment(ref counters.SkippedDisconnected);
            }
        }

        if (connected)
        {
            Interlocked.Increment(ref _inFlightFileMessages);
            ThreadPool.UnsafeQueueUserWorkItem(
                static state => _ = state.Self.FileMessageAsync(state.Sender, state.Conversation, state.Stream, state.Intended),
                (Self: this, Sender: sender, Conversation: conversation, Stream: stream, Intended: intended),
                preferLocal: false);
        }
    }

    /// <summary>After the traffic stopped: waits (at most <paramref name="limit"/>) for the file messages and uploads still going.</summary>
    public async Task DrainAsync(TimeSpan limit, CancellationToken cancellationToken)
    {
        long deadline = Stopwatch.GetTimestamp() + Ticks.Of(limit);
        while (Stopwatch.GetTimestamp() < deadline && (Interlocked.Read(ref _inFlightFileMessages) > 0 || !_phase.IsCompleted))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
        }

        if (!_phase.IsCompleted)
        {
            // Still not done: the run says so (an upload bound after its window is the failed check
            // files.upload.boundInWindow, invalid only when the generator was late); nothing waits for ever.
            await _stop.CancelAsync();
            await Task.WhenAny(_phase, Task.Delay(TimeSpan.FromSeconds(20), cancellationToken));
        }

        _metrics.FileMessagesUnfinished = Interlocked.Read(ref _inFlightFileMessages);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _clock.Dispose();
        _pool.Dispose();
        _stop.Dispose();
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A failed file message is counted by its stage, never fatal to the run.")]
    private async Task FileMessageAsync(VirtualClient sender, Guid conversation, StreamKind stream, long intended)
    {
        RunMetrics metrics = _context.Metrics;
        string stage = "open";
        UploadClient? fileUpload = null;
        UploadClient? thumbnailUpload = null;
        try
        {
            ChatHttp http = _context.HttpFor(sender.Endpoint);
            fileUpload = new UploadClient(http, sender.Token, _metrics);
            byte[] file = new byte[_options.FileBytes];
            Random.Shared.NextBytes(file);
            stage = "file";
            Guid fileId = await fileUpload.RunAsync(
                OpenFileBody(conversation, "load.jpg", "image/jpeg", file.Length, image: true),
                (_, buffer, _) => file.AsSpan(0, buffer.Length).CopyTo(buffer),
                file.Length,
                slot: null,
                CancellationToken.None);
            byte[] thumbnail = new byte[_options.ThumbnailBytes];
            Random.Shared.NextBytes(thumbnail);
            stage = "thumbnail";
            thumbnailUpload = new UploadClient(http, sender.Token, _metrics);
            await thumbnailUpload.RunAsync(
                OpenThumbnailBody(fileId, thumbnail.Length),
                (_, buffer, _) => thumbnail.AsSpan(0, buffer.Length).CopyTo(buffer),
                thumbnail.Length,
                slot: null,
                CancellationToken.None);

            // The client sends the message once its uploads are done: the send and its deliveries are timed from here.
            long send = Stopwatch.GetTimestamp();
            if (metrics.InSteady(intended))
            {
                _metrics.FileUploadTime.RecordTicks(send - intended);
            }

            stage = "send";
            if (!sender.TrySendFile(stream, conversation, send, Interlocked.Increment(ref _sequence), [fileId], done: null))
            {
                throw new UploadFailedException("disconnected");
            }
        }
        catch (Exception ex)
        {
            string reason = stage + ":" + (ex is UploadFailedException failed ? failed.Message : ex.GetType().Name);
            _metrics.CountFailure("fileMessage:" + reason);
            if (metrics.InSteady(intended))
            {
                Interlocked.Increment(ref metrics.Streams[(int)stream].Errors);
                Interlocked.Increment(ref _metrics.FileMessageFailures);
            }

            // The message was not sent: whatever was opened is cancelled, as a client that gives up does.
            await CancelOpenedAsync(thumbnailUpload);
            await CancelOpenedAsync(fileUpload);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlightFileMessages);
        }
    }

    /// <summary>The upload phase: every slot keeps one upload in flight until the nominal window ends.</summary>
    private async Task PhaseAsync(CancellationToken cancellationToken)
    {
        await LoadRunner.DelayUntilAsync(_metrics.NominalFrom, cancellationToken);
        var slots = new Task[_options.UploadConcurrency];
        for (int i = 0; i < slots.Length; i++)
        {
            var slot = new UploadSlot(i, _metrics.NominalFrom, _options.UploadBytesPerSecond, _clock, _metrics);
            slots[i] = Task.Run(() => SlotAsync(slot, cancellationToken), CancellationToken.None);
        }

        await Task.WhenAll(slots);
    }

    private async Task SlotAsync(UploadSlot slot, CancellationToken cancellationToken)
    {
        long start = _metrics.NominalFrom;
        long idleSince = 0;
        while (Stopwatch.GetTimestamp() < _metrics.NominalTo && !cancellationToken.IsCancellationRequested)
        {
            if (PickUploader() is not { } client)
            {
                // No chat sender welcomed and free: the slot is idle (the in-flight count shows it) and looks again in
                // 10 ms. The run refused to start with fewer than twice as many welcomed senders as slots, so what is
                // left to bring this about is senders that lost their connection; the idle is counted and reported.
                if (idleSince == 0)
                {
                    idleSince = Stopwatch.GetTimestamp();
                }

                await Task.Delay(TimeSpan.FromMilliseconds(10), CancellationToken.None);
                start = Stopwatch.GetTimestamp();
                continue;
            }

            if (idleSince != 0)
            {
                _metrics.SenderIdle(Stopwatch.GetTimestamp() - idleSince);
                idleSince = 0;
            }

            long end;
            bool bound;
            try
            {
                (end, bound) = await UploadAsync(slot, client, start, cancellationToken);
            }
            finally
            {
                _busy.TryRemove(client.Ordinal, out _);
            }

            // The next upload of the slot starts in this same step (the gap to its open request is reported). After a
            // failure the slot pauses first; the pause stays inside the slot's interval (the in-flight sweep is the same,
            // the failed upload fails the run on its own), and the byte clock does not make up for it (UploadSlot).
            start = end;
            if (!bound)
            {
                long resume = Math.Min(Stopwatch.GetTimestamp() + Ticks.Of(FailurePause), _metrics.NominalTo);
                await LoadRunner.DelayUntilAsync(resume, CancellationToken.None);
            }
        }

        if (idleSince != 0)
        {
            _metrics.SenderIdle(Math.Min(Stopwatch.GetTimestamp(), _metrics.NominalTo) - idleSince);
        }
    }

    private VirtualClient? PickUploader()
    {
        int count = _chatSenders.Length;
        for (int attempt = 0; attempt < count; attempt++)
        {
            VirtualClient candidate = _chatSenders[(int)((uint)Interlocked.Increment(ref _uploaderCursor) % (uint)count)];
            if (candidate.Welcomed && _busy.TryAdd(candidate.Ordinal, 0))
            {
                return candidate;
            }
        }

        return null;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A failed upload is counted by its stage, never fatal to the run.")]
    private async Task<(long End, bool Bound)> UploadAsync(UploadSlot slot, VirtualClient client, long start, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _metrics.UploadsStarted);
        long sequence = Interlocked.Increment(ref _sequence);
        Guid conversation = client.ChatTargets[Random.Shared.Next(client.ChatTargets.Length)];
        var upload = new UploadClient(_context.HttpFor(client.Endpoint), client.Token, _metrics);
        try
        {
            long openAt = Stopwatch.GetTimestamp();
            if (slot.LastBound == start)
            {
                // The gap of a replacement proper (after a failure the pause is the gap, and it is not reported here).
                _metrics.ReplaceGap(openAt - start);
            }

            Guid id = await upload.RunAsync(
                OpenFileBody(conversation, "load.bin", "application/octet-stream", _options.UploadBytes, image: false),
                (offset, buffer, _) => UploadData.Fill(buffer, sequence, offset),
                _options.UploadBytes,
                slot,
                cancellationToken);

            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!client.TrySendFile(StreamKind.Upload, conversation, Stopwatch.GetTimestamp(), sequence, [id], done))
            {
                throw new UploadFailedException("bind:disconnected");
            }

            if (!await done.Task)
            {
                throw new UploadFailedException("bind:refused");
            }

            long end = Stopwatch.GetTimestamp();
            _metrics.Bound(slot.Index, start, end, upload);
            slot.LastBound = end;
            return (end, true);
        }
        catch (Exception ex)
        {
            long end = Stopwatch.GetTimestamp();
            string reason = ex is UploadFailedException failed ? failed.Message : "transfer:" + ex.GetType().Name;
            _metrics.Failed(slot.Index, start, end, reason);

            // Not bound, whichever step failed after the open: cancel it, as a client that gives up does (its session
            // and parts do not stay on the share or count toward the uploader's bound on unbound uploads).
            await CancelOpenedAsync(upload);
            return (end, false);
        }
    }

    private static Task CancelOpenedAsync(UploadClient? upload) =>
        upload?.Id is { } id ? upload.CancelAsync(id) : Task.CompletedTask;

    private static string OpenFileBody(Guid conversation, string name, string mediaType, long size, bool image)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("conversationId", conversation.ToString("D"));
            json.WriteString("name", name);
            json.WriteString("mediaType", mediaType);
            json.WriteNumber("size", size);
            if (image)
            {
                json.WriteNumber("width", 1600);
                json.WriteNumber("height", 1200);
                json.WriteString("placeholder", Placeholder);
            }

            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static string OpenThumbnailBody(Guid file, long size) => string.Create(
        CultureInfo.InvariantCulture,
        $"{{\"previewOf\":\"{file:D}\",\"mediaType\":\"image/jpeg\",\"size\":{size}}}");
}

/// <summary>An upload that ended without a bound file; the message is its stage and reason (closed set, no id).</summary>
internal sealed class UploadFailedException(string reason) : Exception(reason);

/// <summary>
/// One upload as a client runs it (docs/protocol.md "Yükleme (T8)"): open, every part of the announced size in order with
/// its <c>Content-Digest</c>, complete. A part whose request failed in transit (no answer, 429, a 5xx other than 503) is
/// sent again only if the upload's state does not list it; a 503 (the node refuses file traffic, e.g. its share is marked
/// unavailable) fails the upload at once, like a 503 on any other step (the lead's decision 6 of 2026-12-06);
/// <c>409 parts_missing</c> on complete reads the state and sends what is missing. Every part body is counted when it goes on the wire.
/// </summary>
internal sealed class UploadClient(ChatHttp http, string token, FileMetrics metrics)
{
    private const int MaxResends = 3;

    /// <summary>The bytes of a part: (offset in the file, destination, part number).</summary>
    public delegate void Source(long offset, Span<byte> destination, int part);

    /// <summary>The upload's id from the moment the open answered (null before, or when the open failed).</summary>
    public Guid? Id { get; private set; }

    public long BodyBytes { get; private set; }

    public long FirstByte { get; private set; }

    public long LastByte { get; private set; }

    /// <summary>Opens, sends every part, completes; returns the upload's id (also in <see cref="Id"/> from the open on). One upload per instance.</summary>
    public async Task<Guid> RunAsync(string openBody, Source source, long size, UploadSlot? slot, CancellationToken cancellationToken)
    {
        (HttpStatusCode openStatus, JsonDocument? opened) = await SendAsync("open", HttpMethod.Post, "api/v1/uploads", new StringContent(openBody, Encoding.UTF8, "application/json"), cancellationToken);
        using JsonDocument open = openStatus == HttpStatusCode.Created && opened is not null
            ? opened
            : throw new UploadFailedException(Text($"open:{(int)openStatus}"));
        JsonElement upload = open.RootElement.GetProperty("upload");
        Guid id = Guid.Parse(upload.GetProperty("id").GetString()!, CultureInfo.InvariantCulture);
        Id = id;
        int partBytes = upload.GetProperty("partBytes").GetInt32();
        int parts = (int)((size + partBytes - 1) / partBytes);
        byte[] buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(partBytes, size));
        try
        {
            for (int n = 1; n <= parts; n++)
            {
                await PartAsync(id, n, partBytes, size, buffer, source, slot, resend: false, cancellationToken);
            }

            for (int attempt = 0; ; attempt++)
            {
                (HttpStatusCode status, JsonDocument? completed) = await SendAsync("complete", HttpMethod.Post, Text($"api/v1/uploads/{id:D}/complete"), null, cancellationToken);
                completed?.Dispose();
                if (status == HttpStatusCode.OK)
                {
                    return id;
                }

                if (status != HttpStatusCode.Conflict || attempt >= MaxResends)
                {
                    throw new UploadFailedException(Text($"complete:{(int)status}"));
                }

                // 409 parts_missing: the server's record says what goes next.
                foreach (int missing in await MissingAsync(id, parts, cancellationToken))
                {
                    await PartAsync(id, missing, partBytes, size, buffer, source, slot, resend: true, cancellationToken);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Cancels an upload that will not be bound (best effort).</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Best effort; the product's sweeper removes what stays.")]
    public async Task CancelAsync(Guid id)
    {
        try
        {
            (_, JsonDocument? body) = await SendAsync("cancel", HttpMethod.Delete, Text($"api/v1/uploads/{id:D}"), null, CancellationToken.None);
            body?.Dispose();
        }
        catch (Exception)
        {
            // Counted as the upload's failure already.
        }
    }

    private async Task PartAsync(Guid id, int n, int partBytes, long size, byte[] buffer, Source source, UploadSlot? slot, bool resend, CancellationToken cancellationToken)
    {
        long offset = (long)(n - 1) * partBytes;
        int length = (int)Math.Min(partBytes, size - offset);
        source(offset, buffer.AsSpan(0, length), n);
        string digest = "sha-256=:" + Convert.ToBase64String(SHA256.HashData(buffer.AsSpan(0, length))) + ":";
        for (int attempt = 0; ; attempt++)
        {
            if (resend || attempt > 0)
            {
                Interlocked.Increment(ref metrics.PartsResent);
            }

            Interlocked.Increment(ref metrics.PartsSent);
            HttpStatusCode status;
            try
            {
                var content = new PartContent(buffer, length, slot, this, metrics, upload: slot is not null);
                using var request = new HttpRequestMessage(HttpMethod.Put, new Uri(http.BaseAddress, Text($"api/v1/uploads/{id:D}/parts/{n}"))) { Content = content };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Headers.TryAddWithoutValidation("Content-Digest", digest);
                using HttpResponseMessage response = await http.Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
                status = response.StatusCode;
                if (status == HttpStatusCode.ServiceUnavailable)
                {
                    metrics.CountUnavailable("part");
                }
            }
            catch (HttpRequestException)
            {
                status = 0;
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                status = 0;
            }

            if (status == HttpStatusCode.NoContent)
            {
                return;
            }

            bool transient = status is 0 or HttpStatusCode.TooManyRequests || ((int)status >= 500 && status != HttpStatusCode.ServiceUnavailable);
            if (!transient || attempt >= MaxResends)
            {
                throw new UploadFailedException(Text($"part:{(int)status}"));
            }

            // A transport failure: the state is the truth; a part it lists is not sent again.
            if (!(await MissingAsync(id, (int)((size + partBytes - 1) / partBytes), cancellationToken)).Contains(n))
            {
                return;
            }
        }
    }

    private async Task<List<int>> MissingAsync(Guid id, int parts, CancellationToken cancellationToken)
    {
        (HttpStatusCode status, JsonDocument? state) = await SendAsync("state", HttpMethod.Get, Text($"api/v1/uploads/{id:D}"), null, cancellationToken);
        using JsonDocument document = status == HttpStatusCode.OK && state is not null ? state : throw new UploadFailedException(Text($"state:{(int)status}"));
        var received = new HashSet<int>();
        foreach (JsonElement part in document.RootElement.GetProperty("upload").GetProperty("receivedParts").EnumerateArray())
        {
            received.Add(part.GetInt32());
        }

        return [.. Enumerable.Range(1, parts).Where(p => !received.Contains(p))];
    }

    private async Task<(HttpStatusCode, JsonDocument?)> SendAsync(string step, HttpMethod method, string path, HttpContent? content, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(http.BaseAddress, path)) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using HttpResponseMessage response = await http.Client.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
        {
            metrics.CountUnavailable(step);
        }

        byte[] body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        return (response.StatusCode, response.IsSuccessStatusCode && body.Length > 0 ? JsonDocument.Parse(body) : null);
    }

    internal void Wrote(int bytes, long now)
    {
        if (FirstByte == 0)
        {
            FirstByte = now;
        }

        LastByte = now;
        BodyBytes += bytes;
    }

    private static string Text(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// A part's body. Without a slot it is written at once (a small file at LAN speed); with one, in
/// <see cref="FileTraffic.BlockBytes"/> blocks, each only at its slot's due moment (bytes over time on the wire).
/// </summary>
internal sealed class PartContent(byte[] buffer, int length, UploadSlot? slot, UploadClient owner, FileMetrics metrics, bool upload) : HttpContent
{
    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        for (int offset = 0; offset < length; offset += FileTraffic.BlockBytes)
        {
            int count = Math.Min(FileTraffic.BlockBytes, length - offset);
            if (slot is not null)
            {
                await slot.WaitAsync(count);
            }

            await stream.WriteAsync(buffer.AsMemory(offset, count), cancellationToken);
            long now = Stopwatch.GetTimestamp();
            owner.Wrote(count, now);
            metrics.Wrote(count, now, upload);
        }
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override bool TryComputeLength(out long length1)
    {
        length1 = length;
        return true;
    }
}

/// <summary>
/// One slot of the upload phase: a byte clock of <c>bytesPerSecond</c> from the phase's start, across its uploads. The
/// short moments between two parts or two uploads (a request's round trip) do not lower the slot's pace: the blocks due
/// meanwhile follow at once. A longer pause is not made up: when a block is more than <see cref="MaxBehind"/> behind its
/// due moment, the clock moves forward to that limit and the bytes it skipped are counted as the slot's shortfall, so a
/// slot never writes more than <see cref="MaxBehind"/> of its pace in one burst (a resend, a slow complete or bind, a
/// failed upload's pause).
/// </summary>
internal sealed class UploadSlot(int index, long origin, double bytesPerSecond, ReleaseClock clock, FileMetrics metrics)
{
    /// <summary>The most a slot's clock may lag the wall clock before it gives the lag up (100 ms: 1.25 MB at 12.5 MB/s).</summary>
    public static readonly TimeSpan MaxBehind = TimeSpan.FromMilliseconds(100);

    private readonly long _maxBehindTicks = Ticks.Of(MaxBehind);
    private long _origin = origin;
    private long _scheduled;

    public int Index => index;

    public FileMetrics Metrics => metrics;

    /// <summary>When the slot's last upload was bound (its replacement's gap is measured from there).</summary>
    public long LastBound { get; set; } = origin;

    /// <summary>Waits until a block of <paramref name="bytes"/> may go: the slot's bytes so far over its pace.</summary>
    public Task WaitAsync(int bytes) => WaitAsync(bytes, Stopwatch.GetTimestamp());

    internal Task WaitAsync(int bytes, long now)
    {
        long due = _origin + (long)(_scheduled * (double)Stopwatch.Frequency / bytesPerSecond);
        long behind = now - due;
        if (behind > _maxBehindTicks)
        {
            long skipped = behind - _maxBehindTicks;
            _origin += skipped;
            due += skipped;
            metrics.ClockSkipped((long)(skipped * bytesPerSecond / Stopwatch.Frequency));
        }

        _scheduled += bytes;
        return clock.WaitUntilAsync(due);
    }
}

/// <summary>
/// Releases waiters at their due moment from one dedicated thread with <see cref="Pacer"/>'s high-resolution timer
/// (Task.Delay follows the 15.6 ms tick and would send a slot's blocks in bursts). The thread looks at least once a
/// millisecond; each release's lateness is kept.
/// </summary>
internal sealed class ReleaseClock : IDisposable
{
    private readonly PriorityQueue<TaskCompletionSource, long> _queue = new();
    private readonly Lock _gate = new();
    private readonly Thread _thread;
    private readonly Func<long, bool>? _counts;
    private readonly List<(long From, long To)> _stalls = [];
    private readonly long _stallTicks = Ticks.Of(UploadSlot.MaxBehind);
    private volatile bool _stopped;

    /// <param name="counts">Which tick moments <see cref="TickLateness"/> keeps (the upload phase); null keeps every tick.</param>
    public ReleaseClock(Func<long, bool>? counts = null)
    {
        _counts = counts;
        _thread = new Thread(Loop) { IsBackground = true, Name = "wsload-upload-clock", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    /// <summary>Release time − due time of every block (a block due in the past is released at once and counted late).</summary>
    public Histogram Lateness { get; } = new();

    /// <summary>
    /// The clock's own lateness: for every block the clock thread released, its tick against the block's due time (blocks
    /// already due when asked are not here: a slot behind its clock was held up by its request, not by the clock).
    /// </summary>
    public Histogram TickLateness { get; } = new();

    /// <summary>
    /// The clock's stalls: for every tick that released a block more than <see cref="UploadSlot.MaxBehind"/> after its due
    /// time, the stretch from that limit to the tick (<c>[due + 100 ms, tick)</c> of the earliest block it released). That
    /// stretch is what a slot's clock gives up (<see cref="UploadSlot"/>); the ticks follow each other, so the stretches
    /// do not overlap. Every tick is kept here; the report cuts them by the phase's window (<see cref="Stalls.Within"/>).
    /// </summary>
    public IReadOnlyList<(long From, long To)> StallsSnapshot()
    {
        lock (_stalls)
        {
            return [.. _stalls];
        }
    }

    public Task WaitUntilAsync(long due)
    {
        long now = Stopwatch.GetTimestamp();
        if (due <= now || _stopped)
        {
            Lateness.RecordTicks(now - due);
            return Task.CompletedTask;
        }

        var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _queue.Enqueue(waiter, due);
        }

        return waiter.Task;
    }

    public void Dispose()
    {
        _stopped = true;
        _thread.Join(TimeSpan.FromSeconds(2));
        lock (_gate)
        {
            while (_queue.TryDequeue(out TaskCompletionSource? waiter, out _))
            {
                waiter.TrySetResult();
            }
        }
    }

    /// <summary>A tick at <paramref name="now"/> released a block due at <paramref name="earliestDue"/>.</summary>
    internal void Stalled(long earliestDue, long now)
    {
        long from = earliestDue + _stallTicks;
        if (now > from)
        {
            lock (_stalls)
            {
                _stalls.Add((from, now));
            }
        }
    }

    private void Loop()
    {
        using var pacer = new Pacer();
        long millisecond = Stopwatch.Frequency / 1000;
        var due = new List<(TaskCompletionSource Waiter, long Due)>();
        while (!_stopped)
        {
            long now = Stopwatch.GetTimestamp();
            long next;
            lock (_gate)
            {
                while (_queue.TryPeek(out TaskCompletionSource? waiter, out long at) && at <= now)
                {
                    _queue.Dequeue();
                    due.Add((waiter, at));
                }

                next = _queue.TryPeek(out _, out long first) ? first : long.MaxValue;
            }

            bool counted = due.Count > 0 && (_counts?.Invoke(now) ?? true);
            if (due.Count > 0)
            {
                // The queue gives the earliest due first.
                Stalled(due[0].Due, now);
            }

            foreach ((TaskCompletionSource waiter, long at) in due)
            {
                Lateness.RecordTicks(now - at);
                if (counted)
                {
                    TickLateness.RecordTicks(now - at);
                }

                waiter.TrySetResult();
            }

            due.Clear();
            pacer.WaitUntil(Math.Min(next, now + millisecond));
        }
    }
}

/// <summary>
/// The bytes of the phase's uploads: incompressible and different in every upload and every block (a provider or a disk
/// that recognised repeated content would not do the work a real file makes): a fixed random pool, each 4 KiB block of
/// it stamped with the upload's sequence number and the block's offset. Deterministic, so a part sent again is the same.
/// </summary>
internal static class UploadData
{
    private const int PoolBytes = 1 << 20;
    private const int Block = 4096;

    private static readonly byte[] Pool = CreatePool();

    public static void Fill(Span<byte> destination, long sequence, long offset)
    {
        for (int i = 0; i < destination.Length; i += Block)
        {
            long at = offset + i;
            int count = Math.Min(Block, destination.Length - i);
            int from = (int)((at + (sequence * 7_919)) % (PoolBytes - Block));
            Pool.AsSpan(from, count).CopyTo(destination.Slice(i, count));
            if (count >= 16)
            {
                BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(i, 8), sequence);
                BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(i + 8, 8), at);
            }
        }
    }

    private static byte[] CreatePool()
    {
        byte[] pool = new byte[PoolBytes];
        new Random(20261206).NextBytes(pool);
        return pool;
    }
}

/// <summary>
/// The numbers of M4's file traffic: the file messages' upload time and failures, the upload phase (uploads by outcome,
/// bytes on the wire and in the window, parts sent and resent, each slot's coverage of the window, the pace and the
/// clock's lateness), and the base streams' ack and live delivery cut by the phase (docs/load-tools.md: each limit is
/// judged in the phase and outside it).
/// </summary>
internal sealed class FileMetrics
{
    public const int Outside = 0;
    public const int InPhase = 1;

    private readonly Lock _gate = new();
    private readonly List<(int Slot, long Start, long End, bool Bound)> _intervals = [];

    public FileMetrics(LoadOptions options)
    {
        Options = options;
    }

    public LoadOptions Options { get; }

    /// <summary>The time one upload takes at its pace, plus five seconds: how far the phase's window reaches past the nominal one.</summary>
    public static TimeSpan Tail(LoadOptions options) =>
        TimeSpan.FromSeconds(options.UploadBytes / options.UploadBytesPerSecond) + TimeSpan.FromSeconds(5);

    /// <summary>Start of the nominal window (new uploads start until <see cref="NominalTo"/>).</summary>
    public long NominalFrom { get; private set; } = long.MaxValue;

    public long NominalTo { get; private set; } = long.MaxValue;

    /// <summary>End of the window the base streams' latencies are cut by: the nominal end plus <see cref="Tail"/>.</summary>
    public long PhaseTo { get; private set; } = long.MaxValue;

    public bool HasPhase => NominalFrom != long.MaxValue;

    /// <summary>Send→ack by phase (index <see cref="Outside"/>, <see cref="InPhase"/>), then fan-out and chat.</summary>
    public Histogram[][] AckByPhase { get; } = [[new(), new()], [new(), new()]];

    public Histogram[] FanoutLiveByPhase { get; } = [new(), new()];

    public Histogram[] ChatLiveByPhase { get; } = [new(), new()];

    /// <summary>A file message: from its intended moment to the moment its uploads were done and it was sent.</summary>
    public Histogram FileUploadTime { get; } = new();

    public Histogram UploadDuration { get; } = new();

    public Histogram? PacerLateness { get; set; }

    /// <summary>The release clock's own ticks against their blocks' due time, in the phase (the generator's lateness).</summary>
    public Histogram? ClockTickLateness { get; set; }

    /// <summary>The steps an unavailable answer is counted by (HTTP 503; the bind's WebSocket ERROR_CODE_UNAVAILABLE).</summary>
    public static readonly string[] UnavailableSteps = ["open", "part", "state", "complete", "bind", "cancel"];

    /// <summary>503 and UNAVAILABLE answers by step, the phase's uploads and the file messages together.</summary>
    public ConcurrentDictionary<string, long> Unavailable { get; } = new(StringComparer.Ordinal);

    public ConcurrentQueue<double> UploadPaceMBps { get; } = new();

    public ConcurrentDictionary<string, long> Failures { get; } = new(StringComparer.Ordinal);

    public long FileMessageFailures;
    public long FileMessagesUnfinished;
    public long UploadsStarted;
    public long UploadsBound;
    public long UploadsFailed;
    public long UploadsBoundAfterWindow;
    public long PartsSent;
    public long PartsResent;
    public long UploadBodyBytes;
    public long FileBodyBytes;
    public long UploadBytesInWindow;
    public long MaxReplaceGapTicks;
    public long ClockShortfallBytes;
    public long ClockSkips;
    public long MaxClockSkipBytes;
    public long SenderIdleEpisodes;
    public long SenderIdleTicks;
    public long MaxSenderIdleTicks;

    /// <summary>The release clock's stalls (<see cref="ReleaseClock.StallsSnapshot"/>), set by the file traffic.</summary>
    public Func<IReadOnlyList<(long From, long To)>>? ClockStalls { get; set; }

    /// <summary>The thread-pool probe's stalls (<see cref="ThreadPoolProbe.StallsSnapshot"/>), set by the file traffic.</summary>
    public Func<IReadOnlyList<(long From, long To)>>? ThreadPoolStalls { get; set; }

    /// <summary>The thread-pool probe's items' lateness, those queued in the phase.</summary>
    public Histogram? ThreadPoolLateness { get; set; }

    public void SetPhase(long from, long nominalTo)
    {
        NominalFrom = from;
        NominalTo = nominalTo;
        PhaseTo = nominalTo + Ticks.Of(Tail(Options));
    }

    public int PhaseOf(long intended) => intended >= NominalFrom && intended < PhaseTo ? InPhase : Outside;

    public void Ack(StreamKind stream, long intended, long ticks) => AckByPhase[PhaseOf(intended)][(int)stream].RecordTicks(ticks);

    public void LiveDelivery(StreamKind stream, long intended, long ticks) =>
        (stream == StreamKind.Fanout ? FanoutLiveByPhase : ChatLiveByPhase)[PhaseOf(intended)].RecordTicks(ticks);

    public void CountFailure(string reason) => Failures.AddOrUpdate(reason, 1, static (_, n) => n + 1);

    /// <summary>The node answered 503 (or UNAVAILABLE) to a request of <paramref name="step"/>.</summary>
    public void CountUnavailable(string step) => Unavailable.AddOrUpdate(step, 1, static (_, n) => n + 1);

    public void Wrote(int bytes, long now, bool upload)
    {
        if (!upload)
        {
            Interlocked.Add(ref FileBodyBytes, bytes);
            return;
        }

        Interlocked.Add(ref UploadBodyBytes, bytes);
        if (now >= NominalFrom && now < NominalTo)
        {
            Interlocked.Add(ref UploadBytesInWindow, bytes);
        }
    }

    /// <summary>A slot's clock gave up a lag (<see cref="UploadSlot.MaxBehind"/>): the bytes its pace did not write.</summary>
    public void ClockSkipped(long bytes)
    {
        Interlocked.Increment(ref ClockSkips);
        Interlocked.Add(ref ClockShortfallBytes, bytes);
        Max(ref MaxClockSkipBytes, bytes);
    }

    /// <summary>A slot found no welcomed, free chat sender for <paramref name="ticks"/> (one episode, until it found one or the window ended).</summary>
    public void SenderIdle(long ticks)
    {
        Interlocked.Increment(ref SenderIdleEpisodes);
        Interlocked.Add(ref SenderIdleTicks, ticks);
        Max(ref MaxSenderIdleTicks, ticks);
    }

    private static void Max(ref long location, long value)
    {
        long seen = Interlocked.Read(ref location);
        while (value > seen)
        {
            long previous = Interlocked.CompareExchange(ref location, value, seen);
            if (previous == seen)
            {
                return;
            }

            seen = previous;
        }
    }

    public void ReplaceGap(long ticks) => Max(ref MaxReplaceGapTicks, ticks);

    public void Bound(int slot, long start, long end, UploadClient upload)
    {
        Interlocked.Increment(ref UploadsBound);
        UploadDuration.RecordTicks(end - start);
        if (upload.LastByte > upload.FirstByte)
        {
            UploadPaceMBps.Enqueue(upload.BodyBytes / ((upload.LastByte - upload.FirstByte) / (double)Stopwatch.Frequency) / 1_000_000);
        }

        if (end > PhaseTo)
        {
            Interlocked.Increment(ref UploadsBoundAfterWindow);
        }

        lock (_gate)
        {
            _intervals.Add((slot, start, end, true));
        }
    }

    public void Failed(int slot, long start, long end, string reason)
    {
        Interlocked.Increment(ref UploadsFailed);
        CountFailure("upload:" + reason);
        lock (_gate)
        {
            _intervals.Add((slot, start, end, false));
        }
    }

    /// <summary>
    /// The fewest uploads in flight at any moment of the nominal window (exact, from every upload's interval: open request
    /// to bind ack; a failed upload counts until it failed), and the same per second of the window.
    /// </summary>
    public (int Min, int[] PerSecond) InFlight()
    {
        List<(long At, int Delta)> events;
        lock (_gate)
        {
            events = [.. _intervals.SelectMany(i => new[] { (i.Start, 1), (i.End, -1) })];
        }

        return InFlight(events, NominalFrom, NominalTo);
    }

    /// <summary>The sweep behind <see cref="InFlight()"/>: an end and a start at the same tick do not leave a gap.</summary>
    internal static (int Min, int[] PerSecond) InFlight(List<(long At, int Delta)> events, long from, long to)
    {
        if (to <= from || to == long.MaxValue)
        {
            return (0, []);
        }

        // At one tick the starts come first: a slot's next upload starts at the tick its previous one ended.
        events.Sort(static (a, b) => a.At != b.At ? a.At.CompareTo(b.At) : b.Delta.CompareTo(a.Delta));
        long second = Stopwatch.Frequency;
        int[] perSecond = new int[(int)Math.Ceiling((to - from) / (double)second)];
        Array.Fill(perSecond, int.MaxValue);
        int count = 0;
        int min = int.MaxValue;
        long cursor = from;
        int index = 0;
        while (index < events.Count && events[index].At <= from)
        {
            count += events[index].Delta;
            index++;
        }

        void Cover(long a, long b, int value)
        {
            if (b <= a)
            {
                return;
            }

            min = Math.Min(min, value);
            for (long s = (a - from) / second; s <= (b - 1 - from) / second && s < perSecond.Length; s++)
            {
                perSecond[s] = Math.Min(perSecond[s], value);
            }
        }

        for (; index < events.Count && events[index].At < to; index++)
        {
            Cover(cursor, events[index].At, count);
            cursor = events[index].At;
            count += events[index].Delta;
        }

        Cover(cursor, to, count);
        return (min == int.MaxValue ? 0 : min, perSecond);
    }
}

/// <summary>
/// The generator's stalls cut by a window: the time inside [<c>from</c>, <c>to</c>) covered by at least one stretch
/// (overlapping stretches count once). The decision's rule (docs/load-tools.md "Karar"): a stretch is the part of a
/// lateness above 100 ms, so one stall of 150 ms gives 50 ms, what a slot's clock gives up for it.
/// </summary>
internal static class Stalls
{
    /// <summary>The lateness a stretch starts above (<see cref="UploadSlot.MaxBehind"/>: beyond it a slot gives bytes up).</summary>
    public static readonly TimeSpan Above = UploadSlot.MaxBehind;

    /// <summary>Stopwatch ticks of <paramref name="stretches"/> inside [<paramref name="from"/>, <paramref name="to"/>), each moment once.</summary>
    public static long Within(IEnumerable<(long From, long To)> stretches, long from, long to)
    {
        if (to <= from)
        {
            return 0;
        }

        long total = 0;
        long covered = from;
        foreach ((long a, long b) in stretches.Select(x => (Math.Max(x.From, from), Math.Min(x.To, to))).Where(static x => x.Item2 > x.Item1).OrderBy(static x => x.Item1))
        {
            long start = Math.Max(a, covered);
            if (b > start)
            {
                total += b - start;
                covered = b;
            }
        }

        return total;
    }
}
