import type { HttpFetch, HttpResponseLike } from '../auth/http.js';
import { notImplementedAsync } from '../notImplemented.js';
import type { ConversationRole, ConversationType } from '../storage/Storage.js';
import { YankiApiError } from './errors.js';
import type { ChatProblemCode } from './errors.js';
import type { components } from './gen/openapi.js';
import { messageFromJson } from './message.js';
import type {
  AddMembersResult,
  AuditDigest,
  ChangesPage,
  ChatMessageRecord,
  ConversationMember,
  CreatedConversation,
  CreateGroupRequest,
  HistoryQuery,
  MembersResult,
  MessagePage,
  PageQuery,
  ReactionUsersPage,
  SyncConversation,
  SyncResult,
  ThreadPage,
  ThreadQuery,
} from './types.js';

/** The package that fills the M3 members of the HTTP modules (docs/m3-plan.md §4). */
export const API_OWNER = 'm3-client-model';

type Schemas = components['schemas'];

/** Options of every HTTP module of the core (chat, teams, directory, search, ops, admin). */
export interface ApiOptions {
  /** Origin of the node or the load balancer, e.g. `https://yanki.corp.example`. A path is ignored. */
  baseUrl: string;
  /** HTTP seam; pass the host's global `fetch`. */
  fetch: HttpFetch;
  /**
   * The Bearer token for every call (`AuthClient.getToken`). An empty token sends no
   * `Authorization` header (cookie sessions).
   */
  getToken?: () => Promise<string>;
  /** `include` for a cookie session in a browser or webview. Default `omit`. */
  credentials?: 'include' | 'omit';
}

/** Options for {@link createChatApi}. */
export type ChatApiOptions = ApiOptions;

/**
 * The chat calls of the HTTP API (docs/protocol.md "HTTP API (M2)"). No retry and no state: the
 * sync engine decides what to call, when, and what a result means.
 */
export interface ChatApi {
  sync(): Promise<SyncResult>;
  history(conversationId: string, query?: HistoryQuery): Promise<MessagePage>;
  changes(conversationId: string, sinceRev: bigint, limit?: number): Promise<ChangesPage>;
  members(conversationId: string): Promise<MembersResult>;
  createDm(userId: string): Promise<CreatedConversation>;
  createGroup(request: CreateGroupRequest): Promise<CreatedConversation>;
  addMembers(
    conversationId: string,
    userIds: readonly string[],
    includeHistory?: boolean,
  ): Promise<AddMembersResult>;
  removeMember(conversationId: string, userId: string): Promise<{ membersRev: bigint }>;

  // M3 (feature level 3, "Duyuru ve sürüm uyumu (T8)"): `ChatClient.api` gates these three with
  // `gateFeatureLevel` (docs/m3-plan.md P19 g); this module itself does not check the level.
  /** `GET …/threads/{rootId}` ("Thread (T1)"). */
  thread(conversationId: string, rootId: string, query?: ThreadQuery): Promise<ThreadPage>;
  /** `GET …/messages/{messageId}/reactions?emoji=` ("Reaksiyon (T3)", detail endpoint). */
  reactionUsers(
    conversationId: string,
    messageId: string,
    emoji: string,
    page?: PageQuery,
  ): Promise<ReactionUsersPage>;
  /** `GET …/audit?fromSeq&toSeq` ("Kayıp denetimi özeti (T12)"; `toSeq − fromSeq < 1000`). */
  auditDigest(conversationId: string, fromSeq: bigint, toSeq: bigint): Promise<AuditDigest>;
}

const CONVERSATION_TYPES: ReadonlySet<string> = new Set(['dm', 'group', 'channel']);
const ROLES: ReadonlySet<string> = new Set(['member', 'admin', 'owner']);
const PROBLEM_CODES: ReadonlySet<string> = new Set([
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

class BodyError extends Error {}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function field(body: Record<string, unknown>, name: string): unknown {
  return body[name];
}

function requireString(body: Record<string, unknown>, name: string): string {
  const value = field(body, name);
  if (typeof value !== 'string' || value === '') throw new BodyError(`${name} is not a string`);
  return value;
}

function optionalString(body: Record<string, unknown>, name: string): string | undefined {
  const value = field(body, name);
  if (value === undefined || value === null) return undefined;
  if (typeof value !== 'string') throw new BodyError(`${name} is not a string`);
  return value;
}

/** `int64` is a decimal string on the wire; a JSON number is accepted too (docs/protocol.md). */
function requireInt64(body: Record<string, unknown>, name: string): bigint {
  const value = field(body, name);
  if (typeof value === 'string' && /^-?\d+$/.test(value)) return BigInt(value);
  if (typeof value === 'number' && Number.isSafeInteger(value)) return BigInt(value);
  throw new BodyError(`${name} is not an int64`);
}

function requireBoolean(body: Record<string, unknown>, name: string): boolean {
  const value = field(body, name);
  if (typeof value !== 'boolean') throw new BodyError(`${name} is not a boolean`);
  return value;
}

function requireArray(body: Record<string, unknown>, name: string): unknown[] {
  const value = field(body, name);
  if (!Array.isArray(value)) throw new BodyError(`${name} is not an array`);
  return value;
}

function optionalTime(body: Record<string, unknown>, name: string): number | undefined {
  const text = optionalString(body, name);
  if (text === undefined) return undefined;
  const ms = Date.parse(text);
  if (Number.isNaN(ms)) throw new BodyError(`${name} is not a time`);
  return ms;
}

function parseRole(value: unknown): ConversationRole {
  if (typeof value !== 'string' || !ROLES.has(value)) throw new BodyError('role is unknown');
  return value as ConversationRole;
}

function parseConversation(raw: unknown): SyncConversation {
  if (!isRecord(raw)) throw new BodyError('a conversation is not an object');
  const type = field(raw, 'type');
  if (typeof type !== 'string' || !CONVERSATION_TYPES.has(type)) {
    throw new BodyError('type is unknown');
  }
  const row: SyncConversation = {
    id: requireString(raw, 'id').toLowerCase(),
    type: type as ConversationType,
    role: parseRole(field(raw, 'role')),
    lastSeq: requireInt64(raw, 'lastSeq'),
    lastRev: requireInt64(raw, 'lastRev'),
    lastReadSeq: requireInt64(raw, 'lastReadSeq'),
    visibleFromSeq: requireInt64(raw, 'visibleFromSeq'),
    membersRev: requireInt64(raw, 'membersRev'),
  };
  const title = optionalString(raw, 'title');
  if (title !== undefined) row.title = title;
  const dmPeerId = optionalString(raw, 'dmPeerId');
  if (dmPeerId !== undefined) row.dmPeerId = dmPeerId.toLowerCase();
  const lastMessageAt = optionalTime(raw, 'lastMessageAt');
  if (lastMessageAt !== undefined) row.lastMessageAt = lastMessageAt;
  return row;
}

function parseMessages(raw: unknown[]): ChatMessageRecord[] {
  return raw.map((item) => {
    try {
      return messageFromJson(item);
    } catch (cause) {
      throw new BodyError(`a message is not a ChatMessage: ${String(cause)}`);
    }
  });
}

function parseIds(raw: unknown[]): string[] {
  return raw.map((id) => {
    if (typeof id !== 'string') throw new BodyError('an id is not a string');
    return id.toLowerCase();
  });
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

/** Creates a {@link ChatApi}. */
export function createChatApi(options: ChatApiOptions): ChatApi {
  const origin = toOrigin(options.baseUrl);
  const credentials = options.credentials ?? 'omit';

  async function call(
    method: string,
    path: string,
    okStatuses: readonly number[],
    payload?: unknown,
  ): Promise<{ status: number; body: Record<string, unknown> }> {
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
    let parsed: unknown;
    let text = '';
    try {
      text = await response.text();
      parsed = text === '' ? undefined : (JSON.parse(text) as unknown);
    } catch (cause) {
      if (okStatuses.includes(response.status)) {
        throw new YankiApiError({
          reason: 'protocol',
          status: response.status,
          message: `${method} ${describePath(path)} returned a body that is not JSON`,
          cause,
        });
      }
    }
    if (!okStatuses.includes(response.status)) {
      const code =
        isRecord(parsed) && typeof parsed.code === 'string' && PROBLEM_CODES.has(parsed.code)
          ? (parsed.code as ChatProblemCode)
          : undefined;
      throw new YankiApiError({
        reason: 'http',
        status: response.status,
        code,
        retryAfterMs: retryAfterMs(response, parsed),
        message: `${method} ${describePath(path)} answered ${response.status.toString()}${code === undefined ? '' : ` (${code})`}`,
      });
    }
    if (!isRecord(parsed)) {
      throw new YankiApiError({
        reason: 'protocol',
        status: response.status,
        message: `${method} ${describePath(path)} returned a body that is not an object`,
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

  const conversationPath = (id: string): string =>
    `/api/v1/conversations/${encodeURIComponent(id)}`;

  return {
    async sync() {
      const path = '/api/v1/sync';
      const { status, body } = await call('GET', path, [200]);
      return parse('GET', path, status, () => {
        const wire = body as Partial<Schemas['SyncResponse']>;
        const serverTime = Date.parse(typeof wire.serverTime === 'string' ? wire.serverTime : '');
        return {
          conversations: requireArray(body, 'conversations').map(parseConversation),
          serverTime: Number.isNaN(serverTime) ? 0 : serverTime,
        };
      });
    },

    async history(conversationId, query = {}) {
      const params: string[] = [];
      if (query.afterSeq !== undefined) params.push(`afterSeq=${query.afterSeq.toString()}`);
      if (query.beforeSeq !== undefined) params.push(`beforeSeq=${query.beforeSeq.toString()}`);
      if (query.limit !== undefined) params.push(`limit=${query.limit.toString()}`);
      const path = `${conversationPath(conversationId)}/messages${params.length === 0 ? '' : `?${params.join('&')}`}`;
      const { status, body } = await call('GET', path, [200]);
      return parse('GET', path, status, () => ({
        messages: parseMessages(requireArray(body, 'messages')),
        rangeFrom: requireInt64(body, 'rangeFrom'),
        rangeTo: requireInt64(body, 'rangeTo'),
        hasMore: requireBoolean(body, 'hasMore'),
      }));
    },

    async changes(conversationId, sinceRev, limit) {
      const path = `${conversationPath(conversationId)}/changes?sinceRev=${sinceRev.toString()}${limit === undefined ? '' : `&limit=${limit.toString()}`}`;
      const { status, body } = await call('GET', path, [200]);
      return parse('GET', path, status, () => ({
        changes: parseMessages(requireArray(body, 'changes')),
        rangeFromRev: requireInt64(body, 'rangeFromRev'),
        rangeToRev: requireInt64(body, 'rangeToRev'),
        hasMore: requireBoolean(body, 'hasMore'),
      }));
    },

    async members(conversationId) {
      const path = `${conversationPath(conversationId)}/members`;
      const { status, body } = await call('GET', path, [200]);
      return parse('GET', path, status, () => ({
        membersRev: requireInt64(body, 'membersRev'),
        members: requireArray(body, 'members').map((raw): ConversationMember => {
          if (!isRecord(raw)) throw new BodyError('a member is not an object');
          return {
            userId: requireString(raw, 'userId').toLowerCase(),
            role: parseRole(field(raw, 'role')),
          };
        }),
      }));
    },

    async createDm(userId) {
      const path = '/api/v1/conversations/dm';
      const request: Schemas['CreateDmRequest'] = { userId };
      const { status, body } = await call('POST', path, [200, 201], request);
      return parse('POST', path, status, () => ({
        created: status === 201,
        conversation: parseConversation(field(body, 'conversation')),
      }));
    },

    async createGroup(group) {
      const path = '/api/v1/conversations/group';
      const request: Schemas['CreateGroupRequest'] = {
        requestId: group.requestId,
        memberUserIds: [...group.memberUserIds],
        ...(group.title === undefined ? {} : { title: group.title }),
      };
      const { status, body } = await call('POST', path, [200, 201], request);
      return parse('POST', path, status, () => ({
        created: status === 201,
        conversation: parseConversation(field(body, 'conversation')),
      }));
    },

    async addMembers(conversationId, userIds, includeHistory = false) {
      const path = `${conversationPath(conversationId)}/members`;
      const request: Schemas['AddMembersRequest'] = { userIds: [...userIds], includeHistory };
      const { status, body } = await call('POST', path, [200], request);
      return parse('POST', path, status, () => ({
        membersRev: requireInt64(body, 'membersRev'),
        added: parseIds(requireArray(body, 'added')),
      }));
    },

    async removeMember(conversationId, userId) {
      const path = `${conversationPath(conversationId)}/members/${encodeURIComponent(userId)}`;
      const { status, body } = await call('DELETE', path, [200]);
      return parse('DELETE', path, status, () => ({
        membersRev: requireInt64(body, 'membersRev'),
      }));
    },

    thread: () => notImplementedAsync('ChatApi.thread', API_OWNER),
    reactionUsers: () => notImplementedAsync('ChatApi.reactionUsers', API_OWNER),
    auditDigest: () => notImplementedAsync('ChatApi.auditDigest', API_OWNER),
  };
}

/** The path shape without identifiers, for error messages (no ids in error texts). */
function describePath(path: string): string {
  return path
    .replace(/\?.*$/, '')
    .replace(/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/gi, '{id}');
}
