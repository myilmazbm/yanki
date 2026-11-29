import type { ConversationRole, ConversationType, StoredMessage } from '../storage/Storage.js';

/**
 * Parsed results of the chat HTTP API (docs/protocol.md "HTTP API (M2)"). The wire shapes are
 * the generated OpenAPI types in `./gen/openapi.ts`; here every `int64` is a `bigint` and every
 * time is epoch milliseconds. A message is the stored form of `yanki.v1.ChatMessage`.
 */
export type ChatMessageRecord = StoredMessage;

/** One row of `GET /api/v1/sync`: a conversation as the caller sees it. */
export interface SyncConversation {
  id: string;
  type: ConversationType;
  role: ConversationRole;
  title?: string;
  dmPeerId?: string;
  lastSeq: bigint;
  lastRev: bigint;
  lastReadSeq: bigint;
  visibleFromSeq: bigint;
  membersRev: bigint;
  lastMessageAt?: number;
}

export interface SyncResult {
  /** Every current membership of the caller. A conversation not listed is not the caller's. */
  conversations: SyncConversation[];
  serverTime: number;
}

/** Query of `GET /api/v1/conversations/{id}/messages`: at most one of the two cursors. */
export interface HistoryQuery {
  beforeSeq?: bigint;
  afterSeq?: bigint;
  /** 1–100; the server's default (50) when absent. */
  limit?: number;
}

/** A history page with its authoritative range: every visible `seq` in `[rangeFrom, rangeTo]` is in it. */
export interface MessagePage {
  /** `seq` ascending. */
  messages: ChatMessageRecord[];
  rangeFrom: bigint;
  rangeTo: bigint;
  hasMore: boolean;
}

/** A change page with its authoritative `rev` range. */
export interface ChangesPage {
  /** Current state, `rev` ascending. */
  changes: ChatMessageRecord[];
  rangeFromRev: bigint;
  rangeToRev: bigint;
  hasMore: boolean;
}

export interface ConversationMember {
  userId: string;
  role: ConversationRole;
}

export interface MembersResult {
  membersRev: bigint;
  members: ConversationMember[];
}

/** Result of creating a DM or a group: `created` is `false` for an existing one (`200`). */
export interface CreatedConversation {
  created: boolean;
  conversation: SyncConversation;
}

export interface CreateGroupRequest {
  /** Idempotency key; the same on every retry of one creation. */
  requestId: string;
  memberUserIds: readonly string[];
  title?: string;
}

export interface AddMembersResult {
  membersRev: bigint;
  added: string[];
}
