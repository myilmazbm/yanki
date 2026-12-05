using Microsoft.Data.SqlClient;
using Yanki.Data;

namespace Yanki.Files;

/// <summary>
/// The file policy in force (K5, K7): the administrator's <c>file_policy</c> row, or <see cref="Default"/> without one. The
/// same on every node (docs/protocol.md "Dosya yönetimi (M4)"); whether scanning runs is node configuration, not policy.
/// </summary>
/// <param name="MaxFileBytes">Largest file; never above <see cref="MaxFileBytesCeiling"/>, whether scanning is on or off.</param>
/// <param name="BlockedExtensions">Blocked extensions, lower case, without the dot.</param>
/// <param name="AllowUnscannedDownload">K5: files that were not scanned may be downloaded (marked so); read per download.</param>
/// <param name="FromDatabase">True when the administrator's row applies.</param>
public sealed record EffectiveFilePolicy(
    long MaxFileBytes,
    IReadOnlySet<string> BlockedExtensions,
    bool AllowUnscannedDownload,
    bool FromDatabase)
{
    // The three values below are FileContract's (Yanki.Core.Files, m4-contracts: DefaultMaxFileBytes, MaxFileBytesCeiling,
    // DefaultBlockedExtensions). That class reached main after this package's branch was cut; at merge these become
    // references to it, so the contract keeps one home.

    /// <summary>The policy's file limit when no row is written (K7): 100 MiB.</summary>
    public const long DefaultMaxFileBytes = 100L * 1024 * 1024;

    /// <summary>The largest file limit the policy may hold in M4, scanning on or off (T13): 128 MiB.</summary>
    public const long MaxFileBytesCeiling = 128L * 1024 * 1024;

    /// <summary>The blocked extensions when no row is written (K7: executables and scripts), lower case without the dot.</summary>
    public static IReadOnlyList<string> DefaultBlockedExtensions { get; } =
    [
        "appref-ms", "appx", "bat", "chm", "cmd", "com", "cpl", "dll", "exe", "gadget", "hta", "inf", "jar", "js", "jse",
        "lnk", "msi", "msix", "msp", "pif", "ps1", "psd1", "psm1", "reg", "scr", "settingcontent-ms", "sys", "vbe", "vbs",
        "wsf", "wsh",
    ];

    /// <summary>The policy without a <c>file_policy</c> row: 100 MiB, the default list, unscanned files not downloadable.</summary>
    public static EffectiveFilePolicy Default { get; } =
        new(DefaultMaxFileBytes, ParseExtensions(DefaultBlockedExtensions), AllowUnscannedDownload: false, FromDatabase: false);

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

    /// <summary>Splits a stored list into the set form.</summary>
    public static IReadOnlySet<string> ParseExtensions(IEnumerable<string> extensions) =>
        extensions
            .Select(static e => e.Trim().TrimStart('.').ToLowerInvariant())
            .Where(static e => e.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
}

/// <summary>
/// Reads the effective file policy for the upload (limit, blocked types), the download (K5) and Welcome, with a short cache so a
/// session open costs no extra SQL round trip most of the time. The admin endpoint that writes the row calls
/// <see cref="Invalidate"/> on its node; other nodes see the change within <see cref="CacheFor"/>.
/// </summary>
public sealed class FilePolicyReader(SqlConnectionSource connections, TimeProvider time)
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

    private sealed record CachedPolicy(EffectiveFilePolicy Policy, DateTimeOffset ReadAt);

    private async Task<EffectiveFilePolicy> ReadAsync(CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new SqlCommand(ReadSql, connection) { CommandTimeout = connections.CommandTimeoutSeconds };
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return EffectiveFilePolicy.Default;
        }

        // The table's CHECK holds the same bound; the clamp keeps it if a row was written around the constraint.
        long max = Math.Clamp(reader.GetInt64(0), 1, EffectiveFilePolicy.MaxFileBytesCeiling);

        return new EffectiveFilePolicy(
            max,
            EffectiveFilePolicy.ParseExtensions(reader.GetString(1).Split(',')),
            reader.GetBoolean(2),
            FromDatabase: true);
    }
}
