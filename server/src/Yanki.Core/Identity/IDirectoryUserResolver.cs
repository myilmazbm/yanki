using Yanki.Core.Domain;

namespace Yanki.Core.Identity;

/// <summary>
/// A Yanki user as a sign-in path needs it: enough to decide whether a session may be issued.
/// </summary>
/// <param name="UserId">Row id in <c>users</c>.</param>
/// <param name="IdentitySourceId">Source the user was provisioned from.</param>
/// <param name="HomeDomain">Federation domain of the user.</param>
/// <param name="UserName">
/// Login name: the lower-cased UPN for directory users (decision K8), at most 128 characters. A
/// directory user whose UPN is longer, or whose lower-cased UPN another source already uses, is not
/// provisioned: the sync reports it to the administrator as an error, it is never truncated or merged.
/// Personal data: never logged.
/// </param>
/// <param name="DisplayName">Display name. Personal data: never logged.</param>
/// <param name="State">Only <see cref="UserState.Active"/> users may receive a session.</param>
/// <param name="IsOrgAdmin">Effective org_admin: directory group or emergency grant (decision K9).</param>
public sealed record DirectoryUser(
    Guid UserId,
    Guid IdentitySourceId,
    string HomeDomain,
    string UserName,
    string DisplayName,
    UserState State,
    bool IsOrgAdmin)
{
    /// <summary>Prints ids and state only; the user and display names are personal data.</summary>
    public override string ToString() =>
        $"DirectoryUser {{ UserId = {UserId}, IdentitySourceId = {IdentitySourceId}, State = {State}, IsOrgAdmin = {IsOrgAdmin} }}";
}

/// <summary>
/// Maps a proven directory identity to a Yanki user. Implemented by Yanki.Identity <c>Directory</c>
/// (m1-directory); called by the Negotiate sign-in (by SID) and the OIDC sign-in (by the immutable
/// claim mapped to <c>users.external_id</c>).
/// </summary>
/// <remarks>
/// <para>The implementation may consult the directory when the user has not been synced yet (a new
/// employee signing in before the next sync) and provision or refresh the row; it bounds that call
/// with its own timeout. A user found in any state is returned; the caller refuses a session unless
/// <see cref="DirectoryUser.State"/> is <see cref="UserState.Active"/>.</para>
/// <para>Returning <see langword="null"/> means "no such user in any configured source". Throwing
/// means the directory or SQL is temporarily unavailable.</para>
/// </remarks>
public interface IDirectoryUserResolver
{
    /// <summary>Finds the user whose <c>objectSid</c> is <paramref name="sid"/> (string form, <c>S-1-5-21-...</c>).</summary>
    /// <remarks>Only the primary SID is matched; <c>sIDHistory</c> is deliberately not used.</remarks>
    ValueTask<DirectoryUser?> FindBySidAsync(string sid, CancellationToken cancellationToken);

    /// <summary>Finds the user of <paramref name="identitySourceId"/> whose <c>external_id</c> is <paramref name="externalId"/>.</summary>
    ValueTask<DirectoryUser?> FindByExternalIdAsync(Guid identitySourceId, string externalId, CancellationToken cancellationToken);
}
