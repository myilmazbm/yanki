using Yanki.Core.Domain;

namespace Yanki.Core.Push;

/// <summary>
/// M5 (T15 b): the device write path. The client makes a device id once (a UUID kept in its profile) and registers it
/// with every new session; registering writes the <c>devices</c> row and sets the session's device.
/// </summary>
/// <remarks>
/// <para><b>Implemented by</b> m5-schema (<c>Yanki.Data.Push.SqlDeviceRegistry</c>). <b>Called by</b> m5-push-core's
/// registration endpoint, with the caller's own session and user (never ids from the body).</para>
/// <para><b>Promises.</b> Idempotent: the same registration again changes only the name, platform, version and
/// <c>last_seen_at</c>. A device id that arrives under another person's session moves to that person (a shared
/// computer; the vocabulary's rule): in the same transaction the earlier person's sessions are detached from it
/// (<c>sessions.device_id</c> set to NULL; the sessions stay valid, they just no longer name this device), their web
/// push subscriptions are deleted, and the device's mobile push token is cleared; nothing of the earlier person's
/// remains attached to the device. Lock order: <c>devices</c>, then <c>sessions</c>, then <c>web_push_subscriptions</c>.
/// The session's cached principal (<c>SessionPrincipal.DeviceId</c>) keeps its old value until the session cache drops
/// it; code that needs a session's device reads it from SQL (the push rule's read does).</para>
/// <para><b>What it may log.</b> The result kind. Never the device's name, its id together with a user id, or a session id
/// together with a user id.</para>
/// </remarks>
public interface IDeviceRegistry
{
    /// <summary>Writes the device and sets it as the session's device.</summary>
    /// <returns>What happened; <see cref="DeviceRegistrationResult.SessionGone"/> when the session is not this user's live session (nothing written).</returns>
    Task<DeviceRegistrationResult> RegisterAsync(DeviceRegistration registration, CancellationToken cancellationToken);
}

/// <summary>One registration.</summary>
/// <param name="DeviceId">The client's device id (a UUID it made once).</param>
/// <param name="UserId">The registering session's user.</param>
/// <param name="SessionId">The registering session.</param>
/// <param name="Platform">From the existing set.</param>
/// <param name="Name">Shown in "your devices"; at most <see cref="PushContract.MaxDeviceNameLength"/> UTF-16 units.</param>
/// <param name="AppVersion">The application's version; at most <see cref="PushContract.MaxAppVersionLength"/> characters.</param>
/// <param name="Now">The node's clock (<c>TimeProvider</c>), UTC.</param>
public sealed record DeviceRegistration(
    Guid DeviceId,
    Guid UserId,
    Guid SessionId,
    DevicePlatform Platform,
    string Name,
    string AppVersion,
    DateTime Now)
{
    /// <summary>No name (personal data) and no user–device pair.</summary>
    public override string ToString() => $"DeviceRegistration {{ Platform = {Platform} }}";
}

/// <summary>What a registration did.</summary>
public enum DeviceRegistrationResult
{
    /// <summary>A new device row.</summary>
    Created = 0,

    /// <summary>The same person's device, refreshed.</summary>
    Updated = 1,

    /// <summary>The device belonged to another person; it moved, and the earlier person's sessions and subscriptions were detached from it.</summary>
    MovedFromAnotherPerson = 2,

    /// <summary>The session is revoked, expired or not this user's: nothing was written.</summary>
    SessionGone = 3,
}
