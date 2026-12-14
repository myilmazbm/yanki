using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Microsoft.Extensions.Options;
using Yanki.Core.Calls;

namespace Yanki.Core.Configuration;

/// <summary>
/// <c>Yanki:Media</c> (M5, m5-schema): the media nodes (LiveKit) and the call limits that are an administrator's
/// settings. Documented in docs/configuration.md "<c>Yanki:Media</c>". Bound by
/// <see cref="YankiOptionsRegistration.AddYankiMediaOptions"/>, validated by <see cref="ValidateMediaOptions"/>.
/// </summary>
/// <remarks>
/// A media node's API key and secret are not settings: they live in the cluster's key ring
/// (<see cref="Media.IMediaNodeKeyStore"/>). Every bound a client is announced or sends is <see cref="CallContract"/>'s
/// (one place for a bound): the ranges and defaults here are its constants, and a unit test pins them to it. No node: calls answer 503 and chat is unaffected (T6).
/// </remarks>
public sealed class MediaOptions
{
    /// <summary>Configuration section these options are bound from.</summary>
    public const string SectionName = YankiConfiguration.MediaSection;

    /// <summary>The media nodes, each with a unique name (T6). Empty: no media; calls answer 503.</summary>
    public MediaNodeOptions[] Nodes { get; set; } = [];

    /// <summary>T1, T3: how long a call rings, in seconds; announced to clients (<c>ringSeconds</c>).</summary>
    [Range(CallContract.MinRingSeconds, CallContract.MaxRingSeconds)]
    public int RingSeconds { get; set; } = CallContract.DefaultRingSeconds;

    /// <summary>K8: a group rings only while its member count is at most this; announced to clients (<c>ringMaxMembers</c>).</summary>
    [Range(CallContract.MinRingMaxMembers, CallContract.MaxRingMaxMembers)]
    public int RingLimit { get; set; } = CallContract.DefaultRingMaxMembers;

    /// <summary>
    /// T9: the most people seated in one call at once; announced to clients (<c>maxCallParticipants</c>). Spike A decides
    /// the default for production.
    /// </summary>
    [Range(CallContract.MinMaxParticipants, CallContract.MaxMaxParticipants)]
    public int ParticipantLimit { get; set; } = CallContract.DefaultMaxParticipants;

    /// <summary>
    /// T3: the start bucket, one per user and node (a new call or a new link meeting; an answer with a live call or a
    /// repeated request id does not draw): starts per minute.
    /// </summary>
    [Range(0.1, 100_000d)]
    public double CallStartsPerMinute { get; set; } = CallContract.DefaultStartsPerMinute;

    /// <summary>T3: burst of the start bucket.</summary>
    [Range(1, 100_000)]
    public int CallStartBurst { get; set; } = CallContract.DefaultStartBurst;

    /// <summary>
    /// T2: the call request bucket, one per user and node, shared by every other call write (accept, decline, cancel,
    /// leave, end, join, locate, the host controls): requests per second. Reads draw from no bucket.
    /// </summary>
    [Range(0.1, 100_000d)]
    public double CallRequestsPerSecond { get; set; } = CallContract.DefaultCallRequestsPerSecond;

    /// <summary>T2: burst of the call request bucket.</summary>
    [Range(1, 100_000)]
    public int CallRequestBurst { get; set; } = CallContract.DefaultCallRequestBurst;

    /// <summary>
    /// T5: how long a media token is accepted for a first connection, in seconds. Short on purpose: a token is meant to be
    /// used at once (LiveKit checks the expiry only when a connection opens, and renews a connected client's token
    /// itself); a client that needs another asks "where is my call" (T6).
    /// </summary>
    [Range(30, 900)]
    public int TokenLifetimeSeconds { get; set; } = 120;
}

/// <summary>One media node of <c>Yanki:Media:Nodes</c>.</summary>
public sealed class MediaNodeOptions
{
    /// <summary>
    /// The node's name: 1 to 32 characters of <c>a-z</c>, <c>0-9</c> and <c>-</c>, unique (also a path segment of the
    /// signalling address, and the key of the node's secret).
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// The node's own address as <c>api</c> nodes reach it (LiveKit's HTTP port: its room service and its signalling,
    /// which the binary forwards; e.g. <c>http://media-01.corp.example:7880</c>). Absolute <c>http</c> or <c>https</c>,
    /// no user information, query or fragment. Clients never see it.
    /// </summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>The node as <c>yanki config validate</c> prints it: <c>name=url</c>.</summary>
    public override string ToString() => $"{Name}={Url}";
}

/// <summary>Validates <c>Yanki:Media</c> beyond its annotations. No network call: only the values' shape.</summary>
public sealed class ValidateMediaOptions : IValidateOptions<MediaOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, MediaOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();
        DataAnnotationsValidation.Collect(options, failures);

        if (options.RingLimit > options.ParticipantLimit)
        {
            failures.Add("Yanki:Media:RingLimit must not be larger than Yanki:Media:ParticipantLimit.");
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        MediaNodeOptions[] nodes = options.Nodes ?? [];
        for (int i = 0; i < nodes.Length; i++)
        {
            MediaNodeOptions? node = nodes[i];
            string key = string.Create(CultureInfo.InvariantCulture, $"Yanki:Media:Nodes:{i}");
            if (node is null)
            {
                failures.Add($"{key} is empty.");
                continue;
            }

            if (!CallContract.IsMediaNodeName(node.Name))
            {
                failures.Add($"{key}:Name must be 1 to {CallContract.MaxMediaNodeNameLength} characters of a-z, 0-9 and '-'.");
            }
            else if (!names.Add(node.Name))
            {
                failures.Add($"{key}:Name '{node.Name}' is used by another node; node names are unique.");
            }

            if (!IsNodeUrl(node.Url))
            {
                failures.Add($"{key}:Url must be an absolute http or https address without user information, query or fragment, e.g. 'http://media-01.corp.example:7880'.");
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static bool IsNodeUrl(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
        uri.Host.Length > 0 &&
        uri.UserInfo.Length == 0 &&
        uri.Query.Length == 0 &&
        uri.Fragment.Length == 0;
}
