import { notImplementedAsync } from '../notImplemented.js';
import { API_OWNER } from './client.js';
import type { ApiOptions } from './client.js';
import type { ClientErrorReport } from './types.js';

/**
 * Operations calls of a signed-in client (T11): the client error intake, which also carries the
 * loss audit's completion report (`kind: 'audit_completed'` with `audit`, T12).
 */
export interface OpsApi {
  /**
   * `POST /api/v1/client-errors` (`204`). Needs a session (errors before sign-in are not collected
   * in v1); size and rate limited (`413`, `429`).
   */
  reportClientError(report: ClientErrorReport): Promise<void>;
}

/** Creates an {@link OpsApi}. (Stub: every call rejects until `m3-client-model`.) */
export function createOpsApi(_options: ApiOptions): OpsApi {
  return {
    reportClientError: () => notImplementedAsync('OpsApi.reportClientError', API_OWNER),
  };
}
