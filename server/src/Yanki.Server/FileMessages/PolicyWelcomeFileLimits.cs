using Yanki.Core.Files;
using Yanki.Files;
using Yanki.Realtime.Hub.Inbound;

namespace Yanki.Server.FileMessages;

/// <summary>
/// M4 (docs/protocol.md "Düzey 4 (T14)", "Dosya yönetimi (M4)"): the file policy a node announces in <c>Welcome</c>,
/// from the file module's policy reader (<see cref="FilePolicyReader"/>, which caches the SQL row for
/// <see cref="FilePolicyReader.CacheFor"/>) behind a snapshot of its own. The protocol bounds the age of an announced
/// policy at <see cref="MaxPolicyAge"/> (60 s); the reader's cache takes up to <see cref="FilePolicyReader.CacheFor"/> of
/// it, so the snapshot is announced for at most <see cref="ServeFor"/> after it was taken: from <see cref="RefreshAfter"/>
/// on, a handshake starts one background refresh and is still answered from the snapshot; past <see cref="ServeFor"/> (a
/// quiet period with no handshake), the handshake waits for the refresh. Under steady connections no handshake waits for
/// SQL. The first handshake of the process waits for the first read; a read that fails answers the last snapshot, or the
/// contract's defaults before any (logged), and is retried after <see cref="RefreshAfter"/>.
/// </summary>
internal sealed partial class PolicyWelcomeFileLimits(FilePolicyReader policies, TimeProvider time, ILogger<PolicyWelcomeFileLimits> logger)
    : IWelcomeFileLimits
{
    /// <summary>The longest a policy change may take to reach a new connection's <c>Welcome</c> (the protocol's 60 s).</summary>
    internal static readonly TimeSpan MaxPolicyAge = TimeSpan.FromSeconds(60);

    /// <summary>Age of the snapshot past which it is no longer announced: what the reader's cache leaves of the bound.</summary>
    internal static readonly TimeSpan ServeFor = MaxPolicyAge - FilePolicyReader.CacheFor;

    /// <summary>Age of the snapshot from which a handshake starts a background refresh (and is answered from the snapshot).</summary>
    internal static readonly TimeSpan RefreshAfter = ServeFor / 2;

    private static readonly WelcomeFileLimits Defaults = new(FileContract.DefaultMaxFileBytes, UnscannedDownloadAllowed: false);

    private readonly Lock _gate = new();
    private Snapshot? _snapshot;
    private Task<WelcomeFileLimits>? _refresh;

    /// <inheritdoc />
    public ValueTask<WelcomeFileLimits> GetAsync(CancellationToken cancellationToken)
    {
        Task<WelcomeFileLimits>? wait = null;
        Snapshot? snapshot;
        lock (_gate)
        {
            snapshot = _snapshot;
            TimeSpan age = snapshot is null ? TimeSpan.MaxValue : time.GetUtcNow() - snapshot.ReadAt;
            if (age >= RefreshAfter)
            {
                _refresh ??= Task.Run(RefreshAsync, CancellationToken.None);
                wait = age >= ServeFor ? _refresh : null;
            }
        }

        return wait is null
            ? ValueTask.FromResult(snapshot!.Limits)
            : new ValueTask<WelcomeFileLimits>(wait.WaitAsync(cancellationToken));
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

    [LoggerMessage(EventId = Core.Diagnostics.YankiLogEventIds.FileMessagesFirst + 3, Level = LogLevel.Warning, Message = "The file policy could not be read for Welcome; the last values (or the defaults) are announced.")]
    private static partial void LogReadFailed(ILogger logger, Exception exception);
}
