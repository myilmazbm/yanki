import type { ApiOptions } from './client.js';
import type { components } from './gen/openapi.js';
import { createHttpCaller, withQuery } from './http.js';
import { parseUser, requireArray } from './parse.js';
import type { DirectoryUser } from './types.js';

/**
 * The user directory (docs/protocol.md "Kullanıcı dizini (T7, K11 b)"): every signed-in user may
 * resolve and search the users of every identity source. Both calls share one per-user budget
 * (`429` with `retryAfterMs`). No cache here: the app keeps what it resolved (T7). An M3 route
 * like the others: `ChatClient.directoryApi` is behind the core's one gate and refuses below
 * feature level 3 (docs/m3-plan.md P19 g).
 */
export interface DirectoryApi {
  /**
   * `POST /api/v1/users/resolve` with 1–200 ids (duplicates count once): one entry per existing
   * id, in no defined order; an unknown id is simply missing.
   */
  resolve(userIds: readonly string[]): Promise<DirectoryUser[]>;
  /**
   * `GET /api/v1/users/search`: active users whose folded display name or UPN starts with the
   * folded `query` (1–100 code points after trimming), ordered by folded display name.
   * `limit` 1–50 (the server's default 20 when absent).
   */
  search(query: string, limit?: number): Promise<DirectoryUser[]>;
}

/** Creates a {@link DirectoryApi}. */
export function createDirectoryApi(options: ApiOptions): DirectoryApi {
  const http = createHttpCaller(options);
  return {
    resolve: (userIds) => {
      const wire: components['schemas']['ResolveUsersRequest'] = { userIds: [...userIds] };
      return http.object(
        'POST',
        '/api/v1/users/resolve',
        [200],
        (body) => requireArray(body, 'users').map(parseUser),
        wire,
      );
    },
    search: (query, limit) =>
      http.object('GET', withQuery('/api/v1/users/search', { q: query, limit }), [200], (body) =>
        requireArray(body, 'users').map(parseUser),
      ),
  };
}
