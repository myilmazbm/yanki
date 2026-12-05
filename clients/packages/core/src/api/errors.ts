/**
 * `code` of an HTTP chat problem (docs/protocol.md "Hata eşlemesi"), the value the client
 * branches on.
 */
export type ChatProblemCode =
  | 'unauthenticated'
  | 'bad_request'
  | 'forbidden'
  | 'not_found'
  | 'conflict'
  | 'limit_exceeded'
  | 'rate_limited'
  | 'unavailable'
  | 'internal'
  // M4: only on the upload and download routes ("Dosya hata kodları (M4)").
  | 'parts_missing'
  | 'file_unavailable'
  | 'upload_expired'
  | 'file_type_blocked'
  | 'part_digest_mismatch';

/**
 * Why a {@link YankiApiError} was raised.
 *
 * - `http` — the server answered with an error status; `status` and usually `code` are set.
 * - `transport` — no response arrived (network, TLS, aborted).
 * - `protocol` — a response arrived but its body is not what the contract says.
 */
export type YankiApiErrorReason = 'http' | 'transport' | 'protocol';

export interface YankiApiErrorInit {
  reason: YankiApiErrorReason;
  message: string;
  status?: number | undefined;
  code?: ChatProblemCode | undefined;
  retryAfterMs?: number | undefined;
  cause?: unknown;
}

/** The error every chat HTTP call rejects with. Messages carry no user data and no identifier. */
export class YankiApiError extends Error {
  override readonly name = 'YankiApiError';
  readonly reason: YankiApiErrorReason;
  readonly status: number | undefined;
  readonly code: ChatProblemCode | undefined;
  readonly retryAfterMs: number | undefined;

  constructor(init: YankiApiErrorInit) {
    super(init.message, init.cause === undefined ? undefined : { cause: init.cause });
    this.reason = init.reason;
    this.status = init.status;
    this.code = init.code;
    this.retryAfterMs = init.retryAfterMs;
  }

  /** Worth retrying as is: no response, 429, or a 5xx. */
  get transient(): boolean {
    if (this.reason === 'transport') return true;
    if (this.reason !== 'http' || this.status === undefined) return false;
    return this.status === 429 || this.status >= 500;
  }
}

/** Type guard for {@link YankiApiError}. */
export function isYankiApiError(value: unknown): value is YankiApiError {
  return value instanceof YankiApiError;
}
