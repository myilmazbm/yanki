import type { AppServices } from '../../platform/services.tsx';

/** An enabled OIDC sign-in source (`GET /api/v1/auth/oidc/sources`, `docs/identity-oidc.md`). */
export interface OidcSource {
  readonly id: string;
  readonly name: string;
}

const SOURCES_PATH = '/api/v1/auth/oidc/sources';

/**
 * The OIDC buttons of the sign-in page. OIDC switched off on the node (503), an old node (404) or
 * an unreachable one all mean "no buttons": the other methods stay on the page.
 */
export async function listOidcSources(services: AppServices): Promise<OidcSource[]> {
  try {
    const response = await services.fetch(services.origin + SOURCES_PATH, {
      method: 'GET',
      headers: { Accept: 'application/json' },
      credentials: 'omit',
    });
    if (response.status !== 200) return [];
    const body: unknown = JSON.parse(await response.text());
    if (!Array.isArray(body)) return [];
    return body.filter(isSource).map(({ id, name }) => ({ id, name }));
  } catch {
    return [];
  }
}

function isSource(value: unknown): value is OidcSource {
  if (typeof value !== 'object' || value === null) return false;
  const { id, name } = value as Record<string, unknown>;
  return typeof id === 'string' && /^[\da-f-]{36}$/i.test(id) && typeof name === 'string';
}

/**
 * Why an OIDC sign-in failed, from `/signin?error=<code>` (P17 (i)): the server's callback
 * brings the browser back with one code of a small closed set (`docs/identity-oidc.md`, "Tarayıcıda
 * hata kodları") and never the provider's message. Only the code picks a text of the app's own; an
 * unknown or missing code is the general failure (`oidc_failed`), and nothing of the URL is ever
 * shown.
 */
export type OidcReturnError = 'expired' | 'provider' | 'account' | 'unavailable' | 'failed';

const oidcReturnErrors: Readonly<Record<string, OidcReturnError>> = {
  oidc_expired: 'expired',
  oidc_provider: 'provider',
  oidc_account: 'account',
  oidc_unavailable: 'unavailable',
  oidc_failed: 'failed',
};

export function oidcReturnError(code: string): OidcReturnError {
  return Object.hasOwn(oidcReturnErrors, code) ? (oidcReturnErrors[code] ?? 'failed') : 'failed';
}

/**
 * Where the browser goes to start an OIDC sign-in: the server is the relying party and brings the
 * browser back to `returnPath` with the session cookie set.
 */
export function oidcStartHref(source: OidcSource, returnPath: string): string {
  return `/api/v1/auth/oidc/${encodeURIComponent(source.id)}/start?return_path=${encodeURIComponent(returnPath)}`;
}

/** The server's longest accepted OIDC `return_path` (`OidcEndpoints.MaxReturnPathLength`). */
const MAX_RETURN_PATH_LENGTH = 512;

/**
 * A return path that stays on this origin and that the server accepts as the OIDC `return_path`
 * (`OidcEndpoints.IsLocalPath`): 1 to 512 characters, starting with `/` but not `//`, only
 * printable ASCII without space or `\`, and not the sign-in page itself. Anything else becomes
 * `/`, so a long or unusual deep link costs the user the deep link, never the sign-in. This one
 * also guards the app's own navigation after sign-in.
 */
export function safeReturnPath(candidate: unknown): string {
  if (typeof candidate !== 'string') return '/';
  if (candidate.length > MAX_RETURN_PATH_LENGTH) return '/';
  if (!candidate.startsWith('/') || candidate.startsWith('//')) return '/';
  for (let i = 0; i < candidate.length; i++) {
    const code = candidate.charCodeAt(i);
    if (code <= 0x20 || code >= 0x7f || code === 0x5c) return '/';
  }
  if (
    candidate === '/signin' ||
    candidate.startsWith('/signin?') ||
    candidate.startsWith('/signin#')
  ) {
    return '/';
  }
  return candidate;
}
