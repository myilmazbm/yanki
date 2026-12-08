using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Files;
using Yanki.Core.Hosting;
using Yanki.Data;
using Yanki.Data.Chat;
using Yanki.Files.Scanning;

namespace Yanki.IntegrationTests.Files;

/// <summary>
/// The product's <see cref="FileContentLoss"/> over a test's store and the real SQL verdict writer, for tests that build
/// their services by hand (download, sweeper): no scanner is registered and nothing is scanned or published. The pause
/// between the content probe's looks is none (the callers may run on a fake clock).
/// </summary>
internal static class ContentLossKit
{
    /// <param name="connections">The test database.</param>
    /// <param name="blobs">The test share.</param>
    /// <param name="time">The clock (the system's by default).</param>
    /// <param name="writer">Wraps the real verdict writer (a test that acts around the commit).</param>
    public static FileContentLoss Create(
        SqlConnectionSource connections,
        IBlobStore blobs,
        TimeProvider? time = null,
        Func<IAttachmentVerdictWriter, IAttachmentVerdictWriter>? writer = null)
    {
        time ??= TimeProvider.System;
        IAttachmentVerdictWriter verdicts = new SqlAttachmentVerdictWriter(connections, time);
        NodeInfo node = NodeInfo.Create(new NodeOptions { Id = "loss-" + Guid.NewGuid().ToString("N")[..8], Roles = "worker" }, time);
        ServiceProvider services = new ServiceCollection()
            .AddMetrics()
            .AddSingleton(writer is null ? verdicts : writer(verdicts))
            .AddSingleton(ContentProbePause.None)
            .BuildServiceProvider();
        var store = new FileCheckStore(connections);
        var processor = new FileCheckProcessor(
            store,
            blobs,
            new NoScanner(),
            new ScannerProofStore(connections),
            new DefenderStatusMonitor(new NoDefender(), time, NullLogger<DefenderStatusMonitor>.Instance),
            Options.Create(new FilesOptions { ScanWithAmsi = false, ScannerProofAutomatic = false }),
            node,
            time,
            new ScanCallWatch(time, node, services.GetRequiredService<IMeterFactory>()),
            services,
            NullLogger<FileCheckProcessor>.Instance);
        return new FileContentLoss(processor, store, node, time, NullLogger<FileContentLoss>.Instance, ContentProbePause.None);
    }

    private sealed class NoScanner : IMalwareScanner
    {
        public ScannerProvider? ReadProvider() => null;

        public ScanResult Scan(ScanBuffer buffer, string contentName) => throw new InvalidOperationException("Nothing is scanned here.");
    }

    private sealed class NoDefender : IDefenderStatusReader
    {
        public DefenderStatusReading Read() => DefenderStatusReading.Unreadable("not read in tests");
    }
}
