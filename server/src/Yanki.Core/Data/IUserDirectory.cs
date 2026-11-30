namespace Yanki.Core.Data;

/// <summary>
/// M3 (T7, K11 b; docs/protocol.md "Kullanıcı dizini"): the organisation directory every signed-in user may read:
/// id to name resolution and prefix search over every identity source. Implemented by m3-users in
/// <c>Yanki.Data/Users</c>; called by the directory endpoints (<c>Yanki.Server/Endpoints/Users</c>, m3-users).
/// Singleton, thread-safe, callable without a DI scope. Transient failures throw <see cref="DataUnavailableException"/>.
/// Neither method logs a name, a UPN or the query text.
/// </summary>
public interface IUserDirectory
{
    /// <summary>
    /// The users among <paramref name="userIds"/> that exist (active or not); unknown ids are left out. Order undefined.
    /// The caller has de-duplicated the list and bounded it (1 to 200).
    /// </summary>
    Task<IReadOnlyList<DirectoryUserRecord>> ResolveAsync(IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The user directory is not implemented yet (m3-users).");

    /// <summary>
    /// Active users whose folded display name or folded UPN starts with <paramref name="foldedPrefix"/>
    /// (<c>Yanki.Core.Text.NameFolding.Fold</c> of the trimmed query), ordered by the folded display name (ordinal),
    /// ties by the canonical id string; at most <paramref name="limit"/> (1 to 50).
    /// </summary>
    Task<IReadOnlyList<DirectoryUserRecord>> SearchAsync(string foldedPrefix, int limit, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The user directory is not implemented yet (m3-users).");
}

/// <summary>A user as the directory shows it (docs/protocol.md "Kullanıcı dizini", the user object).</summary>
/// <param name="Id">The user.</param>
/// <param name="DisplayName">The display name.</param>
/// <param name="Upn">The user principal name; null when the source has none.</param>
/// <param name="Active">Whether the user's state is active.</param>
public sealed record DirectoryUserRecord(Guid Id, string DisplayName, string? Upn, bool Active)
{
    /// <summary>Never the name or the UPN (personal data).</summary>
    public override string ToString() => $"DirectoryUserRecord {{ Id = {Id}, Active = {Active} }}";
}
