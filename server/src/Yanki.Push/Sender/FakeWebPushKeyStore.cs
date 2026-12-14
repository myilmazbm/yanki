using Yanki.Core.Push;

namespace Yanki.Push.Sender;

/// <summary>
/// M5: a web push key store in memory, for tests and the flows' runner ("a key pair made for the run"). The product's
/// store is the key ring's (<c>Yanki.Data.Secrets.SqlClusterSecretStore</c>); nothing of the product registers this.
/// </summary>
public sealed class FakeWebPushKeyStore : IWebPushKeyStore
{
    private WebPushKeyPair? _pair;

    /// <summary>A store holding <paramref name="pair"/> (a new pair when none is given; null for an empty store when <paramref name="empty"/>).</summary>
    public FakeWebPushKeyStore(WebPushKeyPair? pair = null, bool empty = false) => _pair = empty ? null : pair ?? VapidToken.Generate();

    /// <inheritdoc />
    public ValueTask<WebPushKeyPair?> GetAsync(CancellationToken cancellationToken) => ValueTask.FromResult(Volatile.Read(ref _pair));

    /// <inheritdoc />
    public ValueTask<byte[]?> GetPublicKeyAsync(CancellationToken cancellationToken) => ValueTask.FromResult(Volatile.Read(ref _pair)?.PublicKey);

    /// <inheritdoc />
    public Task SetAsync(WebPushKeyPair pair, CancellationToken cancellationToken)
    {
        Volatile.Write(ref _pair, pair);
        return Task.CompletedTask;
    }
}
