using System.Data;
using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Yanki.Core.Configuration;
using Yanki.Core.Domain;
using Yanki.Core.Files;
using Yanki.Core.Hosting;
using Yanki.Data;
using Yanki.Data.Modeling;
using Yanki.Files.Scanning;

namespace Yanki.ContractTests.Flows.Runner;

/// <summary>
/// M4 (docs/protocol.md "M4 ekleri"): what a level-4 flow host needs for files, in one place. A flow of level 4 gets a
/// local folder of its own as the file share (<see cref="CreateShare"/>, removed with the host); every flow host runs
/// without the check job's worker, because a flow's verdicts come only from its <c>scan-settle</c> steps
/// (<see cref="SettleAsync"/>): "Akış düzeneklerinde tarama kendiliğinden bitmez".
/// </summary>
internal static class FlowFiles
{
    /// <summary>
    /// A new share folder under temp for a flow of level 4 and above, or null for an older flow (which never touches
    /// files: its host keeps the share unconfigured, as an M3 node).
    /// </summary>
    public static string? CreateShare(FlowFixture fixture)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        if (fixture.FeatureLevel < FlowFixture.M4FeatureLevel)
        {
            return null;
        }

        string directory = Path.Combine(Path.GetTempPath(), "yanki-flow-tests", "share-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    /// <summary>
    /// The flow host's file services: <paramref name="share"/> as the share (when given), and no check job worker on any
    /// flow host (the product registers it on worker nodes; a flow decides every verdict itself). The verdict's publication
    /// job keeps running on the host's api role, as in the product.
    /// </summary>
    public static void Configure(IServiceCollection services, string? share)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (share is not null)
        {
            services.PostConfigure<FilesOptions>(o => o.ShareUnc = share);
        }

        // AddHostedServiceForRole registers a factory of RoleGatedHostedService<FileCheckWorker>: the factory's return type
        // names it.
        for (int i = services.Count - 1; i >= 0; i--)
        {
            ServiceDescriptor d = services[i];
            if (d.ServiceType == typeof(IHostedService)
                && d.ImplementationFactory?.Method.ReturnType == typeof(RoleGatedHostedService<FileCheckWorker>))
            {
                services.RemoveAt(i);
            }
        }
    }

    /// <summary>
    /// The <c>scan-settle</c> action: every completed upload without a result (pending and not condemned), files and
    /// thumbnails in completion order, gets <paramref name="verdict"/> through the product's verdict seam
    /// (<see cref="IAttachmentVerdictWriter"/>), with the stored file's SHA-256 as the check job would write it, and then
    /// loses its upload session and part rows as after the check job (<see cref="FileCheckStore.DeleteSessionAsync"/>; a
    /// part sent afterwards meets no part row, docs/protocol.md "Parça sırası"). Returns once every verdict and its rev
    /// (and, with a rev, its publication job) is committed; the publication reaches the clients through that job on the
    /// host's api role.
    /// </summary>
    public static async Task SettleAsync(IServiceProvider services, string verdict, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        (ScanStatus state, ScanDetail? detail) = verdict switch
        {
            "clean" => (ScanStatus.Clean, (ScanDetail?)null),
            "harmful" => (ScanStatus.Infected, null),
            "failed" => (ScanStatus.Failed, ScanDetail.ScannerError),
            "not-scanned" => (ScanStatus.Skipped, ScanDetail.NoProof),
            _ => throw new ArgumentOutOfRangeException(nameof(verdict), verdict, "Not a scan-settle verdict."),
        };

        var writer = services.GetRequiredService<IAttachmentVerdictWriter>();
        var checks = services.GetRequiredService<FileCheckStore>();
        var blobs = services.GetRequiredService<IBlobStore>();
        string node = services.GetRequiredService<INodeInfo>().NodeId;
        TimeProvider time = services.GetRequiredService<TimeProvider>();
        foreach ((Guid id, string key) in await PendingAsync(services.GetRequiredService<SqlConnectionSource>(), cancellationToken))
        {
            byte[] sha256 = await HashAsync(blobs, key, cancellationToken);
            await writer.WriteAsync(new AttachmentVerdict(id, state, detail, sha256, node, time.GetUtcNow()), cancellationToken);
            await checks.DeleteSessionAsync(id, cancellationToken);
        }
    }

    private static async Task<List<(Guid Id, string Key)>> PendingAsync(SqlConnectionSource connections, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            "SELECT id, object_key FROM dbo.attachments WHERE scan_status = 0 AND deleted_at IS NULL ORDER BY created_at, id;",
            connection);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.Default, cancellationToken);
        var rows = new List<(Guid, string)>();
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add((MessageIdStorage.FromBytes((byte[])reader.GetValue(0)), reader.GetString(1)));
        }

        return rows;
    }

    private static async Task<byte[]> HashAsync(IBlobStore blobs, string key, CancellationToken cancellationToken)
    {
        Stream stream = await blobs.OpenReadAsync(key, cancellationToken);
        await using (stream)
        {
            return await SHA256.HashDataAsync(stream, cancellationToken);
        }
    }
}
