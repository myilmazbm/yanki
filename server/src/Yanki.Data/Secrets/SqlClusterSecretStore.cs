using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Data;
using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using Yanki.Core.Calls;
using Yanki.Core.Identity;
using Yanki.Core.Media;
using Yanki.Core.Push;

namespace Yanki.Data.Secrets;

/// <summary>
/// <see cref="IMediaNodeKeyStore"/> and <see cref="IWebPushKeyStore"/> (M5, m5-schema): one row per slot in
/// <c>cluster_secrets</c>, the secret half protected by the cluster's key ring (<see cref="ISecretProtector"/>: ASP.NET
/// Data Protection keys in SQL, encrypted with DPAPI-NG to the nodes' group). A node on another machine reads a slot
/// exactly as it reads an identity source's secret: its service account is a member of the group the key ring's
/// descriptor names (<c>Yanki:Identity:KeyRing:ProtectionDescriptor</c>), so it unwraps the key ring and then the blob.
/// </summary>
/// <remarks>
/// <para>The protected text is the slot's name, a line feed and the secret: a blob copied into another slot (or from
/// an identity source's configuration, which shares the protector's purpose) is refused on read with a
/// <see cref="CryptographicException"/>. Nothing here writes a secret, a blob or a key's name to a log or an exception
/// message.</para>
/// <para>Reads are cached per slot for <see cref="CacheLifetime"/> on the node's clock; a write on this node replaces
/// its cache entry at once. The protector itself queries SQL on every use (it refuses unprotected keys), so the cache
/// also keeps that off every token minted.</para>
/// </remarks>
internal sealed class SqlClusterSecretStore(
    SqlConnectionSource connections,
    ISecretProtector protector,
    TimeProvider timeProvider) : IMediaNodeKeyStore, IWebPushKeyStore
{
    /// <summary>How long a read is served from memory.</summary>
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(60);

    /// <summary>The web push key pair's slot.</summary>
    public const string WebPushSlot = "web-push";

    /// <summary>The prefix of a media node's slot (followed by the node's name).</summary>
    public const string MediaNodeSlotPrefix = "media-node:";

    internal const string ReadSql = "SELECT public_part, protected_value FROM dbo.cluster_secrets WHERE name = @name;";

    internal const string WriteSql =
        """
        SET XACT_ABORT ON;
        BEGIN TRANSACTION;
        UPDATE dbo.cluster_secrets WITH (SERIALIZABLE)
        SET public_part = @public, protected_value = @protected, updated_at = @now
        WHERE name = @name;
        IF @@ROWCOUNT = 0
            INSERT INTO dbo.cluster_secrets (name, public_part, protected_value, updated_at)
            VALUES (@name, @public, @protected, @now);
        COMMIT;
        """;

    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);

    public async ValueTask<MediaNodeKey?> GetAsync(string nodeName, CancellationToken cancellationToken)
    {
        Slot slot = await ReadAsync(MediaNodeSlot(nodeName), unprotect: true, cancellationToken);
        return slot.PublicPart is { } apiKey && slot.Secret is { } apiSecret ? new MediaNodeKey(apiKey, apiSecret) : null;
    }

    public async Task SetAsync(string nodeName, MediaNodeKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (string.IsNullOrEmpty(key.ApiKey) || key.ApiKey.Length > 256 || key.ApiKey.Any(static c => c is < '!' or > '~'))
        {
            throw new ArgumentException("The API key must be 1 to 256 printable ASCII characters.", nameof(key));
        }

        if (string.IsNullOrEmpty(key.ApiSecret))
        {
            throw new ArgumentException("The API secret is empty.", nameof(key));
        }

        await WriteAsync(MediaNodeSlot(nodeName), key.ApiKey, key.ApiSecret, cancellationToken);
    }

    async ValueTask<WebPushKeyPair?> IWebPushKeyStore.GetAsync(CancellationToken cancellationToken)
    {
        Slot slot = await ReadAsync(WebPushSlot, unprotect: true, cancellationToken);
        return slot.PublicPart is { } publicKey && slot.Secret is { } privateKey
            ? new WebPushKeyPair(Base64Url.DecodeFromChars(publicKey), Base64Url.DecodeFromChars(privateKey))
            : null;
    }

    public async ValueTask<byte[]?> GetPublicKeyAsync(CancellationToken cancellationToken)
    {
        Slot slot = await ReadAsync(WebPushSlot, unprotect: false, cancellationToken);
        return slot.PublicPart is { } publicKey ? Base64Url.DecodeFromChars(publicKey) : null;
    }

    public Task SetAsync(WebPushKeyPair pair, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pair);
        if (pair.PublicKey is not { Length: PushContract.VapidPublicKeyBytes } || pair.PublicKey[0] != 0x04)
        {
            throw new ArgumentException("The public key is not an uncompressed P-256 point.", nameof(pair));
        }

        if (pair.PrivateKey is not { Length: PushBounds.ServerPrivateKeyLength })
        {
            throw new ArgumentException("The private key is not a 32-byte P-256 scalar.", nameof(pair));
        }

        return WriteAsync(WebPushSlot, Base64Url.EncodeToString(pair.PublicKey), Base64Url.EncodeToString(pair.PrivateKey), cancellationToken);
    }

    private static string MediaNodeSlot(string nodeName) =>
        CallContract.IsMediaNodeName(nodeName)
            ? MediaNodeSlotPrefix + nodeName
            : throw new ArgumentException("Not a valid media node name.", nameof(nodeName));

    private async Task WriteAsync(string name, string publicPart, string secret, CancellationToken cancellationToken)
    {
        string blob = await protector.ProtectAsync(Bind(name, secret), cancellationToken);
        DateTime now = SqlTime.UtcNow(timeProvider);

        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using SqlCommand command = connections.NewCommand(WriteSql, connection);
        command.Parameters.Add("@name", SqlDbType.VarChar, 64).Value = name;
        command.Parameters.Add("@public", SqlDbType.VarChar, 256).Value = publicPart;
        command.Parameters.Add("@protected", SqlDbType.VarChar, -1).Value = blob;
        SqlTime.AddTimestamp(command, "@now", now);
        await command.ExecuteNonQueryAsync(cancellationToken);

        _cache[name] = new CacheEntry(now, publicPart, secret);
    }

    private async Task<Slot> ReadAsync(string name, bool unprotect, CancellationToken cancellationToken)
    {
        DateTime now = timeProvider.GetUtcNow().UtcDateTime;
        if (_cache.TryGetValue(name, out CacheEntry? cached) && now - cached.ReadAt < CacheLifetime &&
            (!unprotect || cached.PublicPart is null || cached.Secret is not null))
        {
            return new Slot(cached.PublicPart, cached.Secret);
        }

        string? publicPart = null;
        string? blob = null;
        await using (SqlConnection connection = await connections.OpenAsync(cancellationToken))
        await using (SqlCommand command = connections.NewCommand(ReadSql, connection))
        {
            command.Parameters.Add("@name", SqlDbType.VarChar, 64).Value = name;
            await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                publicPart = await reader.IsDBNullAsync(0, cancellationToken) ? null : reader.GetString(0);
                blob = reader.GetString(1);
            }
        }

        string? secret = null;
        if (unprotect && blob is not null)
        {
            secret = Unbind(name, await protector.UnprotectAsync(blob, cancellationToken));
        }

        _cache[name] = new CacheEntry(now, publicPart, secret);
        return new Slot(publicPart, secret);
    }

    private static string Bind(string name, string secret) => name + "\n" + secret;

    private static string Unbind(string name, string text) =>
        text.Length > name.Length && text[name.Length] == '\n' && text.StartsWith(name, StringComparison.Ordinal)
            ? text[(name.Length + 1)..]
            : throw new CryptographicException("The stored value does not belong to this slot.");

    private sealed record Slot(string? PublicPart, string? Secret)
    {
        public override string ToString() => "Slot";
    }

    private sealed record CacheEntry(DateTime ReadAt, string? PublicPart, string? Secret)
    {
        public override string ToString() => "CacheEntry";
    }
}
