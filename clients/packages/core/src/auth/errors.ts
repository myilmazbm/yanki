/**
 * Why a {@link YankiAuthError} was raised. Apps switch on this (and on `code` for the message
 * they show; the server's `code` values are i18n keys), never on message text.
 *
 * - `rejected` — the server refused the credential or the session (`401`, `403`). For the LDAP
 *   form every credential failure is the same `sign_in_failed`, by design.
 * - `rate-limited` — `429`; `retryAfterMs` says when to try again.
 * - `unavailable` — `503` or another 5xx: the node or its directory cannot answer now.
 * - `bad-request` — `400`/`415`/other 4xx: the client sent something the server cannot read.
 * - `transport` — the request never produced a response (DNS, TLS, refused, offline).
 * - `protocol` — the response is not what the contract says (unexpected status or body).
 */
export type YankiAuthErrorReason =
  'rejected' | 'rate-limited' | 'unavailable' | 'bad-request' | 'transport' | 'protocol';

/** Constructor payload for {@link YankiAuthError}. */
export interface YankiAuthErrorInit {
  reason: YankiAuthErrorReason;
  message?: string | undefined;
  /** HTTP status, when there was a response. */
  status?: number | undefined;
  /** The problem body's `code` (`sign_in_failed`, `too_many_attempts`, `https_required`, …). */
  code?: string | undefined;
  /** From `Retry-After`, in milliseconds. */
  retryAfterMs?: number | undefined;
  cause?: unknown;
}

/** The single error type the auth client rejects with. It never carries a password or a token. */
export class YankiAuthError extends Error {
  override readonly name = 'YankiAuthError';
  readonly reason: YankiAuthErrorReason;
  readonly status: number | undefined;
  readonly code: string | undefined;
  readonly retryAfterMs: number | undefined;

  constructor(init: YankiAuthErrorInit) {
    super(
      init.message ?? init.reason,
      init.cause === undefined ? undefined : { cause: init.cause },
    );
    this.reason = init.reason;
    this.status = init.status;
    this.code = init.code;
    this.retryAfterMs = init.retryAfterMs;
  }
}

/** Type guard for {@link YankiAuthError}. */
export function isYankiAuthError(value: unknown): value is YankiAuthError {
  return value instanceof YankiAuthError;
}
