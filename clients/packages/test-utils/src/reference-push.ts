/**
 * M5 (docs/protocol.md "Cihazlar ve web push (T15)"): the reference node's devices and web push
 * subscriptions. It keeps rows and answers the routes in the protocol's order; it sends nothing (no
 * push service exists in a flow). The notification's content is built by the reference server
 * (`ReferenceServer.pushNotification`), which owns the conversations it reads.
 */

/** The flows' push service host, the allow-list's one entry (the server runner's `FlowCalls.PushHost`). */
export const REFERENCE_PUSH_HOST = 'push.example.net';

/** `platform` values a device may register with ("Cihazlar ve web push (T15)"; `unknown` is refused). */
const PLATFORMS = new Set(['web', 'windows', 'mac-os', 'linux', 'android', 'ios']);

/** Bounds of `PushContract`: device name, app version, subscription address. */
const MAX_DEVICE_NAME = 100;
const MAX_APP_VERSION = 32;
const MAX_ENDPOINT = 2048;

/** What a device route or a subscription route answers: a status and a body, or a refusal. */
export type PushAnswer =
  | { status: number; json: unknown }
  | {
      refused:
        | 'bad_request'
        | 'limit_exceeded'
        | 'push_disabled'
        | 'device_required'
        | 'push_endpoint_refused';
    };

interface Device {
  userId: string;
  platform: string;
  name: string;
  appVersion: string;
}

interface Subscription {
  token: string;
  deviceId: string;
}

/** The session's side the push routes need: who it is and the device it registered. */
export interface PushSession {
  token: string;
  userId: string;
}

export class ReferencePush {
  private readonly devices = new Map<string, Device>();
  /** session token → the device it registered (the session's device). */
  private readonly sessionDevice = new Map<string, string>();
  /** subscription address → its row (one row per address). */
  private readonly subscriptions = new Map<string, Subscription>();

  /**
   * `PUT /api/v1/devices/{id}`: 400 (id, body, platform), 422 (lengths), then the management
   * bucket (`takeToken`), then the write. A device of another person moves to the caller and
   * takes nothing of the previous person along (its subscriptions are removed).
   */
  registerDevice(
    session: PushSession,
    id: string | null,
    body: unknown,
    takeToken: () => void,
  ): PushAnswer {
    if (id === null || !isObject(body)) return { refused: 'bad_request' };
    const { platform, name, appVersion } = body;
    if (typeof platform !== 'string' || !PLATFORMS.has(platform)) return { refused: 'bad_request' };
    if (typeof name !== 'string' || typeof appVersion !== 'string')
      return { refused: 'bad_request' };
    if (name.length === 0 || name.length > MAX_DEVICE_NAME) return { refused: 'limit_exceeded' };
    if (appVersion.length === 0 || appVersion.length > MAX_APP_VERSION)
      return { refused: 'limit_exceeded' };
    takeToken();
    const existing = this.devices.get(id);
    if (existing !== undefined && existing.userId !== session.userId) {
      for (const [address, row] of [...this.subscriptions])
        if (row.deviceId === id) this.subscriptions.delete(address);
      for (const [token, device] of [...this.sessionDevice])
        if (device === id) this.sessionDevice.delete(token);
    }
    this.devices.set(id, { userId: session.userId, platform, name, appVersion });
    this.sessionDevice.set(session.token, id);
    return {
      status: existing?.userId === session.userId ? 200 : 201,
      json: { device: { id, platform, name, appVersion } },
    };
  }

  /**
   * `PUT /api/v1/push/web`: 409 `push_disabled`, 400 (body), 409 `device_required`, 422
   * `push_endpoint_refused`, the management bucket, the write (201 a new address, 200 a known one).
   */
  putSubscription(
    session: PushSession,
    enabled: boolean,
    body: unknown,
    takeToken: () => void,
  ): PushAnswer {
    if (!enabled) return { refused: 'push_disabled' };
    if (!isObject(body)) return { refused: 'bad_request' };
    const { endpoint, p256dh, auth } = body;
    if (typeof endpoint !== 'string') return { refused: 'bad_request' };
    const url = pushEndpoint(endpoint);
    if (url === null) return { refused: 'bad_request' };
    const key = decodeBase64Url(p256dh, 65);
    if (key?.[0] !== 4 || decodeBase64Url(auth, 16) === null) return { refused: 'bad_request' };
    const deviceId = this.sessionDevice.get(session.token);
    if (deviceId === undefined || this.devices.get(deviceId)?.userId !== session.userId)
      return { refused: 'device_required' };
    if (!hostMatches(url.hostname, REFERENCE_PUSH_HOST))
      return { refused: 'push_endpoint_refused' };
    takeToken();
    const known = this.subscriptions.has(endpoint);
    this.subscriptions.set(endpoint, { token: session.token, deviceId });
    return { status: known ? 200 : 201, json: {} };
  }

  /** `DELETE /api/v1/push/web` and the session's end (sign-out, revocation): its subscriptions go. */
  removeForSession(token: string): void {
    for (const [address, row] of [...this.subscriptions])
      if (row.token === token) this.subscriptions.delete(address);
  }

  /** Test oracle: the subscription addresses kept now. */
  addresses(): string[] {
    return [...this.subscriptions.keys()];
  }
}

function isObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

/** `PushContract.IsEndpoint`: printable ASCII, at most 2,048, https on 443, a DNS host, no user or fragment. */
function pushEndpoint(text: string): URL | null {
  if (text.length === 0 || text.length > MAX_ENDPOINT) return null;
  for (const c of text) if (c < '!' || c > '~') return null;
  let url: URL;
  try {
    url = new URL(text);
  } catch {
    return null;
  }
  if (url.protocol !== 'https:' || (url.port !== '' && url.port !== '443')) return null;
  if (url.username !== '' || url.password !== '' || text.includes('#')) return null;
  if (url.hostname === '' || /^[\d.]+$/.test(url.hostname) || url.hostname.startsWith('['))
    return null;
  return url;
}

/** `PushContract.HostMatches`: equal to the suffix, or ending with "." + suffix (whole labels). */
function hostMatches(host: string, suffix: string): boolean {
  const h = host.toLowerCase();
  return h === suffix || h.endsWith(`.${suffix}`);
}

/** Base64url (padding optional) that decodes to exactly `length` bytes, or null. */
function decodeBase64Url(value: unknown, length: number): Uint8Array | null {
  if (typeof value !== 'string' || value.length === 0) return null;
  const unpadded = value.replace(/=+$/, '');
  if (!/^[A-Za-z0-9_-]*$/.test(unpadded)) return null;
  const bytes = Buffer.from(unpadded, 'base64url');
  return bytes.length === length ? bytes : null;
}
