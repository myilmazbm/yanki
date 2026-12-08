using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Diagnostics;
using Yanki.Core.Domain;
using Yanki.Core.Files;
using Yanki.Core.Hosting;
using Yanki.Core.Ids;
using Yanki.Data;
using Yanki.Data.Jobs;
using Yanki.Data.Modeling;
using Yanki.Files;
using Yanki.Data.Operations;
using Yanki.Files.Scanning;
using Yanki.IntegrationTests.Data;
using Yanki.IntegrationTests.Identity.Admin;
using Yanki.IntegrationTests.Identity.SignIn;
using Yanki.Server.Diagnostics.Metrics;

namespace Yanki.IntegrationTests.Files.Scanning;

/// <summary>
/// The file check job against SQL and a local folder as the share, with a FAKE scanner and a fake test sample (no virus
/// test string is made, written or scanned on the development machine): every path to a verdict where a regression
/// would hide (M4 plan T8, T13; docs/protocol.md "Dosya mesajı (T10)"). The verdict seams are fakes that record the call
/// and write the state to the row, as m4-files-message's writer will.
/// </summary>
public sealed class FileCheckTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>, IDisposable
{
    private const int PartSize = 4096;
    private static readonly byte[] Marker = Encoding.ASCII.GetBytes("YANKI-FAKE-HARMFUL-MARKER");
    private static readonly ScannerProvider Provider = new("{00000000-0000-0000-0000-0000000000AA} Fake provider", "1.0.0.0 fake.dll");
    private static readonly ScannerProvider DefenderProvider =
        new(DefenderStatusMonitor.DefenderProviderClsid + " Windows Defender IOfficeAntiVirus implementation", "4.18.1.0 MpOav.dll");

    private const int StuckEvent = YankiLogEventIds.FileScanFirst + 16;
    private const int LateEvent = YankiLogEventIds.FileScanFirst + 17;

    private static readonly DefenderStatusReading DefenderActive = new("Normal", true, true, true);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "yanki-tests", "scan-" + Guid.NewGuid().ToString("N"));
    private readonly string _nodeId = "scan-" + Guid.NewGuid().ToString("N")[..8];

    private static CancellationToken Token => CancellationToken.None;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [RequiresSqlServerFact]
    public async Task A_file_whose_parts_match_is_clean_only_with_a_proof_and_is_published_and_tidied()
    {
        Harness h = await CreateAsync();
        byte[] content = RandomNumberGenerator.GetBytes((2 * PartSize) + 1234);
        Guid id = await SeedAsync(content);

        CheckResult result = await h.Processor.CheckAsync(id, claim: null, Token);

        Assert.Equal(new CheckResult(CheckOutcome.Written, ScanStatus.Clean, null), result);
        Assert.Equal(1, h.Scanner.Calls);
        AttachmentVerdict verdict = Assert.Single(h.Writer.Verdicts);
        Assert.Equal(SHA256.HashData(content), verdict.Sha256!.Value.ToArray());
        Assert.Equal(_nodeId, verdict.ScannedBy);
        Assert.Single(h.Publisher.Published); // an api node publishes directly

        // ... and then completes the publication job the write committed, unclaimed: the job will not publish it again.
        Assert.Equal((1, 0), (await PublishJobsAsync(id, state: 2), await PublishJobsAsync(id, state: 0)));
        Assert.Equal(0, await CountAsync("SELECT COUNT(*) FROM upload_sessions WHERE id = @id", id));
        Assert.Equal(0, await CountAsync("SELECT COUNT(*) FROM upload_parts WHERE session_id = @id", id));
    }

    [RequiresSqlServerFact]
    public async Task A_part_whose_bytes_differ_from_its_recorded_hash_is_never_clean_and_is_not_scanned()
    {
        Harness h = await CreateAsync();
        byte[] content = RandomNumberGenerator.GetBytes((2 * PartSize) + 10);
        Guid id = await SeedAsync(content);

        // The stored file's middle part is not what the client sent (a lost or mixed write): one byte differs.
        byte[] stored = (byte[])content.Clone();
        stored[PartSize + 7] ^= 0xFF;
        await File.WriteAllBytesAsync(PathOf(id), stored, Token);

        CheckResult result = await h.Processor.CheckAsync(id, claim: null, Token);

        Assert.Equal(new CheckResult(CheckOutcome.Written, ScanStatus.Failed, ScanDetail.PartMismatch), result);
        Assert.Equal(0, h.Scanner.Calls);

        // A file shorter than recorded is the same verdict, without reading past its end.
        Guid shortId = await SeedAsync(content);
        await File.WriteAllBytesAsync(PathOf(shortId), content.AsSpan(0, content.Length - 1).ToArray(), Token);
        Assert.Equal(ScanDetail.PartMismatch, (await h.Processor.CheckAsync(shortId, claim: null, Token)).Detail);
    }

    [RequiresSqlServerFact]
    public async Task Without_a_valid_proof_a_file_ends_not_scanned_and_the_scanner_is_not_asked()
    {
        Harness h = await CreateAsync(proof: false);
        Guid noProof = await SeedAsync(RandomNumberGenerator.GetBytes(100));
        Assert.Equal(new CheckResult(CheckOutcome.Written, ScanStatus.Skipped, ScanDetail.NoProof), await h.Processor.CheckAsync(noProof, null, Token));

        // ... and doctor says so: no proof at all.
        DoctorResult noProofDoctor = await h.Doctor().RunAsync(Token);
        Assert.Equal(DoctorSeverity.Error, noProofDoctor.Severity);
        Assert.Contains("No valid scanner proof", noProofDoctor.Message, StringComparison.Ordinal);
        Assert.Contains("--prove-scanner", noProofDoctor.Message, StringComparison.Ordinal);
        Assert.Equal(ScannerProofs.Describe(ProofStatus.NoProof), noProofDoctor.Details!["proof"]);

        // m4-lab-findings (e): on a node without a file share (files are off) the same state is a Warning that says so;
        // the share line is no stricter (a Warning too).
        DoctorResult noShareDoctor = await h.Doctor(shareConfigured: false).RunAsync(Token);
        Assert.Equal(DoctorSeverity.Warning, noShareDoctor.Severity);
        Assert.Contains("Files are off on this node", noShareDoctor.Message, StringComparison.Ordinal);
        Assert.Contains("No valid scanner proof", noShareDoctor.Message, StringComparison.Ordinal);

        // A proof that did not detect.
        await WriteProofAsync(Provider, FileContract.MaxFileBytesCeiling, detected: false);
        Guid notDetected = await SeedAsync(RandomNumberGenerator.GetBytes(100));
        Assert.Equal(ScanDetail.NoProof, (await h.Processor.CheckAsync(notDetected, null, Token)).Detail);
        DoctorResult notDetectedDoctor = await h.Doctor().RunAsync(Token);
        Assert.Equal(DoctorSeverity.Error, notDetectedDoctor.Severity);
        Assert.Contains("No valid scanner proof", notDetectedDoctor.Message, StringComparison.Ordinal);
        Assert.Equal(ScannerProofs.Describe(ProofStatus.NotDetected), notDetectedDoctor.Details!["proof"]);

        // A stale proof: made with another version of the provider.
        await WriteProofAsync(Provider with { Version = "0.9.0.0 fake.dll" }, FileContract.MaxFileBytesCeiling);
        Guid stale = await SeedAsync(RandomNumberGenerator.GetBytes(100));
        Assert.Equal(ScanDetail.NoProof, (await h.Processor.CheckAsync(stale, null, Token)).Detail);

        // A proof smaller than the file limit in force (the default 100 MiB).
        await WriteProofAsync(Provider, FileContract.DefaultMaxFileBytes - 1);
        Guid small = await SeedAsync(RandomNumberGenerator.GetBytes(100));
        Assert.Equal(ScanDetail.NoProof, (await h.Processor.CheckAsync(small, null, Token)).Detail);

        // No provider registered, whatever the row says.
        await WriteProofAsync(Provider, FileContract.MaxFileBytesCeiling);
        h.Scanner.Provider = null;
        Guid none = await SeedAsync(RandomNumberGenerator.GetBytes(100));
        Assert.Equal(ScanDetail.NoProof, (await h.Processor.CheckAsync(none, null, Token)).Detail);
        DoctorResult noProviderDoctor = await h.Doctor().RunAsync(Token);
        Assert.Equal(DoctorSeverity.Error, noProviderDoctor.Severity);
        Assert.Contains("No antimalware (AMSI) provider", noProviderDoctor.Message, StringComparison.Ordinal);

        Assert.Equal(0, h.Scanner.Calls);
        Assert.All(h.Writer.Verdicts, v => Assert.NotNull(v.Sha256)); // the content check still ran
    }

    [RequiresSqlServerFact]
    public async Task A_file_above_the_proven_size_is_not_scanned()
    {
        // The policy was lowered after this file was uploaded: the proof covers the policy (4 KiB) but not the file.
        await ExecuteAsync(
            "INSERT INTO file_policy (id, max_file_bytes, blocked_extensions, allow_unscanned_download, updated_at) VALUES (1, 4096, '', 0, SYSUTCDATETIME())");
        try
        {
            Harness h = await CreateAsync(provenBytes: 4096);
            Guid fits = await SeedAsync(RandomNumberGenerator.GetBytes(4096));
            Guid above = await SeedAsync(RandomNumberGenerator.GetBytes(4097));

            Assert.Equal(ScanStatus.Clean, (await h.Processor.CheckAsync(fits, null, Token)).State);
            Assert.Equal(new CheckResult(CheckOutcome.Written, ScanStatus.Skipped, ScanDetail.NoProof), await h.Processor.CheckAsync(above, null, Token));
            Assert.Equal(1, h.Scanner.Calls);
        }
        finally
        {
            await ExecuteAsync("DELETE FROM file_policy");
        }
    }

    [RequiresSqlServerFact]
    public async Task A_provider_replaced_during_the_scan_makes_the_answer_prove_nothing()
    {
        Harness h = await CreateAsync();
        h.Scanner.ProviderAfterScan = Provider with { Version = "2.0.0.0 fake.dll" };
        Guid id = await SeedAsync(RandomNumberGenerator.GetBytes(100));

        Assert.Equal(new CheckResult(CheckOutcome.Written, ScanStatus.Skipped, ScanDetail.NoProof), await h.Processor.CheckAsync(id, null, Token));
        Assert.Equal(1, h.Scanner.Calls);
    }

    [RequiresSqlServerFact]
    public async Task With_scanning_off_a_file_is_hashed_and_ends_not_scanned_and_a_worker_only_node_leaves_the_publication_to_its_job()
    {
        Harness h = await CreateAsync(scanning: false, roles: "worker");
        byte[] content = RandomNumberGenerator.GetBytes(PartSize + 1);
        Guid id = await SeedAsync(content);

        CheckResult result = await h.Processor.CheckAsync(id, null, Token);

        Assert.Equal(new CheckResult(CheckOutcome.Written, ScanStatus.Skipped, ScanDetail.ScanningOff), result);
        Assert.Equal(0, h.Scanner.Calls);
        Assert.Equal(SHA256.HashData(content), Assert.Single(h.Writer.Verdicts).Sha256!.Value.ToArray());
        Assert.Empty(h.Publisher.Published);

        // The verdict's write commits the publication job with the revision (m4-files-integration B2): the check job
        // enqueues none of its own, and a node that did not publish leaves that one job pending for an api node.
        Assert.Equal((1, 0), (await PublishJobsAsync(id, state: 0), await PublishJobsAsync(id, state: 2)));
    }

    [RequiresSqlServerFact]
    public async Task A_file_past_the_deadline_ends_could_not_be_scanned_without_being_read()
    {
        Harness h = await CreateAsync();
        Guid id = await SeedAsync(RandomNumberGenerator.GetBytes(100), createdAgo: TimeSpan.FromMinutes(61));
        File.Delete(PathOf(id)); // proves it is not read

        CheckResult result = await h.Processor.CheckAsync(id, null, Token);

        Assert.Equal(new CheckResult(CheckOutcome.Written, ScanStatus.Failed, ScanDetail.TimedOut), result);
        Assert.Null(Assert.Single(h.Writer.Verdicts).Sha256);
    }

    [RequiresSqlServerFact]
    public async Task The_maintenance_ends_a_pending_file_past_the_deadline_without_a_job_could_not_be_scanned_and_gives_it_none()
    {
        Harness h = await CreateAsync();
        Guid id = await SeedAsync(RandomNumberGenerator.GetBytes(100), createdAgo: TimeSpan.FromMinutes(61));

        await h.Worker.MaintainAsync(Token);

        AttachmentVerdict verdict = Assert.Single(h.Writer.Verdicts, v => v.AttachmentId == id);
        Assert.Equal((ScanStatus.Failed, (ScanDetail?)ScanDetail.TimedOut), (verdict.State, verdict.Detail));
        Assert.Equal(0, h.Scanner.Calls);
        Assert.Equal(0, await CountAsync(
            "SELECT COUNT(*) FROM jobs WHERE dedupe_key = N'file-check:' + LOWER(CONVERT(varchar(32), @id, 2))", id));
    }

    [RequiresSqlServerFact]
    public async Task Provider_calls_that_never_return_do_not_stop_the_deadline_and_of_their_late_answers_only_harmful_is_written()
    {
        // Closing audit, line 3: two provider calls that never return hold both scan slots. The deadline does not wait for
        // a slot: the two blocked files and the one queued behind them end "could not be scanned" (timed out) while the
        // calls are still blocked; the node says so (health degraded, gauge, doctor). Of the answers that come later only
        // "harmful" is written (the writer's rule: harmful replaces any state); any other is discarded. The queue runs on
        // the test's clock, so the claims of the blocked calls live through the hour only because the worker renews them.
        var clock = new FakeTimeProvider(fixture.Clock.GetUtcNow());
        var queue = new SqlJobQueue(fixture.Resolve<SqlConnectionSource>(), clock);
        Harness h = await CreateAsync(clock: clock, queue: queue);
        await DrainAsync(h); // the class shares one database: earlier tests' jobs are checked before the scanner blocks

        int callsBefore = h.Scanner.Calls;
        h.Scanner.Block();
        Guid[] files = [await SeedWithJobAsync(Marker), await SeedWithJobAsync([]), await SeedWithJobAsync([])];
        using var stop = new CancellationTokenSource();
        await h.Worker.StartAsync(stop.Token);
        try
        {
            await h.Scanner.WaitForBlockedAsync(FileCheckWorker.MaxConcurrentChecks);
            Assert.All(files, id => Assert.DoesNotContain(h.Writer.Verdicts, v => v.AttachmentId == id));
            Assert.Equal(HealthStatus.Healthy, (await h.Health().CheckHealthAsync(new HealthCheckContext(), Token)).Status);

            clock.Advance(TimeSpan.FromMinutes(61));
            await WaitForAsync(async () => await CountAsync(
                "SELECT COUNT(*) FROM attachments WHERE id IN (@a, @b, @c) AND scan_status = 3 AND scan_detail = @d", files) == files.Length);

            // Ended while both calls are still blocked; the third file was never scanned.
            Assert.Equal(FileCheckWorker.MaxConcurrentChecks, h.Scanner.Blocked);
            Assert.Equal(callsBefore + FileCheckWorker.MaxConcurrentChecks, h.Scanner.Calls);
            foreach (Guid id in files)
            {
                AttachmentVerdict ended = Assert.Single(h.Writer.Verdicts, v => v.AttachmentId == id);
                Assert.Equal((ScanStatus.Failed, (ScanDetail?)ScanDetail.TimedOut), (ended.State, ended.Detail));
            }

            // Event 4316 once per stuck call, not on every pass: a later pass (shown by the file it ends) writes none.
            Guid later = await SeedAsync(RandomNumberGenerator.GetBytes(100));
            clock.Advance(FileCheckTimings.Default.MaintenanceInterval);
            await WaitForAsync(() => Task.FromResult(h.Writer.Verdicts.Any(v => v.AttachmentId == later)));
            Assert.Equal(FileCheckWorker.MaxConcurrentChecks, h.Logged(StuckEvent));
            Assert.Equal(0, h.Logged(LateEvent));

            // Said out loud: the health entry (degraded, so the node stays ready) and, through the minute series the
            // service writes, the doctor's row.
            HealthCheckResult health = await h.Health().CheckHealthAsync(new HealthCheckContext(), Token);
            Assert.Equal(HealthStatus.Degraded, health.Status);
            Assert.Equal(FileCheckWorker.MaxConcurrentChecks, health.Data["stuckCalls"]);
            await WriteMinuteAsync(clock);
            DoctorResult doctor = await h.Doctor().RunAsync(Token);
            Assert.Equal(DoctorSeverity.Error, doctor.Severity);
            Assert.Contains("2 antimalware provider call(s) on this node are stuck", doctor.Message, StringComparison.Ordinal);
            Assert.Equal("2", doctor.Details!["stuckCalls"]);
            Assert.True(doctor.Details.ContainsKey("stuckSince"));

            // The calls return. The first file's answer is "harmful": written over "could not be scanned", as on the normal
            // path (the content leaves the share, one audit line, no 4317). The second's is "no detection": discarded (one
            // 4317), the file stays timed out. Both jobs are completed by their own claims (attempt 1).
            int verdicts = h.Writer.Verdicts.Count;
            h.Scanner.Release();
            await WaitForAsync(() => Task.FromResult(h.Scanner.Blocked == 0 && h.Watch.Stuck().Count == 0));
            await WaitForAsync(async () => await CheckJobAsync(files[0]) == (2, 1) && await CheckJobAsync(files[1]) == (2, 1));
            await WaitForAsync(async () => await CountAsync(
                "SELECT COUNT(*) FROM jobs WHERE dedupe_key = N'file-check:' + LOWER(CONVERT(varchar(32), @id, 2)) AND state < 2", files[2]) == 0);
            Assert.Equal(verdicts + 1, h.Writer.Verdicts.Count);
            AttachmentVerdict harmful = h.Writer.Verdicts[^1];
            Assert.Equal((files[0], ScanStatus.Infected, (ScanDetail?)null), (harmful.AttachmentId, harmful.State, harmful.Detail));
            Assert.Equal(1, await CountAsync("SELECT COUNT(*) FROM attachments WHERE id = @id AND scan_status = 2 AND content_deleted_at IS NOT NULL", files[0]));
            Assert.False(File.Exists(PathOf(files[0])));
            Assert.Equal(1, await AuditLinesAsync(files[0]));
            Assert.Equal(1, h.Logged(LateEvent)); // only the discarded answer
            Assert.Equal(FileCheckWorker.MaxConcurrentChecks, h.Logged(StuckEvent));
            Assert.Equal(2, await CountAsync(
                "SELECT COUNT(*) FROM attachments WHERE id IN (@a, @b, @c) AND scan_status = 3 AND scan_detail = @d AND content_deleted_at IS NULL", files));
            Assert.Equal(1, await CountAsync("SELECT COUNT(*) FROM attachments WHERE id = @id AND scan_status = 3", files[1]));
            Assert.True(File.Exists(PathOf(files[1])));

            // ... and stuck clears with the calls.
            Assert.Equal(HealthStatus.Healthy, (await h.Health().CheckHealthAsync(new HealthCheckContext(), Token)).Status);
            clock.Advance(TimeSpan.FromMinutes(1));
            await WriteMinuteAsync(clock);
            Assert.Equal("0", (await h.Doctor().RunAsync(Token)).Details!["stuckCalls"]);
        }
        finally
        {
            h.Scanner.Release();
            await stop.CancelAsync();
            await h.Worker.StopAsync(CancellationToken.None);
        }

        async Task<Guid> SeedWithJobAsync(byte[] tail)
        {
            Guid id = await SeedAsync([.. RandomNumberGenerator.GetBytes(100), .. tail]);
            await FileJobs.EnqueueCheckAsync(fixture.Resolve<IJobQueue>(), id, Token);
            return id;
        }

        // The node's minute writer, as the host runs it: the catalog's series, read once, into metrics_1m.
        async Task WriteMinuteAsync(FakeTimeProvider at)
        {
            using var collector = new MinuteMetricsCollector([.. MinuteSeriesCatalog.All.Where(static s => s.Name == FileScannerDoctorCheck.StuckCallsSeries)]);
            collector.Start();
            DateTime now = at.GetUtcNow().UtcDateTime;
            DateTime bucket = new(now.Ticks - (now.Ticks % TimeSpan.TicksPerMinute), DateTimeKind.Utc);
            var rows = collector.Rotate(bucket, _nodeId);
            Assert.Single(rows);
            await new SqlOperationsStore(fixture.Resolve<SqlConnectionSource>()).WriteMetricsAsync(_nodeId, rows, Token);
        }
    }

    [RequiresSqlServerFact]
    public async Task A_live_worker_keeps_the_claim_of_a_blocked_call_past_the_stale_window()
    {
        // The lead's decision after the review (F1): the stale window is for a worker that died. A worker whose provider
        // call blocks renews the job's claim in every maintenance pass, before the sweep, so the job does not go back to
        // the queue and no other worker node starts a second call on the same file.
        var clock = new FakeTimeProvider(fixture.Clock.GetUtcNow());
        var queue = new SqlJobQueue(fixture.Resolve<SqlConnectionSource>(), clock);
        Harness h = await CreateAsync(clock: clock, queue: queue);
        await DrainAsync(h);

        int callsBefore = h.Scanner.Calls;
        h.Scanner.Block();
        Guid id = await SeedAsync(RandomNumberGenerator.GetBytes(100));
        await FileJobs.EnqueueCheckAsync(queue, id, Token);
        using var stop = new CancellationTokenSource();
        await h.Worker.StartAsync(stop.Token);
        try
        {
            await h.Scanner.WaitForBlockedAsync(1);

            // Past the stale window (300 s) a maintenance interval at a time: each pass renews the claim.
            TimeSpan interval = FileCheckTimings.Default.MaintenanceInterval;
            TimeSpan stale = TimeSpan.FromSeconds(new FilesOptions().ScanJobStaleSeconds);
            for (TimeSpan moved = TimeSpan.Zero; moved <= stale + interval; moved += interval)
            {
                clock.Advance(interval);
                DateTime now = clock.GetUtcNow().UtcDateTime;
                await WaitForAsync(async () => await LockedAtAsync(id) >= now.AddSeconds(-1));
            }

            Assert.Equal((1, 1), await CheckJobAsync(id)); // still running, its first attempt: not released
            Assert.Empty(await queue.ClaimAsync("other-" + _nodeId, [FileJobs.CheckJobType], 10, Token));
            Assert.Equal(callsBefore + 1, h.Scanner.Calls);

            // At the deadline the file ends "could not be scanned" while the call is still blocked; the claim lives on
            // (this pass jumps the whole hour: its renewal comes before its sweep).
            clock.Advance(TimeSpan.FromMinutes(61));
            await WaitForAsync(async () => await CountAsync(
                "SELECT COUNT(*) FROM attachments WHERE id = @id AND scan_status = 3", id) == 1);
            Assert.Equal(1, h.Scanner.Blocked);

            // The call returns: its job is completed by the claim it was started with (attempt 1, never claimed again).
            h.Scanner.Release();
            await WaitForAsync(async () => await CheckJobAsync(id) == (2, 1));
            Assert.Equal(1, h.Logged(LateEvent));
            Assert.Equal(callsBefore + 1, h.Scanner.Calls);
        }
        finally
        {
            h.Scanner.Release();
            await stop.CancelAsync();
            await h.Worker.StopAsync(CancellationToken.None);
        }
    }

    [RequiresSqlServerFact]
    public async Task A_claim_left_under_this_workers_id_by_an_earlier_process_is_not_renewed_and_goes_stale()
    {
        // The worker id is the node's id and survives a restart: a claim the process before this one took is not in this
        // worker's memory, so it is not renewed and the sweep releases it.
        var clock = new FakeTimeProvider(fixture.Clock.GetUtcNow());
        var queue = new SqlJobQueue(fixture.Resolve<SqlConnectionSource>(), clock);
        Harness h = await CreateAsync(clock: clock, queue: queue);
        await DrainAsync(h);
        Guid id = await SeedAsync(RandomNumberGenerator.GetBytes(100), createdAgo: TimeSpan.FromMinutes(2));
        await FileJobs.EnqueueCheckAsync(queue, id, Token);
        ClaimedJob left = Assert.Single(await queue.ClaimAsync(_nodeId, [FileJobs.CheckJobType], 1, Token));

        clock.Advance(TimeSpan.FromSeconds(new FilesOptions().ScanJobStaleSeconds) + TimeSpan.FromMinutes(1));
        Assert.True((await h.Worker.MaintainAsync(Token)).Released >= 1);

        Assert.Equal((0, 1), await CheckJobAsync(id)); // back in the queue
        Assert.False(await queue.RenewAsync(left, _nodeId, Token));
        await DrainAsync(h);
        Assert.Equal(ScanStatus.Clean, Assert.Single(h.Writer.Verdicts, v => v.AttachmentId == id).State);
    }

    [RequiresSqlServerFact]
    public async Task A_job_that_comes_back_to_a_call_still_running_on_this_node_starts_no_second_call()
    {
        // Closing audit, line 3 (review F1, the guard kept as the second line): when this node's renewals cannot reach SQL,
        // another node's stale sweep gives the job of a blocked call back. On the node of that call it must not take a
        // second slot for the same file, and the file gets no new job every pass while the call runs.
        Harness h = await CreateAsync();
        await DrainAsync(h);
        IJobQueue jobs = fixture.Resolve<IJobQueue>();
        Guid id = await SeedAsync(RandomNumberGenerator.GetBytes(100), createdAgo: TimeSpan.FromMinutes(2));
        await FileJobs.EnqueueCheckAsync(jobs, id, Token);

        int callsBefore = h.Scanner.Calls;
        h.Scanner.Block();
        Task first = Task.Run(() => h.Worker.RunOneAsync(Token));
        try
        {
            await h.Scanner.WaitForBlockedAsync(1);

            // The claim goes stale (its age past Yanki:Files:ScanJobStaleSeconds, no renewal reached SQL) and another
            // node's sweep releases it.
            await ExecuteAsync(
                "UPDATE jobs SET locked_at = DATEADD(minute, -10, locked_at) WHERE dedupe_key = @key AND state = 1",
                new SqlParameter("@key", FileJobs.CheckDedupeKey(id)));
            Assert.True(await jobs.RequeueStaleAsync(FileJobs.CheckJobType, TimeSpan.FromSeconds(new FilesOptions().ScanJobStaleSeconds), Token) >= 1);

            // The job comes back to this node: ended, no second call (the drain also runs what earlier tests left; a
            // second call would block it, hence the bound).
            await DrainAsync(h).WaitAsync(TimeSpan.FromSeconds(30), Token);
            Assert.Equal(callsBefore + 1, h.Scanner.Calls);
            Assert.Equal(1, h.Scanner.Blocked);

            // While the call runs the file gets no new job.
            await h.Worker.MaintainAsync(Token);
            Assert.Equal(0, await CountAsync("SELECT COUNT(*) FROM jobs WHERE dedupe_key = N'file-check:' + LOWER(CONVERT(varchar(32), @id, 2)) AND state < 2", id));
        }
        finally
        {
            h.Scanner.Release();
            await first;
        }

        // The call that comes back has lost its claim: nothing is written, and the file is given a job again.
        Assert.DoesNotContain(h.Writer.Verdicts, v => v.AttachmentId == id);
        await h.Worker.MaintainAsync(Token);
        Assert.Equal(1, await CountAsync("SELECT COUNT(*) FROM jobs WHERE dedupe_key = N'file-check:' + LOWER(CONVERT(varchar(32), @id, 2)) AND state < 2", id));
        await DrainAsync(h);
        Assert.Equal(ScanStatus.Clean, Assert.Single(h.Writer.Verdicts, v => v.AttachmentId == id).State);
    }

    [RequiresSqlServerFact]
    public async Task A_job_that_ends_in_the_dead_letters_writes_could_not_be_scanned_and_so_does_one_lost_on_its_last_claim()
    {
        Harness h = await CreateAsync();

        // A run that fails on the last allowed attempt: the queue dead-letters it and the worker writes the verdict.
        h.Scanner.Throw = true;
        Guid failing = await SeedAsync(RandomNumberGenerator.GetBytes(100));
        IJobQueue jobs = fixture.Resolve<IJobQueue>();
        await jobs.EnqueueAsync(FileJobs.CheckJobType, FileJobs.CheckPayload(failing), null, FileJobs.CheckDedupeKey(failing), maxAttempts: 1, Token);
        await DrainAsync(h);
        AttachmentVerdict dead = Assert.Single(h.Writer.Verdicts, v => v.AttachmentId == failing);
        Assert.Equal((ScanStatus.Failed, (ScanDetail?)ScanDetail.DeadLettered), (dead.State, dead.Detail));

        // A worker lost on the last claim: the stale sweep dead-letters the job, the maintenance finds the file.
        Guid lost = await SeedAsync(RandomNumberGenerator.GetBytes(100), createdAgo: TimeSpan.FromMinutes(5));
        Guid job = await FileJobs.EnqueueCheckAsync(jobs, lost, Token);
        await ExecuteAsync(
            "UPDATE jobs SET state = 3, completed_at = @now WHERE id = @job",
            new SqlParameter("@job", job),
            new SqlParameter("@now", SqlDbType.DateTime2) { Value = fixture.Clock.GetUtcNow().UtcDateTime });

        await h.Worker.MaintainAsync(Token);

        AttachmentVerdict last = Assert.Single(h.Writer.Verdicts, v => v.AttachmentId == lost);
        Assert.Equal((ScanStatus.Failed, (ScanDetail?)ScanDetail.DeadLettered), (last.State, last.Detail));
    }

    [RequiresSqlServerFact]
    public async Task An_unreadable_share_spends_no_attempt_and_the_file_is_given_a_new_job()
    {
        Harness up = await CreateAsync();
        var down = new Harness(fixture, Path.Combine(_root, "missing-share"), _nodeId, scanning: true, roles: "api,worker");
        Guid id = await SeedAsync(RandomNumberGenerator.GetBytes(100), createdAgo: TimeSpan.FromMinutes(2));
        IJobQueue jobs = fixture.Resolve<IJobQueue>();

        // Its only allowed attempt meets the outage: before, that dead-lettered the file for good.
        await jobs.EnqueueAsync(FileJobs.CheckJobType, FileJobs.CheckPayload(id), null, FileJobs.CheckDedupeKey(id), maxAttempts: 1, Token);
        await DrainAsync(down);

        Assert.DoesNotContain(down.Writer.Verdicts, v => v.AttachmentId == id);
        Assert.Equal(1, await CountAsync("SELECT COUNT(*) FROM attachments WHERE id = @id AND scan_status = 0", id));
        Assert.Equal(0, await CountAsync(
            "SELECT COUNT(*) FROM jobs WHERE dedupe_key = N'file-check:' + LOWER(CONVERT(varchar(32), @id, 2)) AND state = 3", id));

        // The share is back: the maintenance gives the still-pending file a job and it is checked.
        await up.Worker.MaintainAsync(Token);
        await DrainAsync(up);
        Assert.Contains(up.Writer.Verdicts, v => v.AttachmentId == id && v.State == ScanStatus.Clean);
    }

    [RequiresSqlServerFact]
    public async Task A_pending_file_without_a_live_job_is_given_one()
    {
        Harness h = await CreateAsync();
        Guid id = await SeedAsync(RandomNumberGenerator.GetBytes(100), createdAgo: TimeSpan.FromMinutes(2));
        var store = new FileCheckStore(fixture.Resolve<SqlConnectionSource>());
        Assert.Contains(await store.ListOrphansAsync(fixture.Clock.GetUtcNow().UtcDateTime, 1000, Token), o => o.Id == id);

        await h.Worker.MaintainAsync(Token);

        // Now it has a live job: it is no orphan any more (the query matches FileJobs.CheckDedupeKey), and a second pass
        // enqueues nothing new.
        Assert.DoesNotContain(await store.ListOrphansAsync(fixture.Clock.GetUtcNow().UtcDateTime, 1000, Token), o => o.Id == id);
        await h.Worker.MaintainAsync(Token);

        Assert.Equal(1, await CountAsync(
            "SELECT COUNT(*) FROM jobs WHERE dedupe_key = N'file-check:' + LOWER(CONVERT(varchar(32), @id, 2))", id));
        await DrainAsync(h);
        Assert.Contains(h.Writer.Verdicts, v => v.AttachmentId == id && v.State == ScanStatus.Clean);
    }

    [RequiresSqlServerFact]
    public async Task A_condemned_row_is_done_for_the_job_and_never_an_orphan()
    {
        // m4-files-integration B2: a cancelled upload (or a deleted message's file) is condemned before its content goes;
        // the job neither checks it nor waits for a file that will not come, and the maintenance gives it no new job.
        Harness h = await CreateAsync();
        Guid id = await SeedAsync(RandomNumberGenerator.GetBytes(100), createdAgo: TimeSpan.FromMinutes(2));
        await ExecuteAsync(
            "UPDATE attachments SET deleted_at = SYSUTCDATETIME() WHERE id = @id",
            new SqlParameter("@id", SqlDbType.Binary, 16) { Value = MessageIdStorage.ToBytes(id) });

        Assert.Equal(new CheckResult(CheckOutcome.Gone), await h.Processor.CheckAsync(id, claim: null, Token));
        Assert.Equal(new CheckResult(CheckOutcome.Gone), await h.Processor.EndUncheckedAsync(id, ScanDetail.TimedOut, Token));
        Assert.Empty(h.Writer.Verdicts);
        Assert.Equal(0, h.Scanner.Calls);
        var store = new FileCheckStore(fixture.Resolve<SqlConnectionSource>());
        Assert.DoesNotContain(await store.ListOrphansAsync(fixture.Clock.GetUtcNow().UtcDateTime, 1000, Token), o => o.Id == id);
    }

    [RequiresSqlServerFact]
    public async Task A_harmful_file_loses_its_content_and_its_thumbnails_while_the_rows_and_one_audit_line_stay()
    {
        Harness h = await CreateAsync();
        byte[] harmful = [.. RandomNumberGenerator.GetBytes(PartSize + 50), .. Marker];
        Guid file = await SeedAsync(harmful);
        Guid thumbnail = await SeedAsync(RandomNumberGenerator.GetBytes(300), thumbnailOf: file);

        Assert.Equal(ScanStatus.Infected, (await h.Processor.CheckAsync(file, null, Token)).State);

        Assert.False(File.Exists(PathOf(file)));
        Assert.False(File.Exists(PathOf(thumbnail)));
        Assert.Equal(2, await CountAsync("SELECT COUNT(*) FROM attachments WHERE (id = @id OR thumbnail_of = @id) AND content_deleted_at IS NOT NULL", file));
        Assert.Equal(1, await AuditLinesAsync(file));

        // The line is a security record an administrator reads: no conversation, no message, no name (docs/admin-api.md).
        // Its target id is the harmful list's id; what it says of the file is what that list's row says.
        using (JsonDocument data = await AuditDataAsync(file))
        {
            JsonElement line = data.RootElement;
            Assert.Equal(
                ["kind", "thumbnailOf", "uploaderId", "uploadedAt", "mediaType", "size", "sha256", "cause", "amsiResult", "provider", "providerVersion", "node"],
                line.EnumerateObject().Select(p => p.Name));
            (Guid uploader, DateTime created) = await ListedAsAsync(file);
            Assert.Equal("file", line.GetProperty("kind").GetString());
            Assert.Equal(JsonValueKind.Null, line.GetProperty("thumbnailOf").ValueKind);
            Assert.Equal(uploader, line.GetProperty("uploaderId").GetGuid());
            Assert.Equal(created, line.GetProperty("uploadedAt").GetDateTime().ToUniversalTime());
            Assert.Equal("application/octet-stream", line.GetProperty("mediaType").GetString());
            Assert.Equal(harmful.Length, line.GetProperty("size").GetInt64());
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(harmful)), line.GetProperty("sha256").GetString());
            Assert.Equal("scanner", line.GetProperty("cause").GetString());
            Assert.Equal(AmsiResults.Detected, line.GetProperty("amsiResult").GetInt32());
            Assert.Equal(Provider.Identity, line.GetProperty("provider").GetString());
            Assert.Equal(Provider.Version, line.GetProperty("providerVersion").GetString());
            Assert.Equal(_nodeId, line.GetProperty("node").GetString());
        }

        // The thumbnail's own job, delivered later, finds it decided (the writer marked it with its file) and writes nothing.
        Assert.Equal(CheckOutcome.AlreadyDecided, (await h.Processor.CheckAsync(thumbnail, null, Token)).Outcome);

        // The file's job delivered twice: no second verdict, no second audit line.
        Assert.Equal(CheckOutcome.AlreadyDecided, (await h.Processor.CheckAsync(file, null, Token)).Outcome);
        Assert.Single(h.Writer.Verdicts, v => v.AttachmentId == file);
        Assert.Equal(1, await AuditLinesAsync(file));

        // A thumbnail completed after its file was found harmful is never scanned (so never clean, never a preview) and
        // its content leaves the share (a file has at most one thumbnail: a second harmful file without one).
        Guid alone = await SeedAsync([.. RandomNumberGenerator.GetBytes(200), .. Marker]);
        Assert.Equal(ScanStatus.Infected, (await h.Processor.CheckAsync(alone, null, Token)).State);
        Guid late = await SeedAsync(RandomNumberGenerator.GetBytes(300), thumbnailOf: alone);
        int calls = h.Scanner.Calls;
        Assert.Equal(new CheckResult(CheckOutcome.Written, ScanStatus.Infected), await h.Processor.CheckAsync(late, null, Token));
        Assert.Equal(calls, h.Scanner.Calls);
        Assert.False(File.Exists(PathOf(late)));
        Assert.Equal(1, await CountAsync("SELECT COUNT(*) FROM attachments WHERE id = @id AND content_deleted_at IS NOT NULL", late));

        // Thumbnails are not listed: the thumbnail's line names its file, the harmful list's row.
        using JsonDocument lateData = await AuditDataAsync(late);
        Assert.Equal("thumbnail", lateData.RootElement.GetProperty("kind").GetString());
        Assert.Equal(alone, lateData.RootElement.GetProperty("thumbnailOf").GetGuid());
        Assert.Equal("file", lateData.RootElement.GetProperty("cause").GetString());
        Assert.Equal(JsonValueKind.Null, lateData.RootElement.GetProperty("sha256").ValueKind);
        Assert.Equal(JsonValueKind.Null, lateData.RootElement.GetProperty("amsiResult").ValueKind);
    }

    [RequiresSqlServerFact]
    public async Task A_harmful_thumbnail_leaves_its_clean_file_alone_and_a_failed_removal_is_left_for_the_sweeper()
    {
        Harness h = await CreateAsync();
        Guid file = await SeedAsync(RandomNumberGenerator.GetBytes(500));
        Guid thumbnail = await SeedAsync([.. RandomNumberGenerator.GetBytes(10), .. Marker], thumbnailOf: file);

        // The content cannot be removed now: a writer handle without delete sharing is open on it.
        CheckResult thumbResult;
        using (new FileStream(PathOf(thumbnail), FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            thumbResult = await h.Processor.CheckAsync(thumbnail, null, Token);
        }

        Assert.Equal(ScanStatus.Infected, thumbResult.State);
        Assert.True(File.Exists(PathOf(thumbnail)));
        Assert.Equal(1, await CountAsync("SELECT COUNT(*) FROM attachments WHERE id = @id AND scan_status = 2 AND content_deleted_at IS NULL", thumbnail));

        Assert.Equal(ScanStatus.Clean, (await h.Processor.CheckAsync(file, null, Token)).State);
        Assert.True(File.Exists(PathOf(file)));
        Assert.Equal(0, await CountAsync("SELECT COUNT(*) FROM attachments WHERE id = @id AND content_deleted_at IS NOT NULL", file));

        // A later delivery of the thumbnail's job finishes the removal.
        Assert.Equal(CheckOutcome.AlreadyDecided, (await h.Processor.CheckAsync(thumbnail, null, Token)).Outcome);
        Assert.False(File.Exists(PathOf(thumbnail)));
        Assert.Equal(1, await AuditLinesAsync(thumbnail));
    }

    [RequiresSqlServerFact]
    public async Task The_proof_action_scans_the_sample_at_the_end_of_a_buffer_of_the_file_limit_and_records_the_outcome()
    {
        Harness h = await CreateAsync(proof: false);
        ScannerProofAction action = h.ProofAction(pinnedNodeId: true);

        ProofAttempt attempt = await action.RunAsync(Token);

        Assert.True(attempt.Detected, attempt.Message);
        Assert.Equal(FileContract.DefaultMaxFileBytes, h.Scanner.LastLength);
        Assert.Equal(FileContract.DefaultMaxFileBytes - Marker.Length, h.Scanner.LastMarkerOffset); // at the END
        ScannerProof row = (await new ScannerProofStore(fixture.Resolve<SqlConnectionSource>()).ReadAsync(_nodeId, Token))!;
        Assert.Equal((true, Provider.Identity, Provider.Version, FileContract.DefaultMaxFileBytes), (row.Detected, row.Provider, row.ProviderVersion, row.ProvenSizeBytes));

        // A provider that does not detect it: recorded as a failed attempt.
        h.Scanner.IgnoreMarker = true;
        Assert.False((await action.RunAsync(Token)).Detected);
        Assert.False((await new ScannerProofStore(fixture.Resolve<SqlConnectionSource>()).ReadAsync(_nodeId, Token))!.Detected);

        // A node id the service would not share is refused before anything is scanned.
        int calls = h.Scanner.Calls;
        Assert.False((await h.ProofAction(pinnedNodeId: false).RunAsync(Token)).Attempted);
        Assert.Equal(calls, h.Scanner.Calls);
    }

    /// <summary>
    /// The numbers of the package (diagnostic): one 100 MiB file end to end through the job with the REAL AMSI provider
    /// (read, part and whole hashes, one scan), then two at once, with the process's private bytes sampled meanwhile. Only
    /// the decision is fake: the proof row names the real provider without any test string. Runs only with
    /// <c>YANKI_SCAN_MEASURE_DIR</c> set to a folder for the large files (removed at the end); writes <c>scan-measure.txt</c>.
    /// </summary>
    [RequiresScanMeasurementFact]
    public async Task Measure_a_100_MiB_file_end_to_end_and_two_at_once()
    {
        string folder = Environment.GetEnvironmentVariable(RequiresScanMeasurementFactAttribute.Variable)!;
        using var amsi = new AmsiScanner();
        ScannerProvider provider = amsi.ReadProvider() ?? throw new InvalidOperationException("No AMSI provider is registered.");
        string root = Path.Combine(folder, "share-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        var report = new StringBuilder();
        try
        {
            await WriteProofAsync(provider, FileContract.MaxFileBytesCeiling);
            var h = new Harness(fixture, root, _nodeId, scanning: true, roles: "api,worker", realScanner: amsi);
            const int Size = 100 << 20;
            async Task<Guid> SeedLargeAsync()
            {
                byte[] content = RandomNumberGenerator.GetBytes(Size); // the seed only; the job never holds a managed copy
                return await SeedAsync(content, partSize: FileContract.PartBytes, root: root);
            }

            Guid[] ids = [await SeedLargeAsync(), await SeedLargeAsync(), await SeedLargeAsync(), await SeedLargeAsync()];
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            report.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"provider: {provider.Identity} | {provider.Version}");
            report.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"cpus: {Environment.ProcessorCount}, server GC: {System.Runtime.GCSettings.IsServerGC}");

            for (int run = 0; run < 2; run++)
            {
                (TimeSpan wall, long baseline, long peak, CheckResult[] results, long managed) = await MeasureAsync(() => [h.Processor.CheckAsync(ids[run], null, Token)]);
                report.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"one file, run {run + 1}: {wall.TotalMilliseconds:0} ms, verdict {results[0].State}, private {baseline >> 20} MiB -> peak {peak >> 20} MiB (+{(peak - baseline) >> 20} MiB), managed allocations {managed >> 10} KiB");
            }

            {
                (TimeSpan wall, long baseline, long peak, CheckResult[] results, long managed) = await MeasureAsync(() =>
                [
                    Task.Run(() => h.Processor.CheckAsync(ids[2], null, Token)),
                    Task.Run(() => h.Processor.CheckAsync(ids[3], null, Token)),
                ]);
                report.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"two at once: {wall.TotalMilliseconds:0} ms wall, verdicts {results[0].State}/{results[1].State}, private {baseline >> 20} MiB -> peak {peak >> 20} MiB (+{(peak - baseline) >> 20} MiB), managed allocations {managed >> 10} KiB");
            }

            Assert.All(h.Writer.Verdicts, v => Assert.Equal(ScanStatus.Clean, v.State));
        }
        finally
        {
            await File.WriteAllTextAsync(Path.Combine(folder, "scan-measure.txt"), report.ToString(), Token);
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<(TimeSpan Wall, long Baseline, long Peak, CheckResult[] Results, long Allocated)> MeasureAsync(Func<Task<CheckResult>[]> start)
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        self.Refresh();
        long baseline = self.PrivateMemorySize64;
        long peak = baseline;
        using var stop = new CancellationTokenSource();
        Task sampler = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                self.Refresh();
                peak = Math.Max(peak, self.PrivateMemorySize64);
                await Task.Delay(5, CancellationToken.None);
            }
        });
        long allocated = GC.GetTotalAllocatedBytes(precise: true);
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        CheckResult[] results = await Task.WhenAll(start());
        TimeSpan wall = System.Diagnostics.Stopwatch.GetElapsedTime(t0);
        await stop.CancelAsync();
        await sampler;
        return (wall, baseline, peak, results, GC.GetTotalAllocatedBytes(precise: true) - allocated);
    }

    [RequiresSqlServerFact]
    public async Task A_proof_one_day_past_its_maximum_age_is_not_valid_and_the_doctor_says_it_expired()
    {
        Harness h = await CreateAsync(proofAge: TimeSpan.FromDays(31)); // default maximum: 30 days
        Guid id = await SeedAsync(RandomNumberGenerator.GetBytes(100));

        Assert.Equal(new CheckResult(CheckOutcome.Written, ScanStatus.Skipped, ScanDetail.NoProof), await h.Processor.CheckAsync(id, null, Token));
        Assert.Equal(0, h.Scanner.Calls);

        DoctorResult doctor = await h.Doctor().RunAsync(Token);
        Assert.Equal(DoctorSeverity.Error, doctor.Severity);
        Assert.Contains("EXPIRED", doctor.Message, StringComparison.Ordinal);

        // Renewed by the operator's action, the same node calls files clean again.
        Assert.True((await h.ProofAction(pinnedNodeId: true).RunAsync(Token)).Detected);
        Guid after = await SeedAsync(RandomNumberGenerator.GetBytes(100));
        Assert.Equal(ScanStatus.Clean, (await h.Processor.CheckAsync(after, null, Token)).State);
    }

    [RequiresSqlServerFact]
    public async Task A_proof_about_to_expire_still_scans_and_the_doctor_warns_with_the_date()
    {
        Harness h = await CreateAsync(proofAge: TimeSpan.FromDays(25.5)); // 4.5 days left
        Guid id = await SeedAsync(RandomNumberGenerator.GetBytes(100));

        Assert.Equal(ScanStatus.Clean, (await h.Processor.CheckAsync(id, null, Token)).State);

        DoctorResult doctor = await h.Doctor().RunAsync(Token);
        Assert.Equal(DoctorSeverity.Warning, doctor.Severity);
        Assert.Contains("expires at", doctor.Message, StringComparison.Ordinal);
        Assert.Contains("in 4 day(s)", doctor.Message, StringComparison.Ordinal);
        Assert.True(doctor.Details!.ContainsKey("proofExpiresAt"));

        // Ten days younger it is not yet worth a warning (other tests' failed files may still make doctor warn).
        h = await CreateAsync(proofAge: TimeSpan.FromDays(15.5));
        Assert.DoesNotContain("expires", (await h.Doctor().RunAsync(Token)).Message, StringComparison.Ordinal);
    }

    [RequiresSqlServerFact]
    public async Task Defender_off_or_passive_makes_the_proof_invalid_and_an_unknown_status_leaves_it_to_the_age()
    {
        foreach (DefenderStatusReading reading in new[]
        {
            DefenderActive with { RealTimeProtectionEnabled = false },
            DefenderActive with { AMRunningMode = "Passive" },
        })
        {
            Harness off = await CreateAsync(provider: DefenderProvider, defender: reading);
            Guid id = await SeedAsync(RandomNumberGenerator.GetBytes(100));
            Assert.Equal(new CheckResult(CheckOutcome.Written, ScanStatus.Skipped, ScanDetail.NoProof), await off.Processor.CheckAsync(id, null, Token));
            Assert.Equal(0, off.Scanner.Calls);
            DoctorResult doctor = await off.Doctor().RunAsync(Token);
            Assert.Equal(DoctorSeverity.Error, doctor.Severity);
            Assert.Contains("Defender", doctor.Message, StringComparison.Ordinal);
        }

        // The status cannot be read (no rights, the class absent): the proof is used; doctor says "status unknown".
        Harness unknown = await CreateAsync(provider: DefenderProvider, defender: DefenderStatusReading.Unreadable("access denied, HRESULT 0x80041003"));
        Guid scanned = await SeedAsync(RandomNumberGenerator.GetBytes(100));
        Assert.Equal(ScanStatus.Clean, (await unknown.Processor.CheckAsync(scanned, null, Token)).State);
        DoctorResult unknownDoctor = await unknown.Doctor().RunAsync(Token);
        Assert.Equal(DoctorSeverity.Warning, unknownDoctor.Severity);
        Assert.StartsWith("status unknown", unknownDoctor.Details!["defenderStatus"], StringComparison.Ordinal);

        // A provider that is not Defender: Defender's status is not read at all, the proof (and its age) decide.
        Harness other = await CreateAsync(defender: DefenderActive with { RealTimeProtectionEnabled = false });
        Guid otherId = await SeedAsync(RandomNumberGenerator.GetBytes(100));
        Assert.Equal(ScanStatus.Clean, (await other.Processor.CheckAsync(otherId, null, Token)).State);
        Assert.Equal(0, other.DefenderReader.Reads);
    }

    // ---- harness ----

    /// <summary>Runs every due check job (the class shares one database: other tests may have left jobs).</summary>
    private static async Task DrainAsync(Harness h)
    {
        while (await h.Worker.RunOneAsync(Token))
        {
        }
    }

    private async Task<Harness> CreateAsync(
        bool proof = true,
        bool scanning = true,
        string roles = "api,worker",
        long provenBytes = FileContract.MaxFileBytesCeiling,
        ScannerProvider? provider = null,
        DefenderStatusReading? defender = null,
        TimeSpan? proofAge = null,
        FakeTimeProvider? clock = null,
        IJobQueue? queue = null)
    {
        Directory.CreateDirectory(_root);
        provider ??= Provider;
        if (proof)
        {
            await WriteProofAsync(provider, provenBytes, checkedAt: fixture.Clock.GetUtcNow().UtcDateTime - (proofAge ?? TimeSpan.Zero));
        }
        else
        {
            await ExecuteAsync("DELETE FROM scanner_proofs WHERE node_id = @node", new SqlParameter("@node", _nodeId));
        }

        var h = new Harness(fixture, _root, _nodeId, scanning, roles, defender: defender ?? DefenderActive, clock: clock, queue: queue);
        h.Scanner.Provider = provider;
        return h;
    }

    private Task WriteProofAsync(ScannerProvider provider, long size, bool detected = true, DateTime? checkedAt = null) =>
        new ScannerProofStore(fixture.Resolve<SqlConnectionSource>()).WriteAsync(
            new ScannerProof
            {
                NodeId = _nodeId,
                Provider = provider.Identity,
                ProviderVersion = provider.Version,
                ProvenSizeBytes = size,
                Detected = detected,
                CheckedAt = checkedAt ?? fixture.Clock.GetUtcNow().UtcDateTime,
            },
            Token);

    private string PathOf(Guid id) => Path.Combine(_root, BlobKeys.Final(id).Replace('/', Path.DirectorySeparatorChar));

    /// <summary>A completed upload: the stored file, its session with parts of <see cref="PartSize"/>, and the pending row.</summary>
    private async Task<Guid> SeedAsync(byte[] content, Guid? thumbnailOf = null, TimeSpan? createdAgo = null, int partSize = PartSize, string? root = null)
    {
        Guid id = UuidV7.Shared.Next();
        string path = root is null ? PathOf(id) : Path.Combine(root, BlobKeys.Final(id).Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, content, Token);

        DateTime created = fixture.Clock.GetUtcNow().UtcDateTime - (createdAgo ?? TimeSpan.Zero);
        created = new DateTime(created.Ticks - (created.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
        int partCount = (content.Length + partSize - 1) / partSize;
        byte kind = thumbnailOf is null ? (byte)0 : (byte)1;
        Guid conversation = Guid.NewGuid();
        Guid uploader = Guid.NewGuid();

        await using SqlConnection connection = await fixture.OpenAsync(Token);
        await using (var command = new SqlCommand(
            """
            INSERT INTO upload_sessions (id, kind, thumbnail_of, conversation_id, uploader_id, state, file_name, media_type,
                                         size_bytes, part_size, part_count, created_at, expires_at)
            VALUES (@id, @kind, @thumb, @conv, @up, 1, N'x.bin', 'application/octet-stream', @size, @part, @count, @at, DATEADD(day, 1, @at));
            INSERT INTO attachments (id, kind, thumbnail_of, conversation_id, uploader_id, object_key, stored_at, file_name, media_type,
                                     size_bytes, scan_status, has_preview, created_at)
            VALUES (@id, @kind, @thumb, @conv, @up, @key, @at, N'x.bin', 'application/octet-stream', @size, 0, 0, @at);
            """,
            connection))
        {
            command.Parameters.Add("@id", SqlDbType.Binary, 16).Value = MessageIdStorage.ToBytes(id);
            command.Parameters.Add("@kind", SqlDbType.TinyInt).Value = kind;
            command.Parameters.Add("@thumb", SqlDbType.Binary, 16).Value = thumbnailOf is { } t ? MessageIdStorage.ToBytes(t) : DBNull.Value;
            command.Parameters.Add("@conv", SqlDbType.UniqueIdentifier).Value = conversation;
            command.Parameters.Add("@up", SqlDbType.UniqueIdentifier).Value = uploader;
            command.Parameters.Add("@size", SqlDbType.BigInt).Value = (long)content.Length;
            command.Parameters.Add("@part", SqlDbType.Int).Value = partSize;
            command.Parameters.Add("@count", SqlDbType.Int).Value = partCount;
            command.Parameters.Add("@key", SqlDbType.VarChar, 200).Value = BlobKeys.Final(id);
            command.Parameters.Add("@at", SqlDbType.DateTime2).Value = created;
            await command.ExecuteNonQueryAsync(Token);
        }

        for (int n = 1; n <= partCount; n++)
        {
            int offset = (n - 1) * partSize;
            int length = Math.Min(partSize, content.Length - offset);
            await using var part = new SqlCommand(
                "INSERT INTO upload_parts (session_id, part_number, size_bytes, sha256, received_at) VALUES (@id, @n, @size, @sha, SYSUTCDATETIME());",
                connection);
            part.Parameters.Add("@id", SqlDbType.Binary, 16).Value = MessageIdStorage.ToBytes(id);
            part.Parameters.Add("@n", SqlDbType.Int).Value = n;
            part.Parameters.Add("@size", SqlDbType.Int).Value = length;
            part.Parameters.Add("@sha", SqlDbType.Binary, 32).Value = SHA256.HashData(content.AsSpan(offset, length));
            await part.ExecuteNonQueryAsync(Token);
        }

        return id;
    }

    private async Task<int> CountAsync(string sql, Guid[] ids) =>
        await fixture.ScalarAsync<int>(
            sql,
            Token,
            new SqlParameter("@a", SqlDbType.Binary, 16) { Value = MessageIdStorage.ToBytes(ids[0]) },
            new SqlParameter("@b", SqlDbType.Binary, 16) { Value = MessageIdStorage.ToBytes(ids[1]) },
            new SqlParameter("@c", SqlDbType.Binary, 16) { Value = MessageIdStorage.ToBytes(ids[2]) },
            new SqlParameter("@d", SqlDbType.TinyInt) { Value = (byte)ScanDetail.TimedOut });

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        DateTime giveUp = DateTime.UtcNow.AddSeconds(30);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < giveUp, "The condition was not met within 30 s.");
            await Task.Delay(50, CancellationToken.None);
        }
    }

    /// <summary>The claim time of the file's check job.</summary>
    private async Task<DateTime> LockedAtAsync(Guid id) =>
        DateTime.SpecifyKind(
            await fixture.ScalarAsync<DateTime>(
                "SELECT TOP (1) locked_at FROM jobs WHERE dedupe_key = @key ORDER BY created_at DESC",
                Token,
                new SqlParameter("@key", FileJobs.CheckDedupeKey(id))),
            DateTimeKind.Utc);

    /// <summary>The state and attempts of the file's check job (one per file in these tests).</summary>
    private async Task<(int State, int Attempts)> CheckJobAsync(Guid id)
    {
        int packed = await fixture.ScalarAsync<int>(
            "SELECT TOP (1) CONVERT(int, state) * 1000 + attempts FROM jobs WHERE dedupe_key = @key ORDER BY created_at DESC",
            Token,
            new SqlParameter("@key", FileJobs.CheckDedupeKey(id)));
        return (packed / 1000, packed % 1000);
    }

    private async Task<int> CountAsync(string sql, Guid id) =>
        await fixture.ScalarAsync<int>(sql, Token, new SqlParameter("@id", SqlDbType.Binary, 16) { Value = MessageIdStorage.ToBytes(id) });

    /// <summary>The publication jobs of <paramref name="id"/>'s verdicts in <paramref name="state"/>, never claimed (attempts 0).</summary>
    private Task<int> PublishJobsAsync(Guid id, int state) =>
        fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM jobs WHERE dedupe_key LIKE N'file-verdict-publish:' + LOWER(CONVERT(varchar(32), @id, 2)) + N':%' AND state = @s AND attempts = 0",
            Token,
            new SqlParameter("@id", SqlDbType.Binary, 16) { Value = MessageIdStorage.ToBytes(id) },
            new SqlParameter("@s", SqlDbType.Int) { Value = state });

    private Task<int> AuditLinesAsync(Guid id) =>
        fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM audit_logs WHERE action = N'file.harmful' AND target_type = N'attachment' AND target_id = @t",
            Token,
            new SqlParameter("@t", id.ToString("D")));

    private async Task<JsonDocument> AuditDataAsync(Guid id) =>
        JsonDocument.Parse((await fixture.ScalarAsync<string>(
            "SELECT data FROM audit_logs WHERE action = N'file.harmful' AND target_type = N'attachment' AND target_id = @t",
            Token,
            new SqlParameter("@t", id.ToString("D"))))!);

    /// <summary>The sender and completion time the harmful list shows for the attachment.</summary>
    private async Task<(Guid Uploader, DateTime CreatedAt)> ListedAsAsync(Guid id)
    {
        await using SqlConnection connection = await fixture.OpenAsync(Token);
        await using var command = new SqlCommand("SELECT uploader_id, created_at FROM attachments WHERE id = @id", connection);
        command.Parameters.Add("@id", SqlDbType.Binary, 16).Value = MessageIdStorage.ToBytes(id);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(Token);
        Assert.True(await reader.ReadAsync(Token));
        return (reader.GetGuid(0), DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc));
    }

    private async Task ExecuteAsync(string sql, params SqlParameter[] parameters)
    {
        await using SqlConnection connection = await fixture.OpenAsync(Token);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync(Token);
    }

    private sealed class Harness
    {
        private readonly YankiDatabaseFixture _fixture;
        private readonly NodeInfo _node;
        private readonly IOptions<FilesOptions> _options;

        public Harness(
            YankiDatabaseFixture fixture,
            string root,
            string nodeId,
            bool scanning,
            string roles,
            IMalwareScanner? realScanner = null,
            DefenderStatusReading? defender = null,
            FakeTimeProvider? clock = null,
            IJobQueue? queue = null)
        {
            _fixture = fixture;
            _clock = clock ?? fixture.Clock;
            _node = NodeInfo.Create(new NodeOptions { Id = nodeId, Roles = roles }, TimeProvider.System);
            Watch = new ScanCallWatch(_clock, _node, new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>());
            _options = Options.Create(new FilesOptions { ShareUnc = root, ScanWithAmsi = scanning });
            var services = new ServiceCollection();
            services.AddSingleton<IAttachmentVerdictWriter>(Writer = new FakeWriter(fixture));
            services.AddSingleton<IAttachmentVerdictPublisher>(Publisher = new FakePublisher());
            services.AddSingleton(fixture.Resolve<IJobQueue>());
            ServiceProvider provider = services.BuildServiceProvider();

            SqlConnectionSource sql = fixture.Resolve<SqlConnectionSource>();
            var store = new FileCheckStore(sql);
            _store = store;
            _realScanner = realScanner;
            DefenderReader = new FakeDefenderReader(defender ?? DefenderActive);
            Defender = new DefenderStatusMonitor(DefenderReader, fixture.Clock, NullLogger<DefenderStatusMonitor>.Instance);
            Processor = new FileCheckProcessor(
                store,
                new ShareBlobStore(root),
                realScanner ?? Scanner,
                new ScannerProofStore(sql),
                Defender,
                new FilePolicyReader(sql, fixture.Clock),
                _options,
                _node,
                _clock,
                Watch,
                provider,
                new CapturedLogger<FileCheckProcessor>(Logs));
            Worker = new FileCheckWorker(
                Processor,
                store,
                queue ?? fixture.Resolve<IJobQueue>(),
                _options,
                _node,
                _clock,
                FileCheckTimings.Default,
                Watch,
                new CapturedLogger<FileCheckWorker>(Logs));
        }

        private readonly FakeTimeProvider _clock;

        /// <summary>The lines the processor and the worker logged.</summary>
        public CapturingLoggerProvider Logs { get; } = new();

        /// <summary>How many lines carry event <paramref name="eventId"/>.</summary>
        public int Logged(int eventId) => Logs.Lines.Count(l => l.Contains($"[{eventId}]", StringComparison.Ordinal));

        public ScanCallWatch Watch { get; }

        public FileScannerHealthCheck Health() => new(Watch);

        private readonly FileCheckStore _store;
        private readonly IMalwareScanner? _realScanner;

        public FakeScanner Scanner { get; } = new();

        public FakeDefenderReader DefenderReader { get; }

        public DefenderStatusMonitor Defender { get; }

        public FileScannerDoctorCheck Doctor(bool shareConfigured = true)
        {
            SqlConnectionSource sql = _fixture.Resolve<SqlConnectionSource>();
            return new FileScannerDoctorCheck(
                _options,
                _node,
                _realScanner ?? Scanner,
                new ScannerProofStore(sql),
                Defender,
                new FilePolicyReader(sql, _fixture.Clock),
                _store,
                new ServiceCollection().BuildServiceProvider(),
                _clock,
                new ShareBlobStore(shareConfigured ? _options.Value.ShareUnc : null));
        }

        public FakeWriter Writer { get; }

        public FakePublisher Publisher { get; }

        public FileCheckProcessor Processor { get; }

        public FileCheckWorker Worker { get; }

        public ScannerProofAction ProofAction(bool pinnedNodeId)
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(pinnedNodeId ? new Dictionary<string, string?> { ["Yanki:Node:Id"] = _node.NodeId } : [])
                .Build();
            SqlConnectionSource sql = _fixture.Resolve<SqlConnectionSource>();
            return new ScannerProofAction(
                Scanner,
                new FakeSample(),
                new ScannerProofStore(sql),
                Defender,
                new FilePolicyReader(sql, _fixture.Clock),
                _options,
                _node,
                configuration,
                _fixture.Clock,
                NullLogger<ScannerProofAction>.Instance);
        }
    }

    /// <summary>Defender's status as the test sets it; counts the reads (none for another provider).</summary>
    private sealed class FakeDefenderReader(DefenderStatusReading reading) : IDefenderStatusReader
    {
        public int Reads { get; private set; }

        public DefenderStatusReading Read()
        {
            Reads++;
            return reading;
        }
    }

    /// <summary>A harmless marker in place of the standard test string.</summary>
    private sealed class FakeSample : IScannerTestSample
    {
        public byte[] CreateBytes() => (byte[])Marker.Clone();
    }

    /// <summary>"Detects" the harmless marker; records what it was given.</summary>
    private sealed class FakeScanner : IMalwareScanner
    {
        public ScannerProvider? Provider { get; set; } = FileCheckTests.Provider;

        public ScannerProvider? ProviderAfterScan { get; set; }

        public bool IgnoreMarker { get; set; }

        public bool Throw { get; set; }

        private readonly object _gate = new();
        private bool _closed;
        private int _blocked;
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        /// <summary>Calls blocked in <see cref="Scan"/> now (see <see cref="Block"/>).</summary>
        public int Blocked => Volatile.Read(ref _blocked);

        public long LastLength { get; private set; }

        /// <summary>From now on every call blocks, as a hung provider does, until <see cref="Release"/>.</summary>
        public void Block()
        {
            lock (_gate)
            {
                _closed = true;
            }
        }

        public void Release()
        {
            lock (_gate)
            {
                _closed = false;
                Monitor.PulseAll(_gate);
            }
        }

        public async Task WaitForBlockedAsync(int count)
        {
            DateTime giveUp = DateTime.UtcNow.AddSeconds(30);
            while (Blocked < count)
            {
                Assert.True(DateTime.UtcNow < giveUp, $"{Blocked} of {count} calls blocked within 30 s.");
                await Task.Delay(20, CancellationToken.None);
            }
        }

        public long LastMarkerOffset { get; private set; } = -1;

        public ScannerProvider? ReadProvider() => Provider;

        public ScanResult Scan(ScanBuffer buffer, string contentName)
        {
            Interlocked.Increment(ref _calls);
            lock (_gate)
            {
                if (_closed)
                {
                    // Synchronous and not cancellable, like the provider call.
                    _blocked++;
                    while (_closed)
                    {
                        Monitor.Wait(_gate);
                    }

                    _blocked--;
                }
            }

            if (Throw)
            {
                throw new InvalidOperationException("fake scanner failure");
            }

            LastLength = buffer.Length;
            LastMarkerOffset = Find(buffer);
            if (ProviderAfterScan is not null)
            {
                Provider = ProviderAfterScan;
            }

            return LastMarkerOffset >= 0 && !IgnoreMarker
                ? new ScanResult(ScanVerdict.Malware, 0, AmsiResults.Detected)
                : new ScanResult(ScanVerdict.NoDetection, 0, AmsiResults.NotDetected);
        }

        private static long Find(ScanBuffer buffer)
        {
            // Reads in blocks (the proof's buffer is 100 MiB): no managed array of the buffer's size.
            byte[] block = new byte[(1 << 20) + Marker.Length];
            for (long offset = 0; offset < buffer.Length; offset += 1 << 20)
            {
                int count = (int)Math.Min(block.Length, buffer.Length - offset);
                buffer.Read(offset, block, 0, count);
                int at = block.AsSpan(0, count).IndexOf(Marker);
                if (at >= 0)
                {
                    return offset + at;
                }
            }

            return -1;
        }
    }

    /// <summary>
    /// Records the verdict and writes the state to the row as m4-files-message's writer does, and the publication job of
    /// the revision it returns (the real writer commits it in its transaction; here it follows the update).
    /// </summary>
    private sealed class FakeWriter(YankiDatabaseFixture fixture) : IAttachmentVerdictWriter
    {
        public List<AttachmentVerdict> Verdicts { get; } = [];

        public async Task<VerdictPublication?> WriteAsync(AttachmentVerdict verdict, CancellationToken cancellationToken)
        {
            Verdicts.Add(verdict);
            await using SqlConnection connection = await fixture.OpenAsync(cancellationToken);
            await using var command = new SqlCommand(
                """
                UPDATE attachments SET scan_status = @state, scan_detail = @detail, sha256 = @sha, scanned_by = @by, scanned_at = SYSUTCDATETIME()
                 WHERE id = @id;
                IF @state = 2
                    UPDATE attachments SET scan_status = 2 WHERE thumbnail_of = @id;
                SELECT conversation_id FROM attachments WHERE id = @id;
                """,
                connection);
            command.Parameters.Add("@id", SqlDbType.Binary, 16).Value = MessageIdStorage.ToBytes(verdict.AttachmentId);
            command.Parameters.Add("@state", SqlDbType.TinyInt).Value = (byte)verdict.State;
            command.Parameters.Add("@detail", SqlDbType.TinyInt).Value = verdict.Detail is { } d ? (byte)d : DBNull.Value;
            command.Parameters.Add("@sha", SqlDbType.Binary, 32).Value = verdict.Sha256 is { } s ? s.ToArray() : DBNull.Value;
            command.Parameters.Add("@by", SqlDbType.NVarChar, 128).Value = verdict.ScannedBy;
            object? conversation = await command.ExecuteScalarAsync(cancellationToken);
            if (conversation is not Guid c)
            {
                return null;
            }

            var publication = new VerdictPublication(c, verdict.AttachmentId, Verdicts.Count);
            await FileJobs.EnqueueVerdictPublishAsync(fixture.Resolve<IJobQueue>(), publication, cancellationToken);
            return publication;
        }
    }

    private sealed class FakePublisher : IAttachmentVerdictPublisher
    {
        public List<VerdictPublication> Published { get; } = [];

        public Task PublishAsync(VerdictPublication publication, CancellationToken cancellationToken)
        {
            Published.Add(publication);
            return Task.CompletedTask;
        }
    }
}
