using Microsoft.Extensions.Options;
using Yanki.Core.Push;

namespace Yanki.Core.Configuration;

/// <summary>
/// <c>Yanki:Push</c> (M5, m5-schema; T15, K4): push is off by default, and while it is off nothing else of push is
/// required and the binary sends nothing out. Documented in docs/configuration.md "<c>Yanki:Push</c>". Bound by
/// <see cref="YankiOptionsRegistration.AddYankiPushOptions"/>, validated by <see cref="ValidatePushOptions"/>.
/// </summary>
/// <remarks>
/// The web push key pair is not a setting: it lives in the cluster's key ring (<see cref="IWebPushKeyStore"/>). The
/// relay (<c>push-relay</c> role, in the DMZ) reads <see cref="AllowedHosts"/> and the relay-side keys of
/// <see cref="Relay"/> from its own configuration; it reads no SQL and holds no key.
/// </remarks>
public sealed class PushOptions
{
    /// <summary>Configuration section these options are bound from.</summary>
    public const string SectionName = YankiConfiguration.PushSection;

    /// <summary>Push is on: inner nodes send pushes and web clients may subscribe. Off by default (K4).</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Inner nodes send to push services directly instead of through the relay. Off by default; meant for a network
    /// whose inner nodes may reach the push services themselves.
    /// </summary>
    public bool DirectSend { get; set; }

    /// <summary>
    /// The push services' hosts, as host suffixes matched on whole labels (<c>notify.windows.com</c>,
    /// <c>fcm.googleapis.com</c>): checked by the inner node before it sends and by the relay before it forwards.
    /// Required when push is on (inner nodes) and on a relay.
    /// </summary>
    public string[] AllowedHosts { get; set; } = [];

    /// <summary>
    /// M5 (P23): the contact the signed identity (VAPID, RFC 8292 §2.1 <c>sub</c>) gives every push service: a
    /// <c>mailto:</c> or <c>https:</c> address the organisation chooses (<c>mailto:push-admin@corp.example</c>). With push
    /// on and no subject, push is not operable on inner nodes: nothing is sent, the key is not announced and
    /// <c>yanki doctor</c> says so. The server's own address is never used in its place.
    /// </summary>
    public string? Subject { get; set; }

    /// <summary>The relay: how inner nodes reach and recognise it, and (on the relay) whom it accepts.</summary>
    public PushRelayOptions Relay { get; set; } = new();

    /// <summary>Longest <see cref="Subject"/> accepted, characters.</summary>
    public const int MaxSubjectLength = 256;

    /// <summary>
    /// Whether <paramref name="value"/> is a usable contact: <c>mailto:</c> with one address (a local part, <c>@</c> and a
    /// domain; no query) or an absolute <c>https:</c> address with a host and no user information; at most
    /// <see cref="MaxSubjectLength"/> ASCII characters without spaces.
    /// </summary>
    public static bool IsSubject(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxSubjectLength || !value.All(static c => c is > ' ' and < (char)0x7F))
        {
            return false;
        }

        if (value.StartsWith("mailto:", StringComparison.Ordinal))
        {
            string address = value["mailto:".Length..];
            int at = address.IndexOf('@', StringComparison.Ordinal);
            return at > 0 && at == address.LastIndexOf('@') && at < address.Length - 1
                && address.IndexOfAny(['?', ',', '<', '>', '"']) < 0;
        }

        return Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
            && uri.Scheme == Uri.UriSchemeHttps
            && uri.Host.Length > 0
            && uri.UserInfo.Length == 0;
    }
}

/// <summary><c>Yanki:Push:Relay</c>.</summary>
public sealed class PushRelayOptions
{
    /// <summary>
    /// Inner nodes: the relay's address, <c>https://relay.corp.example:9445</c> (absolute <c>https</c>, host and port,
    /// no path, query or user information). Required when push is on and <see cref="PushOptions.DirectSend"/> is off.
    /// </summary>
    public string? Url { get; set; }

    /// <summary>Inner nodes: the SHA-1 thumbprints of relay certificates they accept (as <c>Yanki:Cluster:AllowedPeerThumbprints</c>).</summary>
    public string[] AllowedThumbprints { get; set; } = [];

    /// <summary>Inner nodes: the full subjects of relay certificates they accept, with a chain that validates (as <c>Yanki:Cluster:AllowedPeerSubjects</c>).</summary>
    public string[] AllowedSubjects { get; set; } = [];

    /// <summary>The relay: the port its relay service listens on (mutual TLS only).</summary>
    public int Port { get; set; } = 9445;

    /// <summary>
    /// The relay: the one IP address of this machine its relay port listens on (the network card that faces the inner
    /// nodes), read like <c>Yanki:Cluster:MeshListenAddress</c>; unset listens on every address (m5-push-relay).
    /// </summary>
    public string? ListenAddress { get; set; }

    /// <summary>The relay: the certificate it presents (server authentication); <c>Store</c> or <c>Pfx</c>.</summary>
    public CertificateOptions Certificate { get; set; } = new();

    /// <summary>The relay: the SHA-1 thumbprints of inner nodes' client certificates it accepts.</summary>
    public string[] AllowedClientThumbprints { get; set; } = [];

    /// <summary>The relay: the full subjects of inner nodes' client certificates it accepts, with a chain that validates.</summary>
    public string[] AllowedClientSubjects { get; set; } = [];
}

/// <summary>
/// Validates <c>Yanki:Push</c>: the shape of every value that is given, and, when push is on, what an inner node needs.
/// The relay's own requirements (its certificate, whom it accepts) are checked when the relay role starts, not here.
/// No certificate is loaded and no address is resolved.
/// </summary>
public sealed class ValidatePushOptions : IValidateOptions<PushOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, PushOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();
        foreach (string suffix in options.AllowedHosts ?? [])
        {
            if (!PushHostAllowList.IsValidSuffix(suffix))
            {
                failures.Add("Yanki:Push:AllowedHosts must hold host suffixes of whole labels (e.g. 'notify.windows.com'): no scheme, port, path, wildcard or IP address.");
                break;
            }
        }

        // A subject that is given must be usable; a missing one is not an error (push is then not operable: P23).
        if (!string.IsNullOrEmpty(options.Subject) && !PushOptions.IsSubject(options.Subject))
        {
            failures.Add("Yanki:Push:Subject must be a 'mailto:' address (mailto:push-admin@corp.example) or an absolute 'https:' address, at most 256 ASCII characters.");
        }

        PushRelayOptions relay = options.Relay ?? new PushRelayOptions();
        if (relay.Url is { Length: > 0 } url && !IsRelayUrl(url))
        {
            failures.Add("Yanki:Push:Relay:Url must be an absolute https address with a host (and port), without path, query or user information.");
        }

        if (relay.Port is < 1 or > 65_535)
        {
            failures.Add("Yanki:Push:Relay:Port must be 1 to 65535.");
        }

        if (!ClusterOptions.TryParseMeshListenAddress(relay.ListenAddress, out _, out _))
        {
            failures.Add("Yanki:Push:Relay:ListenAddress must be one IP address of this machine (for example 10.0.0.5, or 127.0.0.1), " +
                "or unset to listen on every address. Host names (also 'localhost') and brackets are not accepted.");
        }

        CheckThumbprints(relay.AllowedThumbprints, "Yanki:Push:Relay:AllowedThumbprints", failures);
        CheckThumbprints(relay.AllowedClientThumbprints, "Yanki:Push:Relay:AllowedClientThumbprints", failures);

        if (options.Enabled)
        {
            if ((options.AllowedHosts ?? []).Length == 0)
            {
                failures.Add("Yanki:Push:Enabled requires Yanki:Push:AllowedHosts (the push services' host suffixes).");
            }

            if (!options.DirectSend)
            {
                if (string.IsNullOrWhiteSpace(relay.Url))
                {
                    failures.Add("Yanki:Push:Enabled requires Yanki:Push:Relay:Url unless Yanki:Push:DirectSend is true.");
                }

                if ((relay.AllowedThumbprints ?? []).Length == 0 && (relay.AllowedSubjects ?? []).Length == 0)
                {
                    failures.Add("Yanki:Push:Enabled requires Yanki:Push:Relay:AllowedThumbprints or Yanki:Push:Relay:AllowedSubjects unless Yanki:Push:DirectSend is true.");
                }
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static void CheckThumbprints(string[]? thumbprints, string key, List<string> failures)
    {
        foreach (string thumbprint in thumbprints ?? [])
        {
            string normalized = ValidateServerOptions.NormalizeThumbprint(thumbprint ?? string.Empty);
            if (normalized.Length != 40 || !normalized.All(Uri.IsHexDigit))
            {
                failures.Add($"{key} must hold 40-hex-digit SHA-1 thumbprints.");
                return;
            }
        }
    }

    private static bool IsRelayUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        uri.Host.Length > 0 &&
        uri.UserInfo.Length == 0 &&
        uri.AbsolutePath == "/" &&
        uri.Query.Length == 0 &&
        uri.Fragment.Length == 0;
}
