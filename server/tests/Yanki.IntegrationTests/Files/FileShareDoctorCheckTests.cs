using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Yanki.Core.Configuration;
using Yanki.Core.Diagnostics;
using Yanki.Core.Domain;
using Yanki.Core.Files;
using Yanki.Core.Hosting;
using Yanki.Data;
using Yanki.Files;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Files;

/// <summary>
/// <c>yanki doctor</c>'s <c>files-share</c> check (M4 exit criterion 10) against a folder that is there, one that is missing
/// and one this account may not write, with the service's own record read from SQL.
/// </summary>
public sealed class FileShareDoctorCheckTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>, IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "yanki-tests", "share-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [RequiresSqlServerFact]
    public async Task A_share_that_is_there_is_ok_once_the_service_recorded_a_passing_check()
    {
        Directory.CreateDirectory(_root);
        (FileShareDoctorCheck check, FileShareCheckStore records, string nodeId) = Create(_root);

        // This identity can use the share, but the service has not recorded its own check: a warning.
        DoctorResult beforeService = await check.RunAsync(CancellationToken.None);
        Assert.Equal(DoctorSeverity.Warning, beforeService.Severity);

        ShareBlobStore store = Store(_root);
        FileShareProbeResult serviceCheck = await FileShareProbe.RunAsync(store, CancellationToken.None);
        Assert.True(serviceCheck.Available);
        await records.WriteAsync(nodeId, @"EXAMPLE\yanki-svc$", serviceCheck, CancellationToken.None);

        DoctorResult ok = await RunUntilMeasuredFastAsync(check);
        Assert.Equal(DoctorSeverity.Ok, ok.Severity);
        Assert.Equal(@"EXAMPLE\yanki-svc$", ok.Details!["serviceIdentity"]);
        Assert.Empty(Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)); // the probe cleans up

        // The service's own identity failing is an error even when doctor's identity passes.
        await records.WriteAsync(
            nodeId,
            @"EXAMPLE\yanki-svc$",
            new FileShareProbeResult(false, Core.Domain.ShareProbeStep.Write, unchecked((int)0x80070005), TimeSpan.Zero, "denied"),
            CancellationToken.None);
        DoctorResult serviceDenied = await check.RunAsync(CancellationToken.None);
        Assert.Equal(DoctorSeverity.Error, serviceDenied.Severity);
        Assert.Equal("Write", serviceDenied.Details!["serviceFailedStep"]);
    }

    [RequiresSqlServerFact]
    public async Task The_check_carries_its_latency_and_warns_when_the_share_is_slow()
    {
        Directory.CreateDirectory(_root);
        var store = new GatedBlobStore(Store(_root));
        (FileShareDoctorCheck check, FileShareCheckStore records, string nodeId) = Create(_root, store);
        await records.WriteAsync(nodeId, @"EXAMPLE\yanki-svc$", await FileShareProbe.RunAsync(store, CancellationToken.None), CancellationToken.None);

        DoctorResult fast = await RunUntilMeasuredFastAsync(check);
        Assert.Equal(DoctorSeverity.Ok, fast.Severity);
        Assert.InRange(int.Parse(fast.Details!["latencyMs"], System.Globalization.CultureInfo.InvariantCulture), 0, (int)FileShareDoctorCheck.SlowLatency.TotalMilliseconds);
        Assert.True(int.TryParse(fast.Details["serviceLatencyMs"], System.Globalization.CultureInfo.InvariantCulture, out _));

        // Each of the probe's calls (root, create, open, rename, read, delete) a little slower: the whole check passes
        // SlowLatency, and the warning names the time.
        store.Delay = FileShareDoctorCheck.SlowLatency / 4;
        DoctorResult slow = await check.RunAsync(CancellationToken.None);
        AssertSlowWarning(slow);
    }

    private static void AssertSlowWarning(DoctorResult slow)
    {
        Assert.Equal(DoctorSeverity.Warning, slow.Severity);
        int latency = int.Parse(slow.Details!["latencyMs"], System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(latency > FileShareDoctorCheck.SlowLatency.TotalMilliseconds, $"latency {latency} ms");
        Assert.Contains($"one check took {latency} ms", slow.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The first check whose own measurement is within <see cref="FileShareDoctorCheck.SlowLatency"/>. The probe measures
    /// itself in real time (it takes no clock), so a check that meets a slow moment of the machine is slow, and rightly says
    /// so: that is asserted, and the check is run again.
    /// </summary>
    private static async Task<DoctorResult> RunUntilMeasuredFastAsync(FileShareDoctorCheck check)
    {
        DateTime giveUp = DateTime.UtcNow + ShareCallClock.Guard;
        while (true)
        {
            DoctorResult result = await check.RunAsync(CancellationToken.None);
            if (int.Parse(result.Details!["latencyMs"], System.Globalization.CultureInfo.InvariantCulture) <= FileShareDoctorCheck.SlowLatency.TotalMilliseconds)
            {
                return result;
            }

            AssertSlowWarning(result);
            Assert.True(DateTime.UtcNow < giveUp, $"No check was fast on this machine; the last: {result.Message}");
        }
    }

    [RequiresSqlServerFact]
    public async Task A_share_that_hangs_is_unavailable_at_the_probes_time_out_and_a_second_probe_does_not_pile_up()
    {
        // A dead SMB server blocks file system calls instead of failing them: the probe is given up at its time-out, the
        // status says unavailable with the time-out named (also in the record doctor reads), and the next tick starts no
        // second probe while the first is still blocked.
        Directory.CreateDirectory(_root);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var store = new GatedBlobStore(Store(_root));
        var status = new FileShareStatus();
        string nodeId = "hang-" + Guid.NewGuid().ToString("N")[..8];
        var records = new FileShareCheckStore(fixture.Resolve<SqlConnectionSource>());
        var lines = new IdsLogger();
        using var monitor = new FileShareMonitor(
            store,
            status,
            records,
            Options.Create(new FilesOptions { ShareUnc = _root }),
            NodeInfo.Create(new NodeOptions { Id = nodeId, Roles = "api" }, TimeProvider.System),
            clock,
            lines);
        TimeSpan timeout = TimeSpan.FromSeconds(5);

        await monitor.ProbeOnceAsync(timeout, CancellationToken.None);
        AssertAvailable(status);

        // The process's first passing check writes 4001 (it closes a 4000 an earlier process may have left open), once.
        await monitor.ProbeOnceAsync(timeout, CancellationToken.None);
        Assert.Equal([YankiLogEventIds.FileShareAvailableAgain], lines.Ids);

        store.Hang();
        Task first = monitor.ProbeOnceAsync(timeout, CancellationToken.None);
        await WaitForAsync(() => store.HungProbeCalls == 1);
        Assert.False(first.IsCompleted);
        clock.Advance(timeout);
        await first.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(FileShareState.Unavailable, status.State);
        Assert.Equal(ShareProbeStep.Timeout, status.LastProbe!.FailedStep);
        (FileShareCheck record, _) = (await records.ReadAsync(nodeId, CancellationToken.None))!.Value;
        Assert.Equal((false, (ShareProbeStep?)ShareProbeStep.Timeout), (record.Available, record.FailedStep));

        // The next tick: the first probe is still blocked; no second one enters the store, the share stays unavailable.
        clock.Advance(TimeSpan.FromSeconds(15));
        await monitor.ProbeOnceAsync(timeout, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, store.HungProbeCalls);
        Assert.Equal(FileShareState.Unavailable, status.State);

        // The share comes back: the blocked probe ends, the next one passes.
        store.Release();
        await WaitForAsync(() => store.HungProbeCalls == 1 && first.IsCompleted);
        DateTime giveUp = DateTime.UtcNow + ShareCallClock.Guard;
        while (status.State != FileShareState.Available && DateTime.UtcNow < giveUp)
        {
            await monitor.ProbeOnceAsync(timeout, CancellationToken.None);
            await Task.Delay(20, CancellationToken.None);
        }

        AssertAvailable(status);

        // M4 (m4-lab2-findings, the lead's decisions): 4001, which the Application log admits by its id, is written at the
        // process's first passing check and after that only to answer the 4000 before it.
        Assert.Equal(
            [YankiLogEventIds.FileShareAvailableAgain, YankiLogEventIds.FilesStoreFirst, YankiLogEventIds.FileShareAvailableAgain],
            lines.Ids);
    }

    [RequiresSqlServerFact]
    public async Task A_file_call_that_finds_the_share_gone_records_the_row_at_once_and_once()
    {
        // M4 (m4-lab2-findings, decision 4): the laboratory's doctor showed the last probe's "OK" for eleven seconds while the
        // node already answered 503, because only the probe wrote the row. The probes here never tick (a fake clock): the
        // only writer between them is the change a file call found.
        Directory.CreateDirectory(_root);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var status = new FileShareStatus();
        ShareBlobStore store = Store(_root, status);
        string nodeId = "callrow-" + Guid.NewGuid().ToString("N")[..8];
        var records = new FileShareCheckStore(fixture.Resolve<SqlConnectionSource>());
        using var monitor = new FileShareMonitor(
            store,
            status,
            records,
            Options.Create(new FilesOptions { ShareUnc = _root }),
            NodeInfo.Create(new NodeOptions { Id = nodeId, Roles = "api" }, TimeProvider.System),
            clock,
            NullLogger<FileShareMonitor>.Instance);
        await monitor.StartAsync(CancellationToken.None);
        try
        {
            FileShareCheck first = await WaitForRowAsync(records, nodeId, static r => r.Available);

            // The share goes; a file call finds it gone (twice): the row says so, written once.
            Directory.Move(_root, _root + "-gone");
            await Assert.ThrowsAsync<BlobStoreUnavailableException>(() => store.GetInfoAsync(BlobKeys.Probe(), CancellationToken.None));
            FileShareCheck gone = await WaitForRowAsync(records, nodeId, static r => !r.Available);
            Assert.Equal(ShareProbeStep.Root, gone.FailedStep);
            Assert.True(gone.CheckedAt > first.CheckedAt);

            await Assert.ThrowsAsync<BlobStoreUnavailableException>(() => store.GetInfoAsync(BlobKeys.Probe(), CancellationToken.None));
            await Task.Delay(500, CancellationToken.None);
            Assert.Equal(gone.CheckedAt, (await records.ReadAsync(nodeId, CancellationToken.None))!.Value.Check.CheckedAt);

            // The share comes back: the next probe passes and the row says so (its own rule unchanged: 15 s).
            Directory.Move(_root + "-gone", _root);
            clock.Advance(TimeSpan.FromSeconds(15));
            await WaitForRowAsync(records, nodeId, static r => r.Available);
            AssertAvailable(status);
        }
        finally
        {
            await monitor.StopAsync(CancellationToken.None);
            if (Directory.Exists(_root + "-gone"))
            {
                Directory.Delete(_root + "-gone", recursive: true);
            }
        }
    }

    [RequiresSqlServerFact]
    public async Task A_call_over_its_limit_writes_4003_once_and_the_next_passing_check_answers_it_with_4001()
    {
        // m4-share-silence: a store call over its limit marks the share between two passing checks (4003, once per change of
        // state, however many calls time out); the next passing check writes 4001 although the check before it passed too.
        // The limit is on the test's clock: only the calls that meet the silence exceed it, however slow the machine is.
        Directory.CreateDirectory(_root);
        var clock = new ShareCallClock();
        var limit = TimeSpan.FromMilliseconds(300);
        var lines = new IdsLogger();
        var status = new FileShareStatus();
        using var silence = new SilentShare();
        var store = new ShareBlobStore(_root, status, workers: 4, limit, clock, lines) { Hook = silence };
        using var monitor = new FileShareMonitor(
            store,
            status,
            new FileShareCheckStore(fixture.Resolve<SqlConnectionSource>()),
            Options.Create(new FilesOptions { ShareUnc = _root }),
            NodeInfo.Create(new NodeOptions { Id = "late-" + Guid.NewGuid().ToString("N")[..8], Roles = "api" }, TimeProvider.System),
            clock,
            lines);
        TimeSpan timeout = TimeSpan.FromSeconds(5);
        await monitor.ProbeOnceAsync(timeout, CancellationToken.None);
        await monitor.ProbeOnceAsync(timeout, CancellationToken.None);
        Assert.Equal([YankiLogEventIds.FileShareAvailableAgain], lines.Ids);

        silence.Begin();
        await Assert.ThrowsAsync<BlobStoreUnavailableException>(() => clock.ExceedLimitAsync(silence, limit, () => store.GetInfoAsync(BlobKeys.Probe(), CancellationToken.None)));
        await Assert.ThrowsAsync<BlobStoreUnavailableException>(() => clock.ExceedLimitAsync(silence, limit, () => store.GetInfoAsync(BlobKeys.Probe(), CancellationToken.None)));
        Assert.Equal(FileShareState.Unavailable, status.State);
        silence.End(answer: true);
        await WaitForAsync(() => store.Workers.Busy == 0);

        await monitor.ProbeOnceAsync(timeout, CancellationToken.None);
        AssertAvailable(status);
        Assert.Equal(
            [YankiLogEventIds.FileShareAvailableAgain, YankiLogEventIds.FilesStoreFirst + 3, YankiLogEventIds.FileShareAvailableAgain],
            lines.Ids);

        // Answered once: the next passing check is silent again.
        await monitor.ProbeOnceAsync(timeout, CancellationToken.None);
        Assert.Equal(3, lines.Ids.Length);
    }

    [RequiresSqlServerFact]
    public async Task A_check_that_cannot_run_changes_nothing_in_the_monitor_and_is_a_warning_in_doctor()
    {
        // m4-share-silence (D1): the check's own worker is still held by an earlier check's call over its limit. The next
        // check does not run: the monitor keeps the status, its events and its record as they were (also when the record's
        // minute has passed), and doctor warns instead of reporting the share. The store's limits are on the test's clock too.
        Directory.CreateDirectory(_root);
        var clock = new ShareCallClock();
        var lines = new IdsLogger();
        var status = new FileShareStatus();
        using var silence = new SilentShare();
        var limit = TimeSpan.FromMilliseconds(300);
        var store = new ShareBlobStore(_root, status, workers: 2, limit, clock, lines) { Hook = silence };
        string nodeId = "notrun-" + Guid.NewGuid().ToString("N")[..8];
        var records = new FileShareCheckStore(fixture.Resolve<SqlConnectionSource>());
        using var monitor = new FileShareMonitor(
            store,
            status,
            records,
            Options.Create(new FilesOptions { ShareUnc = _root }),
            NodeInfo.Create(new NodeOptions { Id = nodeId, Roles = "api" }, TimeProvider.System),
            clock,
            lines);
        TimeSpan timeout = TimeSpan.FromSeconds(5);
        await monitor.ProbeOnceAsync(timeout, CancellationToken.None);
        AssertAvailable(status);

        // The share goes silent: the check's first call exceeds its limit and stays blocked on the lane's worker.
        silence.Begin();
        await clock.ExceedLimitAsync(silence, limit, () => monitor.ProbeOnceAsync(timeout, CancellationToken.None));
        Assert.Equal(ShareProbeStep.Timeout, status.LastProbe!.FailedStep);
        int[] ids = lines.Ids;
        Assert.Equal(YankiLogEventIds.FilesStoreFirst, ids[^1]);
        FileShareCheck recorded = (await records.ReadAsync(nodeId, CancellationToken.None))!.Value.Check;
        Assert.Equal(ShareProbeStep.Timeout, recorded.FailedStep);

        // The next check cannot run: nothing changes, although the record's minute has passed. It does not wait for its
        // worker either: the clock stands still, so a check that waited for its limit would never end.
        clock.Advance(FileShareMonitor.RecordInterval + TimeSpan.FromSeconds(1));
        await monitor.ProbeOnceAsync(timeout, CancellationToken.None).WaitAsync(ShareCallClock.Guard);
        Assert.Equal((FileShareState.Unavailable, (ShareProbeStep?)ShareProbeStep.Timeout), (status.State, status.LastProbe!.FailedStep));
        Assert.Equal(ids, lines.Ids);
        FileShareCheck after = (await records.ReadAsync(nodeId, CancellationToken.None))!.Value.Check;
        Assert.Equal((recorded.CheckedAt, recorded.FailedStep), (after.CheckedAt, after.FailedStep));

        // doctor in the same state: a warning, not a finding about the share.
        (FileShareDoctorCheck doctor, _, _) = Create(_root, store);
        DoctorResult warned = await doctor.RunAsync(CancellationToken.None).WaitAsync(ShareCallClock.Guard);
        Assert.Equal(DoctorSeverity.Warning, warned.Severity);
        Assert.Contains("was not checked", warned.Message, StringComparison.Ordinal);
        Assert.False(warned.Details!.ContainsKey("failedStep"));

        silence.End(answer: true);
        await WaitForAsync(() => store.CheckLane is { Held: 0, Posted: 0, Busy: 0 });
        await monitor.ProbeOnceAsync(timeout, CancellationToken.None);
        AssertAvailable(status);
    }

    private static async Task<FileShareCheck> WaitForRowAsync(FileShareCheckStore records, string nodeId, Func<FileShareCheck, bool> condition)
    {
        DateTime giveUp = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            if (await records.ReadAsync(nodeId, CancellationToken.None) is { } found && condition(found.Check))
            {
                return found.Check;
            }

            Assert.True(DateTime.UtcNow < giveUp, "The row did not say so within 30 s.");
            await Task.Delay(20, CancellationToken.None);
        }
    }

    [RequiresSqlServerFact]
    public async Task A_missing_share_is_an_error_at_the_root_step()
    {
        (FileShareDoctorCheck check, _, _) = Create(Path.Combine(_root, "missing"));

        DoctorResult result = await check.RunAsync(CancellationToken.None);

        Assert.Equal(DoctorSeverity.Error, result.Severity);
        Assert.Equal("Root", result.Details!["failedStep"]);
        Assert.False(Directory.Exists(Path.Combine(_root, "missing")));
    }

    [RequiresSqlServerFact]
    public async Task A_share_this_account_may_not_write_is_an_error_at_the_write_step()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // ACLs: the server runs on Windows only.
        }

        Directory.CreateDirectory(_root);
        (FileShareDoctorCheck check, _, _) = Create(_root);

        FileSystemAccessRule deny = DenyWrites(_root);
        try
        {
            if (!DenyTakesEffect(_root))
            {
                // A process with SeRestorePrivilege enabled (some elevated shells) is not stopped by a deny entry. There the
                // folder the probe writes into is taken by a file instead, which fails the same step.
                RemoveRule(_root, deny);
                await File.WriteAllBytesAsync(Path.Combine(_root, "probe"), []);
            }

            DoctorResult result = await check.RunAsync(CancellationToken.None);

            Assert.Equal(DoctorSeverity.Error, result.Severity);
            Assert.Equal("Write", result.Details!["failedStep"]);
        }
        finally
        {
            RemoveRule(_root, deny);
        }
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        DateTime giveUp = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < giveUp, "The condition was not met within 30 s.");
            await Task.Delay(20, CancellationToken.None);
        }
    }

    /// <summary>The share is available; if not, says what the last check found (its step and its error).</summary>
    private static void AssertAvailable(FileShareStatus status) =>
        Assert.True(
            status.State == FileShareState.Available,
            $"The share is {status.State}; the last check: step {status.LastProbe?.FailedStep}, 0x{status.LastProbe?.ErrorCode ?? 0:X8}, {status.LastProbe?.Error}");

    /// <summary>A store with the default workers and limit whose clock stands still: none of its calls can exceed the limit.</summary>
    private static ShareBlobStore Store(string root, FileShareStatus? status = null)
    {
        var defaults = new FilesOptions();
        return new ShareBlobStore(root, status, defaults.ShareCallWorkers, TimeSpan.FromSeconds(defaults.ShareProbeTimeoutSeconds), new ShareCallClock(), logger: null);
    }

    private (FileShareDoctorCheck Check, FileShareCheckStore Records, string NodeId) Create(string root, IBlobStore? store = null)
    {
        string nodeId = "doctor-" + Guid.NewGuid().ToString("N")[..8];
        INodeInfo node = NodeInfo.Create(new NodeOptions { Id = nodeId, Roles = "api" }, TimeProvider.System);
        var records = new FileShareCheckStore(fixture.Resolve<SqlConnectionSource>());
        var check = new FileShareDoctorCheck(
            store ?? Store(root),
            Options.Create(new FilesOptions { ShareUnc = root }),
            node,
            records);
        return (check, records, nodeId);
    }

    /// <summary>Keeps the event ids the monitor writes, in order.</summary>
    private sealed class IdsLogger : Microsoft.Extensions.Logging.ILogger<FileShareMonitor>
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<int> _ids = new();

        public int[] Ids => [.. _ids];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) => _ids.Enqueue(eventId.Id);
    }

    private static bool DenyTakesEffect(string root)
    {
        string probe = Path.Combine(root, "deny-check");
        try
        {
            Directory.CreateDirectory(probe);
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }

        Directory.Delete(probe);
        return false;
    }

    [SupportedOSPlatform("windows")]
    private static FileSystemAccessRule DenyWrites(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var rule = new FileSystemAccessRule(
            identity.User!,
            FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories,
            AccessControlType.Deny);
        var directory = new DirectoryInfo(path);
        DirectorySecurity security = directory.GetAccessControl();
        security.AddAccessRule(rule);
        directory.SetAccessControl(security);
        return rule;
    }

    [SupportedOSPlatform("windows")]
    private static void RemoveRule(string path, FileSystemAccessRule rule)
    {
        var directory = new DirectoryInfo(path);
        DirectorySecurity security = directory.GetAccessControl();
        security.RemoveAccessRule(rule);
        directory.SetAccessControl(security);
    }
}
