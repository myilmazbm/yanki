import type { HttpFetch } from '../auth/http.js';
import type { components } from './gen/openapi.js';
import { createHttpCaller, segment, withQuery } from './http.js';
import {
  BodyError,
  nextCursor,
  parseConversation,
  parseIds,
  parseMessages,
  parseMyReactions,
  parseRole,
  requireArray,
  requireBoolean,
  requireCount,
  requireId,
  requireInt64,
  requireRecord,
  requireString,
} from './parse.js';
import type {
  AddMembersResult,
  AuditDigest,
  ChangesPage,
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
  // `history` and `changes` carry the page's `myReactions` envelope when the node sends it.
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

  // M4 (feature level 4): `ChatClient.api` gates it like the M3 members, at level 4.
  /**
   * `PATCH /api/v1/conversations/{id}` `{title}` ("Grup adı (T16)"): rename a group; the caller's
   * sync row. Any member may; the same title changes nothing.
   */
  renameGroup(conversationId: string, title: string): Promise<SyncConversation>;
}

/** Creates a {@link ChatApi}. */
export function createChatApi(options: ChatApiOptions): ChatApi {
  const http = createHttpCaller(options);
  const conversationPath = (id: string): string => `/api/v1/conversations/${segment(id)}`;

  return {
    renameGroup: (conversationId, title) =>
      http.object(
        'PATCH',
        conversationPath(conversationId),
        [200],
        (body) => parseConversation(body.conversation),
        { title },
      ),

    sync: () =>
      http.object('GET', '/api/v1/sync', [200], (body) => {
        const serverTime = Date.parse(typeof body.serverTime === 'string' ? body.serverTime : '');
        const result: SyncResult = {
          conversations: requireArray(body, 'conversations').map(parseConversation),
          serverTime: Number.isNaN(serverTime) ? 0 : serverTime,
        };
        if (typeof body.lineage === 'string') result.lineage = body.lineage;
        return result;
      }),

    history: (conversationId, query = {}) =>
      http.object(
        'GET',
        withQuery(`${conversationPath(conversationId)}/messages`, {
          afterSeq: query.afterSeq,
          beforeSeq: query.beforeSeq,
          limit: query.limit,
        }),
        [200],
        (body) => {
          const page: MessagePage = {
            messages: parseMessages(requireArray(body, 'messages')),
            rangeFrom: requireInt64(body, 'rangeFrom'),
            rangeTo: requireInt64(body, 'rangeTo'),
            hasMore: requireBoolean(body, 'hasMore'),
          };
          const myReactions = parseMyReactions(body);
          if (myReactions !== undefined) page.myReactions = myReactions;
          return page;
        },
      ),

    changes: (conversationId, sinceRev, limit) =>
      http.object(
        'GET',
        withQuery(`${conversationPath(conversationId)}/changes`, { sinceRev, limit }),
        [200],
        (body) => {
          const page: ChangesPage = {
            changes: parseMessages(requireArray(body, 'changes')),
            rangeFromRev: requireInt64(body, 'rangeFromRev'),
            rangeToRev: requireInt64(body, 'rangeToRev'),
            hasMore: requireBoolean(body, 'hasMore'),
          };
          const myReactions = parseMyReactions(body);
          if (myReactions !== undefined) page.myReactions = myReactions;
          return page;
        },
      ),

    members: (conversationId) =>
      http.object('GET', `${conversationPath(conversationId)}/members`, [200], (body) => ({
        membersRev: requireInt64(body, 'membersRev'),
        members: requireArray(body, 'members').map((raw): ConversationMember => {
          const member = requireRecord(raw, 'a member');
          return { userId: requireId(member, 'userId'), role: parseRole(member.role) };
        }),
      })),

    createDm: (userId) => {
      const request: Schemas['CreateDmRequest'] = { userId };
      return http.object(
        'POST',
        '/api/v1/conversations/dm',
        [200, 201],
        (body, status) => ({
          created: status === 201,
          conversation: parseConversation(body.conversation),
        }),
        request,
      );
    },

    createGroup: (group) => {
      const request: Schemas['CreateGroupRequest'] = {
        requestId: group.requestId,
        memberUserIds: [...group.memberUserIds],
        ...(group.title === undefined ? {} : { title: group.title }),
      };
      return http.object(
        'POST',
        '/api/v1/conversations/group',
        [200, 201],
        (body, status) => ({
          created: status === 201,
          conversation: parseConversation(body.conversation),
        }),
        request,
      );
    },

    addMembers: (conversationId, userIds, includeHistory = false) => {
      const request: Schemas['AddMembersRequest'] = { userIds: [...userIds], includeHistory };
      return http.object(
        'POST',
        `${conversationPath(conversationId)}/members`,
        [200],
        (body) => ({
          membersRev: requireInt64(body, 'membersRev'),
          added: parseIds(requireArray(body, 'added')),
        }),
        request,
      );
    },

    removeMember: (conversationId, userId) =>
      http.object(
        'DELETE',
        `${conversationPath(conversationId)}/members/${segment(userId)}`,
        [200],
        (body) => ({ membersRev: requireInt64(body, 'membersRev') }),
      ),

    thread: (conversationId, rootId, query = {}) =>
      http.object(
        'GET',
        withQuery(`${conversationPath(conversationId)}/threads/${segment(rootId)}`, {
          afterSeq: query.afterSeq,
          beforeSeq: query.beforeSeq,
          limit: query.limit,
        }),
        [200],
        (body) => {
          const page: ThreadPage = {
            replies: parseMessages(requireArray(body, 'replies')),
            rangeFrom: requireInt64(body, 'rangeFrom'),
            rangeTo: requireInt64(body, 'rangeTo'),
            hasMore: requireBoolean(body, 'hasMore'),
            myReactions: parseMyReactions(body) ?? new Map(),
          };
          if (body.root !== undefined && body.root !== null) {
            const [root] = parseMessages([body.root]);
            if (root !== undefined) page.root = root;
          }
          return page;
        },
      ),

    reactionUsers: (conversationId, messageId, emoji, page = {}) =>
      http.object(
        'GET',
        withQuery(`${conversationPath(conversationId)}/messages/${segment(messageId)}/reactions`, {
          emoji,
          limit: page.limit,
          cursor: page.cursor,
        }),
        [200],
        (body) => {
          const result: ReactionUsersPage = {
            emoji: requireString(body, 'emoji'),
            userIds: parseIds(requireArray(body, 'userIds')),
          };
          const cursor = nextCursor(body);
          if (cursor !== undefined) result.nextCursor = cursor;
          return result;
        },
      ),

    auditDigest: (conversationId, fromSeq, toSeq) =>
      http.object(
        'GET',
        withQuery(`${conversationPath(conversationId)}/audit`, { fromSeq, toSeq }),
        [200],
        (body) => {
          const digest = requireString(body, 'digest');
          if (!/^[0-9a-f]{64}$/.test(digest)) throw new BodyError('digest is not 64 hex digits');
          return {
            fromSeq: requireInt64(body, 'fromSeq'),
            toSeq: requireInt64(body, 'toSeq'),
            lastRev: requireInt64(body, 'lastRev'),
            count: requireCount(body, 'count'),
            digest,
          };
        },
      ),
  };
}
