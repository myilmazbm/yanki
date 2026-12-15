import { YankiApiError } from '@yanki/core';
import type { Page, PageQuery } from '@yanki/core';
import type { AppServices } from '../platform/services.tsx';

/**
 * The admin panel's media and push reads (docs/protocol.md "Medya ve push yönetimi (M5)"). The
 * core's `AdminApi` does not carry them (its signatures are frozen), so the panel calls them here,
 * as it calls the file routes (`files-api.ts`), and fails with the core's `YankiApiError`, so
 * `adminProblem` words it. The shapes mirror the OpenAPI document (`AdminMediaNodeDto`,
 * `AdminLiveCallDto`, `AdminPushStateDto`). Read-only: no route here ends a call.
 */

/**
 * One configured media node. `healthy` is the answering server's last probe, not the cluster's
 * opinion; the counts are from the records (live calls placed on it, their seated people).
 */
export interface MediaNode {
  readonly name: string;
  readonly healthy: boolean;
  readonly rooms: number;
  readonly participants: number;
  /** When the answering server last probed it; absent when never. */
  readonly checkedAt?: string | null;
  /**
   * Why that probe failed, for a node that is not healthy and was probed (`unreachable`,
   * `key_refused`, `key_missing`, `server_error`, `not_livekit`); absent otherwise.
   */
  readonly failure?: string | null;
}

/**
 * One participant row: the person, their state (`CALL_PARTICIPANT_STATE_…`) and role, and on a
 * removed row who removed them (the administrator's answer alone carries it).
 */
export interface LiveCallParticipant {
  readonly userId: string;
  readonly state: string;
  readonly role: string;
  readonly removedBy?: string | null;
}

/** One live call: never its title or secret. */
export interface LiveCall {
  readonly id: string;
  /** `CALL_KIND_DIRECT`, `CALL_KIND_GROUP` or `CALL_KIND_MEETING`. */
  readonly kind: string;
  /** `CALL_STATE_RINGING` or `CALL_STATE_ACTIVE`. */
  readonly state: string;
  readonly startedAt: string;
  readonly participants: readonly LiveCallParticipant[];
  /** Absent for a link meeting. */
  readonly conversationId?: string | null;
  /** The media node it is placed on; absent before placement. */
  readonly node?: string | null;
}

/** Push as this server is configured, and what is registered. */
export interface PushState {
  readonly enabled: boolean;
  readonly direct: boolean;
  readonly devices: number;
  readonly subscriptions: number;
}

export interface MediaApi {
  nodes(): Promise<MediaNode[]>;
  calls(page?: PageQuery): Promise<Page<LiveCall>>;
  push(): Promise<PushState>;
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function list<T>(body: unknown, field: string, valid: (item: Record<string, unknown>) => boolean) {
  const items = isRecord(body) ? body[field] : undefined;
  if (!Array.isArray(items) || !items.every((item) => isRecord(item) && valid(item)))
    throw new YankiApiError({ reason: 'protocol', message: `admin media: ${field} is not a list` });
  return items as T[];
}

export function createMediaApi(services: AppServices): MediaApi {
  async function get(path: string): Promise<unknown> {
    const headers: Record<string, string> = { Accept: 'application/json' };
    const token = await services.auth.getToken();
    if (token !== '') headers.Authorization = `Bearer ${token}`;
    let response;
    try {
      response = await services.fetch(services.origin + path, {
        method: 'GET',
        headers,
        credentials: 'include',
      });
    } catch (cause) {
      throw new YankiApiError({ reason: 'transport', message: 'admin media: no response', cause });
    }
    const text = await response.text();
    if (response.status !== 200)
      throw new YankiApiError({
        reason: 'http',
        status: response.status,
        message: `admin media answered ${String(response.status)}`,
      });
    try {
      return JSON.parse(text) as unknown;
    } catch {
      throw new YankiApiError({ reason: 'protocol', message: 'admin media: not JSON' });
    }
  }

  return {
    nodes: async () =>
      list<MediaNode>(
        await get('/api/v1/admin/media/nodes'),
        'nodes',
        (node) => typeof node.name === 'string' && typeof node.healthy === 'boolean',
      ),
    calls: async (page = {}) => {
      const query = new URLSearchParams();
      if (page.limit !== undefined) query.set('limit', String(page.limit));
      if (page.cursor !== undefined) query.set('cursor', page.cursor);
      const body = await get(`/api/v1/admin/media/calls?${query.toString()}`);
      const items = list<LiveCall>(
        body,
        'calls',
        (call) => typeof call.id === 'string' && Array.isArray(call.participants),
      );
      const next = isRecord(body) ? body.nextCursor : undefined;
      return typeof next === 'string' ? { items, nextCursor: next } : { items };
    },
    push: async () => {
      const body = await get('/api/v1/admin/push');
      if (!isRecord(body) || typeof body.enabled !== 'boolean' || typeof body.direct !== 'boolean')
        throw new YankiApiError({
          reason: 'protocol',
          message: 'admin media: push is not a state',
        });
      return body as unknown as PushState;
    },
  };
}
