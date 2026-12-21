using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Yanki.Tools.Shared;

/// <summary>
/// The one token derivation the load tools share (plan T12): <c>Yanki.Seed</c> writes a session row whose
/// <c>token_hash</c> is <see cref="StorageHash"/> of <see cref="DeriveToken(ReadOnlySpan{byte}, long)"/>, and <c>yanki-wsload</c>
/// derives the same token to sign in as that user. Compiled into both tools (and the unit test that pins it
/// to the server's own hashing); not part of <c>yanki.exe</c>.
/// </summary>
/// <remarks>
/// <para>The run secret comes from the environment variable <see cref="SecretVariable"/>, has no default and
/// must be at least <see cref="MinimumSecretLength"/> characters; a tool that does not find it stops. The
/// variable name deliberately does not start with <c>YANKI_</c>, which the server maps into its own
/// configuration.</para>
/// <para>Tokens and hashes are never written to a file, a log or a report, and never printed; only the user
/// ordinal identifies a load session in output.</para>
/// <para>Token shape: base64url without padding of HMAC-SHA256(secret, <c>"yanki-load-session/v1/" + ordinal</c>),
/// 43 characters, the exact shape the server issues, so the server's session lookup needs no special path.
/// Storage form: standard base64 of SHA-256 over the token's ASCII text, as <c>sessions.token_hash</c>.</para>
/// </remarks>
internal static class LoadSessionTokens
{
    /// <summary>Environment variable that holds the run secret.</summary>
    public const string SecretVariable = "YANKILOAD_RUN_SECRET";

    /// <summary>Shortest accepted run secret.</summary>
    public const int MinimumSecretLength = 32;

    /// <summary>
    /// Value of <c>sessions.user_agent</c> on every seeded session, so operators and the seed tool's own
    /// guard recognise load sessions.
    /// </summary>
    public const string SessionSourceTag = "yanki-load/1";

    private const string Context = "yanki-load-session/v1/";

    /// <summary>Reads the run secret from the environment; null when missing or too short.</summary>
    public static byte[]? ReadSecret()
    {
        string? secret = Environment.GetEnvironmentVariable(SecretVariable);
        return secret is null || secret.Length < MinimumSecretLength ? null : Encoding.UTF8.GetBytes(secret);
    }

    /// <summary>The session token of the user with <paramref name="ordinal"/> (0-based) in this run.</summary>
    public static string DeriveToken(ReadOnlySpan<byte> secret, long ordinal)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
        byte[] message = Encoding.ASCII.GetBytes(Context + ordinal.ToString(CultureInfo.InvariantCulture));
        Span<byte> mac = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(secret, message, mac);
        return Base64Url.EncodeToString(mac);
    }

    /// <summary>
    /// The session token of device <paramref name="device"/> of the user with <paramref name="ordinal"/> (M5, P39 b: a
    /// person with more than one device). Device 0 is <see cref="DeriveToken(ReadOnlySpan{byte}, long)"/>; device
    /// <c>d &gt; 0</c> signs <c>"yanki-load-session/v1/" + ordinal + "/d" + d</c>.
    /// </summary>
    public static string DeriveToken(ReadOnlySpan<byte> secret, long ordinal, int device)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(device);
        if (device == 0)
        {
            return DeriveToken(secret, ordinal);
        }

        ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
        byte[] message = Encoding.ASCII.GetBytes(
            Context + ordinal.ToString(CultureInfo.InvariantCulture) + "/d" + device.ToString(CultureInfo.InvariantCulture));
        Span<byte> mac = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(secret, message, mac);
        return Base64Url.EncodeToString(mac);
    }

    /// <summary>The <c>sessions.token_hash</c> value of <paramref name="token"/>.</summary>
    public static string StorageHash(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.ASCII.GetBytes(token), digest);
        return Convert.ToBase64String(digest);
    }
}
