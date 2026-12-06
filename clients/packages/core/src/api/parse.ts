import type {
  ChannelVisibility,
  ConversationRole,
  ConversationType,
  NotifyLevel,
} from '../storage/Storage.js';
import { messageFromJson } from './message.js';
import type {
  Channel,
  ChatMessageRecord,
  DirectoryUser,
  MyReactionsByMessage,
  SearchHighlight,
  SearchResult,
  SyncConversation,
  Team,
  TeamRole,
} from './types.js';

/**
 * Body parsers of the HTTP modules: the wire's JSON (docs/protocol.md "HTTP API (M2)", "HTTP API
 * (M3)"; the generated `./gen/openapi.ts` types) into the core's types. Every `int64` becomes a
 * `bigint` (a decimal string on the wire; a safe JSON number is accepted too), every time epoch
 * milliseconds, every id its canonical lowercase form. A field the server leaves out when it holds
 * its default ("Yoksa" column) is left out here as well, and a default the server did write is
 * dropped, so "absent = default" has one form in the client. A body that breaks the contract
 * throws {@link BodyError}; the request path turns it into a `protocol` error.
 */
export class BodyError extends Error {}

export function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

/** A field; JSON `null` reads as absent (the generated types allow `null` for optionals). */
function field(body: Record<string, unknown>, name: string): unknown {
  const value = body[name];
  return value === null ? undefined : value;
}

export function requireRecord(value: unknown, what: string): Record<string, unknown> {
  if (!isRecord(value)) throw new BodyError(`${what} is not an object`);
  return value;
}

export function requireString(body: Record<string, unknown>, name: string): string {
  const value = field(body, name);
  if (typeof value !== 'string' || value === '') throw new BodyError(`${name} is not a string`);
  return value;
}

export function optionalString(body: Record<string, unknown>, name: string): string | undefined {
  const value = field(body, name);
  if (value === undefined) return undefined;
  if (typeof value !== 'string') throw new BodyError(`${name} is not a string`);
  return value;
}

/** An id: a non-empty string, lowercased. */
export function requireId(body: Record<string, unknown>, name: string): string {
  return requireString(body, name).toLowerCase();
}

export function optionalId(body: Record<string, unknown>, name: string): string | undefined {
  const value = optionalString(body, name);
  return value === undefined || value === '' ? undefined : value.toLowerCase();
}

function toInt64(value: unknown, name: string): bigint {
  if (typeof value === 'string' && /^-?\d+$/.test(value)) return BigInt(value);
  if (typeof value === 'number' && Number.isSafeInteger(value)) return BigInt(value);
  throw new BodyError(`${name} is not an int64`);
}

/** `int64` is a decimal string on the wire; a JSON number is accepted too (docs/protocol.md). */
export function requireInt64(body: Record<string, unknown>, name: string): bigint {
  return toInt64(field(body, name), name);
}

export function optionalInt64(body: Record<string, unknown>, name: string): bigint | undefined {
  const value = field(body, name);
  return value === undefined ? undefined : toInt64(value, name);
}

/** A JSON number that is a non-negative integer (a count; 32 bit on the wire). */
export function requireCount(body: Record<string, unknown>, name: string): number {
  const value = field(body, name);
  if (typeof value !== 'number' || !Number.isSafeInteger(value) || value < 0) {
    throw new BodyError(`${name} is not a count`);
  }
  return value;
}

export function requireBoolean(body: Record<string, unknown>, name: string): boolean {
  const value = field(body, name);
  if (typeof value !== 'boolean') throw new BodyError(`${name} is not a boolean`);
  return value;
}

/** A boolean whose absence means `false`. */
export function flag(body: Record<string, unknown>, name: string): boolean {
  const value = field(body, name);
  if (value === undefined) return false;
  if (typeof value !== 'boolean') throw new BodyError(`${name} is not a boolean`);
  return value;
}

export function requireArray(body: Record<string, unknown>, name: string): unknown[] {
  const value = field(body, name);
  if (!Array.isArray(value)) throw new BodyError(`${name} is not an array`);
  return value;
}

/** RFC 3339 → epoch ms. */
export function requireTime(body: Record<string, unknown>, name: string): number {
  const ms = Date.parse(requireString(body, name));
  if (Number.isNaN(ms)) throw new BodyError(`${name} is not a time`);
  return ms;
}

export function optionalTime(body: Record<string, unknown>, name: string): number | undefined {
  const text = optionalString(body, name);
  if (text === undefined) return undefined;
  const ms = Date.parse(text);
  if (Number.isNaN(ms)) throw new BodyError(`${name} is not a time`);
  return ms;
}

/** `nextCursor`: absent (or `null`) on the last page. */
export function nextCursor(body: Record<string, unknown>): string | undefined {
  const value = optionalString(body, 'nextCursor');
  return value === '' ? undefined : value;
}

function oneOf<T extends string>(value: unknown, allowed: readonly T[], name: string): T {
  if (typeof value !== 'string' || !(allowed as readonly string[]).includes(value)) {
    throw new BodyError(`${name} is unknown`);
  }
  return value as T;
}

const CONVERSATION_TYPES = ['dm', 'group', 'channel'] as const;
const ROLES = ['member', 'admin', 'owner'] as const;
const TEAM_ROLES = ['member', 'owner'] as const;
const VISIBILITIES = ['public', 'private'] as const;
const NOTIFY_LEVELS = ['all', 'mentions', 'none'] as const;

export function parseRole(value: unknown): ConversationRole {
  return oneOf<ConversationRole>(value, ROLES, 'role');
}

export function parseIds(raw: unknown[]): string[] {
  return raw.map((id) => {
    if (typeof id !== 'string' || id === '') throw new BodyError('an id is not a string');
    return id.toLowerCase();
  });
}

/** A sync row (`GET /api/v1/sync`, and every route that answers with one), M3 fields included. */
export function parseConversation(raw: unknown): SyncConversation {
  const body = requireRecord(raw, 'a conversation');
  const row: SyncConversation = {
    id: requireId(body, 'id'),
    type: oneOf<ConversationType>(field(body, 'type'), CONVERSATION_TYPES, 'type'),
    role: parseRole(field(body, 'role')),
    lastSeq: requireInt64(body, 'lastSeq'),
    lastRev: requireInt64(body, 'lastRev'),
    lastReadSeq: requireInt64(body, 'lastReadSeq'),
    visibleFromSeq: requireInt64(body, 'visibleFromSeq'),
    membersRev: requireInt64(body, 'membersRev'),
  };
  const title = optionalString(body, 'title');
  if (title !== undefined) row.title = title;
  const dmPeerId = optionalId(body, 'dmPeerId');
  if (dmPeerId !== undefined) row.dmPeerId = dmPeerId;
  const lastMessageAt = optionalTime(body, 'lastMessageAt');
  if (lastMessageAt !== undefined) row.lastMessageAt = lastMessageAt;
  // M3 ("HTTP API (M3)", the `/sync` row table): only values other than the default are kept.
  const teamId = optionalId(body, 'teamId');
  if (teamId !== undefined) row.teamId = teamId;
  const visibility = field(body, 'visibility');
  if (visibility !== undefined) {
    row.visibility = oneOf<ChannelVisibility>(visibility, VISIBILITIES, 'visibility');
  }
  if (flag(body, 'general')) row.general = true;
  const topic = optionalString(body, 'topic');
  if (topic !== undefined && topic !== '') row.topic = topic;
  if (flag(body, 'archived')) row.archived = true;
  if (field(body, 'mentionCount') !== undefined) {
    const mentionCount = requireCount(body, 'mentionCount');
    if (mentionCount > 0) row.mentionCount = mentionCount;
  }
  const lastEveryoneSeq = optionalInt64(body, 'lastEveryoneSeq');
  if (lastEveryoneSeq !== undefined && lastEveryoneSeq > 0n) row.lastEveryoneSeq = lastEveryoneSeq;
  if (flag(body, 'muted')) row.muted = true;
  const notifyLevel = field(body, 'notifyLevel');
  if (notifyLevel !== undefined) {
    const level = oneOf<NotifyLevel>(notifyLevel, NOTIFY_LEVELS, 'notifyLevel');
    if (level !== 'all') row.notifyLevel = level;
  }
  // M4 ("`/sync` satırının M4 alanı").
  const joinedAt = optionalTime(body, 'joinedAt');
  if (joinedAt !== undefined) row.joinedAt = joinedAt;
  return row;
}

export function parseMessages(raw: unknown[]): ChatMessageRecord[] {
  return raw.map((item) => {
    try {
      return messageFromJson(item);
    } catch (cause) {
      throw new BodyError(`a message is not a ChatMessage: ${String(cause)}`);
    }
  });
}

/**
 * The `myReactions` envelope ("HTTP API (M3)"): `messageId → [emoji…]`. Absent (an M2 node) →
 * `undefined`; `{}` → an empty map.
 */
export function parseMyReactions(body: Record<string, unknown>): MyReactionsByMessage | undefined {
  const value = field(body, 'myReactions');
  if (value === undefined) return undefined;
  const envelope = requireRecord(value, 'myReactions');
  const map = new Map<string, readonly string[]>();
  for (const [messageId, emojis] of Object.entries(envelope)) {
    if (!Array.isArray(emojis) || !emojis.every((e): e is string => typeof e === 'string')) {
      throw new BodyError('myReactions holds a value that is not a list of emoji');
    }
    map.set(messageId.toLowerCase(), [...emojis]);
  }
  return map;
}

export function parseTeamRole(value: unknown): TeamRole {
  return oneOf<TeamRole>(value, TEAM_ROLES, 'role');
}

/** A team object (`{"id", "name", "description"?, "role", "generalChannelId"}`). */
export function parseTeam(raw: unknown): Team {
  const body = requireRecord(raw, 'a team');
  const team: Team = {
    id: requireId(body, 'id'),
    name: requireString(body, 'name'),
    role: parseTeamRole(field(body, 'role')),
    generalChannelId: requireId(body, 'generalChannelId'),
  };
  const description = optionalString(body, 'description');
  if (description !== undefined && description !== '') team.description = description;
  return team;
}

/** A channel object ("HTTP API (M3)"). */
export function parseChannel(raw: unknown): Channel {
  const body = requireRecord(raw, 'a channel');
  const channel: Channel = {
    id: requireId(body, 'id'),
    teamId: requireId(body, 'teamId'),
    visibility: oneOf<ChannelVisibility>(field(body, 'visibility'), VISIBILITIES, 'visibility'),
    general: flag(body, 'general'),
    archived: flag(body, 'archived'),
    memberCount: requireCount(body, 'memberCount'),
    isMember: requireBoolean(body, 'isMember'),
  };
  const title = optionalString(body, 'title');
  if (title !== undefined) channel.title = title;
  const topic = optionalString(body, 'topic');
  if (topic !== undefined && topic !== '') channel.topic = topic;
  const ownerId = optionalId(body, 'ownerId');
  if (ownerId !== undefined) channel.ownerId = ownerId;
  return channel;
}

/** A directory user (`{"id", "displayName", "upn"?, "active"}`). */
export function parseUser(raw: unknown): DirectoryUser {
  const body = requireRecord(raw, 'a user');
  const user: DirectoryUser = {
    id: requireId(body, 'id'),
    displayName: requireString(body, 'displayName'),
    active: requireBoolean(body, 'active'),
  };
  const upn = optionalString(body, 'upn');
  if (upn !== undefined && upn !== '') user.upn = upn;
  return user;
}

/** One search result ("Arama (M3, T10)"). */
export function parseSearchResult(raw: unknown): SearchResult {
  const body = requireRecord(raw, 'a search result');
  const result: SearchResult = {
    messageId: requireId(body, 'messageId'),
    conversationId: requireId(body, 'conversationId'),
    seq: requireInt64(body, 'seq'),
    senderId: requireId(body, 'senderId'),
    createdAt: requireTime(body, 'createdAt'),
    snippet: optionalString(body, 'snippet') ?? '',
    highlights: parseHighlights(body),
  };
  const parentId = optionalId(body, 'parentId');
  if (parentId !== undefined) result.parentId = parentId;
  // M4: a hit's files, absent when it has none.
  const files = field(body, 'attachments');
  if (files !== undefined)
    result.attachments = requireArray(body, 'attachments').map((item) => {
      const file = requireRecord(item, 'a search result file');
      return {
        name: requireString(file, 'name'),
        mediaType: requireString(file, 'mediaType'),
        size: requireInt64(file, 'size'),
        highlights: parseHighlights(file),
      };
    });
  return result;
}

/** The `highlights` of a search result or of its file: `[start, end)` ranges. */
function parseHighlights(body: Record<string, unknown>): SearchHighlight[] {
  return requireArray(body, 'highlights').map((item) => {
    const h = requireRecord(item, 'a highlight');
    const start = requireCount(h, 'start');
    const end = requireCount(h, 'end');
    if (end < start) throw new BodyError('a highlight ends before it starts');
    return { start, end };
  });
}
