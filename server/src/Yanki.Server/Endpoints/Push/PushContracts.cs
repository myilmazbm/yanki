using System.Text.Json.Serialization;
using Yanki.Core.Domain;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server.Endpoints.Push;

// The wire shapes of the M5 device and push routes (docs/protocol.md "Cihazlar ve web push (T15)", normative). Frozen by
// m5-contracts together with the OpenAPI document. A subscription's address and keys are personal data: no record here
// prints them.

/// <summary>M5 (T15 b): body of <c>PUT /api/v1/devices/{id}</c>.</summary>
/// <param name="Platform">The device's platform, the stored set without its "unknown" (<c>web</c>, <c>windows</c>, <c>mac-os</c>, <c>linux</c>, <c>android</c>, <c>ios</c>; the desktop application is <c>windows</c>).</param>
/// <param name="Name">A label of the installation (the browser and system, say), 1 to 100 characters.</param>
/// <param name="AppVersion">The application's version, 1 to 32 characters.</param>
public sealed record RegisterDeviceRequest(
    [property: JsonConverter(typeof(ChatEnumConverter<DevicePlatformDto>))] DevicePlatformDto Platform,
    string Name,
    string AppVersion)
{
    /// <summary>Never the name.</summary>
    public override string ToString() => $"RegisterDeviceRequest {{ Platform = {Platform} }}";
}

/// <summary>M5 (T15 b): a registered device as its own person sees it.</summary>
/// <param name="Id">The device id the client made once and keeps in its profile.</param>
/// <param name="Platform">The platform.</param>
/// <param name="Name">The label.</param>
/// <param name="AppVersion">The application's version.</param>
public sealed record DeviceDto(
    Guid Id,
    [property: JsonConverter(typeof(ChatEnumConverter<DevicePlatformDto>))] DevicePlatformDto Platform,
    string Name,
    string AppVersion)
{
    /// <summary>Never the name.</summary>
    public override string ToString() => $"DeviceDto {{ Id = {Id}, Platform = {Platform} }}";
}

/// <summary>The answer of <c>PUT /api/v1/devices/{id}</c>.</summary>
/// <param name="Device">The device as registered.</param>
public sealed record DeviceResponse(DeviceDto Device);

/// <summary>
/// M5 (T15 b): body of <c>PUT /api/v1/push/web</c>: the browser's <c>PushSubscription</c> (its <c>toJSON()</c> keys
/// flattened). Never logged.
/// </summary>
/// <param name="Endpoint">The push service's address for this browser: an https URL on port 443, at most 2048 ASCII characters, its host on the organisation's allow-list.</param>
/// <param name="P256dh">The browser's public key: base64url of 65 bytes (an uncompressed P-256 point).</param>
/// <param name="Auth">The authentication secret: base64url of 16 bytes.</param>
public sealed record WebPushSubscriptionRequest(string Endpoint, string P256dh, string Auth)
{
    /// <summary>Nothing of the subscription.</summary>
    public override string ToString() => "WebPushSubscriptionRequest { }";
}

/// <summary>
/// M5 (T15 d): body of <c>POST /api/v1/push/notification</c>, what the service worker learned from a push (the payload's
/// fields as they came).
/// </summary>
/// <param name="Kind">The payload's kind.</param>
/// <param name="ConversationId">The payload's conversation.</param>
/// <param name="MessageId">The payload's message (a new message, a missed call's card).</param>
/// <param name="CallId">The payload's call (an incoming or a missed call).</param>
public sealed record PushNotificationRequest(
    [property: JsonConverter(typeof(PushKindConverter))] PushKindDto Kind,
    Guid ConversationId,
    Guid? MessageId = null,
    Guid? CallId = null);

/// <summary>
/// M5 (T15 d): what a notification of a push shows, read with the session of the browser that got it; the worker
/// words it in the person's language and applies the person's content preference. Empty fields are omitted.
/// </summary>
/// <param name="ConversationType"><c>dm</c>, <c>group</c> or <c>channel</c>.</param>
/// <param name="ConversationTitle">A group's or channel's title; omitted for a DM, an untitled group and the General channel.</param>
/// <param name="SenderName">The display name of the message's sender, or of the caller.</param>
/// <param name="Text">The message's text, at most 200 UTF-16 units (cut, never inside a pair); omitted for a call, a deleted message and a file without caption.</param>
/// <param name="AttachmentCount">How many files the message carries (a JSON number); omitted when none.</param>
/// <param name="MentionNames">M5 (P38 b, P44): the people the returned text mentions: every id of the message's stored mention list whose canonical token is in the returned text, in the list's order, at most 20, each with the display name the directory resolves; omitted when none, and whenever the text is omitted. The notification draws exactly these person tokens as mentions (K12).</param>
/// <param name="MentionsEveryone">M5 (P44): <c>true</c> when the message's stored mention list calls everyone; omitted otherwise, and whenever the text is omitted. Only then does the notification draw the everyone token as a mention (K12).</param>
public sealed record PushNotificationDto(
    [property: JsonConverter(typeof(ChatEnumConverter<ConversationType>))] ConversationType ConversationType,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ConversationTitle = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SenderName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text = null,
    [property: JsonNumberHandling(JsonNumberHandling.Strict), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int AttachmentCount = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<PushMentionNameDto>? MentionNames = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool MentionsEveryone = false)
{
    /// <summary>Never the title, the name or the text.</summary>
    public override string ToString() => $"PushNotificationDto {{ ConversationType = {ConversationType} }}";
}

/// <summary>M5 (P38 b, P44): a person the notification's text mentions.</summary>
/// <param name="Id">The person's id, as the mention token in the text carries it.</param>
/// <param name="DisplayName">Their display name, as the directory resolves it; omitted when the directory has no row for the id (the notification writes the generic word for a person).</param>
public sealed record PushMentionNameDto(
    Guid Id,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DisplayName = null)
{
    /// <summary>Never the name.</summary>
    public override string ToString() => $"PushMentionNameDto {{ Id = {Id} }}";
}

/// <summary>
/// M5 (T15 b): a device's platform as a client registers it: the stored <c>DevicePlatform</c> with the same numbers and
/// lower-case names, without <c>unknown</c> (a client always knows its platform). A type of its own so that the
/// document's nullable <c>DevicePlatform</c> of the admin reads stays as it is.
/// </summary>
public enum DevicePlatformDto
{
    /// <summary><c>web</c>: a browser.</summary>
    Web = 1,

    /// <summary><c>windows</c>: the desktop application (Windows only in v1).</summary>
    Windows = 2,

    /// <summary><c>mac-os</c>.</summary>
    MacOs = 3,

    /// <summary><c>linux</c>.</summary>
    Linux = 4,

    /// <summary><c>android</c> (M6).</summary>
    Android = 5,

    /// <summary><c>ios</c> (M6).</summary>
    Ios = 6,
}

/// <summary>M5 (T15 a): the kind a push payload names.</summary>
public enum PushKindDto
{
    /// <summary><c>message</c>: a new message.</summary>
    [JsonStringEnumMemberName("message")]
    Message = 0,

    /// <summary><c>missed_call</c>: a call card that is a missed call for the person.</summary>
    [JsonStringEnumMemberName("missed_call")]
    MissedCall = 1,

    /// <summary><c>incoming_call</c>: a call rings the person.</summary>
    [JsonStringEnumMemberName("incoming_call")]
    IncomingCall = 2,
}

/// <summary>The names of <see cref="PushKindDto"/>; integers are refused.</summary>
public sealed class PushKindConverter() : JsonStringEnumConverter<PushKindDto>(namingPolicy: null, allowIntegerValues: false);
