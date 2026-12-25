import type { HttpResponseLike } from '../auth/http.js';
import type { ApiOptions } from './client.js';
import { YankiApiError } from './errors.js';
import type { ChatProblemCode } from './errors.js';
import { BodyError, isRecord } from './parse.js';
import { wellFormed } from '../text/wellFormed.js';

/**
 * The one request path of every HTTP module of the core (chat, teams, directory, search, ops,
 * admin). No retry and no state: a call either resolves with the parsed body or rejects with a
 * {@link YankiApiError} whose message carries no identifier and no body data.
 *
 * Error mapping (docs/protocol.md "Hata eşlemesi", "Hata eşlemesi (M3)", P1):
 * - a status the route does not answer with on success → `reason: 'http'` with `status`, the
 *   problem body's `code` when it is one of the protocol's codes, and `retryAfterMs` (body first,
 *   then the `Retry-After` header). Whether it is worth retrying follows the status
 *   (`YankiApiError.transient`: 429 and 5xx) — the protocol's table gives every code exactly one
 *   status, so the code and the status never disagree;
 * - a problem body whose `code` is a string the client does not know → `reason: 'protocol'`
 *   (with `status`): P1 makes an unknown code permanent for that request, whatever the status,
 *   and `transient` is `false` for a protocol error. The server never sends one (P1); a proxy or
 *   a newer node could;
 * - no response (network, TLS, abort) → `reason: 'transport'` (transient);
 * - a success status whose body is not what the contract says → `reason: 'protocol'`.
 */

const PROBLEM_CODES: ReadonlySet<string> = new Set<ChatProblemCode>([
  'unauthenticated',
  'bad_request',
  'forbidden',
  'not_found',
  'conflict',
  'limit_exceeded',
  'rate_limited',
  'unavailable',
  'internal',
]);

/** A query string value; arrays repeat the parameter, `undefined` leaves it out. */
export type QueryValue = string | number | bigint | readonly string[] | undefined;

/**
 * `path?a=1&b=x` with every name and value URI-encoded; no `?` when nothing is set. A value is made
 * well formed first: `encodeURIComponent` throws on half a surrogate pair, which a typed query can hold.
 */
export function withQuery(path: string, params: Readonly<Record<string, QueryValue>>): string {
  const parts: string[] = [];
  for (const [name, value] of Object.entries(params)) {
    if (value === undefined) continue;
    const values = typeof value === 'object' ? value : [String(value)];
    for (const item of values) {
      parts.push(`${encodeURIComponent(name)}=${encodeURIComponent(wellFormed(item))}`);
    }
  }
  return parts.length === 0 ? path : `${path}?${parts.join('&')}`;
}

/** One path segment (an id, an emoji), encoded. */
export function segment(value: string): string {
  return encodeURIComponent(value);
}

/** The path shape without identifiers, for error messages (no ids in error texts). */
export function describePath(path: string): string {
  return path
    .replace(/\?.*$/, '')
    .replace(/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/gi, '{id}');
}

function toOrigin(baseUrl: string): string {
  const match = /^(https?:\/\/[^/?#]+)/i.exec(baseUrl.trim());
  if (match?.[1] === undefined) {
    throw new TypeError('ChatApiOptions.baseUrl must be an absolute http(s) URL.');
  }
  return match[1];
}

function retryAfterMs(response: HttpResponseLike, body: unknown): number | undefined {
  if (isRecord(body) && typeof body.retryAfterMs === 'number' && body.retryAfterMs >= 0) {
    return body.retryAfterMs;
  }
  const header = response.headers.get('Retry-After');
  if (header === null || !/^\d+$/.test(header.trim())) return undefined;
  return Number.parseInt(header.trim(), 10) * 1000;
}

/** What a successful response carries. */
type BodyShape = 'object' | 'array' | 'none';

export interface HttpCaller {
  /** A JSON object body, handed to `parser` (whose {@link BodyError} becomes a protocol error). */
  object<T>(
    method: string,
    path: string,
    ok: readonly number[],
    parser: (body: Record<string, unknown>, status: number) => T,
    payload?: unknown,
  ): Promise<T>;
  /** A JSON array body (the M1 admin routes that answer with a bare list). */
  array<T>(
    method: string,
    path: string,
    ok: readonly number[],
    parser: (body: unknown[], status: number) => T,
    payload?: unknown,
  ): Promise<T>;
  /** A success whose body, if any, carries nothing (`204`, or `200 {}`). */
  none(method: string, path: string, ok: readonly number[], payload?: unknown): Promise<void>;
}

/** Creates the request path of one module. */
export function createHttpCaller(options: ApiOptions): HttpCaller {
  const origin = toOrigin(options.baseUrl);
  const credentials = options.credentials ?? 'omit';

  async function send(
    method: string,
    path: string,
    ok: readonly number[],
    shape: BodyShape,
    payload: unknown,
  ): Promise<{ status: number; body: unknown }> {
    const headers: Record<string, string> = { Accept: 'application/json' };
    const token = options.getToken === undefined ? '' : await options.getToken();
    if (token !== '') headers.Authorization = `Bearer ${token}`;
    if (payload !== undefined) headers['Content-Type'] = 'application/json';
    let response: HttpResponseLike;
    try {
      response = await options.fetch(origin + path, {
        method,
        headers,
        ...(payload === undefined ? {} : { body: JSON.stringify(payload) }),
        credentials,
      });
    } catch (cause) {
      throw new YankiApiError({
        reason: 'transport',
        message: `${method} ${describePath(path)} failed before a response arrived`,
        cause,
      });
    }
    const success = ok.includes(response.status);
    let parsed: unknown;
    try {
      const text = await response.text();
      parsed = text === '' ? undefined : (JSON.parse(text) as unknown);
    } catch (cause) {
      if (success && shape !== 'none') {
        throw new YankiApiError({
          reason: 'protocol',
          status: response.status,
          message: `${method} ${describePath(path)} returned a body that is not JSON`,
          cause,
        });
      }
    }
    if (!success) {
      const rawCode = isRecord(parsed) && typeof parsed.code === 'string' ? parsed.code : undefined;
      const status = response.status.toString();
      if (rawCode !== undefined && !PROBLEM_CODES.has(rawCode)) {
        throw new YankiApiError({
          reason: 'protocol',
          status: response.status,
          message: `${method} ${describePath(path)} answered ${status} with an unknown code`,
        });
      }
      const code = rawCode as ChatProblemCode | undefined;
      throw new YankiApiError({
        reason: 'http',
        status: response.status,
        code,
        retryAfterMs: retryAfterMs(response, parsed),
        message: `${method} ${describePath(path)} answered ${status}${code === undefined ? '' : ` (${code})`}`,
      });
    }
    if (shape === 'object' && !isRecord(parsed)) {
      throw new YankiApiError({
        reason: 'protocol',
        status: response.status,
        message: `${method} ${describePath(path)} returned a body that is not an object`,
      });
    }
    if (shape === 'array' && !Array.isArray(parsed)) {
      throw new YankiApiError({
        reason: 'protocol',
        status: response.status,
        message: `${method} ${describePath(path)} returned a body that is not an array`,
      });
    }
    return { status: response.status, body: parsed };
  }

  /** Run a parser; a contract violation becomes a `protocol` error without any body data. */
  function parse<T>(method: string, path: string, status: number, parser: () => T): T {
    try {
      return parser();
    } catch (cause) {
      if (!(cause instanceof BodyError)) throw cause;
      throw new YankiApiError({
        reason: 'protocol',
        status,
        message: `${method} ${describePath(path)}: ${cause.message}`,
      });
    }
  }

  return {
    async object(method, path, ok, parser, payload) {
      const { status, body } = await send(method, path, ok, 'object', payload);
      return parse(method, path, status, () => parser(body as Record<string, unknown>, status));
    },
    async array(method, path, ok, parser, payload) {
      const { status, body } = await send(method, path, ok, 'array', payload);
      return parse(method, path, status, () => parser(body as unknown[], status));
    },
    async none(method, path, ok, payload) {
      await send(method, path, ok, 'none', payload);
    },
  };
}
