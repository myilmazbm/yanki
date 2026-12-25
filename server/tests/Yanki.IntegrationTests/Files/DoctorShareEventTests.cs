using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Diagnostics;
using Yanki.Core.Files;
using Yanki.Core.Hosting;
using Yanki.Data;
using Yanki.Files;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Files;

/// <summary>
/// m4-share-outage-polish, the lead's decision 2: <c>yanki doctor</c> runs in its own process and writes into the node's
/// log folder, so its share check must not write the node's event about the node. The laboratory saw two 4003 during one
/// outage, one of them doctor's (docs/m4-measurements.md §15.7, 2). A silent share at doctor's first call: the check's
/// result says <c>Timeout</c>, no event is written and the store's status is left alone; a request's call on the same store,
/// outside doctor's flow, still writes its 4003.
/// </summary>
public sealed class DoctorShareEventTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>, IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "yanki-tests", "doctor-event-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best effort, under temp: a probe object released a moment late.
        }
    }

    [RequiresSqlServerFact]
    public async Task A_check_that_times_out_in_doctor_reports_it_in_its_result_and_writes_no_node_event()
    {
        Directory.CreateDirectory(_root);
        var events = new EventIds();
        var status = new FileShareStatus();
        using var silence = new SilentShare();
        var clock = new ShareCallClock();
        var limit = TimeSpan.FromMilliseconds(300);
        var store = new ShareBlobStore(_root, status, workers: 2, limit, clock, events) { Hook = silence };
        var doctor = new FileShareDoctorCheck(
            store,
            Options.Create(new FilesOptions { ShareUnc = _root }),
            NodeInfo.Create(new NodeOptions { Id = "doctor-" + Guid.NewGuid().ToString("N")[..8], Roles = "api" }, TimeProvider.System),
            new FileShareCheckStore(fixture.Resolve<SqlConnectionSource>()));

        silence.Begin();
        try
        {
            DoctorResult result = await clock.ExceedLimitAsync(silence, limit, () => doctor.RunAsync(CancellationToken.None));

            // Said where it belongs: doctor's own row.
            Assert.Equal(DoctorSeverity.Error, result.Severity);
            Assert.Equal("Timeout", result.Details!["failedStep"]);
            Assert.Contains("did not return within", result.Message, StringComparison.Ordinal);

            // Nothing of the node's: no event, no status.
            Assert.Empty(events.Ids);
            Assert.Equal(FileShareState.Unknown, status.State);

            // The same store, a request's call (not doctor's flow): the node's 4003, once.
            await Assert.ThrowsAsync<BlobStoreUnavailableException>(() => clock.ExceedLimitAsync(silence, limit, () => store.GetInfoAsync(BlobKeys.Probe(), CancellationToken.None)));
            Assert.Equal([YankiLogEventIds.FilesStoreFirst + 3], events.Ids);
            Assert.Equal(FileShareState.Unavailable, status.State);
        }
        finally
        {
            silence.End(answer: true);
            DateTime giveUp = DateTime.UtcNow.AddSeconds(30);
            while ((store.Workers.Busy > 0 || store.CheckLane.Busy > 0) && DateTime.UtcNow < giveUp)
            {
                await Task.Delay(20);
            }
        }
    }

    /// <summary>Keeps the event ids the store writes, in order.</summary>
    private sealed class EventIds : ILogger
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<int> _ids = new();

        public int[] Ids => [.. _ids];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _ids.Enqueue(eventId.Id);
    }
}
