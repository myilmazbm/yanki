using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Yanki.Core.Push;
using Yanki.Data;
using Yanki.Push.Sender;

namespace Yanki.Push.Keys;

/// <summary>What <see cref="WebPushKeyAdministration.GenerateAsync"/> did.</summary>
public enum WebPushKeyResult
{
    /// <summary>The first key was made.</summary>
    Created = 0,

    /// <summary>A key existed and was replaced; every subscription was removed.</summary>
    Replaced = 1,

    /// <summary>A key exists and replacing it was not confirmed: nothing changed.</summary>
    ConfirmationRequired = 2,
}

/// <summary>
/// M5 (T15 c): the server's web push (VAPID) key pair is made here, by the <c>yanki push key generate</c> verb, and kept in
/// the key ring (<see cref="IWebPushKeyStore"/>). A new key invalidates every subscription made for the old one (the push
/// services refuse a token signed with another key than the subscription's), so replacing it needs the caller's
/// confirmation and removes every subscription: the browsers subscribe again when they are next told the new public key.
/// </summary>
public sealed class WebPushKeyAdministration(IWebPushKeyStore keys, SqlConnectionSource connections, ILogger<WebPushKeyAdministration> logger)
{
    private const string RemoveAllSql = """
        SET NOCOUNT ON;
        DECLARE @removed int = 0, @batch int = 1;
        WHILE @batch > 0
        BEGIN
            DELETE TOP (5000) FROM dbo.web_push_subscriptions;
            SET @batch = @@ROWCOUNT;
            SET @removed += @batch;
        END;
        SELECT @removed;
        """;

    /// <summary>The public key now stored, or null.</summary>
    public ValueTask<byte[]?> GetPublicKeyAsync(CancellationToken cancellationToken) => keys.GetPublicKeyAsync(cancellationToken);

    /// <summary>
    /// Makes a key pair and stores it. When a key exists and <paramref name="replace"/> is false, nothing changes. The
    /// result carries the new public key and the number of subscriptions removed.
    /// </summary>
    public async Task<(WebPushKeyResult Result, byte[]? PublicKey, int Removed)> GenerateAsync(bool replace, CancellationToken cancellationToken)
    {
        bool exists = await keys.GetPublicKeyAsync(cancellationToken) is not null;
        if (exists && !replace)
        {
            return (WebPushKeyResult.ConfirmationRequired, null, 0);
        }

        WebPushKeyPair pair = VapidToken.Generate();
        await keys.SetAsync(pair, cancellationToken);
        int removed = 0;
        if (exists)
        {
            removed = await RemoveAllSubscriptionsAsync(cancellationToken);
            PushLog.KeyReplaced(logger, removed);
        }

        return (exists ? WebPushKeyResult.Replaced : WebPushKeyResult.Created, pair.PublicKey, removed);
    }

    private async Task<int> RemoveAllSubscriptionsAsync(CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(RemoveAllSql, connection) { CommandTimeout = 300 };
        return (int)(await command.ExecuteScalarAsync(cancellationToken))!;
    }
}
