using System.Data.Common;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Diagnostics;
using Yanki.Core.Hosting;
using Yanki.Core.Media;
using Yanki.Media.LiveKit;
using Yanki.Media.Webhook;

namespace Yanki.Media.Nodes;

/// <summary>
/// <c>yanki doctor</c>'s <c>media-nodes</c> check (M5 exit line 12), on api nodes. For each configured media node: its
/// key is set and readable here; the node answers the room service and accepts that key; its LiveKit version (a
/// warning when it is not <see cref="LiveKitVersionProbe.PinnedVersion"/>); and its webhook block points at this cluster.
/// </summary>
/// <remarks>
/// The webhook is checked by a round trip through LiveKit itself, because the doctor process has no listener and no
/// table records what the running nodes received: the check creates a probe room (<c>yanki-doctor-…</c>), LiveKit
/// posts its <c>room_started</c> to the configured webhook address, the api node that receives and verifies it writes a
/// marker into the room's metadata (<see cref="MediaWebhookDispatcher"/>), and the check reads the marker back with
/// <c>ListRooms</c> before it deletes the room. No marker within <see cref="WebhookWait"/> is a warning: no running api
/// node took the node's webhook (wrong <c>webhook.urls</c>, wrong <c>webhook.api_key</c>, or no node running). The output
/// carries node names, addresses, the version and verdicts; never a key's name, a secret or a token.
/// </remarks>
public sealed class MediaNodesDoctorCheck(
    MediaNodeRegistry nodes,
    LiveKitRoomService service,
    IMediaNodeKeyStore keys,
    LiveKitTransport transport,
    IOptions<ServerOptions> server,
    INodeInfo node,
    TimeProvider time) : IDoctorCheck
{
    /// <summary>How long the check waits for the webhook's marker.</summary>
    public static readonly TimeSpan WebhookWait = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    /// <inheritdoc />
    public string Name => "media-nodes";

    /// <inheritdoc />
    public async Task<DoctorResult> RunAsync(CancellationToken cancellationToken)
    {
        if (!node.HasRole(NodeRole.Api))
        {
            return DoctorResult.Ok("Not an api node: media nodes are not used here.");
        }

        if (!nodes.AnyConfigured)
        {
            return DoctorResult.Warning("No media node is configured (Yanki:Media:Nodes): calls answer 503 on this node.");
        }

        var details = new Dictionary<string, string>(StringComparer.Ordinal);
        DoctorSeverity worst = DoctorSeverity.Ok;
        var problems = new List<string>();
        foreach (string name in nodes.Names)
        {
            (DoctorSeverity severity, string? problem) = await CheckNodeAsync(name, details, cancellationToken).ConfigureAwait(false);
            if (severity > worst)
            {
                worst = severity;
            }

            if (problem is not null)
            {
                problems.Add(problem);
            }
        }

        string summary = problems.Count == 0
            ? $"{nodes.Names.Count} media node(s) answer with their key, run LiveKit {LiveKitVersionProbe.PinnedVersion} and send their webhooks to this cluster."
            : string.Join(" ", problems);
        return new DoctorResult(worst, summary, details);
    }

    private async Task<(DoctorSeverity Severity, string? Problem)> CheckNodeAsync(
        string name, Dictionary<string, string> details, CancellationToken cancellationToken)
    {
        Uri address = nodes.AddressOf(name)!;
        details[name + ".url"] = address.GetLeftPart(UriPartial.Path);

        MediaNodeKey? key;
        try
        {
            key = await keys.GetAsync(name, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbException or DataUnavailableException or InvalidOperationException or CryptographicException)
        {
            details[name + ".key"] = "unreadable";
            return (DoctorSeverity.Error, $"Media node {name}: its key cannot be read on this machine ({ex.GetType().Name}; see the key ring and sql checks).");
        }

        if (key is null)
        {
            details[name + ".key"] = "missing";
            return (DoctorSeverity.Error, $"Media node {name}: no key is set; run 'yanki media-node set-key {name} --key-name <name> --secret-file -'.");
        }

        details[name + ".key"] = "set";
        MediaNodeFailure? failure = await service.ProbeAsync(name, ProbeTimeout, cancellationToken).ConfigureAwait(false);
        if (failure is { } found)
        {
            details[name + ".reachable"] = LiveKitMetrics.Name(found);
            return (DoctorSeverity.Error, found == MediaNodeFailure.KeyRefused
                ? $"Media node {name} refuses the key set for it: the key's name and secret must be in the node's 'keys'."
                : $"Media node {name} does not answer the room service at {details[name + ".url"]} ({LiveKitMetrics.Name(found)}).");
        }

        details[name + ".reachable"] = "yes";
        string room = MediaWebhookEvent.DoctorRoomPrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        try
        {
            await service.CreateRoomAsync(name, room, cancellationToken).ConfigureAwait(false);
        }
        catch (MediaNodeUnavailableException)
        {
            details[name + ".version"] = "unknown";
            details[name + ".webhook"] = "not checked";
            return (DoctorSeverity.Warning, $"Media node {name} answers but did not create the doctor's probe room; version and webhook not checked.");
        }

        try
        {
            string? version = await LiveKitVersionProbe.ReadAsync(
                address, key, room, transport.Invoker, time.GetUtcNow(), ProbeTimeout, cancellationToken).ConfigureAwait(false);
            details[name + ".version"] = version ?? "unknown";
            bool webhook = await WebhookArrivedAsync(name, room, cancellationToken).ConfigureAwait(false);
            details[name + ".webhook"] = webhook ? "received" : "not received";

            var problems = new List<string>();
            DoctorSeverity severity = DoctorSeverity.Ok;
            if (!string.Equals(version, LiveKitVersionProbe.PinnedVersion, StringComparison.Ordinal))
            {
                severity = DoctorSeverity.Warning;
                problems.Add(version is null
                    ? $"Media node {name}: its LiveKit version could not be read (expected {LiveKitVersionProbe.PinnedVersion})."
                    : $"Media node {name} runs LiveKit {version}, not the pinned {LiveKitVersionProbe.PinnedVersion}.");
            }

            if (!webhook)
            {
                severity = DoctorSeverity.Warning;
                string expected = WebhookAddress(name);
                problems.Add($"No running api node received media node {name}'s webhook within {WebhookWait.TotalSeconds:0} s: " +
                             $"its webhook.urls must be {expected} and webhook.api_key the key set for it.");
            }

            return (severity, problems.Count == 0 ? null : string.Join(" ", problems));
        }
        finally
        {
            try
            {
                await service.DeleteRoomAsync(name, room, CancellationToken.None).ConfigureAwait(false);
            }
            catch (MediaNodeUnavailableException)
            {
                // The node closes an empty room by itself.
            }
        }
    }

    private async Task<bool> WebhookArrivedAsync(string name, string room, CancellationToken cancellationToken)
    {
        long deadline = time.GetTimestamp() + (long)(WebhookWait.TotalSeconds * time.TimestampFrequency);
        while (true)
        {
            try
            {
                IReadOnlyList<LiveKitRoom> rooms = await service.ListRoomsAsync(name, [room], cancellationToken).ConfigureAwait(false);
                if (rooms.Any(r => r.Name == room && r.Metadata == MediaWebhookEvent.DoctorMarker))
                {
                    return true;
                }
            }
            catch (MediaNodeUnavailableException)
            {
                return false;
            }

            if (time.GetTimestamp() >= deadline)
            {
                return false;
            }

            await Task.Delay(PollInterval, time, cancellationToken).ConfigureAwait(false);
        }
    }

    private string WebhookAddress(string name)
    {
        string? publicUrl = server.Value.PublicUrl;
        string origin = !string.IsNullOrWhiteSpace(publicUrl) && Uri.TryCreate(publicUrl.Trim(), UriKind.Absolute, out Uri? uri)
            ? uri.GetLeftPart(UriPartial.Authority)
            : "https://<Yanki:Server:PublicUrl>";
        return origin + "/internal/livekit/webhook/" + name;
    }
}
