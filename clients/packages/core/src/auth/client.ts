import type { KvStore } from '../storage/Storage.js';
import { YankiAuthError } from './errors.js';
import type { YankiAuthErrorReason } from './errors.js';
import type { HttpFetch, HttpResponseLike } from './http.js';
import type {
  CurrentSessionResponse,
  LdapSignInRequest,
  SessionCheck,
  SessionDelivery,
  SignedInSession,
  SignInResponse,
} from './types.js';

/** Request header that asks the server for the token in the body (`docs/identity.md`). */
export const SESSION_DELIVERY_HEADER = 'X-Yanki-Session-Delivery';

/** `KvStore` key of the stored session. */
export const DEFAULT_SESSION_KEY = 'auth.session';

const PATHS = {
  ldap: '/api/v1/auth/ldap',
  negotiate: '/api/v1/auth/negotiate',
  session: '/api/v1/auth/session',
  signOut: '/api/v1/auth/signout',
} as const;

/** Options for {@link createAuthClient}. */
export interface AuthClientOptions {
  /** Origin of the node or the load balancer, e.g. `https://yanki.corp`. A path is ignored. */
  baseUrl: string;
  /** HTTP seam; pass the host's global `fetch`. */
  fetch: HttpFetch;
  /** Where the session (and, for `bearer`, the token) survives restarts: `Storage.kv`. */
  store: KvStore;
  /** Default `bearer`. The web app uses `cookie`. */
  delivery?: SessionDelivery;
  /** `KvStore` key. Default {@link DEFAULT_SESSION_KEY}. */
  storageKey?: string;
  /**
   * Lets {@link AuthClient.signInWithPassword} send the password to an `http://` origin, in clear
   * text. Only for a lab node that runs the documented plain-HTTP exception; default `false`, and
   * then a password sign-in to a non-https origin fails before any request is made.
   */
  allowInsecurePasswordOverHttp?: boolean;
}

/**
 * Sign-in, session and sign-out calls of the HTTP API, for every app (web, desktop, mobile,
 * scripted). No UI and no platform API: HTTP arrives through {@link HttpFetch}, persistence
 * through {@link KvStore}.
 */
export interface AuthClient {
  /**
   * LDAP form: user principal name (`user@suffix`) and password. The password is sent once in
   * the request body and kept nowhere.
   *
   * @throws {YankiAuthError} `rejected` for every credential failure (same answer for unknown
   *   user, wrong password, disabled or locked account), `rate-limited`, `unavailable`, …
   */
  signInWithPassword(userName: string, password: string): Promise<SignedInSession>;
  /**
   * Windows integrated sign-in (Kerberos). Works where the host's HTTP stack answers the
   * Negotiate challenge itself: a browser or webview in the intranet zone, not Node's `fetch`.
   */
  signInWithWindows(): Promise<SignedInSession>;
  /**
   * The server's view of the current session, or `null` when there is none (the stored session
   * is then forgotten). The same request as {@link AuthClient.checkSession}, without the reason.
   */
  getSession(): Promise<CurrentSessionResponse | null>;
  /**
   * The server's view of the current session with the reason of a `401` (P18 b): `revoked` when
   * the server knows the presented session was ended deliberately. A `401` forgets the stored
   * session. Other statuses reject with a {@link YankiAuthError}.
   */
  checkSession(): Promise<SessionCheck>;
  /**
   * The answer of the latest completed {@link AuthClient.getSession} or
   * {@link AuthClient.checkSession} call, `undefined` before the first: a caller that did not ask
   * (the web data layer, after the app asked at load) reads the reason here.
   */
  lastSessionCheck(): SessionCheck | undefined;
  /**
   * Ends the session on the server (all its WebSocket connections close within a second) and
   * forgets it locally. A session the server no longer knows is forgotten too.
   */
  signOut(): Promise<void>;
  /** For `WsClientOptions.getToken`: the Bearer token, or `''` (cookie delivery, signed out). */
  getToken(): Promise<string>;
  /** The stored session, without asking the server. */
  current(): Promise<SignedInSession | null>;
}

interface StoredSession extends SignedInSession {
  token?: string;
}

/** Creates an {@link AuthClient}. */
export function createAuthClient(options: AuthClientOptions): AuthClient {
  const origin = toOrigin(options.baseUrl);
  const delivery: SessionDelivery = options.delivery ?? 'bearer';
  const key = options.storageKey ?? DEFAULT_SESSION_KEY;
  const { store } = options;
  const credentials = delivery === 'cookie' ? 'include' : 'omit';

  let cached: StoredSession | null | undefined;
  let lastCheck: SessionCheck | undefined;

  async function load(): Promise<StoredSession | null> {
    if (cached !== undefined) return cached;
    const text = await store.get(key);
    cached = text === undefined ? null : parseStored(text);
    return cached;
  }

  async function save(session: StoredSession): Promise<void> {
    await store.set(key, JSON.stringify(session));
    cached = session;
  }

  async function forget(): Promise<void> {
    await store.delete(key);
    cached = null;
  }

  async function send(
    path: string,
    method: string,
    headers: Record<string, string>,
    body: string | undefined,
    credentialsMode: 'include' | 'omit',
  ): Promise<HttpResponseLike> {
    try {
      return await options.fetch(origin + path, {
        method,
        headers: { Accept: 'application/json', ...headers },
        ...(body === undefined ? {} : { body }),
        credentials: credentialsMode,
      });
    } catch (cause) {
      throw new YankiAuthError({
        reason: 'transport',
        message: `${method} ${path} failed before a response arrived`,
        cause,
      });
    }
  }

  async function completeSignIn(
    response: HttpResponseLike,
    path: string,
  ): Promise<SignedInSession> {
    if (response.status !== 200) throw await errorFrom(response, path);
    const body = await readJson(response, path);
    const parsed = parseSignIn(body, delivery);
    if (parsed === undefined) {
      throw new YankiAuthError({
        reason: 'protocol',
        status: response.status,
        message: `${path} returned a body that is not a SignInResponse`,
      });
    }
    await save(parsed);
    return publicView(parsed);
  }

  function deliveryHeaders(): Record<string, string> {
    return delivery === 'bearer' ? { [SESSION_DELIVERY_HEADER]: 'bearer' } : {};
  }

  async function authHeaders(): Promise<Record<string, string>> {
    const token = (await load())?.token;
    return token === undefined ? {} : { Authorization: `Bearer ${token}` };
  }

  async function checkSession(): Promise<SessionCheck> {
    const response = await send(PATHS.session, 'GET', await authHeaders(), undefined, credentials);
    if (response.status === 401) {
      const reason = await endReason(response);
      await forget();
      lastCheck = reason === undefined ? { status: 'none' } : { status: 'none', reason };
      return lastCheck;
    }
    if (response.status !== 200) throw await errorFrom(response, PATHS.session);
    const body = await readJson(response, PATHS.session);
    if (!isCurrentSession(body)) {
      throw new YankiAuthError({
        reason: 'protocol',
        status: response.status,
        message: `${PATHS.session} returned a body that is not a CurrentSessionResponse`,
      });
    }
    lastCheck = { status: 'active', session: body };
    return lastCheck;
  }

  return {
    async signInWithPassword(userName, password) {
      // The server's 403 https_required would arrive only after the password crossed the network.
      if (!/^https:/i.test(origin) && options.allowInsecurePasswordOverHttp !== true) {
        throw new YankiAuthError({
          reason: 'bad-request',
          message: 'password sign-in needs https',
        });
      }
      const request: LdapSignInRequest = { userName, password };
      const response = await send(
        PATHS.ldap,
        'POST',
        { 'Content-Type': 'application/json', ...deliveryHeaders() },
        JSON.stringify(request),
        credentials,
      );
      return completeSignIn(response, PATHS.ldap);
    },

    async signInWithWindows() {
      // The Negotiate challenge is answered by the host's HTTP stack; it needs `include` in a browser.
      const response = await send(PATHS.negotiate, 'POST', deliveryHeaders(), undefined, 'include');
      return completeSignIn(response, PATHS.negotiate);
    },

    async getSession() {
      const check = await checkSession();
      return check.status === 'active' ? check.session : null;
    },

    checkSession,

    lastSessionCheck: () => lastCheck,

    async signOut() {
      const response = await send(
        PATHS.signOut,
        'POST',
        await authHeaders(),
        undefined,
        credentials,
      );
      // 401: the server no longer knows the session (revoked, expired); there is nothing to end.
      if (response.status !== 204 && response.status !== 401) {
        throw await errorFrom(response, PATHS.signOut);
      }
      await forget();
    },

    async getToken() {
      return (await load())?.token ?? '';
    },

    async current() {
      const stored = await load();
      return stored === null ? null : publicView(stored);
    },
  };
}

function toOrigin(baseUrl: string): string {
  const match = /^(https?:\/\/[^/?#]+)/i.exec(baseUrl.trim());
  if (match?.[1] === undefined) {
    throw new TypeError('AuthClientOptions.baseUrl must be an absolute http(s) URL.');
  }
  return match[1];
}

function publicView(session: StoredSession): SignedInSession {
  return {
    sessionId: session.sessionId,
    userId: session.userId,
    expiresAt: session.expiresAt,
    absoluteExpiresAt: session.absoluteExpiresAt,
    delivery: session.delivery,
  };
}

function parseSignIn(body: unknown, delivery: SessionDelivery): StoredSession | undefined {
  if (!isRecord(body)) return undefined;
  const response = body as Partial<SignInResponse>;
  const { sessionId, userId, expiresAt, absoluteExpiresAt, token } = response;
  if (
    typeof sessionId !== 'string' ||
    typeof userId !== 'string' ||
    typeof expiresAt !== 'string' ||
    typeof absoluteExpiresAt !== 'string'
  ) {
    return undefined;
  }
  const session: StoredSession = { sessionId, userId, expiresAt, absoluteExpiresAt, delivery };
  if (delivery === 'bearer') {
    if (typeof token !== 'string' || token.length === 0) return undefined;
    session.token = token;
  }
  return session;
}

function parseStored(text: string): StoredSession | null {
  let value: unknown;
  try {
    value = JSON.parse(text);
  } catch {
    return null;
  }
  if (!isRecord(value)) return null;
  const delivery = value.delivery;
  if (delivery !== 'bearer' && delivery !== 'cookie') return null;
  return parseSignIn(value, delivery) ?? null;
}

/**
 * The closed-set reason of a session `401` (`{"reason":"revoked"}`, P18 b). An absent or
 * unreadable body, or a reason outside the set, is no reason.
 */
async function endReason(response: HttpResponseLike): Promise<'revoked' | undefined> {
  try {
    const body: unknown = JSON.parse(await response.text());
    return isRecord(body) && body.reason === 'revoked' ? 'revoked' : undefined;
  } catch {
    return undefined;
  }
}

function isCurrentSession(body: unknown): body is CurrentSessionResponse {
  return (
    isRecord(body) &&
    typeof body.sessionId === 'string' &&
    typeof body.userId === 'string' &&
    typeof body.homeDomain === 'string' &&
    typeof body.displayName === 'string' &&
    typeof body.isOrgAdmin === 'boolean'
  );
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

async function readJson(response: HttpResponseLike, path: string): Promise<unknown> {
  try {
    return JSON.parse(await response.text()) as unknown;
  } catch (cause) {
    throw new YankiAuthError({
      reason: 'protocol',
      status: response.status,
      message: `${path} returned a body that is not JSON`,
      cause,
    });
  }
}

async function errorFrom(response: HttpResponseLike, path: string): Promise<YankiAuthError> {
  const { status } = response;
  let code: string | undefined;
  try {
    const body: unknown = JSON.parse(await response.text());
    if (isRecord(body) && typeof body.code === 'string') code = body.code;
  } catch {
    // A problem body is optional (401 from the session scheme has none).
  }
  return new YankiAuthError({
    reason: reasonFor(status),
    status,
    code,
    retryAfterMs: retryAfterMs(response.headers.get('Retry-After')),
    message: `${path} answered ${status.toString()}${code === undefined ? '' : ` (${code})`}`,
  });
}

function reasonFor(status: number): YankiAuthErrorReason {
  if (status === 401 || status === 403) return 'rejected';
  if (status === 429) return 'rate-limited';
  if (status >= 500) return 'unavailable';
  if (status >= 400) return 'bad-request';
  return 'protocol';
}

function retryAfterMs(header: string | null): number | undefined {
  if (header === null || !/^\d+$/.test(header.trim())) return undefined;
  return Number.parseInt(header.trim(), 10) * 1000;
}
