import type { ApiOptions } from './client.js';
import type { components } from './gen/openapi.js';
import { createHttpCaller } from './http.js';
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

/** Creates an {@link OpsApi}. */
export function createOpsApi(options: ApiOptions): OpsApi {
  const http = createHttpCaller(options);
  return {
    reportClientError: (report) => {
      const wire: components['schemas']['ClientErrorRequest'] = {
        kind: report.kind,
        message: report.message,
        occurredAt: new Date(report.occurredAt).toISOString(),
        ...(report.platform === undefined ? {} : { platform: report.platform }),
        ...(report.appVersion === undefined ? {} : { appVersion: report.appVersion }),
        ...(report.stack === undefined ? {} : { stack: report.stack }),
        ...(report.context === undefined ? {} : { context: report.context }),
        ...(report.audit === undefined ? {} : { audit: { ...report.audit } }),
      };
      return http.none('POST', '/api/v1/client-errors', [204], wire);
    },
  };
}
