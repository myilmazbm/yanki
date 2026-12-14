using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Diagnostics;
using Yanki.Core.Hosting;
using Yanki.Core.Push;
using Yanki.Push.Sender;

namespace Yanki.Push;

/// <summary>
/// <c>yanki doctor</c>'s <c>push</c> line (M5, T15, K4). With push off: OK, and nothing is sent out. With push on: an
/// error when push cannot work on this node (no contact in <c>Yanki:Push:Subject</c>, no key, a key this node cannot read, no way out: neither the relay's client
/// nor <c>Yanki:Push:DirectSend</c>); otherwise OK with the route and the allow-list's size. Contacts nothing outside the
/// node (the relay's reachability is the relay's own line); never prints a key, an address or an allow-list entry.
/// </summary>
/// <remarks>
/// Push is sent from <c>api</c> nodes only (the rule's job and its sender, m5-integration): on a node without the role the
/// line says so and checks nothing, whatever <c>Yanki:Push</c> holds. The relay has its own line (<c>push-relay</c>).
/// </remarks>
public sealed class PushDoctorCheck(
    IOptions<PushOptions> options,
    PushTransportResolver transports,
    IWebPushKeyStore keys,
    INodeInfo? node = null) : IDoctorCheck
{
    /// <inheritdoc />
    public string Name => "push";

    /// <inheritdoc />
    public async Task<DoctorResult> RunAsync(CancellationToken cancellationToken)
    {
        if (node is not null && !node.HasRole(NodeRole.Api))
        {
            return DoctorResult.Ok("Not an api node: push is sent from api nodes only.");
        }

        PushOptions value = options.Value;
        PushRoute route = transports.Route;
        if (route == PushRoute.Off)
        {
            return DoctorResult.Ok("Push is off (Yanki:Push:Enabled=false): this node sends nothing out and web clients do not subscribe.");
        }

        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["route"] = route.ToString().ToLowerInvariant(),
            ["allowedHosts"] = (value.AllowedHosts?.Length ?? 0).ToString(CultureInfo.InvariantCulture),
        };

        if (route == PushRoute.None)
        {
            return DoctorResult.Error(
                "Push is on but not operable: no relay client is available on this node and Yanki:Push:DirectSend is off; clients are told push is off.",
                details);
        }

        if (transports.Subject is null)
        {
            return DoctorResult.Error(
                "Push is on but not operable: Yanki:Push:Subject is not set. Set it to a contact the push services may use, "
                + "a 'mailto:' address (mailto:push-admin@corp.example) or an 'https:' address; the server's own address is never sent in its place. "
                + "Until then nothing is sent and clients are told push is off.",
                details);
        }

        WebPushKeyPair? pair;
        try
        {
            pair = await keys.GetAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or CryptographicException)
        {
            return DoctorResult.Error(
                "Push is on but the web push key cannot be read on this node (key ring); clients are not told a key and nothing is sent.",
                details);
        }

        if (pair is null)
        {
            return DoctorResult.Error("Push is on but no web push key exists: run 'yanki push key generate'.", details);
        }

        if (!VapidToken.IsValid(pair))
        {
            return DoctorResult.Error("Push is on but the stored web push key is not a valid P-256 pair: run 'yanki push key generate --replace'.", details);
        }

        return route == PushRoute.Direct
            ? DoctorResult.Warning(
                "Push is on and this node sends to the push services directly (Yanki:Push:DirectSend): it needs outbound HTTPS to the allowed hosts.",
                details)
            : DoctorResult.Ok("Push is on and goes out through the relay.", details);
    }
}
