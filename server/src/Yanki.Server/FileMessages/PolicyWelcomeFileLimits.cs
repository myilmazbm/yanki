using Yanki.Core.Files;
using Yanki.Files;
using Yanki.Realtime.Hub.Inbound;

namespace Yanki.Server.FileMessages;

/// <summary>
/// M4 (docs/protocol.md "Düzey 4 (T14)", "Dosya yönetimi (M4)"): the file policy a node announces in <c>Welcome</c>,
/// from the file module's policy reader (<see cref="FilePolicyReader"/>, which caches the SQL row for
/// <see cref="FilePolicyReader.CacheFor"/>) behind a snapshot of its own, so that a handshake never waits for SQL once a
/// value was read: a snapshot older than <see cref="RefreshAfter"/> is still answered while one background refresh runs.
/// A policy change therefore reaches a new connection's <c>Welcome</c> within the two windows together (at most 60 s).
/// Only the first handshake of the process waits for the first read; a read that fails answers the last snapshot, or the
/// contract's defaults before any, and is retried on the next handshake after <see cref="RefreshAfter"/>.
/// </summary>
internal sealed partial class PolicyWelcomeFileLimits(FilePolicyReader policies, TimeProvider time, ILogger<PolicyWelcomeFileLimits> logger)
    : IWelcomeFileLimits
{
    /// <summary>Age after which the snapshot is refreshed (in the background).</summary>
    internal static readonly TimeSpan RefreshAfter = TimeSpan.FromSeconds(30);

    private static readonly WelcomeFileLimits Defaults = new(FileContract.DefaultMaxFileBytes, UnscannedDownloadAllowed: false);

    private readonly Lock _gate = new();
    private Snapshot? _snapshot;
    private Task<WelcomeFileLimits>? _refresh;

    /// <inheritdoc />
    public ValueTask<WelcomeFileLimits> GetAsync(CancellationToken cancellationToken)
    {
        Task<WelcomeFileLimits>? first = null;
        Snapshot? snapshot;
        lock (_gate)
        {
            snapshot = _snapshot;
            if (snapshot is null || time.GetUtcNow() - snapshot.ReadAt >= RefreshAfter)
            {
                _refresh ??= Task.Run(RefreshAsync, CancellationToken.None);
                first = snapshot is null ? _refresh : null;
            }
        }

        return first is null
            ? ValueTask.FromResult(snapshot!.Limits)
            : new ValueTask<WelcomeFileLimits>(first.WaitAsync(cancellationToken));
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "The announcement must not fail a handshake; the failure is logged and the last values stay.")]
    private async Task<WelcomeFileLimits> RefreshAsync()
    {
        WelcomeFileLimits limits;
        try
        {
            EffectiveFilePolicy policy = await policies.GetAsync(CancellationToken.None);
            limits = new WelcomeFileLimits(policy.MaxFileBytes, policy.AllowUnscannedDownload);
        }
        catch (Exception ex)
        {
            LogReadFailed(logger, ex);
            limits = _snapshot?.Limits ?? Defaults;
        }

        lock (_gate)
        {
            _snapshot = new Snapshot(limits, time.GetUtcNow());
            _refresh = null;
        }

        return limits;
    }

    private sealed record Snapshot(WelcomeFileLimits Limits, DateTimeOffset ReadAt);

    [LoggerMessage(EventId = 4703, Level = LogLevel.Warning, Message = "The file policy could not be read for Welcome; the last values (or the defaults) are announced.")]
    private static partial void LogReadFailed(ILogger logger, Exception exception);
}
