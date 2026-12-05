namespace Yanki.Data.Updates;

/// <summary>
/// The desktop update rows (T5, T6; tables <c>desktop_releases</c> and <c>desktop_update_envelopes</c>): what the two
/// anonymous <c>/updates</c> routes read and what <c>yanki updates publish | withdraw | list</c> write and show. The store
/// checks nothing about signatures (it holds no key and trusts no file): the commands verify an envelope before they hand
/// it over, and the store enforces the order rules that need the stored rows, all inside one transaction per change.
/// </summary>
/// <remarks>
/// Every method reports a transient SQL failure as <see cref="Yanki.Core.Data.DataUnavailableException"/> and cancellation
/// as <see cref="OperationCanceledException"/>.
/// </remarks>
public interface IDesktopUpdateStore
{
    /// <summary>The stored envelope with the highest sequence; null when none was ever stored.</summary>
    Task<StoredUpdateEnvelope?> ReadLatestEnvelopeAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The package of a published, not withdrawn version; null otherwise. Every call reads the release's row (one key
    /// seek, without the package column), so a withdrawal answers 404 on every node at once. A version one of the two
    /// highest envelopes offers comes from a small per-node cache filled from SQL once per version; any other is streamed
    /// from SQL behind a small per-node gate, and a full gate is reported as
    /// <see cref="Yanki.Core.Data.DataUnavailableException"/> (<see cref="SqlDesktopUpdateStore"/>). The caller disposes
    /// <see cref="DesktopPackage.Content"/>.
    /// </summary>
    Task<DesktopPackage?> GetPackageAsync(DesktopVersion version, CancellationToken cancellationToken);

    /// <summary>
    /// Stores a new release and its envelope in one transaction (<c>yanki updates publish</c>), with one <c>audit_logs</c>
    /// row (<see cref="SqlDesktopUpdateStore.PublishAuditAction"/>) whose <c>actor_name</c> is <paramref name="actorName"/>
    /// (the Windows account that ran the command; no user id). A rerun that changes nothing writes no row.
    /// </summary>
    Task<UpdateChange> PublishAsync(NewDesktopRelease release, NewUpdateEnvelope envelope, string actorName, CancellationToken cancellationToken);

    /// <summary>
    /// Marks <paramref name="withdrawn"/> withdrawn and stores the withdrawal's envelope in one transaction (<c>yanki
    /// updates withdraw</c>), with one <c>audit_logs</c> row (<see cref="SqlDesktopUpdateStore.WithdrawAuditAction"/>; the
    /// actor as for <see cref="PublishAsync"/>). <paramref name="fallback"/> is what the envelope offers instead, or null when
    /// it offers none.
    /// </summary>
    Task<UpdateChange> WithdrawAsync(
        DesktopVersion withdrawn,
        ReleaseDescription? fallback,
        NewUpdateEnvelope envelope,
        string actorName,
        CancellationToken cancellationToken);

    /// <summary>Every release (newest version first) and the stored envelope with the highest sequence (<c>yanki updates list</c>).</summary>
    Task<DesktopUpdateListing> ListAsync(CancellationToken cancellationToken);
}

/// <summary>A stored envelope, exactly as signed (<see cref="Manifest"/> are the signed bytes).</summary>
public sealed record StoredUpdateEnvelope(
    long Sequence,
    string KeyId,
    byte[] Manifest,
    byte[] Signature,
    string? Version,
    DateTime StoredAt);

/// <summary>
/// A package served by the package GET: <see cref="Size"/> bytes to be read once from <see cref="Content"/>, which the
/// caller disposes. From the cache (<see cref="FromCache"/>) it is a read-only view of the node's shared buffer, whose
/// length and SHA-256 were checked when it was read; otherwise it reads the column from SQL as it goes and holds a SQL
/// connection and a slot of the node's stream gate until it is disposed (the shell checks size and SHA-256 itself).
/// </summary>
public sealed record DesktopPackage(DesktopVersion Version, long Size, byte[] Sha256, Stream Content, bool FromCache);

/// <summary>What a manifest says about a release: its version, size, SHA-256 and publication time.</summary>
/// <param name="Version">The release's version.</param>
/// <param name="Size">The package's length in bytes.</param>
/// <param name="Sha256">The package's SHA-256 (32 bytes).</param>
/// <param name="PublishedAt">UTC, whole milliseconds (the column is <c>datetime2(3)</c>).</param>
public sealed record ReleaseDescription(DesktopVersion Version, long Size, byte[] Sha256, DateTime PublishedAt);

/// <summary>A release to publish: the description its envelope signs and the package's bytes.</summary>
public sealed record NewDesktopRelease(ReleaseDescription Description, byte[] Package);

/// <summary>A verified envelope to store. <see cref="Version"/> is the version its manifest offers, or null.</summary>
public sealed record NewUpdateEnvelope(long Sequence, string KeyId, byte[] Manifest, byte[] Signature, DesktopVersion? Version);

/// <summary>One stored release, without its package.</summary>
public sealed record DesktopReleaseRow(
    DesktopVersion Version,
    long Size,
    byte[] Sha256,
    DateTime PublishedAt,
    DateTime? WithdrawnAt);

/// <summary>What <c>yanki updates list</c> shows.</summary>
/// <param name="Releases">Every release, highest version first.</param>
/// <param name="Latest">The envelope the manifest route serves; null when none is stored.</param>
public sealed record DesktopUpdateListing(IReadOnlyList<DesktopReleaseRow> Releases, StoredUpdateEnvelope? Latest);

/// <summary>How a publish or a withdrawal ended.</summary>
public enum UpdateChangeOutcome
{
    /// <summary>The change was stored.</summary>
    Done = 0,

    /// <summary>The same envelope (same bytes) was already stored by an earlier run; nothing changed.</summary>
    AlreadyDone = 1,

    /// <summary>An envelope with this sequence or a higher one is stored (<see cref="UpdateChange.HighestSequence"/>).</summary>
    SequenceNotGreater = 2,

    /// <summary>Publish: a release with this version exists (published or withdrawn, <see cref="UpdateChange.Release"/>).</summary>
    VersionExists = 3,

    /// <summary>Withdraw: the version to withdraw was never published.</summary>
    VersionUnknown = 4,

    /// <summary>Withdraw: the version is already withdrawn (<see cref="UpdateChange.Release"/>).</summary>
    AlreadyWithdrawn = 5,

    /// <summary>Withdraw: the envelope offers the version being withdrawn.</summary>
    FallbackIsWithdrawn = 6,

    /// <summary>Withdraw: the version the envelope offers was never published.</summary>
    FallbackUnknown = 7,

    /// <summary>Withdraw: the version the envelope offers is withdrawn itself (<see cref="UpdateChange.Release"/>).</summary>
    FallbackWithdrawn = 8,

    /// <summary>
    /// Withdraw: the envelope describes the offered version with another size, SHA-256 or publication time than the stored
    /// release (<see cref="UpdateChange.Release"/> holds the stored values).
    /// </summary>
    FallbackMismatch = 9,

    /// <summary>
    /// Publish: SQL Server holds other bytes than were sent (length or SHA-256 differ after the insert); the transaction
    /// was rolled back.
    /// </summary>
    PackageCorrupted = 10,

    /// <summary>
    /// Withdraw: the served envelope offers another release that stays published (<see cref="UpdateChange.Release"/>), and
    /// the new envelope offers nothing or a lower version, so the withdrawal would stop that release's rollout. The
    /// withdrawal's envelope must offer that release (or the operator withdraws that one as well, first).
    /// </summary>
    WouldStopCurrentOffer = 11,
}

/// <summary>The result of a publish or a withdrawal.</summary>
/// <param name="Outcome">How it ended.</param>
/// <param name="HighestSequence">The highest stored sequence when it ended (0 when none).</param>
/// <param name="Release">
/// The stored release the outcome is about, when there is one (for a publish's <see cref="UpdateChangeOutcome.AlreadyDone"/>:
/// the release, which may have been withdrawn since).
/// </param>
public sealed record UpdateChange(UpdateChangeOutcome Outcome, long HighestSequence, DesktopReleaseRow? Release = null);
