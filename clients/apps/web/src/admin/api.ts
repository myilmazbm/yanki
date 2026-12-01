import { createAdminApi, isYankiApiError } from '@yanki/core';
import type { AdminApi } from '@yanki/core';
import { createContext, use } from 'react';
import type { AppServices } from '../platform/services.tsx';
import type { AdminTranslate } from './messages.ts';

/**
 * The admin API on the app's origin with the cookie session (docs/admin-api.md). Outside the
 * feature-level gate (P20 (g)): a route the node does not have answers 404 or 501 and the screen
 * says so.
 */
export function createPanelApi(services: AppServices): AdminApi {
  return createAdminApi({
    baseUrl: services.origin,
    fetch: services.fetch,
    getToken: () => services.auth.getToken(),
    credentials: 'include',
  });
}

export const AdminApiContext = createContext<AdminApi | null>(null);

export function useAdminApi(): AdminApi {
  const api = use(AdminApiContext);
  if (api === null) throw new Error('useAdminApi outside the admin panel');
  return api;
}

/**
 * A refusal or failure of an admin call in the panel's words (docs/admin-api.md "Yetki ve yanıt
 * sırası"): 401/403 the role, 400 the input, 404 a target that does not exist (or, for a whole
 * screen, a route this node lacks), 501 a route not built on this node, 503 a passing back-end
 * failure.
 */
export function adminProblem(t: AdminTranslate, error: unknown, write = false): string {
  if (!isYankiApiError(error) || error.reason !== 'http') return t('problemNetwork');
  const status = error.status ?? 0;
  if (status === 401 || status === 403) return write ? t('problemRefused') : t('problemRole');
  if (status === 400) return t('problemInput');
  if (status === 404) return write ? t('problemTarget') : t('problemMissing');
  if (status === 501) return t('problemMissing');
  if (status === 503) return t('problemBusy');
  if (status === 429) return t('problemRate');
  return t('problemFailed');
}
