namespace Yanki.Core.Media;

/// <summary>
/// M5 (T5): where a media node's LiveKit API key and secret live: in SQL (<c>cluster_secrets</c>, slot
/// <c>media-node:&lt;name&gt;</c>), the secret protected by the existing key ring (DPAPI-NG to the nodes' group), so an
/// <c>api</c> node on any machine whose account is in that group can mint a token. Never in a settings file, a log, a
/// metric or a diagnostic output (<c>yanki doctor</c> may say whether a node's key is set, never what it is).
/// </summary>
/// <remarks>
/// <para><b>Implemented by</b> m5-schema (<c>Yanki.Data.Secrets.SqlClusterSecretStore</c>). <b>Called by</b>
/// m5-livekit: the command-line verb that sets a node's key (<see cref="SetAsync"/>), the token minting, the room
/// service client and the webhook's signature check (<see cref="GetAsync"/>), and its <c>doctor</c> line.</para>
/// <para><b>Promises.</b> Reads are served from memory for at most 60 seconds, so a key set on one node reaches every
/// other node within a minute (and this node at once); a rotation therefore sets the new key here first and changes
/// LiveKit's own key file after a minute (m5-livekit's operations text). <see cref="GetAsync"/> throws
/// <see cref="InvalidOperationException"/> when this node has no secret protection and
/// <see cref="System.Security.Cryptography.CryptographicException"/> when the stored blob cannot be read here; neither
/// message names the key.</para>
/// </remarks>
public interface IMediaNodeKeyStore
{
    /// <summary>The key of the configured node <paramref name="nodeName"/>, or null when none was set.</summary>
    /// <exception cref="ArgumentException"><paramref name="nodeName"/> is not a valid node name (<see cref="Calls.CallContract.IsMediaNodeName"/>).</exception>
    ValueTask<MediaNodeKey?> GetAsync(string nodeName, CancellationToken cancellationToken);

    /// <summary>Stores the key of <paramref name="nodeName"/>, replacing any earlier key.</summary>
    /// <exception cref="ArgumentException"><paramref name="nodeName"/> is not a valid node name.</exception>
    Task SetAsync(string nodeName, MediaNodeKey key, CancellationToken cancellationToken);
}

/// <summary>A media node's LiveKit API key pair.</summary>
/// <param name="ApiKey">The key's name (LiveKit puts it in a token's <c>iss</c>); not secret, printable ASCII.</param>
/// <param name="ApiSecret">The secret that signs tokens and webhooks. A secret.</param>
public sealed record MediaNodeKey(string ApiKey, string ApiSecret)
{
    /// <summary>Never prints the secret (nor the key's name: one log line should not pair a node with its credential).</summary>
    public override string ToString() => "MediaNodeKey";
}
