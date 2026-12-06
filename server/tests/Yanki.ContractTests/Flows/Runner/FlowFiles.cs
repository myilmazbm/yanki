using System.Data;
using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Yanki.Core.Configuration;
using Yanki.Core.Domain;
using Yanki.Core.Files;
using Yanki.Core.Hosting;
using Yanki.Data;
using Yanki.Data.Modeling;
using Yanki.Files;
using Yanki.Files.Scanning;
using Yanki.Realtime.Hub.Inbound;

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

    /// <summary>
    /// The flow host's Welcome reads the policy through the reader on every handshake, without the announcement's
    /// snapshot (<c>PolicyWelcomeFileLimits</c>, up to 30 s), so a <c>file-policy</c> step reaches the next
    /// <c>Welcome</c> at once. Only for a flow that has such a step; every other flow announces through the product's own.
    /// </summary>
    public static void ConfigurePolicyWithoutSnapshot(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.RemoveAll<IWelcomeFileLimits>();
        services.AddSingleton<IWelcomeFileLimits, UncachedWelcomeFileLimits>();
    }

    /// <summary>
    /// The <c>file-policy</c> action (docs/protocol.md "M4 ekleri"): writes the policy row's "unscanned downloads allowed"
    /// value (the row is created with the contract's other defaults when there is none, as the admin panel would write it)
    /// and drops the policy reader's cache (<see cref="FilePolicyReader.Invalidate"/>, what the admin endpoint does on its
    /// node; the flow host is one node). Every later download, preview and Welcome reads the new value.
    /// </summary>
    public static async Task SetUnscannedDownloadAllowedAsync(IServiceProvider services, bool allowed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        await using (SqlConnection connection = await services.GetRequiredService<SqlConnectionSource>().OpenAsync(cancellationToken))
        {
            await using var command = new SqlCommand(
                """
                UPDATE dbo.file_policy SET allow_unscanned_download = @allowed, updated_at = @now WHERE id = 1;
                IF @@ROWCOUNT = 0
                    INSERT dbo.file_policy (id, max_file_bytes, blocked_extensions, allow_unscanned_download, updated_at, updated_by)
                    VALUES (1, @max, @blocked, @allowed, @now, NULL);
                """,
                connection);
            command.Parameters.Add("@allowed", SqlDbType.Bit).Value = allowed;
            command.Parameters.Add("@now", SqlDbType.DateTime2).Value = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
            command.Parameters.Add("@max", SqlDbType.BigInt).Value = FileContract.DefaultMaxFileBytes;
            command.Parameters.Add("@blocked", SqlDbType.VarChar, 6600).Value = string.Join(',', FileContract.DefaultBlockedExtensions);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        services.GetRequiredService<FilePolicyReader>().Invalidate();
    }

    /// <summary>Removes the policy row a flow wrote (the class's flows share one database), and the reader's cache with it.</summary>
    public static async Task RemovePolicyAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        await using (SqlConnection connection = await services.GetRequiredService<SqlConnectionSource>().OpenAsync(cancellationToken))
        {
            await using var command = new SqlCommand("DELETE FROM dbo.file_policy WHERE id = 1;", connection);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        services.GetRequiredService<FilePolicyReader>().Invalidate();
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

/// <summary>
/// <see cref="FlowFiles.ConfigurePolicyWithoutSnapshot"/>: the announced values straight from the policy reader, whose
/// cache a <c>file-policy</c> step drops.
/// </summary>
internal sealed class UncachedWelcomeFileLimits(FilePolicyReader policies) : IWelcomeFileLimits
{
    public async ValueTask<WelcomeFileLimits> GetAsync(CancellationToken cancellationToken)
    {
        EffectiveFilePolicy policy = await policies.GetAsync(cancellationToken);
        return new WelcomeFileLimits(policy.MaxFileBytes, policy.AllowUnscannedDownload);
    }
}
