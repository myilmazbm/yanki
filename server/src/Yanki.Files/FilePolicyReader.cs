using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Data;

namespace Yanki.Files;

/// <summary>The file policy in force (K5, K7): the administrator's <c>file_policy</c> row, or <c>Yanki:Files</c> without one.</summary>
/// <param name="MaxFileBytes">Largest file; with scanning on never above <see cref="FilesOptions.MaxScannedFileBytes"/>.</param>
/// <param name="BlockedExtensions">Blocked extensions, lower case, without the dot.</param>
/// <param name="AllowUnscannedDownload">K5: files that were not scanned may be downloaded (marked so).</param>
/// <param name="FromDatabase">True when the administrator's row applies.</param>
public sealed record EffectiveFilePolicy(
    long MaxFileBytes,
    IReadOnlySet<string> BlockedExtensions,
    bool AllowUnscannedDownload,
    bool FromDatabase)
{
    /// <summary>
    /// True when <paramref name="fileName"/>'s extension is blocked. Trailing dots and spaces are ignored first, as
    /// Windows ignores them when it opens a file (<c>report.exe.</c> runs as <c>.exe</c>).
    /// </summary>
    public bool IsBlocked(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        string trimmed = fileName.TrimEnd('.', ' ');
        int dot = trimmed.LastIndexOf('.');
        return dot >= 0 && dot < trimmed.Length - 1 && BlockedExtensions.Contains(trimmed[(dot + 1)..].ToLowerInvariant());
    }

    /// <summary>Splits a stored or configured list into the set form.</summary>
    public static IReadOnlySet<string> ParseExtensions(IEnumerable<string> extensions) =>
        extensions
            .Select(static e => e.Trim().TrimStart('.').ToLowerInvariant())
            .Where(static e => e.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
}

/// <summary>
/// Reads the effective file policy for the upload (limit, blocked types) and the scan job (K5), with a short cache so a
/// session open costs no extra SQL round trip most of the time. The admin endpoint that writes the row calls
/// <see cref="Invalidate"/> on its node; other nodes see the change within <see cref="CacheFor"/>.
/// </summary>
public sealed class FilePolicyReader(SqlConnectionSource connections, IOptions<FilesOptions> options, TimeProvider time)
{
    /// <summary>How long a read policy is reused.</summary>
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(30);

    private const string ReadSql =
        "SELECT max_file_bytes, blocked_extensions, allow_unscanned_download FROM file_policy WHERE id = 1;";

    // A reference, so a reader on another thread sees a whole entry or none.
    private volatile CachedPolicy? _cached;

    /// <summary>The effective policy. SQL failures propagate (the caller answers as for any data failure).</summary>
    public async ValueTask<EffectiveFilePolicy> GetAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset now = time.GetUtcNow();
        if (_cached is { } cached && now - cached.ReadAt < CacheFor)
        {
            return cached.Policy;
        }

        EffectiveFilePolicy policy = await ReadAsync(cancellationToken).ConfigureAwait(false);
        _cached = new CachedPolicy(policy, now);
        return policy;
    }

    /// <summary>Drops the cached policy (after this node wrote the row).</summary>
    public void Invalidate() => _cached = null;

    /// <summary>The policy from configuration alone.</summary>
    public EffectiveFilePolicy FromConfiguration()
    {
        FilesOptions settings = options.Value;
        return new EffectiveFilePolicy(
            settings.MaxFileBytes,
            EffectiveFilePolicy.ParseExtensions(settings.EffectiveBlockedExtensions),
            settings.AllowUnscannedDownload,
            FromDatabase: false);
    }

    private sealed record CachedPolicy(EffectiveFilePolicy Policy, DateTimeOffset ReadAt);

    private async Task<EffectiveFilePolicy> ReadAsync(CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new SqlCommand(ReadSql, connection) { CommandTimeout = connections.CommandTimeoutSeconds };
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return FromConfiguration();
        }

        long max = reader.GetInt64(0);
        if (options.Value.ScanWithAmsi)
        {
            // T13 (a) holds whatever the row says: AMSI does not scan a larger buffer.
            max = Math.Min(max, FilesOptions.MaxScannedFileBytes);
        }

        return new EffectiveFilePolicy(
            max,
            EffectiveFilePolicy.ParseExtensions(reader.GetString(1).Split(',')),
            reader.GetBoolean(2),
            FromDatabase: true);
    }
}
