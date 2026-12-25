import { createHash } from 'node:crypto';
import { existsSync, readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { fromJson, toJson } from '@bufbuild/protobuf';
import type { JsonValue } from '@bufbuild/protobuf';
import {
  ClientFrameSchema,
  ErrorCodeSchema,
  MessageKindSchema,
  ServerFrameSchema,
} from '@yanki/protocol/v1';
import type {
  ClientFrameJson,
  ErrorCodeJson,
  MentionsJson,
  ServerFrameJson,
} from '@yanki/protocol/v1';
import { DEFAULT_CLOCK_START_MS } from './clock.js';
import { findFixturesRoot } from './flow.js';
import type {
  FlowFixture,
  FlowLimitKey,
  FlowMediaEvent,
  FlowScanVerdict,
  FlowSeedConversation,
  FlowSeedUserInfo,
} from './flow.js';
import { createIdSource } from './frames.js';
import { CallHttpError, ReferenceCalls } from './reference-calls.js';
import { ReferencePush } from './reference-push.js';
import type { PushAnswer } from './reference-push.js';

/**
 * The minimal reference server of docs/protocol.md (M2 and M3, feature level 3).
 *
 * It exists to execute every golden flow once and keep the fixtures honest: it tracks seq, rev,
 * membership (with the visibility boundary), read cursors, focus and presence in memory, and
 * implements the wire rules (validation order, duplicates, replay plan and gate, error mapping)
 * literally. M3 adds threads, edits, reactions, mentions and counters, moderator delete,
 * archive, teams and channels, conversation settings, the user directory, a trivial search index
 * and the loss-audit digest. It is single-threaded and synchronous: a request's effects are
 * queued before the call returns, so a flow step can read them immediately. It is NOT a model of
 * the real server's concurrency. Hints are never coalesced (the TeamUpdated window is 0, "M3
 * ekleri"). It is deterministic: time comes from an injected clock (frozen by default) and every
 * id from a seeded source, so the same calls produce the same frames, byte for byte. The fake
 * chat server of the client package (`FakeChatServer`) puts this server behind in-process
 * sockets and a fault injector.
 *
 * Not modelled (no flow or client rule observes them): the per-conversation send budget of large
 * conversations (M2, "Sınırlar ve hız (T7)"), the connection's request queue, the per-user
 * budgets whose values are only examples (reaction detail, directory, search, loss audit,
 * MarkRead/Focus/PresenceSubscribe), the replay budget of Hello, TeamUpdated coalescing, and the
 * search index's lag (the index is synchronous; `index-sync` is a no-op).
 */

export interface ReferenceLimits {
  userSendBurst: number;
  userSendPerSecond: number;
  replayLiveBufferCapacity: number;
  /** UTF-16 code units (K10: 4,000); 0 = not enforced. */
  maxBodyLength: number;
  maxMetadataBytes: number;
  maxFocus: number;
  maxPresenceSubscriptions: number;
  maxPresenceSubscriptionsPerUser: number;
  maxGroupMembers: number;
  maxResumeConversations: number;
  replayPerConversation: number;
  replayTotal: number;
  /** M3. */
  maxMentionsPerMessage: number;
  /** M3: distinct emojis in one message's summary. */
  maxReactionsPerMessage: number;
  /** M3: 0 = no edit window. */
  editWindowSeconds: number;
  /** M3: above this member count only owner/admin may mention everyone. */
  everyoneMaxMembers: number;
  /** M3: per-user reaction budget (announced as reactionBurst / reactionsPerSecond). */
  userReactionBurst: number;
  userReactionPerSecond: number;
  /** Conversation creation bucket (M2; M3 adds team and channel creation). */
  userCreateBurst: number;
  userCreatePerMinute: number;
  /** M3 (P6): the per-user team and channel management bucket. */
  userManageBurst: number;
  userManagePerMinute: number;
  /** M5 (K8): a ring is allowed in a group with at most this many members (`ringMaxMembers`). */
  ringMaxMembers: number;
  /** M5 (T9): seats of one call or meeting (`maxCallParticipants`). */
  maxCallParticipants: number;
  /** M5 (T3): the per-user call start bucket. */
  userCallStartBurst: number;
  userCallStartPerMinute: number;
  /** M5 (T15 e): 1 = web push on (the node announces a public key); 0 = off, the default. */
  webPushEnabled: number;
  /** M5 (T3): the ring's length in seconds (`ringSeconds`, announced). */
  ringSeconds: number;
  /**
   * `Yanki:Realtime:MaxFrameBytes`: an event a write would produce must fit one frame (M2 send
   * step 2, M3 edit step 11, reaction step 8). UTF-8 bytes of the frame's JSON text.
   */
  maxFrameBytes: number;
}

/**
 * Behaviour switches of the reference server that are not limits. Everything that varies between
 * runs comes in here, so a run is reproducible: the server reads no wall clock and draws no
 * unseeded random number.
 */
export interface ReferenceServerOptions {
  /** Virtual time in epoch ms (createdAt, editedAt, deletedAt, buckets, the edit window). Default: frozen at {@link DEFAULT_CLOCK_START_MS}. */
  now?: () => number;
  /** Seed of the id source (message, conversation, team, user, session and frame ids). Default 1. */
  seed?: number;
  /**
   * The feature level the node announces and implements (docs/protocol.md "Duyuru ve sürüm uyumu
   * (T8)"); default {@link REFERENCE_FEATURE_LEVEL}. 3 = M3, 4 = M4. Below 3 the server behaves as
   * an M2 node: see {@link ReferenceServer.featureLevel}.
   */
  featureLevel?: number;
  /** `Yanki:Chat:AllowDeleteOwnMessage` (default true). */
  allowDeleteOwnMessage?: boolean;
  /** `Yanki:Teams:CreateRestrictedToAdmins` (default false): only org admins create teams. */
  createTeamsRestrictedToAdmins?: boolean;
  /**
   * Whether a live-path root event (a new root's `MessageAppended`, a root's `MessageChanged`)
   * carries the root's thread summary read from the store. The text allows both ("Thread (T1)":
   * "taşıyabilir ya da taşımayabilir"); this is the one place the choice is made. Asked once per
   * event, at feature level 3, for roots only. Default: never (what the flows expect).
   */
  liveThread?: () => boolean;
  /**
   * M4: the file policy the node holds (docs/protocol.md "Dosya yönetimi (M4)"): the file limit
   * (default 100 MiB), the blocked extensions (default `FileContract.DefaultBlockedExtensions`) and
   * whether a not-scanned file may be downloaded (default false, K5).
   */
  filePolicy?: Partial<ReferenceFilePolicy>;
  /**
   * `Yanki:Operations:LossAuditEnabled` (default false, as on a node): a level-3 node announces it
   * in `Welcome.limits.lossAuditEnabled` (docs/protocol.md "Kayıp denetimi özeti (T12)"). The
   * digest route answers either way, as on a node.
   */
  lossAuditEnabled?: boolean;
  /**
   * M5: the media nodes the node is configured with (default `media-1` and `media-2`, all healthy);
   * `[]` is a node without media (`callsEnabled` not announced, every start `503 media_unavailable`).
   */
  mediaNodes?: readonly string[];
}

export const DEFAULT_REFERENCE_LIMITS: Readonly<ReferenceLimits> = {
  userSendBurst: Number.POSITIVE_INFINITY,
  userSendPerSecond: Number.POSITIVE_INFINITY,
  replayLiveBufferCapacity: 128,
  maxBodyLength: 4000,
  maxMetadataBytes: 4096,
  maxFocus: 5,
  maxPresenceSubscriptions: 200,
  maxPresenceSubscriptionsPerUser: 1000,
  maxGroupMembers: 250,
  maxResumeConversations: 50,
  replayPerConversation: 500,
  replayTotal: 2000,
  maxMentionsPerMessage: 20,
  maxReactionsPerMessage: 20,
  editWindowSeconds: 0,
  everyoneMaxMembers: 100,
  userReactionBurst: 20,
  userReactionPerSecond: 5,
  userCreateBurst: Number.POSITIVE_INFINITY,
  userCreatePerMinute: Number.POSITIVE_INFINITY,
  userManageBurst: 10,
  userManagePerMinute: 30,
  ringMaxMembers: 8,
  maxCallParticipants: 50,
  userCallStartBurst: 5,
  userCallStartPerMinute: 10,
  webPushEnabled: 0,
  ringSeconds: 30,
  maxFrameBytes: 65_536,
};

/**
 * The feature level this server announces by default and the highest level it implements
 * (docs/protocol.md "Duyuru ve sürüm uyumu (T8)"). Raising it does not change what a node at a
 * lower level does: each behaviour compares with its own milestone's fixed level.
 */
export const REFERENCE_FEATURE_LEVEL = 5;

/** The fixed level from which a node speaks M3 (core's `FEATURE_LEVEL_M3`). */
const FEATURE_LEVEL_M3 = 3;
/** The fixed level from which a node speaks M4: files, the group rename, `joinedAt`. */
const FEATURE_LEVEL_M4 = 4;
/** The fixed level from which a node speaks M5: calls, meetings (docs/protocol.md "Düzey 5 (T16)"). */
const FEATURE_LEVEL_M5 = 5;
/** A stand-in VAPID public key, announced when a flow turns web push on (`webPushEnabled`). */
const REFERENCE_WEB_PUSH_KEY =
  'BNcRdreALRFXTkOOUHK1EtK2wtaz5Ry4YfYCA_0QTpQtUbVlUls0VJXg7A8u-Ts1XbjhazAkj7I99e8QcYP7DkM';

/** M4: the file policy (docs/protocol.md "Dosya yönetimi (M4)"). */
export interface ReferenceFilePolicy {
  maxFileBytes: number;
  blockedExtensions: readonly string[];
  unscannedDownloadAllowed: boolean;
}

/** `FileContract.DefaultBlockedExtensions` (K7). */
export const DEFAULT_BLOCKED_EXTENSIONS: readonly string[] = [
  'appref-ms',
  'appx',
  'bat',
  'chm',
  'cmd',
  'com',
  'cpl',
  'dll',
  'exe',
  'gadget',
  'hta',
  'inf',
  'jar',
  'js',
  'jse',
  'lnk',
  'msi',
  'msix',
  'msp',
  'pif',
  'ps1',
  'psd1',
  'psm1',
  'reg',
  'scr',
  'settingcontent-ms',
  'sys',
  'vbe',
  'vbs',
  'wsf',
  'wsh',
];

/** M4 contract constants (`FileContract`). */
const PART_BYTES = 8 * 1024 * 1024;
const MAX_THUMBNAIL_BYTES = 262_144;
const MAX_ATTACHMENTS = 10;
const MAX_UNBOUND_UPLOADS = 100;
const MAX_UNBOUND_BYTES = 4 * 1024 * 1024 * 1024;
const SESSION_LIFETIME_MS = 24 * 3600 * 1000;
const UNBOUND_LIFETIME_MS = 7 * 24 * 3600 * 1000;
const THUMBNAIL_TYPES: ReadonlySet<string> = new Set(['image/jpeg', 'image/png', 'image/webp']);
const SERVED_TYPES: ReadonlySet<string> = new Set([
  'image/jpeg',
  'image/png',
  'image/gif',
  'image/webp',
  'application/pdf',
]);
const MEDIA_TYPE = /^[a-z0-9][a-z0-9!#$&^_.+-]*\/[a-z0-9][a-z0-9!#$&^_.+-]*$/;
const BLURHASH = /^[0-9A-Za-z#$%*+,\-.:;=?@[\]^_{|}~]{1,64}$/;
const CONTENT_DIGEST = /^sha-256=:([A-Za-z0-9+/]{43}=):$/;
/** `AttachmentState` names by value; 0 (scanning) is omitted on the wire. */
const ATTACHMENT_STATES = [
  'ATTACHMENT_STATE_UNSPECIFIED',
  'ATTACHMENT_STATE_CLEAN',
  'ATTACHMENT_STATE_HARMFUL',
  'ATTACHMENT_STATE_FAILED',
  'ATTACHMENT_STATE_NOT_SCANNED',
] as const;
const STATE_CLEAN = 1;
const STATE_HARMFUL = 2;
const STATE_FAILED = 3;
const STATE_NOT_SCANNED = 4;
/** A file's state that never lets it out nor gives it a preview: harmful, could not be scanned. */
const isRefused = (state: number): boolean => state === STATE_HARMFUL || state === STATE_FAILED;
/** A thumbnail's state that gives its file a preview: clean, not scanned (K5 at the preview route). */
const isUsable = (state: number): boolean => state === STATE_CLEAN || state === STATE_NOT_SCANNED;
/** Unicode format characters (Cf): direction controls and isolates, zero-width joiners, tags. */
const FORMAT_CHARACTER = /\p{Cf}/gu;
/** What the quoted `filename=` keeps of a name (the .NET node's set); everything else is `_`. */
const FALLBACK_KEPT = /^[A-Za-z0-9 .\-_()+,=@[\]!#$&'~]$/;
/** RFC 8187 `attr-char`: written as is in `filename*`; every other UTF-8 byte is percent-encoded. */
const ATTR_CHAR = /^[A-Za-z0-9!#$&+\-.^_`|~]$/;
const VERDICT_STATE: Record<FlowScanVerdict, number> = {
  clean: 1,
  harmful: 2,
  failed: 3,
  'not-scanned': 4,
};

/**
 * `MessageStateSize.AttachmentListBytes(n)` ("Dosya mesajı (T10)", Çerçeveye sığma): the worst-case
 * term of `n` attachments, `64 + n·(256 + 6·100 + 100 + 64)`; 0 without attachments.
 */
export function attachmentListBytes(n: number): number {
  return n === 0 ? 0 : 64 + n * 1020;
}

/** The name rule (T10): 1–100 UTF-16 units, well-formed, no control character (Cc). */
function isValidFileName(name: string): boolean {
  if (name.length === 0 || name.length > 100) return false;
  for (let i = 0; i < name.length; i += 1) {
    const c = name.charCodeAt(i);
    if (c <= 0x1f || (c >= 0x7f && c <= 0x9f)) return false;
    if (c >= 0xdc00 && c <= 0xdfff) return false;
    if (c >= 0xd800 && c <= 0xdbff) {
      const next = name.charCodeAt(i + 1);
      if (!(next >= 0xdc00 && next <= 0xdfff)) return false;
      i += 1;
    }
  }
  return true;
}

/**
 * The download's `Content-Disposition` ("İndirme ve önizleme (T11)"), as the .NET node writes it:
 * `filename="<ASCII>"` keeps letters, digits and a few harmless marks of each UTF-16 unit (the rest
 * is `_`; `file` when nothing but dots, spaces and `_` would remain); `filename*` is the name with
 * every format character (Cf) as `_`, its UTF-8 bytes outside RFC 8187's `attr-char`
 * percent-encoded.
 */
function attachmentDisposition(name: string): string {
  let ascii = '';
  let kept = false;
  for (const unit of name.split('')) {
    const keep = FALLBACK_KEPT.test(unit);
    ascii += keep ? unit : '_';
    if (keep && unit !== ' ' && unit !== '.' && unit !== '_') kept = true;
  }
  let encoded = '';
  for (const byte of Buffer.from(name.replace(FORMAT_CHARACTER, '_'), 'utf8')) {
    const char = String.fromCharCode(byte);
    encoded += ATTR_CHAR.test(char) ? char : `%${byte.toString(16).toUpperCase().padStart(2, '0')}`;
  }
  return `attachment; filename="${kept ? ascii : 'file'}"; filename*=UTF-8''${encoded}`;
}

/** An upload as the reference server holds it ("Yükleme (T8)"). */
interface RefUpload {
  id: string;
  uploaderId: string;
  conversationId: string;
  form: 'file' | 'thumbnail';
  name?: string;
  mediaType: string;
  size: number;
  width?: number;
  height?: number;
  placeholder?: string;
  previewOf?: string;
  /** Recorded parts: number → base64 digest and bytes. */
  parts: Map<number, { digest: string; bytes: Uint8Array }>;
  openedAt: number;
  completedAt?: number;
  cancelled: boolean;
  /** The message that carries this file (never cleared, also once the message is deleted). */
  messageId?: string;
  /** `AttachmentState` value; 0 while scanning. */
  state: number;
  /** Its verdict is written (the check job ran: its part rows are gone). */
  settled: boolean;
  /** "Has a preview" ("Küçük resim"): a clean or not-scanned thumbnail, the file neither harmful nor failed. */
  hasPreview: boolean;
  /** Harmful: the content was deleted. */
  contentDeleted: boolean;
}

/** An HTTP request of the reference server (M4: headers and a binary body). */
export interface ReferenceHttpRequest {
  method: string;
  path: string;
  json?: unknown;
  /** A binary body (an upload part). */
  body?: Uint8Array;
  /** Lower-case names. */
  headers?: Record<string, string>;
}

/** What the reference server queued for a connection: a frame or the close it performed. */
export type ReferenceOutbound =
  { frame: ServerFrameJson } | { close: { code: number; reason: string } };

export interface ReferenceHttpResponse {
  status: number;
  headers: Record<string, string>;
  json: unknown;
  /** M4: a binary body (a download); `json` is then undefined. */
  bytes?: Uint8Array;
}

type ConversationType = 'dm' | 'group' | 'channel';
type Role = 'member' | 'admin' | 'owner';
type TeamRole = 'member' | 'owner';
type NotifyLevel = 'all' | 'mentions' | 'none';
type Visibility = 'public' | 'private';
type Json = Record<string, unknown>;
type Ok = (status: number, json: unknown) => ReferenceHttpResponse;
/** A parsed seq-page query (history and thread page). */
interface SeqQuery {
  before: number | undefined;
  after: number | undefined;
  limit: number;
}

interface RefUser {
  id: string;
  name: string;
  displayName: string;
  upn?: string;
  active: boolean;
}

interface RefReactionGroup {
  emoji: string;
  count: number;
  userIds: string[];
}

/** The enum names this schema knows (a frame may carry a newer node's, see `canonical`). */
const ERROR_CODE_NAMES: ReadonlySet<string> = new Set(ErrorCodeSchema.values.map((v) => v.name));
const MESSAGE_KIND_NAMES: ReadonlySet<string> = new Set(
  MessageKindSchema.values.map((v) => v.name),
);

interface RefMessage {
  id: string;
  conversationId: string;
  seq: number;
  rev: number;
  senderId: string;
  clientMsgId: string;
  body: string;
  metadata: string;
  createdAt: number;
  deletedAt?: number;
  /** M3: the thread root's id on a reply. */
  parentId?: string;
  /** M3: the sender's typed list, unfiltered. */
  mentions: { userIds: string[]; everyone: boolean };
  editedAt?: number;
  /** M3: the bounded summary (T3). */
  reactions: RefReactionGroup[];
  /** M3: every reactor of every emoji, in the order they were added (the detail endpoint). */
  reactors: Map<string, string[]>;
  deletedByModerator: boolean;
  /**
   * The `MessageKind` name the message was written with; absent = text (omitted on the wire). Set
   * through {@link ReferenceServer.setNextMessageKind}, as a newer node would (P1), and to
   * `MESSAGE_KIND_FILE` by a send with attachments (M4).
   */
  kind?: string;
  /** M4: the ids of the uploads this file message carries, in the send's order. */
  attachments?: string[];
  /** M5: the card of a `MESSAGE_KIND_CALL` message (`CallCard` JSON); removed by a delete. */
  call?: Record<string, unknown>;
  /** M3: thread summary of a root. */
  replyCount: number;
  lastReplySeq: number;
  lastReplyAt?: number;
}

interface RefMember {
  userId: string;
  role: Role;
  visibleFromSeq: number;
  lastReadSeq: number;
  joinOrder: number;
  mentionCount: number;
  muted: boolean;
  notifyLevel: NotifyLevel;
  /** M4 (T16): when the current membership began (`joinedAt` of the sync row). */
  joinedAt: number;
}

interface RefConversation {
  id: string;
  type: ConversationType;
  title?: string;
  lastSeq: number;
  lastRev: number;
  membersRev: number;
  messages: RefMessage[];
  members: Map<string, RefMember>;
  lastMessageAt?: number;
  dmPeers?: [string, string];
  /** M3: a channel's team (absent on an M2 channel without a team). */
  teamId?: string;
  general: boolean;
  visibility?: Visibility;
  topic?: string;
  archived: boolean;
  lastEveryoneSeq?: number;
}

interface RefTeam {
  id: string;
  name: string;
  description?: string;
  members: Map<string, { role: TeamRole; joinOrder: number }>;
  generalId: string;
}

interface ReplayEntry {
  conversationId: string;
  inSince: boolean;
  inSinceRev: boolean;
  from: number;
  sinceRev: number;
  abandoned: boolean;
}

interface BufferedEvent {
  conversationId: string;
  frame: ServerFrameJson;
  seq?: number;
  rev?: number;
}

interface ReplayState {
  entries: ReplayEntry[];
  gates: Set<string>;
  buffer: BufferedEvent[];
  paused: boolean;
  /** Pause once, after the first replayed conversation's bounds are read (test hook). */
  pauseAfterBound: boolean;
  /** Index of the entry being replayed (the replay can pause in the middle). */
  next: number;
  /** Bounds of `entries[next]` once read. */
  bound?: { throughSeq: number; throughRev: number };
  cursors: Json[];
}

type ReplayPause = 'none' | 'before-read' | 'after-bound';

/** The body case of a WebSocket request (one that carries a rid and gets an Ack or an Error). */
export type RequestKind =
  | 'sendMessage'
  | 'deleteMessage'
  | 'editMessage'
  | 'addReaction'
  | 'removeReaction'
  | 'markRead'
  | 'focus'
  | 'presenceSubscribe';

/** A pending {@link ReferenceServer.rejectNextRequest}. */
interface Rejection {
  code: ErrorCodeJson | `ERROR_CODE_${string}` | number;
  /** Only a request of this kind is refused; absent: the next request of any kind. */
  kind?: RequestKind;
}

interface RefConnection {
  id: number;
  out: ReferenceOutbound[];
  state: 'new' | 'open' | 'closed';
  userId?: string;
  token?: string;
  focus: Set<string>;
  subscriptions: string[];
  replay?: ReplayState;
  lastTypingAt: number;
}

interface Session {
  userId: string;
  revoked: boolean;
  pauseNextReplay: ReplayPause;
}

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const NIL = '00000000-0000-0000-0000-000000000000';
const NOT_FOUND_MESSAGE = 'Conversation not found.';
const ARCHIVED_MESSAGE = 'The conversation is archived.';
/** Group (and channel) title limit in Unicode code points (docs/protocol.md, POST /conversations/group). */
const MAX_GROUP_TITLE_LENGTH = 200;
/** Unannounced M3 constants ("Sınırlar ve hız (M3)"). */
const SUMMARY_IDS_PER_ENTRY = 5;
const SUMMARY_IDS_TOTAL = 20;
const MAX_TEAM_NAME_LENGTH = 100;
const MAX_TEXT_LENGTH = 1000;
const MAX_MEMBERS_PER_ADD = 250;
const MAX_CHANNELS_PER_TEAM = 1000;
const MAX_RESOLVE_IDS = 200;
const MAX_SEARCH_TERMS = 16;
const MAX_SEARCH_QUERY_LENGTH = 256;
const MAX_SEARCH_FROM = 20;
const MAX_SEARCH_CURSOR_LENGTH = 1024;
const MAX_SNIPPET_LENGTH = 200;
const MAX_AUDIT_RANGE = 1000;
const RFC3339 = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$/i;
const BASE64URL = /^[A-Za-z0-9_-]+$/;

function canonicalUuid(value: unknown): string | null {
  if (typeof value !== 'string' || !UUID.test(value)) return null;
  const lower = value.toLowerCase();
  return lower === NIL ? null : lower;
}

/** Length in Unicode code points (the unit of the title and text limits). */
function codePointLength(text: string): number {
  let length = 0;
  for (let i = 0; i < text.length; i += 1) {
    const unit = text.charCodeAt(i);
    // A high surrogate followed by a low surrogate is one code point.
    if (unit >= 0xd800 && unit <= 0xdbff && i + 1 < text.length) {
      const next = text.charCodeAt(i + 1);
      if (next >= 0xdc00 && next <= 0xdfff) i += 1;
    }
    length += 1;
  }
  return length;
}

function iso(ms: number): string {
  return new Date(ms).toISOString();
}

function int64(value: unknown): number | null {
  if (typeof value === 'number' && Number.isInteger(value)) return value;
  if (typeof value === 'string' && /^-?\d+$/.test(value)) return Number(value);
  if (value === undefined) return 0;
  return null;
}

function isJsonObjectText(text: string): boolean {
  try {
    const parsed: unknown = JSON.parse(text);
    return typeof parsed === 'object' && parsed !== null && !Array.isArray(parsed);
  } catch {
    return false;
  }
}

function canonicalCompare(a: string, b: string): number {
  if (a < b) return -1;
  return a > b ? 1 : 0;
}

/**
 * The directory fold ("Kullanıcı dizini"): NFC, invariant lower case, then the Turkish letters to
 * their ASCII base. Also used to sort the channel list.
 */
export function foldText(text: string): string {
  return lowerAndFold(text.normalize('NFC'));
}

/** The fold without NFC: the reference message index's tokens (its own, not the directory's). */
function lowerAndFold(text: string): string {
  return text
    .toLowerCase()
    .replace(/i̇/g, 'i')
    .replace(/ı/g, 'i')
    .replace(/ç/g, 'c')
    .replace(/ğ/g, 'g')
    .replace(/ö/g, 'o')
    .replace(/ş/g, 's')
    .replace(/ü/g, 'u');
}

let emojiSet: ReadonlySet<string> | null = null;

/** The reaction emoji set (api/emoji/emoji-15.1.txt, K8, P11), loaded once. */
export function reactionEmojiSet(): ReadonlySet<string> {
  if (emojiSet !== null) return emojiSet;
  const roots = [findFixturesRoot(), findFixturesRoot(dirname(fileURLToPath(import.meta.url)))];
  for (const root of roots) {
    if (root === null) continue;
    const file = join(root, '..', 'emoji', 'emoji-15.1.txt');
    if (!existsSync(file)) continue;
    const lines = readFileSync(file, 'utf8')
      .split('\n')
      .filter((line) => line !== '' && !line.startsWith('# '));
    emojiSet = new Set(lines);
    return emojiSet;
  }
  throw new Error('api/emoji/emoji-15.1.txt was not found');
}

interface SearchToken {
  text: string;
  start: number;
  end: number;
}

/** A trivial tokenizer for the reference index: runs of letters, digits and marks, folded. */
function searchTokens(text: string): SearchToken[] {
  const tokens: SearchToken[] = [];
  for (const match of text.matchAll(/[\p{L}\p{N}\p{M}]+/gu)) {
    tokens.push({
      text: lowerAndFold(match[0]),
      start: match.index,
      end: match.index + match[0].length,
    });
  }
  return tokens;
}

/**
 * M4 (T15): words as the node's tokenizer keeps them, roughly (Unicode word boundaries): `_` joins
 * any two word characters, `.` and `'` two letters or two digits, `:` two letters, `,` and `;` two
 * digits; folded like `searchTokens`. Enough for the names the flows use (`rapor_2024.final.xlsx`
 * is `rapor_2024` and `final.xlsx`), not a full implementation of the rules.
 */
function joinedTokens(text: string): SearchToken[] {
  const word = /[\p{L}\p{N}\p{M}]/u;
  const letter = /[\p{L}\p{M}]/u;
  const digit = /\p{N}/u;
  const joins = (c: string, prev: string, next: string): boolean => {
    const letters = letter.test(prev) && letter.test(next);
    const digits = digit.test(prev) && digit.test(next);
    if (c === '_') return word.test(prev) && word.test(next);
    if (c === '.' || c === "'") return letters || digits;
    if (c === ':') return letters;
    if (c === ',' || c === ';') return digits;
    return false;
  };
  const tokens: SearchToken[] = [];
  let start = -1;
  for (let i = 0; i <= text.length; i += 1) {
    const c = text.charAt(i);
    const inWord =
      i < text.length &&
      (word.test(c) ||
        (start >= 0 && i + 1 < text.length && joins(c, text.charAt(i - 1), text.charAt(i + 1))));
    if (inWord && start < 0) start = i;
    if (!inWord && start >= 0) {
      tokens.push({ text: lowerAndFold(text.slice(start, i)), start, end: i });
      start = -1;
    }
  }
  return tokens;
}

/**
 * M4 (T15): the [start, end) ranges of the forms the node indexes beyond the cut name and the
 * whole name (docs/protocol.md "Dosya adları"): the name without its extension, then inside each
 * run of parts joined by `_ . : ' , ;` every form of two or more parts (only the run's ends when
 * it has more than six parts); a form whose tokens are its cut words, or a string already seen,
 * adds nothing; at most 16. Roughly as the node (`joinedTokens`), enough for the flows' names.
 */
function nameForms(name: string): { start: number; end: number }[] {
  const parts = [...name.matchAll(/[\p{L}\p{N}\p{M}]+/gu)].map((m) => ({
    start: m.index,
    end: m.index + m[0].length,
  }));
  const forms: { start: number; end: number }[] = [];
  const seen = new Set<string>([name]);
  const add = (start: number, end: number): void => {
    const text = name.slice(start, end);
    if (forms.length >= 16 || seen.has(text)) return;
    seen.add(text);
    const words = (tokens: SearchToken[]): string => tokens.map((t) => t.text).join(' ');
    if (words(joinedTokens(text)) !== words(searchTokens(text))) forms.push({ start, end });
  };
  const [head] = parts;
  const last = parts.at(-1);
  const beforeLast = parts.at(-2);
  if (head !== undefined && last !== undefined && beforeLast !== undefined) {
    if (name.charAt(last.start - 1) === '.') add(head.start, beforeLast.end);
  }
  let first = 0;
  for (let i = 1; i <= parts.length; i += 1) {
    const left = parts[i - 1];
    const right = parts[i];
    if (left !== undefined && right !== undefined) {
      if (/^[_.:',;]+$/u.test(name.slice(left.end, right.start))) continue;
    }
    const run = parts.slice(first, i);
    run.forEach((from, s) => {
      run.forEach((to, e) => {
        if (e > s && (run.length <= 6 || s === 0 || e === run.length - 1)) add(from.start, to.end);
      });
    });
    first = i;
  }
  return forms;
}

/**
 * M4 (T15): the ranges of a name to mark, as the node marks them: every token of the name cut
 * (`searchTokens`), uncut (`joinedTokens`) or of one of its forms (`nameForms`) that is one of the
 * query's words, merged into ascending ranges that neither overlap nor touch.
 */
function nameHighlights(name: string, words: ReadonlySet<string>): Json[] {
  const formTokens = nameForms(name).flatMap(({ start, end }) =>
    joinedTokens(name.slice(start, end)).map((t) => ({
      text: t.text,
      start: t.start + start,
      end: t.end + start,
    })),
  );
  const spans = [...searchTokens(name), ...joinedTokens(name), ...formTokens]
    .filter((t) => words.has(t.text))
    .sort((a, b) => a.start - b.start || a.end - b.end);
  const merged: { start: number; end: number }[] = [];
  for (const span of spans) {
    const last = merged.at(-1);
    if (last !== undefined && span.start <= last.end) last.end = Math.max(last.end, span.end);
    else merged.push({ start: span.start, end: span.end });
  }
  return merged;
}

/** "Sorgu metni" (P10): quoted phrases and plain terms; an unclosed quote closes at the end. */
function parseSearchQuery(q: string): { groups: string[][]; terms: number } {
  const groups: string[][] = [];
  let terms = 0;
  q.split('"').forEach((part, index) => {
    const words = part.split(/\s+/u).filter((word) => word !== '');
    terms += words.length;
    if (words.length === 0) return;
    if (index % 2 === 1) groups.push(words);
    else for (const word of words) groups.push([word]);
  });
  return { groups, terms };
}

class RequestError extends Error {
  /** M4: an HTTP answer of its own (a code without a WebSocket twin, "Dosya hata kodları (M4)"). */
  http?: { status: number; title: string; code: string };
  constructor(
    readonly code: ErrorCodeJson,
    message: string,
    readonly retryAfterMs?: number,
  ) {
    super(message);
  }
}

/** M4: an HTTP-only refusal of the upload and download routes. */
function httpError(status: number, code: string, message: string): RequestError {
  const error = new RequestError('ERROR_CODE_INVALID_FRAME', message);
  const titles: Record<number, string> = {
    400: 'Bad Request',
    403: 'Forbidden',
    404: 'Not Found',
    409: 'Conflict',
    410: 'Gone',
    416: 'Range Not Satisfiable',
    422: 'Unprocessable Entity',
    503: 'Service Unavailable',
  };
  error.http = { status, title: titles[status] ?? 'Error', code };
  return error;
}

const HTTP_OF: Partial<Record<ErrorCodeJson, { status: number; title: string; code: string }>> = {
  ERROR_CODE_UNAUTHENTICATED: { status: 401, title: 'Unauthorized', code: 'unauthenticated' },
  ERROR_CODE_INVALID_FRAME: { status: 400, title: 'Bad Request', code: 'bad_request' },
  ERROR_CODE_FORBIDDEN: { status: 403, title: 'Forbidden', code: 'forbidden' },
  ERROR_CODE_NOT_FOUND: { status: 404, title: 'Not Found', code: 'not_found' },
  ERROR_CODE_CONFLICT: { status: 409, title: 'Conflict', code: 'conflict' },
  ERROR_CODE_LIMIT_EXCEEDED: { status: 422, title: 'Unprocessable Entity', code: 'limit_exceeded' },
  ERROR_CODE_RATE_LIMITED: { status: 429, title: 'Too Many Requests', code: 'rate_limited' },
  ERROR_CODE_UNAVAILABLE: { status: 503, title: 'Service Unavailable', code: 'unavailable' },
  ERROR_CODE_INTERNAL: { status: 500, title: 'Internal Server Error', code: 'internal' },
};

const badRequest = (message: string): RequestError =>
  new RequestError('ERROR_CODE_INVALID_FRAME', message);
const notFound = (message = NOT_FOUND_MESSAGE): RequestError =>
  new RequestError('ERROR_CODE_NOT_FOUND', message);
const forbidden = (message: string): RequestError =>
  new RequestError('ERROR_CODE_FORBIDDEN', message);
const limitExceeded = (message: string): RequestError =>
  new RequestError('ERROR_CODE_LIMIT_EXCEEDED', message);

/** The ids a seeded flow refers to by name. */
export interface ReferenceSeedIds {
  users: Map<string, string>;
  teams: Map<string, string>;
  conversations: Map<string, string>;
  messages: Map<string, string>;
}

export class ReferenceServer {
  readonly limits: ReferenceLimits;
  private readonly users = new Map<string, RefUser>(); // id → user
  private readonly devUsers = new Map<string, string>(); // name → id
  private readonly sessions = new Map<string, Session>(); // token → session
  private readonly conversations = new Map<string, RefConversation>();
  private readonly teams = new Map<string, RefTeam>();
  private readonly dmIndex = new Map<string, string>();
  /** `${creatorId}|${requestId}` → group id (POST /conversations/group idempotency, T10). */
  private readonly groupByRequestId = new Map<string, string>();
  /** `${creatorId}|${requestId}` → team id (POST /teams, same rule). */
  private readonly teamByRequestId = new Map<string, string>();
  /** `${creatorId}|${requestId}` → channel id (POST /teams/{id}/channels, same rule). */
  private readonly channelByRequestId = new Map<string, string>();
  private readonly byClientMsgId = new Map<string, RefMessage>();
  private readonly connections = new Map<number, RefConnection>();
  private readonly buckets = new Map<string, { tokens: number; at: number }>();
  /** Users whose next request that reaches the store fails with UNAVAILABLE (test hook). */
  private readonly unavailable = new Set<string>();
  /** Users whose next WebSocket request is answered with this error code (test hook). */
  private readonly rejectNext = new Map<string, Rejection>();
  /** Users whose next send is written with this `MessageKind` name (test hook). */
  private readonly nextKind = new Map<string, string>();
  /** Org admins (`Yanki:Teams:CreateRestrictedToAdmins`). */
  private readonly orgAdmins = new Set<string>();
  /** M4: every upload, in the order opened. */
  private readonly uploads = new Map<string, RefUpload>();
  /** M4: the file policy (docs/protocol.md "Dosya yönetimi (M4)"). */
  readonly filePolicy: ReferenceFilePolicy;
  /** M4 test hook: the file share cannot be reached (`503 unavailable` on the file routes). */
  shareUnavailable = false;
  private nextConnectionId = 1;
  private joinCounter = 0;
  private draining = false;
  /** The clock every timestamp and bucket reads (never the wall clock). */
  readonly now: () => number;
  /** The id source of everything this server mints. */
  readonly newId: () => string;
  /**
   * The feature level this node announces and implements. 4 is M4, 3 is M3 (a node of the previous
   * build: no M4 field in `Welcome`, no file route). Below 3 the node is an M2 node
   * (docs/protocol.md "Duyuru ve sürüm uyumu (T8)", "M3 sunucusu, M2 istemcisi" read backwards):
   * Welcome carries no feature level and no M3 limit; EditMessage, AddReaction and RemoveReaction
   * are unknown bodies (`INVALID_FRAME`, the connection stays open); a SendMessage's `parentId` and
   * `mentions` are ignored (a root without mentions is written); deletion follows the M2 rule
   * (sender only, no archive step); the M3 HTTP endpoints do not exist (404); no M3 field is
   * written on a message, a sync row or a page, and no M3 hint is sent. The store keeps its M3
   * state, so raising the level again shows it again. Change it with {@link setFeatureLevel}; a
   * real node changes its level only by restarting, so callers drop the connections too.
   */
  featureLevel: number;
  /** `lineage` of `/sync`: a test that restores the store gives another value, `undefined` an older server. */
  lineage: string | undefined = 'reference';
  private readonly allowDeleteOwnMessage: boolean;
  private readonly createTeamsRestrictedToAdmins: boolean;
  private readonly liveThread: () => boolean;
  private readonly lossAuditEnabled: boolean;
  /** M5: the calls (docs/protocol.md "M5: aramalar, toplantılar, push"). */
  readonly calls: ReferenceCalls;
  /** M5: the devices and web push subscriptions ("Cihazlar ve web push (T15)"). */
  readonly push = new ReferencePush();
  /** The session token of the HTTP request being routed (a call's seat remembers it, P1). */
  private httpToken = '';

  constructor(limits: Partial<ReferenceLimits> = {}, options: ReferenceServerOptions = {}) {
    this.limits = { ...DEFAULT_REFERENCE_LIMITS, ...limits };
    this.now = options.now ?? ((): number => DEFAULT_CLOCK_START_MS);
    this.newId = createIdSource(options.seed ?? 1, this.now);
    this.featureLevel = options.featureLevel ?? REFERENCE_FEATURE_LEVEL;
    this.allowDeleteOwnMessage = options.allowDeleteOwnMessage ?? true;
    this.createTeamsRestrictedToAdmins = options.createTeamsRestrictedToAdmins ?? false;
    this.liveThread = options.liveThread ?? ((): boolean => false);
    this.lossAuditEnabled = options.lossAuditEnabled ?? false;
    this.calls = new ReferenceCalls(
      {
        now: () => this.now(),
        newId: () => this.newId(),
        limits: this.limits,
        conversationOf: (conversationId, userId) => {
          const conversation = this.conversations.get(conversationId);
          if (conversation?.members.has(userId) !== true) return undefined;
          return {
            type: conversation.type,
            archived: conversation.archived,
            memberIds: [...conversation.members.keys()],
          };
        },
        memberIds: (conversationId) => [
          ...(this.conversations.get(conversationId)?.members.keys() ?? []),
        ],
        hint: (frame, userIds) => {
          this.publishHint(frame, userIds);
        },
        writeCard: (conversationId, senderId, card) => {
          this.writeCallCard(conversationId, senderId, card);
        },
        takeStartToken: (userId) => {
          this.takeToken(
            `callStart|${userId}`,
            this.limits.userCallStartBurst,
            this.limits.userCallStartPerMinute / 60,
            'Call start rate exceeded.',
          );
        },
      },
      options.mediaNodes,
    );
    this.filePolicy = {
      maxFileBytes: 100 * 1024 * 1024,
      blockedExtensions: DEFAULT_BLOCKED_EXTENSIONS,
      unscannedDownloadAllowed: false,
      ...options.filePolicy,
    };
  }

  /** The node speaks M4 (feature level ≥ 4). */
  /** The node speaks M5 (feature level ≥ 5): calls and meetings. */
  private get m5(): boolean {
    return this.featureLevel >= FEATURE_LEVEL_M5;
  }

  private get m4(): boolean {
    return this.featureLevel >= FEATURE_LEVEL_M4;
  }

  /** The node speaks M3 (feature level ≥ 3). The one switch every M3 behaviour checks. */
  private get m3(): boolean {
    return this.featureLevel >= FEATURE_LEVEL_M3;
  }

  /** Change the announced and implemented feature level (an upgrade or a rollback). */
  setFeatureLevel(level: number): void {
    if (!Number.isInteger(level) || level < 0) throw new Error('feature level must be >= 0');
    this.featureLevel = level;
  }

  /**
   * Test oracle: `userId`'s emojis on a message, in summary order (`[]` when none or when the
   * message is unknown). No membership or visibility check: callers ask about what they listed.
   */
  ownReactions(userId: string, messageId: string): string[] {
    for (const conversation of this.conversations.values()) {
      const message = conversation.messages.find((m) => m.id === messageId);
      if (message !== undefined) return this.ownEmojis(message, userId);
    }
    return [];
  }

  /** Make `userId` an org admin (it may create teams when creation is restricted). */
  setOrgAdmin(userId: string, admin = true): void {
    if (admin) this.orgAdmins.add(userId);
    else this.orgAdmins.delete(userId);
  }

  /**
   * The next WebSocket request of `userId` (one with a rid) is answered with `Error{code, rid}`
   * without touching state. The real server writes enum values by name, so an unknown error code
   * (P1, "Bilinmeyen `ErrorCode`") reaches a client as a name no `ErrorCode` has (for example
   * `ERROR_CODE_FROM_THE_FUTURE`); a number stays possible for a test that wants that form. With
   * `kind`, only the next request with that body case is refused; requests of other kinds pass
   * untouched (a client's automatic `MarkRead` or `Focus` does not take a rejection meant for an
   * edit).
   */
  rejectNextRequest(
    userId: string,
    code: ErrorCodeJson | `ERROR_CODE_${string}` | number,
    kind?: RequestKind,
  ): void {
    const rejection: Rejection = { code };
    if (kind !== undefined) rejection.kind = kind;
    this.rejectNext.set(userId, rejection);
  }

  /**
   * The next message `userId` sends is written with the `MessageKind` name `kind`, as a newer node
   * would write a kind this client does not know (P1, "Mesaj nesnesinin M3 alanları": the client
   * shows it as unsupported). Written by name on every read of the message at feature level 3.
   */
  setNextMessageKind(userId: string, kind: string): void {
    this.nextKind.set(userId, kind);
  }

  /** Build a server configured with a flow's `limits`. */
  static forFlow(fixture: FlowFixture): ReferenceServer {
    const limits: Partial<ReferenceLimits> = {};
    for (const [key, value] of Object.entries(fixture.limits) as [FlowLimitKey, number][]) {
      limits[key] = value;
    }
    // M4 (docs/m4-plan.md T14): a flow that names its level is served at that level, so a frozen
    // flow keeps its bytes when the default level moves; a flow without one gets the default.
    return new ReferenceServer(
      limits,
      fixture.featureLevel > 0 ? { featureLevel: fixture.featureLevel } : {},
    );
  }

  // ---------------------------------------------------------------------------------------
  // Seeding and identities
  // ---------------------------------------------------------------------------------------

  addUser(name: string, info?: FlowSeedUserInfo): string {
    const id = this.newId();
    const user: RefUser = {
      id,
      name,
      displayName: info?.displayName ?? name,
      active: info?.active ?? true,
    };
    const upn = info === undefined ? `${name}@corp.example` : info.upn;
    if (upn !== '') user.upn = upn;
    this.users.set(id, user);
    return id;
  }

  /** A fresh session token for `userId` (each actor gets its own session). */
  issueToken(userId: string): string {
    const token = `ref-${this.newId()}`;
    this.sessions.set(token, { userId, revoked: false, pauseNextReplay: 'none' });
    return token;
  }

  /**
   * The next Hello authenticated with `token` holds its replay until {@link resumeReplay}:
   * `before-read` before the first read (`pause-replay`), `after-bound` after the first
   * replayed conversation's bounds are read and before its first frame
   * (`pause-replay-after-bound`).
   */
  pauseReplay(token: string, at: 'before-read' | 'after-bound' = 'before-read'): void {
    const session = this.sessions.get(token);
    if (session === undefined) throw new Error('pause-replay: unknown token');
    session.pauseNextReplay = at;
  }

  /**
   * `unavailable-next` ("M3 ekleri"): the next request of the token's user that reaches the
   * store (WS or HTTP) fails with UNAVAILABLE / 503 without touching state.
   */
  unavailableNext(token: string): void {
    const session = this.sessions.get(token);
    if (session === undefined) throw new Error('unavailable-next: unknown token');
    this.unavailable.add(session.userId);
  }

  seed(fixture: FlowFixture): ReferenceSeedIds {
    const ids: ReferenceSeedIds = {
      users: new Map(),
      teams: new Map(),
      conversations: new Map(),
      messages: new Map(),
    };
    for (const name of fixture.seed.users)
      ids.users.set(name, this.addUser(name, fixture.seed.userInfo[name]));
    const userId = (name: string): string => {
      const id = ids.users.get(name);
      if (id === undefined) throw new Error(`seed: unknown user ${name}`);
      return id;
    };
    for (const seedTeam of fixture.seed.teams) {
      const team: RefTeam = {
        id: this.newId(),
        name: seedTeam.name,
        members: new Map(),
        generalId: '',
      };
      for (const member of seedTeam.members) {
        this.joinCounter += 1;
        team.members.set(userId(member.user), { role: member.role, joinOrder: this.joinCounter });
      }
      this.teams.set(team.id, team);
      ids.teams.set(team.name, team.id);
    }
    for (const seed of fixture.seed.conversations) this.seedConversation(seed, ids, userId);
    return ids;
  }

  private seedConversation(
    seed: FlowSeedConversation,
    ids: ReferenceSeedIds,
    userId: (name: string) => string,
  ): void {
    const conversation = this.createConversation(seed.type, seed.title);
    if (seed.type === 'dm') {
      const [a, b] = seed.members.map((m) => userId(m.user));
      if (a === undefined || b === undefined) throw new Error('seed: a dm needs two members');
      conversation.dmPeers = [a, b];
      this.dmIndex.set(this.dmKey(a, b), conversation.id);
    }
    if (seed.team !== undefined) {
      const teamId = ids.teams.get(seed.team);
      const team = teamId === undefined ? undefined : this.teams.get(teamId);
      if (team === undefined) throw new Error(`seed: unknown team ${seed.team}`);
      conversation.teamId = team.id;
      conversation.visibility = seed.visibility ?? 'public';
      if (seed.general === true) {
        conversation.general = true;
        team.generalId = conversation.id;
      }
    }
    if (seed.topic !== undefined) conversation.topic = seed.topic;
    for (const member of seed.members) {
      const role: Role = member.role ?? (member.user === seed.owner ? 'owner' : 'member');
      const added = this.addMember(
        conversation,
        userId(member.user),
        role,
        member.visibleFromSeq ?? 1,
      );
      if (member.muted === true) added.muted = true;
      if (member.notifyLevel !== undefined) added.notifyLevel = member.notifyLevel;
    }
    conversation.membersRev = 1;
    ids.conversations.set(seed.name, conversation.id);
    for (const batch of seed.messages) {
      for (let i = 0; i < batch.count; i += 1) {
        const seq = conversation.lastSeq + 1;
        const options: AppendOptions = {
          mentions: {
            userIds: (batch.mentions ?? []).map(userId),
            everyone: batch.everyone === true,
          },
        };
        if (batch.parent !== undefined) {
          const root = conversation.messages[batch.parent - 1];
          if (root === undefined) throw new Error('seed: parent seq out of range');
          options.parentId = root.id;
        }
        if (batch.ageSeconds !== undefined)
          options.createdAt = this.now() - batch.ageSeconds * 1000;
        const message = this.appendMessage(
          conversation,
          userId(batch.sender),
          this.newId(),
          `seed ${seq.toString()}`,
          '',
          options,
        );
        ids.messages.set(`${seed.name}:${seq.toString()}`, message.id);
      }
    }
    for (const reaction of seed.reactions) {
      const message = this.seededMessage(conversation, reaction.seq);
      this.applyReaction(conversation, message, userId(reaction.user), reaction.emoji, true);
    }
    for (const edit of seed.edits) {
      const message = this.seededMessage(conversation, edit.seq);
      this.applyEdit(conversation, message, edit.body, message.mentions);
    }
    for (const seq of seed.deleted) {
      this.deleteMessage(conversation, this.seededMessage(conversation, seq), false);
    }
    for (const [name, seq] of Object.entries(seed.lastRead)) {
      const member = conversation.members.get(userId(name));
      if (member !== undefined) this.applyRead(conversation, member, seq);
    }
    if (seed.archived === true) conversation.archived = true;
  }

  private seededMessage(conversation: RefConversation, seq: number): RefMessage {
    const message = conversation.messages[seq - 1];
    if (message === undefined) throw new Error('seed: seq out of range');
    return message;
  }

  private createConversation(type: ConversationType, title?: string): RefConversation {
    const conversation: RefConversation = {
      id: this.newId(),
      type,
      lastSeq: 0,
      lastRev: 0,
      membersRev: 0,
      messages: [],
      members: new Map(),
      general: false,
      archived: false,
    };
    if (title !== undefined) conversation.title = title;
    this.conversations.set(conversation.id, conversation);
    return conversation;
  }

  private addMember(
    conversation: RefConversation,
    userId: string,
    role: Role,
    visibleFromSeq: number,
    lastReadSeq = visibleFromSeq - 1,
  ): RefMember {
    this.joinCounter += 1;
    const member: RefMember = {
      userId,
      role,
      visibleFromSeq,
      lastReadSeq,
      joinOrder: this.joinCounter,
      mentionCount: 0,
      muted: false,
      notifyLevel: 'all',
      joinedAt: this.now(),
    };
    conversation.members.set(userId, member);
    return member;
  }

  /**
   * The write of a send ("Gönderim (M3)" step 9): a new seq; a root moves the sender's cursor and
   * resets its mention counter, a reply updates the root's summary instead; listed current
   * members (not the sender) get +1 mention; `everyone` writes lastEveryoneSeq.
   */
  private appendMessage(
    conversation: RefConversation,
    senderId: string,
    clientMsgId: string,
    body: string,
    metadata: string,
    options: AppendOptions = {},
  ): RefMessage {
    conversation.lastSeq += 1;
    const now = options.createdAt ?? this.now();
    const message: RefMessage = {
      id: this.newId(),
      conversationId: conversation.id,
      seq: conversation.lastSeq,
      rev: 0,
      senderId,
      clientMsgId,
      body,
      metadata,
      createdAt: now,
      mentions: options.mentions ?? { userIds: [], everyone: false },
      reactions: [],
      reactors: new Map(),
      deletedByModerator: false,
      replyCount: 0,
      lastReplySeq: 0,
    };
    if (options.parentId !== undefined) message.parentId = options.parentId;
    conversation.messages.push(message);
    conversation.lastMessageAt = now;
    this.byClientMsgId.set(`${senderId}|${clientMsgId}`, message);
    if (message.parentId !== undefined) {
      const root = conversation.messages.find((m) => m.id === message.parentId);
      if (root !== undefined) {
        root.replyCount += 1;
        root.lastReplySeq = message.seq;
        root.lastReplyAt = message.createdAt;
      }
    } else {
      const sender = conversation.members.get(senderId);
      if (sender !== undefined) {
        sender.lastReadSeq = Math.max(sender.lastReadSeq, message.seq);
        sender.mentionCount = 0;
      }
    }
    for (const id of message.mentions.userIds) {
      const member = conversation.members.get(id);
      if (member !== undefined && id !== senderId) member.mentionCount += 1;
    }
    if (message.mentions.everyone) conversation.lastEveryoneSeq = message.seq;
    return message;
  }

  private nextRev(conversation: RefConversation, message: RefMessage): void {
    conversation.lastRev += 1;
    message.rev = conversation.lastRev;
  }

  private deleteMessage(
    conversation: RefConversation,
    message: RefMessage,
    byModerator: boolean,
  ): void {
    this.nextRev(conversation, message);
    message.body = '';
    message.metadata = '';
    message.mentions = { userIds: [], everyone: false };
    message.reactions = [];
    message.reactors = new Map();
    delete message.editedAt;
    message.deletedAt = this.now();
    // M5: a deleted call card keeps its kind and loses its card ("Arama kartı", Mesaj işlemleri).
    delete message.call;
    if (byModerator) message.deletedByModerator = true;
  }

  private applyEdit(
    conversation: RefConversation,
    message: RefMessage,
    body: string,
    mentions: { userIds: string[]; everyone: boolean },
  ): void {
    this.nextRev(conversation, message);
    message.body = body;
    message.mentions = mentions;
    message.editedAt = this.now();
  }

  /** Add or remove one reaction and update the bounded summary ("Reaksiyon (T3)", Özet). */
  private applyReaction(
    conversation: RefConversation,
    message: RefMessage,
    userId: string,
    emoji: string,
    add: boolean,
  ): void {
    this.nextRev(conversation, message);
    message.reactions = this.reactionSummary(message, userId, emoji, add);
    const reactors = message.reactors.get(emoji) ?? [];
    if (add) {
      message.reactors.set(emoji, [...reactors, userId]);
    } else {
      const rest = reactors.filter((id) => id !== userId);
      if (rest.length === 0) message.reactors.delete(emoji);
      else message.reactors.set(emoji, rest);
    }
  }

  /**
   * The summary after one change, computed from the summary and the change alone (T3): a new emoji
   * goes last; an id is listed while its entry has fewer than 5 and the summary fewer than 20; a
   * removed id leaves its place empty; an entry at count 0 leaves.
   */
  private reactionSummary(
    message: RefMessage,
    userId: string,
    emoji: string,
    add: boolean,
  ): RefReactionGroup[] {
    const groups = message.reactions.map((g) => ({ ...g, userIds: [...g.userIds] }));
    if (add) {
      let group = groups.find((g) => g.emoji === emoji);
      if (group === undefined) {
        group = { emoji, count: 0, userIds: [] };
        groups.push(group);
      }
      const listed = groups.reduce((n, g) => n + g.userIds.length, 0);
      group.count += 1;
      if (group.userIds.length < SUMMARY_IDS_PER_ENTRY && listed < SUMMARY_IDS_TOTAL)
        group.userIds.push(userId);
      return groups;
    }
    const group = groups.find((g) => g.emoji === emoji);
    if (group === undefined) return groups;
    group.count -= 1;
    group.userIds = group.userIds.filter((id) => id !== userId);
    return group.count <= 0 ? groups.filter((g) => g !== group) : groups;
  }

  /** A message as a send would store it, for the size check before anything is allocated. */
  private draftMessage(
    senderId: string,
    conversationId: string,
    clientMsgId: string,
    body: string,
    metadata: string,
    mentions: { userIds: string[]; everyone: boolean },
  ): RefMessage {
    return {
      id: NIL,
      conversationId,
      seq: Number.MAX_SAFE_INTEGER,
      rev: 0,
      senderId,
      clientMsgId,
      body,
      metadata,
      createdAt: this.now(),
      mentions,
      reactions: [],
      reactors: new Map(),
      deletedByModerator: false,
      replyCount: 0,
      lastReplySeq: 0,
    };
  }

  /**
   * Whether the event of `message` fits one frame (`maxFrameBytes`), measured the largest way it
   * is ever sent: read from the store (thread summary included) on the rebroadcast path.
   */
  private fitsFrame(
    kind: 'messageAppended' | 'messageChanged',
    message: RefMessage,
    attachmentCount = message.attachments?.length ?? 0,
  ): boolean {
    // M4: the attachments count by the contract's worst-case term, not by their actual text.
    const bare: RefMessage = { ...message };
    delete bare.attachments;
    const text = JSON.stringify({
      id: NIL,
      [kind]: { message: this.messageJson(bare, true), path: 'DELIVERY_PATH_REBROADCAST' },
    });
    return (
      new TextEncoder().encode(text).length + attachmentListBytes(attachmentCount) <=
      this.limits.maxFrameBytes
    );
  }

  /** The caller's emojis on a message, in summary order. */
  private ownEmojis(message: RefMessage, userId: string): string[] {
    return message.reactions
      .map((g) => g.emoji)
      .filter((emoji) => message.reactors.get(emoji)?.includes(userId) === true);
  }

  /** MarkRead semantics: never backwards, clipped at lastSeq; reaching lastSeq resets the counter. */
  private applyRead(conversation: RefConversation, member: RefMember, seq: number): boolean {
    const next = Math.max(member.lastReadSeq, Math.min(seq, conversation.lastSeq));
    const increased = next > member.lastReadSeq;
    member.lastReadSeq = next;
    if (next >= conversation.lastSeq) member.mentionCount = 0;
    return increased;
  }

  private dmKey(a: string, b: string): string {
    return canonicalCompare(a, b) <= 0 ? `${a}|${b}` : `${b}|${a}`;
  }

  // ---------------------------------------------------------------------------------------
  // Connections
  // ---------------------------------------------------------------------------------------

  connect(): number {
    const connection: RefConnection = {
      id: this.nextConnectionId,
      out: [],
      state: 'new',
      focus: new Set(),
      subscriptions: [],
      lastTypingAt: Number.NEGATIVE_INFINITY,
    };
    this.nextConnectionId += 1;
    this.connections.set(connection.id, connection);
    if (this.draining) this.close(connection, 1013, 'draining');
    return connection.id;
  }

  /** Next queued item of a connection, or `undefined` when nothing is queued. */
  take(connectionId: number): ReferenceOutbound | undefined {
    return this.connection(connectionId).out.shift();
  }

  /** Whether the connection is authenticated and not closed. */
  isOpen(connectionId: number): boolean {
    return this.connections.get(connectionId)?.state === 'open';
  }

  /** The client dropped the connection without a close handshake. */
  drop(connectionId: number): void {
    const connection = this.connection(connectionId);
    if (connection.state === 'closed') return;
    this.markClosed(connection);
  }

  private connection(connectionId: number): RefConnection {
    const connection = this.connections.get(connectionId);
    if (connection === undefined) throw new Error(`unknown connection ${connectionId.toString()}`);
    return connection;
  }

  private emit(connection: RefConnection, frame: Json): void {
    if (connection.state === 'closed') return;
    connection.out.push({ frame: this.canonical(frame) });
  }

  private emitShared(connection: RefConnection, frame: ServerFrameJson): void {
    if (connection.state === 'closed') return;
    connection.out.push({ frame });
  }

  /**
   * Validate a server frame against the schema and return its canonical proto3 JSON. An enum name
   * this schema does not know (a newer node's error code or message kind, set by a test hook) is
   * left out of the validation and written back by name, as the server writes enums.
   */
  private canonical(frame: Json): ServerFrameJson {
    const withId: Json = { id: this.newId(), ...frame };
    const restore: ((out: Json) => void)[] = [];
    const error = withId.error as Json | undefined;
    if (typeof error?.code === 'string' && !ERROR_CODE_NAMES.has(error.code)) {
      const code = error.code;
      withId.error = { ...error, code: 0 };
      restore.push((out) => {
        (out.error as Json).code = code;
      });
    }
    for (const key of ['messageAppended', 'messageChanged'] as const) {
      const body = withId[key] as Json | undefined;
      const message = body?.message as Json | undefined;
      if (body === undefined || message === undefined) continue;
      if (typeof message.kind !== 'string' || MESSAGE_KIND_NAMES.has(message.kind)) continue;
      const kind = message.kind;
      const rest = { ...message };
      delete rest.kind;
      withId[key] = { ...body, message: rest };
      restore.push((out) => {
        ((out[key] as Json).message as Json).kind = kind;
      });
    }
    const parsed = fromJson(ServerFrameSchema, withId as JsonValue, {
      ignoreUnknownFields: false,
    });
    const out = toJson(ServerFrameSchema, parsed);
    for (const put of restore) put(out);
    return out;
  }

  private close(connection: RefConnection, code: number, reason: string): void {
    if (connection.state === 'closed') return;
    connection.out.push({ close: { code, reason } });
    this.markClosed(connection);
  }

  private markClosed(connection: RefConnection): void {
    const wasOpen = connection.state === 'open';
    connection.state = 'closed';
    if (wasOpen && connection.userId !== undefined) {
      const userId = connection.userId;
      if (!this.isOnline(userId)) this.presenceTransition(userId, 'PRESENCE_STATUS_OFFLINE');
    }
  }

  private openConnections(): RefConnection[] {
    return [...this.connections.values()].filter((c) => c.state === 'open');
  }

  private connectionsOf(userId: string): RefConnection[] {
    return this.openConnections().filter((c) => c.userId === userId);
  }

  private isOnline(userId: string): boolean {
    return this.connectionsOf(userId).length > 0;
  }

  private error(
    connection: RefConnection,
    code: ErrorCodeJson,
    rid: string | undefined,
    message: string,
    retryAfterMs?: number,
  ): void {
    const error: Json = { code, message };
    if (rid !== undefined && rid !== '') error.rid = rid;
    if (retryAfterMs !== undefined) error.retryAfterMs = retryAfterMs;
    this.emit(connection, { error });
  }

  // ---------------------------------------------------------------------------------------
  // Server actions
  // ---------------------------------------------------------------------------------------

  drain(): void {
    this.draining = true;
    for (const connection of this.openConnections()) {
      this.emit(connection, { reconnect: { delayMs: 10_000, reason: 'draining' } });
      this.close(connection, 1001, 'draining');
    }
  }

  revokeSession(connectionId: number): void {
    const connection = this.connection(connectionId);
    if (connection.token !== undefined) this.endSession(connection.token);
    else this.closeSession(connection.token);
  }

  /**
   * A session ends (revocation, sign-out): it authenticates nothing from now on; M5: the server
   * takes its seats out of their calls (P1) and its web push subscriptions go with it (T15 b).
   */
  private endSession(token: string): void {
    const session = this.sessions.get(token);
    if (session !== undefined) session.revoked = true;
    if (this.m5) this.calls.sessionEnded(token);
    this.push.removeForSession(token);
    this.closeSession(token);
  }

  private closeSession(token: string | undefined): void {
    for (const other of this.openConnections().filter((c) => c.token === token)) {
      this.emit(other, {
        error: { code: 'ERROR_CODE_UNAUTHENTICATED', message: 'The session has been revoked.' },
      });
      this.close(other, 1008, 'Unauthenticated');
    }
  }

  resumeReplay(token: string): void {
    const connection = this.openConnections().find(
      (c) => c.token === token && c.replay?.paused === true,
    );
    if (connection?.replay === undefined)
      throw new Error('resume-replay: no paused replay for this actor');
    connection.replay.paused = false;
    this.runReplay(connection, connection.replay);
  }

  /** The store-access point of a request: consumes a pending `unavailable-next`. */
  private reachStore(userId: string): void {
    if (this.unavailable.delete(userId)) {
      throw new RequestError('ERROR_CODE_UNAVAILABLE', 'The back end is temporarily unavailable.');
    }
  }

  // ---------------------------------------------------------------------------------------
  // Inbound frames
  // ---------------------------------------------------------------------------------------

  receive(connectionId: number, text: string): void {
    const connection = this.connection(connectionId);
    if (connection.state === 'closed') return;
    let frame: ClientFrameJson;
    try {
      const parsed = fromJson(ClientFrameSchema, JSON.parse(text) as JsonValue, {
        ignoreUnknownFields: true,
      });
      frame = toJson(ClientFrameSchema, parsed);
    } catch {
      this.error(
        connection,
        'ERROR_CODE_INVALID_FRAME',
        undefined,
        'The frame could not be parsed.',
      );
      this.close(connection, 1003, 'InvalidFrame');
      return;
    }
    const rid = frame.rid;
    if (connection.state === 'new') {
      if (frame.hello === undefined) {
        this.error(connection, 'ERROR_CODE_HELLO_REQUIRED', rid, 'Hello is required first.');
        this.close(connection, 1008, 'HelloRequired');
        return;
      }
      this.handshake(connection, frame);
      return;
    }
    if (frame.ping !== undefined) {
      this.emit(connection, { pong: { ts: frame.ping.ts ?? '0', serverTime: iso(this.now()) } });
      return;
    }
    if (frame.bye !== undefined) {
      this.close(connection, 1000, 'bye');
      return;
    }
    if (frame.hello !== undefined) {
      this.error(connection, 'ERROR_CODE_ALREADY_AUTHENTICATED', rid, 'Already authenticated.');
      return;
    }
    if (frame.typing !== undefined) {
      this.typing(connection, frame.typing.conversationId);
      return;
    }
    // An M2 node does not know the M3 request bodies: to it they are an unknown body ("Kodlama").
    const m3Request =
      frame.editMessage !== undefined ||
      frame.addReaction !== undefined ||
      frame.removeReaction !== undefined;
    const isRequest =
      frame.sendMessage !== undefined ||
      frame.deleteMessage !== undefined ||
      (m3Request && this.m3) ||
      frame.markRead !== undefined ||
      frame.focus !== undefined ||
      frame.presenceSubscribe !== undefined;
    if (!isRequest) {
      this.error(connection, 'ERROR_CODE_INVALID_FRAME', rid, 'Unknown frame body.');
      return;
    }
    if (rid === undefined || rid === '') {
      this.error(connection, 'ERROR_CODE_INVALID_FRAME', undefined, 'A request needs a rid.');
      return;
    }
    const rejected = this.rejectNext.get(connection.userId ?? '');
    if (
      rejected !== undefined &&
      (rejected.kind === undefined || frame[rejected.kind] !== undefined)
    ) {
      this.rejectNext.delete(connection.userId ?? '');
      this.error(connection, rejected.code as ErrorCodeJson, rid, 'Rejected by a test hook.');
      return;
    }
    try {
      if (frame.sendMessage !== undefined) this.sendMessage(connection, rid, frame.sendMessage);
      else if (frame.deleteMessage !== undefined)
        this.deleteMessageRequest(connection, rid, frame.deleteMessage);
      else if (frame.editMessage !== undefined)
        this.editMessage(connection, rid, frame.editMessage);
      else if (frame.addReaction !== undefined)
        this.reaction(connection, rid, frame.addReaction, true);
      else if (frame.removeReaction !== undefined)
        this.reaction(connection, rid, frame.removeReaction, false);
      else if (frame.markRead !== undefined) this.markRead(connection, rid, frame.markRead);
      else if (frame.focus !== undefined)
        this.focus(connection, rid, frame.focus.conversationIds ?? []);
      else if (frame.presenceSubscribe !== undefined)
        this.presenceSubscribe(connection, rid, frame.presenceSubscribe.userIds ?? []);
    } catch (caught) {
      if (!(caught instanceof RequestError)) throw caught;
      this.error(connection, caught.code, rid, caught.message, caught.retryAfterMs);
    }
  }

  private resolveToken(token: string | undefined): Session | null {
    if (token === undefined || token === '') return null;
    const session = this.sessions.get(token);
    if (session !== undefined) return session.revoked ? null : session;
    if (token.startsWith('dev:') && token.length > 4) {
      const name = token.slice(4);
      let userId = this.devUsers.get(name);
      if (userId === undefined) {
        userId = this.addUser(name);
        this.devUsers.set(name, userId);
      }
      const devSession: Session = { userId, revoked: false, pauseNextReplay: 'none' };
      this.sessions.set(token, devSession);
      return devSession;
    }
    return null;
  }

  /**
   * A rate as `Welcome.limits` announces it (P15 (c)): rounded up to a whole number, at least 1.
   * An unbounded rate (no bucket) is not announced (0).
   */
  private announced(value: number): number {
    return Number.isFinite(value) ? Math.max(1, Math.ceil(value)) : 0;
  }

  private handshake(connection: RefConnection, frame: ClientFrameJson): void {
    const hello = frame.hello ?? {};
    if (hello.protoVersion !== 1) {
      this.error(
        connection,
        'ERROR_CODE_PROTOCOL_VERSION_UNSUPPORTED',
        frame.rid,
        'Protocol version 1 is required.',
      );
      this.close(connection, 1002, 'ProtocolVersionUnsupported');
      return;
    }
    const session = this.resolveToken(hello.token);
    if (session === null) {
      this.error(connection, 'ERROR_CODE_UNAUTHENTICATED', frame.rid, 'The token was rejected.');
      this.close(connection, 1008, 'Unauthenticated');
      return;
    }
    const wasOnline = this.isOnline(session.userId);
    connection.state = 'open';
    connection.userId = session.userId;
    connection.token = hello.token ?? '';
    const limits: Json = {
      maxMetadataBytes: this.limits.maxMetadataBytes,
      maxFocus: this.limits.maxFocus,
      maxPresenceSubscriptions: this.limits.maxPresenceSubscriptions,
      maxResumeConversations: this.limits.maxResumeConversations,
    };
    if (this.m3) {
      // "Sınırlar ve hız (M3)": a level-3 node fills every M3 limit.
      limits.maxMentionsPerMessage = this.limits.maxMentionsPerMessage;
      limits.maxReactionsPerMessage = this.limits.maxReactionsPerMessage;
      limits.editWindowSeconds = this.limits.editWindowSeconds;
      limits.everyoneMaxMembers = this.limits.everyoneMaxMembers;
      limits.reactionsPerSecond = this.announced(this.limits.userReactionPerSecond);
      limits.reactionBurst = this.announced(this.limits.userReactionBurst);
      // Not a limit (T12): only `true` is written, so a node with the audit off sends what it did.
      if (this.lossAuditEnabled) limits.lossAuditEnabled = true;
    }
    if (this.m4) {
      // "Düzey 4 (T14)": the policy's file limit; `unscannedDownloadAllowed` only when true.
      limits.maxFileBytes = this.filePolicy.maxFileBytes;
      if (this.filePolicy.unscannedDownloadAllowed) limits.unscannedDownloadAllowed = true;
    }
    if (this.m5) {
      // "Düzey 5 (T16)", "Sınırlar (M5)": every M5 limit, and the two announcements when true.
      limits.ringSeconds = this.limits.ringSeconds;
      limits.ringMaxMembers = this.limits.ringMaxMembers;
      limits.maxCallParticipants = this.limits.maxCallParticipants;
      if (this.calls.configured) limits.callsEnabled = true;
      if (this.limits.webPushEnabled === 1) limits.webPushPublicKey = REFERENCE_WEB_PUSH_KEY;
    }
    if (this.limits.maxBodyLength > 0) limits.maxBodyLength = this.limits.maxBodyLength;
    const welcome: Json = {
      sessionId: this.newId(),
      userId: session.userId,
      nodeId: 'reference',
      serverTime: iso(this.now()),
      heartbeatIntervalMs: 25_000,
      serverVersion: 'reference',
      limits,
    };
    // An M2 node has no featureLevel (0); a node between 0 and 3 announces its own value.
    if (this.featureLevel > 0) welcome.featureLevel = this.featureLevel;
    this.emit(connection, { welcome });
    if (!wasOnline) this.presenceTransition(session.userId, 'PRESENCE_STATUS_ONLINE');
    const since = hello.since ?? {};
    const sinceRev = hello.sinceRev ?? {};
    if (Object.keys(since).length === 0 && Object.keys(sinceRev).length === 0) return;
    const pause = session.pauseNextReplay;
    session.pauseNextReplay = 'none';
    this.planReplay(connection, since, sinceRev, pause);
  }

  // ---------------------------------------------------------------------------------------
  // Resume (docs/protocol.md "Resume (M2)")
  // ---------------------------------------------------------------------------------------

  private planReplay(
    connection: RefConnection,
    since: Record<string, string | number>,
    sinceRev: Record<string, string | number>,
    pause: ReplayPause,
  ): void {
    const userId = connection.userId ?? '';
    // Keys are canonicalised before the union and the cap; within one map the lower value of
    // colliding keys counts; negative values count as 0.
    const plan = new Map<string, { since?: number; sinceRev?: number }>();
    const collect = (map: Record<string, string | number>, field: 'since' | 'sinceRev'): void => {
      for (const [key, raw] of Object.entries(map)) {
        const canonical = canonicalUuid(key) ?? `raw:${key}`;
        const value = Math.max(0, int64(raw) ?? 0);
        const item = plan.get(canonical) ?? {};
        const current = item[field];
        item[field] = current === undefined ? value : Math.min(current, value);
        plan.set(canonical, item);
      }
    };
    collect(since, 'since');
    collect(sinceRev, 'sinceRev');
    if (plan.size > this.limits.maxResumeConversations) {
      this.emit(connection, { resyncRequired: { full: true } });
      this.emit(connection, { replayComplete: {} });
      return;
    }
    const resync: string[] = [];
    const candidates: (ReplayEntry & { estimate: number })[] = [];
    for (const [key, item] of plan) {
      const conversation = key.startsWith('raw:') ? undefined : this.conversations.get(key);
      const member = conversation?.members.get(userId);
      if (conversation === undefined || member === undefined) continue; // silently skipped
      const inSince = item.since !== undefined;
      const inSinceRev = item.sinceRev !== undefined;
      const sinceSeq = item.since ?? 0;
      const sinceRevValue = item.sinceRev ?? 0;
      if (
        (inSince && sinceSeq > conversation.lastSeq) ||
        (inSinceRev && sinceRevValue > conversation.lastRev)
      ) {
        resync.push(conversation.id);
        continue;
      }
      const from = Math.max(sinceSeq, member.visibleFromSeq - 1);
      const estimate =
        (inSince ? conversation.lastSeq - from : 0) +
        (inSinceRev ? conversation.lastRev - sinceRevValue : 0);
      candidates.push({
        conversationId: conversation.id,
        inSince,
        inSinceRev,
        from,
        sinceRev: sinceRevValue,
        abandoned: false,
        estimate,
      });
    }
    candidates.sort(
      (a, b) => a.estimate - b.estimate || canonicalCompare(a.conversationId, b.conversationId),
    );
    const entries: ReplayEntry[] = [];
    let total = 0;
    let overflowed = false;
    for (const candidate of candidates) {
      if (
        overflowed ||
        candidate.estimate > this.limits.replayPerConversation ||
        total + candidate.estimate > this.limits.replayTotal
      ) {
        if (candidate.estimate <= this.limits.replayPerConversation) overflowed = true;
        resync.push(candidate.conversationId);
        continue;
      }
      total += candidate.estimate;
      const { estimate: _estimate, ...entry } = candidate;
      entries.push(entry);
    }
    if (resync.length > 0) {
      this.emit(connection, {
        resyncRequired: { conversationIds: [...resync].sort(canonicalCompare) },
      });
    }
    const state: ReplayState = {
      entries,
      gates: new Set(entries.map((e) => e.conversationId)),
      buffer: [],
      paused: pause === 'before-read',
      pauseAfterBound: pause === 'after-bound',
      next: 0,
      cursors: [],
    };
    connection.replay = state;
    if (!state.paused) this.runReplay(connection, state);
  }

  private runReplay(connection: RefConnection, state: ReplayState): void {
    const userId = connection.userId ?? '';
    for (; state.next < state.entries.length; state.next += 1) {
      const entry = state.entries[state.next];
      const conversation =
        entry === undefined ? undefined : this.conversations.get(entry.conversationId);
      const member = conversation?.members.get(userId);
      if (
        entry === undefined ||
        entry.abandoned ||
        conversation === undefined ||
        member === undefined
      ) {
        delete state.bound;
        continue;
      }
      // Both upper bounds are read in one statement when this conversation's replay starts.
      if (state.bound === undefined) {
        state.bound = { throughSeq: conversation.lastSeq, throughRev: conversation.lastRev };
        if (state.pauseAfterBound) {
          state.pauseAfterBound = false;
          state.paused = true;
          return;
        }
      }
      const { throughSeq, throughRev } = state.bound;
      delete state.bound;
      if (entry.inSince) {
        for (const message of conversation.messages) {
          if (message.seq > entry.from && message.seq <= throughSeq) {
            this.emit(connection, {
              messageAppended: {
                message: this.messageJson(message, true),
                path: 'DELIVERY_PATH_REPLAY',
              },
            });
          }
        }
      }
      if (entry.inSinceRev) {
        const changed = conversation.messages
          .filter(
            (m) => m.rev > entry.sinceRev && m.rev <= throughRev && m.seq >= member.visibleFromSeq,
          )
          .sort((a, b) => a.rev - b.rev);
        for (const message of changed) {
          this.emit(connection, {
            messageChanged: {
              message: this.messageJson(message, true),
              path: 'DELIVERY_PATH_REPLAY',
            },
          });
        }
      }
      // Open the gate: buffered events above the bound go out in order, the rest were in the
      // replay. A stream that is not replayed for this conversation has no bound.
      state.gates.delete(conversation.id);
      const pending = state.buffer.filter((b) => b.conversationId === conversation.id);
      state.buffer = state.buffer.filter((b) => b.conversationId !== conversation.id);
      for (const item of pending) {
        const keepSeq = item.seq !== undefined && (!entry.inSince || item.seq > throughSeq);
        const keepRev = item.rev !== undefined && (!entry.inSinceRev || item.rev > throughRev);
        if (keepSeq || keepRev) this.emitShared(connection, item.frame);
      }
      const cursor: Json = { conversationId: conversation.id };
      if (entry.inSince) cursor.throughSeq = throughSeq.toString();
      if (entry.inSinceRev) cursor.throughRev = throughRev.toString();
      state.cursors.push(cursor);
    }
    this.emit(connection, { replayComplete: { cursors: state.cursors } });
    delete connection.replay;
  }

  /** Deliver a message event to one connection, through the replay gate when it is closed. */
  private deliverMessageEvent(connection: RefConnection, event: BufferedEvent): void {
    const state = connection.replay;
    if (state?.gates.has(event.conversationId) !== true) {
      this.emitShared(connection, event.frame);
      return;
    }
    if (state.buffer.length < this.limits.replayLiveBufferCapacity) {
      state.buffer.push(event);
      return;
    }
    // Overflow: drop C's buffered events (and this one), abandon C's replay, open C's gate.
    state.buffer = state.buffer.filter((b) => b.conversationId !== event.conversationId);
    state.gates.delete(event.conversationId);
    for (const entry of state.entries)
      if (entry.conversationId === event.conversationId) entry.abandoned = true;
    this.emit(connection, { resyncRequired: { conversationIds: [event.conversationId] } });
  }

  // ---------------------------------------------------------------------------------------
  // Fan-out
  // ---------------------------------------------------------------------------------------

  /**
   * A ChatMessage. `withThread`: an object read from the store (pages, replay, rebroadcast)
   * carries a root's summary, `{}` without replies ("Thread (T1)"); live events carry it only
   * when {@link ReferenceServerOptions.liveThread} says so.
   */
  private messageJson(message: RefMessage, withThread: boolean): Json {
    const json: Json = {
      id: message.id,
      conversationId: message.conversationId,
      seq: message.seq.toString(),
      rev: message.rev.toString(),
      senderId: message.senderId,
      clientMsgId: message.clientMsgId,
      body: message.body,
      metadata: message.metadata,
      createdAt: iso(message.createdAt),
    };
    if (message.deletedAt !== undefined) json.deletedAt = iso(message.deletedAt);
    // An M2 node reads the columns it knows: the body an edit wrote, not the M3 fields.
    if (!this.m3) return json;
    if (message.parentId !== undefined) json.parentId = message.parentId;
    if (message.kind !== undefined) json.kind = message.kind;
    if (message.editedAt !== undefined) json.editedAt = iso(message.editedAt);
    if (message.mentions.userIds.length > 0 || message.mentions.everyone) {
      const mentions: MentionsJson = {};
      if (message.mentions.userIds.length > 0) mentions.userIds = [...message.mentions.userIds];
      if (message.mentions.everyone) mentions.everyone = true;
      json.mentions = mentions;
    }
    if (message.reactions.length > 0) {
      json.reactions = message.reactions.map((g) => ({
        emoji: g.emoji,
        count: g.count,
        userIds: [...g.userIds],
      }));
    }
    if (message.deletedByModerator) json.deletedByModerator = true;
    // M4: a deleted message carries no attachments ("Dosya mesajı (T10)", Silme).
    if (this.m4 && message.attachments !== undefined && message.deletedAt === undefined) {
      json.attachments = message.attachments.map((id) => this.attachmentJson(this.upload(id)));
    }
    // M5: the card of a call message ("Arama kartı"); a delete empties it.
    if (message.call !== undefined && message.deletedAt === undefined) json.call = message.call;
    if (withThread && message.parentId === undefined) {
      json.thread =
        message.replyCount === 0 || message.lastReplyAt === undefined
          ? {}
          : {
              replyCount: message.replyCount,
              lastReplySeq: message.lastReplySeq.toString(),
              lastReplyAt: iso(message.lastReplyAt),
            };
    }
    return json;
  }

  private publishMessage(
    conversation: RefConversation,
    message: RefMessage,
    kind: 'appended' | 'changed',
    path?: string,
  ): void {
    // A live root event carries its summary only when the {@link ReferenceServerOptions.liveThread}
    // choice says so; the rebroadcast path always does ("Thread (T1)").
    const withThread =
      path === 'DELIVERY_PATH_REBROADCAST' ||
      (path === undefined && this.m3 && message.parentId === undefined && this.liveThread());
    const body: Json = { message: this.messageJson(message, withThread) };
    if (path !== undefined) body.path = path;
    const frame = this.canonical(
      kind === 'appended' ? { messageAppended: body } : { messageChanged: body },
    );
    for (const connection of this.openConnections()) {
      const member =
        connection.userId === undefined ? undefined : conversation.members.get(connection.userId);
      if (member === undefined || message.seq < member.visibleFromSeq) continue;
      const event: BufferedEvent = { conversationId: conversation.id, frame };
      if (kind === 'appended') event.seq = message.seq;
      else event.rev = message.rev;
      this.deliverMessageEvent(connection, event);
    }
  }

  private publishMembership(
    conversation: RefConversation,
    added: string[],
    removed: string[],
  ): void {
    const frame = this.canonical({
      membershipChanged: {
        conversationId: conversation.id,
        membersRev: conversation.membersRev.toString(),
        addedUserIds: added,
        removedUserIds: removed,
      },
    });
    const recipients = new Set([...conversation.members.keys(), ...removed]);
    for (const connection of this.openConnections()) {
      if (connection.userId !== undefined && recipients.has(connection.userId))
        this.emitShared(connection, frame);
    }
  }

  /** A hint ("İpuçları (M3)"): one frame, to every open connection of the given users. */
  private publishHint(frame: Json, userIds: Iterable<string>): void {
    const shared = this.canonical(frame);
    const recipients = new Set(userIds);
    for (const connection of this.openConnections()) {
      if (connection.userId !== undefined && recipients.has(connection.userId))
        this.emitShared(connection, shared);
    }
  }

  private presenceTransition(
    userId: string,
    status: 'PRESENCE_STATUS_ONLINE' | 'PRESENCE_STATUS_OFFLINE',
  ): void {
    const subscribers = this.openConnections().filter((c) => c.subscriptions.includes(userId));
    if (subscribers.length === 0) return;
    const frame = this.canonical({ presenceUpdate: { entries: [{ userId, status }] } });
    for (const connection of subscribers) this.emitShared(connection, frame);
  }

  // ---------------------------------------------------------------------------------------
  // Requests
  // ---------------------------------------------------------------------------------------

  /** One token bucket per `key`; `perSecond` refills it. An infinite burst is no bucket. */
  private takeToken(key: string, burst: number, perSecond: number, message: string): void {
    if (!Number.isFinite(burst)) return;
    const now = this.now();
    const bucket = this.buckets.get(key) ?? { tokens: burst, at: now };
    bucket.tokens = Math.min(burst, bucket.tokens + ((now - bucket.at) / 1000) * perSecond);
    bucket.at = now;
    this.buckets.set(key, bucket);
    if (bucket.tokens < 1) {
      throw new RequestError(
        'ERROR_CODE_RATE_LIMITED',
        message,
        Math.max(1, Math.ceil(((1 - bucket.tokens) / perSecond) * 1000)),
      );
    }
    bucket.tokens -= 1;
  }

  private takeSendToken(userId: string): void {
    this.takeToken(
      `send|${userId}`,
      this.limits.userSendBurst,
      this.limits.userSendPerSecond,
      'Send rate exceeded.',
    );
  }

  private takeReactionToken(userId: string): void {
    this.takeToken(
      `reaction|${userId}`,
      this.limits.userReactionBurst,
      this.limits.userReactionPerSecond,
      'Reaction rate exceeded.',
    );
  }

  private takeCreateToken(userId: string): void {
    this.takeToken(
      `create|${userId}`,
      this.limits.userCreateBurst,
      this.limits.userCreatePerMinute / 60,
      'Creation rate exceeded.',
    );
  }

  private takeManageToken(userId: string): void {
    this.takeToken(
      `manage|${userId}`,
      this.limits.userManageBurst,
      this.limits.userManagePerMinute / 60,
      'Management rate exceeded.',
    );
  }

  private memberConversation(
    userId: string,
    conversationId: string | null,
  ): { conversation: RefConversation; member: RefMember } {
    const conversation =
      conversationId === null ? undefined : this.conversations.get(conversationId);
    const member = conversation?.members.get(userId);
    if (conversation === undefined || member === undefined) throw notFound();
    return { conversation, member };
  }

  private requireUuid(value: unknown, field: string): string {
    const id = canonicalUuid(value);
    if (id === null) throw badRequest(`${field} must be a UUID.`);
    return id;
  }

  /** "Gönderim (M3)" step 1: every id a UUID, no duplicate (canonical) ids. */
  private parseMentions(mentions: MentionsJson | undefined): {
    userIds: string[];
    everyone: boolean;
  } {
    const userIds = (mentions?.userIds ?? []).map((id) => this.requireUuid(id, 'mentions'));
    if (new Set(userIds).size !== userIds.length) throw badRequest('mentions has a duplicate id.');
    return { userIds, everyone: mentions?.everyone === true };
  }

  private checkMentionCount(mentions: { userIds: string[] }): void {
    if (mentions.userIds.length > this.limits.maxMentionsPerMessage)
      throw limitExceeded('Too many mentions.');
  }

  /** Effective role in a conversation: the stored role; a channel's team owner is `owner`. */
  private effectiveRole(conversation: RefConversation, userId: string): Role | undefined {
    if (conversation.teamId !== undefined) {
      const team = this.teams.get(conversation.teamId);
      if (team?.members.get(userId)?.role === 'owner') return 'owner';
    }
    return conversation.members.get(userId)?.role;
  }

  /** "Mention ve sayaçlar (T4)": who may mention everyone. */
  private checkEveryone(conversation: RefConversation, userId: string): void {
    if (conversation.members.size <= this.limits.everyoneMaxMembers) return;
    const role = this.effectiveRole(conversation, userId);
    if (role !== 'owner' && role !== 'admin')
      throw forbidden('Mentioning everyone is not allowed here.');
  }

  /** A message of the conversation the caller can see (missing, invisible → NOT_FOUND). */
  private visibleMessage(
    conversation: RefConversation,
    member: RefMember,
    messageId: string,
  ): RefMessage {
    const message = conversation.messages.find((m) => m.id === messageId);
    if (message === undefined || message.seq < member.visibleFromSeq)
      throw notFound('Message not found.');
    return message;
  }

  private sendMessage(
    connection: RefConnection,
    rid: string,
    request: NonNullable<ClientFrameJson['sendMessage']>,
  ): void {
    const userId = connection.userId ?? '';
    // 1. Frame.
    const conversationId = this.requireUuid(request.conversationId, 'conversationId');
    const clientMsgId = this.requireUuid(request.clientMsgId, 'clientMsgId');
    const body = request.body ?? '';
    const metadata = request.metadata ?? '';
    // M4 step 1: canonical ids, no duplicate, at most 10; the body may be empty only with files.
    // A node below level 4 does not know the field.
    const attachmentIds = this.m4 ? (request.attachmentIds ?? []) : [];
    const fileIds = attachmentIds.map((id) => canonicalUuid(id));
    if (
      fileIds.some((id) => id === null) ||
      new Set(fileIds).size !== fileIds.length ||
      fileIds.length > MAX_ATTACHMENTS
    )
      throw badRequest('attachmentIds is invalid.');
    if (body === '' && fileIds.length === 0) throw badRequest('body must not be empty.');
    if (metadata !== '' && !isJsonObjectText(metadata))
      throw badRequest('metadata must be a JSON object.');
    // An M2 node ignores the fields it does not know: the message is a root without mentions.
    const rawParent = this.m3 ? (request.parentId ?? '') : '';
    const parentId = rawParent === '' ? undefined : this.requireUuid(rawParent, 'parentId');
    const mentions = this.m3
      ? this.parseMentions(request.mentions)
      : { userIds: [], everyone: false };
    // 2. Size: the fields, then the event as one frame.
    if (this.limits.maxBodyLength > 0 && body.length > this.limits.maxBodyLength)
      throw limitExceeded('body is too long.');
    if (new TextEncoder().encode(metadata).length > this.limits.maxMetadataBytes)
      throw limitExceeded('metadata is too large.');
    this.checkMentionCount(mentions);
    const draft = this.draftMessage(userId, conversationId, clientMsgId, body, metadata, mentions);
    if (parentId !== undefined) draft.parentId = parentId;
    if (!this.fitsFrame('messageAppended', draft, fileIds.length))
      throw limitExceeded('The message is too large.');
    // 3. Rate.
    this.takeSendToken(userId);
    // 4. Duplicate: the original wins (its parentId and mentions too).
    this.reachStore(userId);
    const existing = this.byClientMsgId.get(`${userId}|${clientMsgId}`);
    if (existing !== undefined) {
      if (existing.conversationId !== conversationId) {
        throw new RequestError(
          'ERROR_CODE_CONFLICT',
          'clientMsgId was used in another conversation.',
        );
      }
      this.emit(connection, {
        ack: {
          rid,
          id: existing.id,
          seq: existing.seq.toString(),
          createdAt: iso(existing.createdAt),
        },
      });
      // Re-broadcast only while the sender is still a member (a removed sender gets the Ack only).
      const conversation = this.conversations.get(existing.conversationId);
      if (conversation?.members.has(userId) === true)
        this.publishMessage(conversation, existing, 'appended', 'DELIVERY_PATH_REBROADCAST');
      return;
    }
    // 5. Membership.
    const { conversation, member } = this.memberConversation(userId, conversationId);
    // 6. Root: a message of this conversation, not a reply, within the sender's visibility.
    if (parentId !== undefined) {
      const root = conversation.messages.find((m) => m.id === parentId);
      if (root?.parentId !== undefined || root === undefined || root.seq < member.visibleFromSeq)
        throw notFound('Thread root not found.');
    }
    // 7. Everyone. 8. M4: the attachments ("Gönderim (M4)" step 8). 9. Archive (an M2 node has
    // no archive).
    if (mentions.everyone) this.checkEveryone(conversation, userId);
    const files: RefUpload[] = [];
    for (const id of fileIds) {
      const upload = this.uploads.get(id ?? '');
      if (
        upload?.uploaderId !== userId ||
        upload.form !== 'file' ||
        upload.cancelled ||
        upload.conversationId !== conversation.id ||
        upload.completedAt === undefined ||
        upload.messageId !== undefined ||
        upload.state === STATE_HARMFUL ||
        this.expired(upload)
      )
        throw new RequestError('ERROR_CODE_ATTACHMENT_REJECTED', 'An attachment was rejected.');
      files.push(upload);
    }
    if (this.m3 && conversation.archived) throw forbidden(ARCHIVED_MESSAGE);
    // 10. Write.
    const options: AppendOptions = { mentions };
    if (parentId !== undefined) options.parentId = parentId;
    const message = this.appendMessage(conversation, userId, clientMsgId, body, metadata, options);
    if (files.length > 0) {
      message.kind = 'MESSAGE_KIND_FILE';
      message.attachments = files.map((upload) => {
        upload.messageId = message.id;
        return upload.id;
      });
    }
    const kind = this.nextKind.get(userId);
    if (kind !== undefined) {
      this.nextKind.delete(userId);
      message.kind = kind;
    }
    this.emit(connection, {
      ack: { rid, id: message.id, seq: message.seq.toString(), createdAt: iso(message.createdAt) },
    });
    this.publishMessage(conversation, message, 'appended');
  }

  private deleteMessageRequest(
    connection: RefConnection,
    rid: string,
    request: NonNullable<ClientFrameJson['deleteMessage']>,
  ): void {
    const userId = connection.userId ?? '';
    const conversationId = this.requireUuid(request.conversationId, 'conversationId');
    const messageId = this.requireUuid(request.messageId, 'messageId');
    this.takeSendToken(userId);
    this.reachStore(userId);
    const { conversation, member } = this.memberConversation(userId, conversationId);
    const message = this.visibleMessage(conversation, member, messageId);
    // "Silme (M3)": in a channel a member whose effective role is owner or admin moderates; an
    // M2 node knows only the sender's delete.
    const role = this.effectiveRole(conversation, userId);
    const moderator =
      this.m3 && conversation.type === 'channel' && (role === 'owner' || role === 'admin');
    if (message.senderId !== userId && !moderator)
      throw forbidden('Only the sender may delete a message.');
    // `AllowDeleteOwnMessage = false`: M2 refuses every delete, M3 only a non-moderator's.
    if (!this.allowDeleteOwnMessage && !moderator)
      throw forbidden('Deleting messages is not enabled.');
    if (message.deletedAt !== undefined) {
      this.emit(connection, { ack: { rid, id: message.id, rev: message.rev.toString() } });
      return;
    }
    if (this.m3 && conversation.archived) throw forbidden(ARCHIVED_MESSAGE);
    this.deleteMessage(conversation, message, message.senderId !== userId);
    this.emit(connection, { ack: { rid, id: message.id, rev: message.rev.toString() } });
    this.publishMessage(conversation, message, 'changed');
  }

  /** "Düzenleme (`EditMessage`, T2)". */
  private editMessage(
    connection: RefConnection,
    rid: string,
    request: NonNullable<ClientFrameJson['editMessage']>,
  ): void {
    const userId = connection.userId ?? '';
    // 1. Frame.
    const conversationId = this.requireUuid(request.conversationId, 'conversationId');
    const messageId = this.requireUuid(request.messageId, 'messageId');
    const body = request.body ?? '';
    // M4 ("Düzenleme (M4)"): an empty body passes step 1 on a level-4 node (step 5b decides).
    if (body === '' && !this.m4) throw badRequest('body must not be empty.');
    const mentions = this.parseMentions(request.mentions);
    // 2. Size. 3. Rate (the send budget).
    if (this.limits.maxBodyLength > 0 && body.length > this.limits.maxBodyLength)
      throw limitExceeded('body is too long.');
    this.checkMentionCount(mentions);
    this.takeSendToken(userId);
    // 4. Membership. 5. Message. 6. Author.
    this.reachStore(userId);
    const { conversation, member } = this.memberConversation(userId, conversationId);
    const message = this.visibleMessage(conversation, member, messageId);
    if (message.deletedAt !== undefined) throw notFound('Message not found.');
    // 5b (M4): only a file message's caption may be emptied.
    if (body === '' && message.kind !== 'MESSAGE_KIND_FILE')
      throw badRequest('body must not be empty.');
    if (message.senderId !== userId) throw forbidden('Only the sender may edit a message.');
    // M5: a call card is never edited ("Arama kartı", Mesaj işlemleri).
    if (message.kind === 'MESSAGE_KIND_CALL') throw forbidden('A call card cannot be edited.');
    // 7. No change: same body and the same mention list (ids as a set, everyone).
    const stored = new Set(message.mentions.userIds);
    const sameMentions =
      stored.size === mentions.userIds.length &&
      mentions.userIds.every((id) => stored.has(id)) &&
      message.mentions.everyone === mentions.everyone;
    if (message.body === body && sameMentions) {
      this.emit(connection, { ack: { rid, id: message.id, rev: message.rev.toString() } });
      return;
    }
    // 8. Archive. 9. Window. 10. Everyone.
    if (conversation.archived) throw forbidden(ARCHIVED_MESSAGE);
    if (
      this.limits.editWindowSeconds > 0 &&
      this.now() > message.createdAt + this.limits.editWindowSeconds * 1000
    )
      throw forbidden('The edit window has passed.');
    if (mentions.everyone) this.checkEveryone(conversation, userId);
    // 11. Fit: the edited state's MessageChanged, with the stored metadata and summary.
    const edited: RefMessage = { ...message, body, mentions, editedAt: this.now() };
    if (!this.fitsFrame('messageChanged', edited))
      throw limitExceeded('The edited message is too large.');
    // 12. Write (counters and lastEveryoneSeq do not change).
    this.applyEdit(conversation, message, body, mentions);
    this.emit(connection, { ack: { rid, id: message.id, rev: message.rev.toString() } });
    this.publishMessage(conversation, message, 'changed');
  }

  /** "Reaksiyon (`AddReaction`, `RemoveReaction`, T3)". */
  private reaction(
    connection: RefConnection,
    rid: string,
    request: { conversationId?: string; messageId?: string; emoji?: string },
    add: boolean,
  ): void {
    const userId = connection.userId ?? '';
    // 1. Frame.
    const conversationId = this.requireUuid(request.conversationId, 'conversationId');
    const messageId = this.requireUuid(request.messageId, 'messageId');
    const emoji = request.emoji ?? '';
    if (!reactionEmojiSet().has(emoji)) throw badRequest('emoji is not a standard emoji.');
    // 2. Rate (the reaction budget). 3. Membership. 4. Message.
    this.takeReactionToken(userId);
    this.reachStore(userId);
    const { conversation, member } = this.memberConversation(userId, conversationId);
    const message = this.visibleMessage(conversation, member, messageId);
    if (message.deletedAt !== undefined) throw notFound('Message not found.');
    // 5. No change.
    const has = message.reactors.get(emoji)?.includes(userId) === true;
    if (has === add) {
      this.emit(connection, { ack: { rid, id: message.id, rev: message.rev.toString() } });
      return;
    }
    // 6. Archive. 7. Distinct emoji limit (add only).
    if (conversation.archived) throw forbidden(ARCHIVED_MESSAGE);
    if (
      add &&
      !message.reactions.some((g) => g.emoji === emoji) &&
      message.reactions.length >= this.limits.maxReactionsPerMessage
    )
      throw limitExceeded('Too many distinct reactions on this message.');
    // 8. Fit: the new state's MessageChanged.
    const reacted: RefMessage = {
      ...message,
      reactions: this.reactionSummary(message, userId, emoji, add),
    };
    if (!this.fitsFrame('messageChanged', reacted))
      throw limitExceeded('The message with this reaction is too large.');
    // 9. Write.
    this.applyReaction(conversation, message, userId, emoji, add);
    this.emit(connection, { ack: { rid, id: message.id, rev: message.rev.toString() } });
    this.publishMessage(conversation, message, 'changed');
    this.publishHint(
      {
        ownReactionsUpdated: {
          conversationId: conversation.id,
          messageId: message.id,
          rev: message.rev.toString(),
          emojis: this.ownEmojis(message, userId),
        },
      },
      [userId],
    );
  }

  private markRead(
    connection: RefConnection,
    rid: string,
    request: NonNullable<ClientFrameJson['markRead']>,
  ): void {
    const userId = connection.userId ?? '';
    const conversationId = this.requireUuid(request.conversationId, 'conversationId');
    const seq = int64(request.seq);
    if (seq === null || seq < 0) throw badRequest('seq must be a non-negative integer.');
    this.reachStore(userId);
    const { conversation, member } = this.memberConversation(userId, conversationId);
    const increased = this.applyRead(conversation, member, seq);
    this.emit(connection, { ack: { rid } });
    if (!increased) return;
    const frame = this.canonical({
      readUpdated: { conversationId: conversation.id, lastReadSeq: member.lastReadSeq.toString() },
    });
    for (const own of this.connectionsOf(userId)) this.emitShared(own, frame);
  }

  private focus(connection: RefConnection, rid: string, ids: string[]): void {
    const userId = connection.userId ?? '';
    const conversationIds = ids.map((id) => this.requireUuid(id, 'conversationIds'));
    if (new Set(conversationIds).size > this.limits.maxFocus) {
      throw limitExceeded('Too many focused conversations.');
    }
    this.reachStore(userId);
    for (const id of conversationIds) this.memberConversation(userId, id);
    connection.focus = new Set(conversationIds);
    this.emit(connection, { ack: { rid } });
  }

  private typing(connection: RefConnection, rawConversationId: string | undefined): void {
    const userId = connection.userId ?? '';
    const conversationId = canonicalUuid(rawConversationId);
    if (conversationId === null || !connection.focus.has(conversationId)) return;
    const conversation = this.conversations.get(conversationId);
    if (conversation?.members.has(userId) !== true) return;
    const now = this.now();
    if (now - connection.lastTypingAt < 1000) return;
    connection.lastTypingAt = now;
    const frame = this.canonical({ typingIndicator: { conversationId, userId } });
    for (const other of this.openConnections()) {
      if (other.userId === undefined || other.userId === userId) continue;
      if (!conversation.members.has(other.userId) || !other.focus.has(conversationId)) continue;
      this.emitShared(other, frame);
    }
  }

  private presenceSubscribe(connection: RefConnection, rid: string, ids: string[]): void {
    const userIds = [...new Set(ids.map((id) => this.requireUuid(id, 'userIds')))];
    if (userIds.length > this.limits.maxPresenceSubscriptions) {
      throw limitExceeded('Too many presence subscriptions.');
    }
    const others = this.connectionsOf(connection.userId ?? '')
      .filter((c) => c !== connection)
      .reduce((n, c) => n + c.subscriptions.length, 0);
    if (others + userIds.length > this.limits.maxPresenceSubscriptionsPerUser) {
      throw limitExceeded('Too many presence subscriptions.');
    }
    connection.subscriptions = userIds;
    this.emit(connection, { ack: { rid } });
    this.emit(connection, {
      presenceUpdate: {
        entries: userIds.map((userId) => ({
          userId,
          status: this.isOnline(userId) ? 'PRESENCE_STATUS_ONLINE' : 'PRESENCE_STATUS_OFFLINE',
        })),
      },
    });
  }

  // ---------------------------------------------------------------------------------------
  // HTTP (docs/protocol.md "HTTP API (M2)", "HTTP API (M3)")
  // ---------------------------------------------------------------------------------------

  http(
    token: string | undefined,
    method: string,
    path: string,
    body?: unknown,
  ): ReferenceHttpResponse {
    return this.handleHttp(token, { method, path, json: body }, false);
  }

  /** M4: an HTTP request with headers and, instead of JSON, a binary body (an upload part). */
  request(token: string | undefined, request: ReferenceHttpRequest): ReferenceHttpResponse {
    return this.handleHttp(token, request, false);
  }

  /**
   * A read through the HTTP API for a test oracle: the same answer as {@link http}, but it does not
   * consume a pending `unavailable-next` of the user. Use it only with GET.
   */
  probe(token: string | undefined, path: string): ReferenceHttpResponse {
    return this.handleHttp(token, { method: 'GET', path }, true);
  }

  private handleHttp(
    token: string | undefined,
    request: ReferenceHttpRequest,
    probe: boolean,
  ): ReferenceHttpResponse {
    try {
      const session = this.resolveToken(token);
      if (session === null)
        throw new RequestError('ERROR_CODE_UNAUTHENTICATED', 'Unauthenticated.');
      this.httpToken = token ?? '';
      return this.route(session.userId, request, probe);
    } catch (caught) {
      if (!(caught instanceof RequestError)) throw caught;
      const mapped = caught.http ??
        HTTP_OF[caught.code] ?? {
          status: 500,
          title: 'Internal Server Error',
          code: 'internal',
        };
      const json: Json = { title: mapped.title, status: mapped.status, code: mapped.code };
      const headers: Record<string, string> = { 'content-type': 'application/problem+json' };
      if (caught.retryAfterMs !== undefined) {
        json.retryAfterMs = caught.retryAfterMs;
        headers['retry-after'] = Math.ceil(caught.retryAfterMs / 1000).toString();
      }
      return { status: mapped.status, headers, json };
    }
  }

  /** M5: the device and web push routes ("Cihazlar ve web push (T15)"), in the protocol's order. */
  private pushRoute(
    userId: string,
    route: string,
    segment: string | undefined,
    body: unknown,
    ok: Ok,
  ): ReferenceHttpResponse {
    const session = { token: this.httpToken, userId };
    const take = (): void => {
      this.takeManageToken(userId);
    };
    let answer: PushAnswer;
    if (route === 'PUT devices/*') {
      answer = this.push.registerDevice(session, canonicalUuid(segment), body, take);
    } else if (route === 'PUT push/*' && segment === 'web') {
      answer = this.push.putSubscription(session, this.limits.webPushEnabled === 1, body, take);
    } else if (route === 'DELETE push/*' && segment === 'web') {
      take();
      this.push.removeForSession(this.httpToken);
      return { status: 204, headers: {}, json: undefined };
    } else if (route === 'POST push/*' && segment === 'notification') {
      return ok(200, this.pushNotification(userId, body));
    } else {
      throw notFound('No such endpoint.');
    }
    if ('refused' in answer) {
      switch (answer.refused) {
        case 'bad_request':
          throw badRequest('The request is not valid.');
        case 'limit_exceeded':
          throw limitExceeded('A value is too long.');
        case 'push_disabled':
          throw httpError(409, 'push_disabled', 'Push is off on this server.');
        case 'device_required':
          throw httpError(409, 'device_required', 'Register this device first.');
        case 'push_endpoint_refused':
          throw httpError(422, 'push_endpoint_refused', 'The push service is not allowed.');
      }
    }
    return ok(answer.status, answer.json);
  }

  /**
   * `POST /api/v1/push/notification`: 400 (body), 404 (the conversation, the message or the call is
   * not visible to the caller), then {@link notificationContent}.
   */
  private pushNotification(userId: string, body: unknown): Json {
    const fields =
      typeof body === 'object' && body !== null && !Array.isArray(body)
        ? (body as Record<string, unknown>)
        : null;
    const kind = fields?.kind;
    const conversationId = canonicalUuid(fields?.conversationId);
    const optionalId = (value: unknown): string | null | undefined =>
      value === undefined ? undefined : canonicalUuid(value);
    const messageId = optionalId(fields?.messageId);
    const callId = optionalId(fields?.callId);
    const isMessage = kind === 'message';
    if (
      (kind !== 'message' && kind !== 'missed_call' && kind !== 'incoming_call') ||
      conversationId === null ||
      messageId === null ||
      callId === null ||
      (isMessage ? messageId === undefined : callId === undefined)
    )
      throw badRequest('The request is not valid.');
    const { conversation, member } = this.memberConversation(userId, conversationId);
    if (isMessage) {
      const message = this.visibleMessage(conversation, member, messageId ?? '');
      const live = message.deletedAt === undefined;
      const readable =
        live &&
        (message.kind === undefined ||
          message.kind === 'MESSAGE_KIND_TEXT' ||
          message.kind === 'MESSAGE_KIND_FILE');
      const attachments =
        live && message.kind === 'MESSAGE_KIND_FILE' ? (message.attachments?.length ?? 0) : 0;
      return this.notificationContent(
        conversation,
        message.senderId,
        readable ? message.body : undefined,
        attachments,
        message.mentions,
      );
    }
    const starter = this.calls.starterOf(conversation.id, callId ?? '');
    if (starter === undefined) throw notFound();
    return this.notificationContent(conversation, starter, undefined, 0, {
      userIds: [],
      everyone: false,
    });
  }

  /**
   * The answer of the notification content endpoint, in one place (a field added to the contract
   * is one line here): the conversation's type, the group's or channel's title (none for a DM, an
   * untitled group and a team's General), the sender's or caller's display name, the text cut to
   * 200 UTF-16 units without splitting a surrogate pair, the attachment count, and (P38 b, P44)
   * every listed mention whose canonical token is in the returned text, in the list's order, with
   * the display name of a user the directory knows (an unknown id has none), and the stored
   * everyone flag; the mentions only with the text.
   */
  private notificationContent(
    conversation: RefConversation,
    senderId: string,
    text: string | undefined,
    attachmentCount: number,
    mentioned: { readonly userIds: readonly string[]; readonly everyone: boolean },
  ): Json {
    const json: Json = { conversationType: conversation.type };
    if (conversation.type !== 'dm' && !conversation.general && conversation.title !== undefined)
      json.conversationTitle = conversation.title;
    const sender = this.users.get(senderId);
    if (sender !== undefined) json.senderName = sender.displayName;
    if (text !== undefined && text !== '') {
      const cut =
        text.length <= 200
          ? text
          : text.slice(0, /[\uD800-\uDBFF]/.test(text[199] ?? '') ? 199 : 200);
      json.text = cut;
      const names: Json[] = [];
      for (const id of mentioned.userIds) {
        if (!cut.includes(`<@${id}>`)) continue;
        const user = this.users.get(id);
        names.push(user === undefined ? { id } : { id, displayName: user.displayName });
      }
      if (names.length > 0) json.mentionNames = names;
      if (mentioned.everyone) json.mentionsEveryone = true;
    }
    if (attachmentCount > 0) json.attachmentCount = attachmentCount;
    return json;
  }

  private route(
    userId: string,
    request: ReferenceHttpRequest,
    probe: boolean,
  ): ReferenceHttpResponse {
    const { method, path: rawPath, json: body } = request;
    const url = new URL(rawPath, 'http://reference.invalid');
    const segments = url.pathname.split('/').filter((s) => s !== '');
    const params = url.searchParams;
    const ok: Ok = (status, json) => ({
      status,
      headers: { 'content-type': 'application/json' },
      json,
    });
    const [api, version, resource, ...rest] = segments;
    if (api !== 'api' || version !== 'v1') throw notFound('No such endpoint.');
    if (!probe) this.reachStore(userId);
    // `METHOD resource/*/sub/*/…`: ids sit at the even positions after the resource (the user
    // directory has none).
    const shape = rest.map((segment, i) => (i % 2 === 0 && resource !== 'users' ? '*' : segment));
    const route = `${method} ${[resource ?? '', ...shape].join('/')}`;
    if (!this.m3 && isM3Route(resource, route)) throw notFound('No such endpoint.');
    if (!this.m4 && isM4Route(resource, route)) throw notFound('No such endpoint.');
    const [a, , c] = rest;
    switch (route) {
      // M4 ("Yükleme (T8)").
      case 'POST uploads':
        return ok(201, { upload: this.uploadJson(this.openUpload(userId, body)) });
      case 'PUT uploads/*/parts/*':
        this.putPart(userId, a, c, request);
        return { status: 204, headers: {}, json: undefined };
      case 'GET uploads/*': {
        // The state read also says when the node cannot take file bytes now ("Yükleme (T8)").
        const upload = this.uploadJson(this.ownUpload(userId, a));
        if (this.shareUnavailable && upload.completed !== true) upload.unavailable = true;
        return ok(200, { upload });
      }
      case 'POST uploads/*/complete':
        return ok(200, { upload: this.uploadJson(this.completeUpload(userId, a)) });
      case 'DELETE uploads/*':
        this.cancelUpload(userId, a);
        return { status: 204, headers: {}, json: undefined };
      case 'GET sync':
        return ok(200, this.syncBody(userId));
      case 'GET search':
        return ok(200, this.search(userId, params));
      case 'GET teams':
        return ok(200, { teams: this.userTeams(userId).map((t) => this.teamJson(t, userId)) });
      case 'POST teams':
        return this.createTeam(userId, body, ok);
      case 'GET teams/*':
        return ok(200, { team: this.teamJson(this.memberTeam(userId, a).team, userId) });
      case 'PATCH teams/*':
        return ok(200, this.patchTeam(userId, a, body));
      case 'GET teams/*/members':
        return ok(200, this.teamMembers(userId, a, url));
      case 'POST teams/*/members':
        return ok(200, this.addTeamMembers(userId, a, body));
      case 'DELETE teams/*/members/*':
        return ok(200, this.removeTeamMember(userId, a, c));
      case 'PUT teams/*/members/*/role':
        return ok(200, this.setTeamRole(userId, a, c, body));
      case 'GET teams/*/channels':
        return ok(200, this.channelList(userId, a, url));
      case 'POST teams/*/channels':
        return this.createChannel(userId, a, body, ok);
      case 'PATCH channels/*':
        return ok(200, this.patchChannel(userId, a, body));
      case 'POST channels/*/join':
        return ok(200, this.joinChannel(userId, a));
      case 'POST channels/*/leave':
        return ok(200, this.leaveChannel(userId, a));
      case 'POST channels/*/members':
        return ok(200, this.addChannelMembers(userId, a, body));
      case 'DELETE channels/*/members/*':
        return ok(200, this.removeChannelMember(userId, a, c));
      case 'PUT channels/*/members/*/role':
        return ok(200, this.setChannelRole(userId, a, c, body));
      case 'POST users/resolve':
        return ok(200, this.resolveUsers(body));
      case 'GET users/search':
        return ok(200, this.searchUsers(params));
      default:
        break;
    }
    // M1: sign-out ends the calling session (and with it, M5, its seats and its subscriptions).
    if (route === 'POST auth/*' && a === 'signout') {
      this.endSession(this.httpToken);
      return { status: 204, headers: {}, json: undefined };
    }
    // M5 ("Cihazlar ve web push (T15)"): devices and web push, on a level-5 node only.
    if (resource === 'devices' || resource === 'push') {
      if (!this.m5) throw notFound('No such endpoint.');
      return this.pushRoute(userId, route, a, body, ok);
    }
    // M5 ("Arama uçları", "Toplantılar"): the call routes, on a level-5 node only.
    if (
      resource === 'calls' ||
      resource === 'meetings' ||
      (resource === 'conversations' && rest[1] === 'calls')
    ) {
      if (!this.m5) throw notFound('No such endpoint.');
      try {
        const answer = this.calls.route(userId, this.httpToken, method, [resource, ...rest], body);
        if (answer !== undefined) return ok(answer.status, answer.json);
      } catch (caught) {
        if (caught instanceof CallHttpError)
          throw httpError(caught.status, caught.code, caught.message);
        throw caught;
      }
      throw notFound('No such endpoint.');
    }
    if (resource !== 'conversations') throw notFound('No such endpoint.');
    if (rest.length === 1 && a === 'dm' && method === 'POST')
      return this.createDm(userId, body, ok);
    if (rest.length === 1 && a === 'group' && method === 'POST')
      return this.createGroup(userId, body, ok);
    const conversationId = canonicalUuid(a);
    switch (route) {
      case 'GET conversations/*/messages':
        return ok(200, this.historyPage(userId, conversationId, params));
      // M4 ("İndirme ve önizleme (T11)", "Grup adı (T16)").
      case 'GET conversations/*/attachments/*':
        return this.download(userId, conversationId, c, request, false);
      case 'GET conversations/*/attachments/*/preview':
        return this.download(userId, conversationId, c, request, true);
      case 'PATCH conversations/*':
        return ok(200, this.renameGroup(userId, conversationId, body));
      case 'GET conversations/*/messages/*/reactions':
        return ok(200, this.reactionDetail(userId, conversationId, c, url));
      case 'GET conversations/*/changes':
        return ok(200, this.changesPage(userId, conversationId, params));
      case 'GET conversations/*/threads/*':
        return ok(200, this.threadPage(userId, conversationId, c, params));
      case 'GET conversations/*/audit':
        return ok(200, this.audit(userId, conversationId, params));
      case 'PUT conversations/*/settings':
        return ok(200, this.settings(userId, conversationId, body));
      case 'GET conversations/*/members': {
        const { conversation } = this.memberConversation(userId, conversationId);
        return ok(200, {
          membersRev: conversation.membersRev.toString(),
          members: [...conversation.members.values()].map((m) => ({
            userId: m.userId,
            role: m.role,
          })),
        });
      }
      case 'POST conversations/*/members':
        return ok(200, this.addMembers(userId, conversationId, body));
      case 'DELETE conversations/*/members/*':
        return ok(200, this.removeMember(userId, conversationId, c));
      default:
        throw notFound('No such endpoint.');
    }
  }

  // ---------------------------------------------------------------------------------------
  // M4: uploads, scan results, downloads, the group rename (docs/protocol.md "M4: dosyalar")
  // ---------------------------------------------------------------------------------------

  private upload(id: string): RefUpload {
    const upload = this.uploads.get(id);
    if (upload === undefined) throw new Error(`unknown upload ${id}`);
    return upload;
  }

  /**
   * When the upload ends unless it moves on (24 h open, 7 days completed and unbound). A thumbnail
   * is never bound and follows its file: a completed one ends with its file, an open one at the
   * earlier of its own 24 hours and its file's end.
   */
  private expiresAt(upload: RefUpload): number | undefined {
    if (upload.form === 'thumbnail') {
      const file = this.uploads.get(upload.previewOf ?? '');
      const fileEnd = file === undefined ? undefined : this.expiresAt(file);
      if (upload.completedAt !== undefined) return fileEnd;
      const own = upload.openedAt + SESSION_LIFETIME_MS;
      return fileEnd === undefined ? own : Math.min(own, fileEnd);
    }
    if (upload.messageId !== undefined) return undefined;
    return upload.completedAt === undefined
      ? upload.openedAt + SESSION_LIFETIME_MS
      : upload.completedAt + UNBOUND_LIFETIME_MS;
  }

  /**
   * An upload that no longer exists for anyone (404): cancelled, a file whose message is deleted, or
   * a thumbnail whose file is gone so ("Tamamlama sırası": the file was cancelled, or its message
   * deleted). The reference server has no sweeper, so an expired file stays expired (410).
   */
  private gone(upload: RefUpload): boolean {
    if (upload.cancelled || this.messageDeleted(upload)) return true;
    if (upload.form !== 'thumbnail') return false;
    const file = this.uploads.get(upload.previewOf ?? '');
    return file === undefined || file.cancelled || this.messageDeleted(file);
  }

  private messageDeleted(upload: RefUpload): boolean {
    if (upload.messageId === undefined) return false;
    const conversation = this.conversations.get(upload.conversationId);
    return conversation?.messages.find((m) => m.id === upload.messageId)?.deletedAt !== undefined;
  }

  /** The file's thumbnail that counts: completed and not cancelled (at most one, "Küçük resim"). */
  private thumbnailOf(file: RefUpload): RefUpload | undefined {
    for (const upload of this.uploads.values())
      if (upload.previewOf === file.id && upload.completedAt !== undefined && !upload.cancelled)
        return upload;
    return undefined;
  }

  private expired(upload: RefUpload): boolean {
    const at = this.expiresAt(upload);
    return at !== undefined && this.now() >= at;
  }

  private shareCheck(): void {
    if (this.shareUnavailable)
      throw httpError(503, 'unavailable', 'The file share is unavailable.');
  }

  private attachmentJson(upload: RefUpload): Json {
    const json: Json = {
      id: upload.id,
      name: upload.name ?? '',
      mediaType: upload.mediaType,
      size: upload.size.toString(),
    };
    if (upload.width !== undefined) json.width = upload.width;
    if (upload.height !== undefined) json.height = upload.height;
    if (upload.placeholder !== undefined) json.placeholder = upload.placeholder;
    if (upload.state !== 0) json.state = ATTACHMENT_STATES[upload.state];
    if (upload.hasPreview) json.hasPreview = true;
    return json;
  }

  /** The upload object ("Yükleme nesnesi"), for its uploader only. */
  private uploadJson(upload: RefUpload): Json {
    const json: Json = {
      id: upload.id,
      conversationId: upload.conversationId,
      mediaType: upload.mediaType,
      size: upload.size.toString(),
      partBytes: PART_BYTES,
      receivedParts: [...upload.parts.keys()].sort((x, y) => x - y),
    };
    const expiresAt = this.expiresAt(upload);
    if (expiresAt !== undefined) json.expiresAt = iso(expiresAt);
    if (upload.name !== undefined) json.name = upload.name;
    if (upload.previewOf !== undefined) json.previewOf = upload.previewOf;
    if (upload.completedAt !== undefined) json.completed = true;
    if (upload.messageId !== undefined) json.bound = true;
    if (upload.completedAt !== undefined && upload.form === 'file')
      json.attachment = this.attachmentJson(upload);
    return json;
  }

  /** The caller's own upload by a path id: absent, another's or gone ({@link gone}) → 404. */
  private ownUpload(userId: string, rawId: string | undefined, expiredIsGone = true): RefUpload {
    const upload = this.uploads.get(canonicalUuid(rawId) ?? '');
    if (upload?.uploaderId !== userId || this.gone(upload))
      throw httpError(404, 'not_found', 'Upload not found.');
    if (expiredIsGone && this.expired(upload))
      throw httpError(410, 'upload_expired', 'The upload expired.');
    return upload;
  }

  /** `POST /api/v1/uploads` ("Açma sırası"). */
  private openUpload(userId: string, body: unknown): RefUpload {
    const bad = (message: string): RequestError => httpError(400, 'bad_request', message);
    if (typeof body !== 'object' || body === null || Array.isArray(body))
      throw bad('The body is not an object.');
    const raw = body as Json;
    const fileKeys = [
      'conversationId',
      'name',
      'mediaType',
      'size',
      'width',
      'height',
      'placeholder',
    ];
    const thumbKeys = ['previewOf', 'mediaType', 'size'];
    const keys = Object.keys(raw).filter((k) => raw[k] !== undefined && raw[k] !== null);
    const thumbnail = keys.includes('previewOf');
    const allowed = thumbnail ? thumbKeys : fileKeys;
    const required = thumbnail ? thumbKeys : ['conversationId', 'name', 'mediaType', 'size'];
    if (!keys.every((k) => allowed.includes(k)) || !required.every((k) => keys.includes(k)))
      throw bad('Not one of the two forms.');
    const mediaType = raw.mediaType;
    if (typeof mediaType !== 'string' || mediaType.length > 100 || !MEDIA_TYPE.test(mediaType))
      throw bad('mediaType is invalid.');
    const size = int64(raw.size);
    if (size === null || size < 1) throw bad('size is invalid.');
    let name: string | undefined;
    let width: number | undefined;
    let height: number | undefined;
    let placeholder: string | undefined;
    if (thumbnail) {
      if (!THUMBNAIL_TYPES.has(mediaType)) throw bad('A thumbnail is JPEG, PNG or WebP.');
    } else {
      if (typeof raw.name !== 'string' || !isValidFileName(raw.name)) throw bad('name is invalid.');
      name = raw.name;
      if (raw.placeholder !== undefined && raw.placeholder !== null) {
        if (typeof raw.placeholder !== 'string' || !BLURHASH.test(raw.placeholder))
          throw bad('placeholder is invalid.');
        placeholder = raw.placeholder;
      }
      const w = raw.width ?? undefined;
      const h = raw.height ?? undefined;
      if (w !== undefined || h !== undefined) {
        const pw = int64(w);
        const ph = int64(h);
        if (w === undefined || h === undefined || pw === null || ph === null)
          throw bad('width and height go together.');
        if (pw < 1 || pw > 65_535 || ph < 1 || ph > 65_535)
          throw bad('A dimension is out of range.');
        width = pw;
        height = ph;
      }
    }
    // The conversation (a thumbnail's is its file's).
    let conversation: RefConversation;
    let previewOf: string | undefined;
    if (thumbnail) {
      const file = this.uploads.get(canonicalUuid(raw.previewOf) ?? '');
      if (file?.uploaderId !== userId || file.cancelled || file.form !== 'file')
        throw httpError(404, 'not_found', 'Upload not found.');
      const fileConversation = this.conversations.get(file.conversationId);
      const message = fileConversation?.messages.find((m) => m.id === file.messageId);
      if (fileConversation === undefined || message?.deletedAt !== undefined)
        throw httpError(404, 'not_found', 'Upload not found.');
      if (this.expired(file)) throw httpError(410, 'upload_expired', 'The upload expired.');
      conversation = fileConversation;
      previewOf = file.id;
    } else {
      const found = this.conversations.get(canonicalUuid(raw.conversationId) ?? '');
      if (found?.members.has(userId) !== true) throw httpError(404, 'not_found', NOT_FOUND_MESSAGE);
      conversation = found;
    }
    if (conversation.archived) throw httpError(403, 'forbidden', ARCHIVED_MESSAGE);
    if (size > (thumbnail ? MAX_THUMBNAIL_BYTES : this.filePolicy.maxFileBytes))
      throw httpError(422, 'limit_exceeded', 'The file is too large.');
    if (name !== undefined) {
      const trimmed = name.replace(/[. ]+$/, '');
      const dot = trimmed.lastIndexOf('.');
      const extension = dot < 0 ? '' : trimmed.slice(dot + 1).toLowerCase();
      if (extension !== '' && this.filePolicy.blockedExtensions.includes(extension))
        throw httpError(422, 'file_type_blocked', 'The file type is blocked.');
    }
    const unbound = [...this.uploads.values()].filter(
      (u) =>
        u.uploaderId === userId &&
        !u.cancelled &&
        !this.expired(u) &&
        (u.form === 'file' ? u.messageId : this.uploads.get(u.previewOf ?? '')?.messageId) ===
          undefined,
    );
    if (
      unbound.length + 1 > MAX_UNBOUND_UPLOADS ||
      unbound.reduce((n, u) => n + u.size, 0) + size > MAX_UNBOUND_BYTES
    )
      throw httpError(422, 'limit_exceeded', 'Too many unsent uploads.');
    this.shareCheck();
    const upload: RefUpload = {
      id: this.newId(),
      uploaderId: userId,
      conversationId: conversation.id,
      form: thumbnail ? 'thumbnail' : 'file',
      mediaType,
      size,
      parts: new Map(),
      openedAt: this.now(),
      cancelled: false,
      state: 0,
      settled: false,
      hasPreview: false,
      contentDeleted: false,
    };
    if (name !== undefined) upload.name = name;
    if (width !== undefined && height !== undefined) {
      upload.width = width;
      upload.height = height;
    }
    if (placeholder !== undefined) upload.placeholder = placeholder;
    if (previewOf !== undefined) upload.previewOf = previewOf;
    this.uploads.set(upload.id, upload);
    return upload;
  }

  /** `PUT /api/v1/uploads/{id}/parts/{n}` ("Parça sırası"). */
  private putPart(
    userId: string,
    rawId: string | undefined,
    rawPart: string | undefined,
    request: ReferenceHttpRequest,
  ): void {
    const upload = this.ownUpload(userId, rawId);
    const count = Math.ceil(upload.size / PART_BYTES);
    const part = /^\d+$/.test(rawPart ?? '') ? Number(rawPart) : 0;
    if (part < 1 || part > count) throw httpError(400, 'bad_request', 'No such part.');
    const header = CONTENT_DIGEST.exec(request.headers?.['content-digest'] ?? '');
    const digest = header?.[1];
    if (digest === undefined || Buffer.from(digest, 'base64').length !== 32)
      throw httpError(400, 'bad_request', 'Content-Digest is missing or malformed.');
    // The check job after complete deleted the part rows: a part for the finished upload is 204,
    // its body unread ("Parça sırası"). Before that, every part is recorded (complete needed them).
    if (upload.settled) return;
    const recorded = upload.parts.get(part);
    if (recorded !== undefined) {
      // A recorded part is never written again; the answer comes from the record.
      if (recorded.digest === digest) return;
      throw httpError(409, 'conflict', 'The part was recorded with another digest.');
    }
    const bytes = request.body ?? new Uint8Array(0);
    const expected = part < count ? PART_BYTES : upload.size - (count - 1) * PART_BYTES;
    if (bytes.length !== expected)
      throw httpError(400, 'bad_request', 'The part has the wrong length.');
    if (createHash('sha256').update(bytes).digest('base64') !== digest)
      throw httpError(422, 'part_digest_mismatch', 'The part does not match its digest.');
    this.shareCheck();
    upload.parts.set(part, { digest, bytes: bytes.slice() });
  }

  /** `POST /api/v1/uploads/{id}/complete` ("Tamamlama sırası"): repeatable, reads no file. */
  private completeUpload(userId: string, rawId: string | undefined): RefUpload {
    const upload = this.ownUpload(userId, rawId);
    if (upload.completedAt !== undefined) return upload;
    const count = Math.ceil(upload.size / PART_BYTES);
    if (upload.parts.size < count) throw httpError(409, 'parts_missing', 'Parts are missing.');
    if (
      upload.form === 'thumbnail' &&
      [...this.uploads.values()].some(
        (u) =>
          u !== upload &&
          u.previewOf === upload.previewOf &&
          u.completedAt !== undefined &&
          !u.cancelled,
      )
    )
      throw httpError(409, 'conflict', 'The file already has a thumbnail.');
    this.shareCheck();
    upload.completedAt = this.now();
    return upload;
  }

  /**
   * `DELETE /api/v1/uploads/{id}` ("İptal sırası"); an expired upload is cancelled too. A bound file,
   * and a completed thumbnail of a bound file, live with the message (409). A file takes its
   * thumbnails with it; a cancelled thumbnail takes its unbound file's preview with it.
   */
  private cancelUpload(userId: string, rawId: string | undefined): void {
    const upload = this.ownUpload(userId, rawId, false);
    const file = upload.form === 'thumbnail' ? this.uploads.get(upload.previewOf ?? '') : upload;
    if (
      upload.messageId !== undefined ||
      (upload.form === 'thumbnail' &&
        upload.completedAt !== undefined &&
        file?.messageId !== undefined)
    )
      throw httpError(409, 'conflict', 'The file lives with its message.');
    const gone =
      upload.form === 'file'
        ? [upload, ...[...this.uploads.values()].filter((u) => u.previewOf === upload.id)]
        : [upload];
    for (const each of gone) {
      each.cancelled = true;
      each.parts.clear();
    }
    if (upload.form === 'thumbnail' && upload.completedAt !== undefined && file !== undefined)
      file.hasPreview = false;
  }

  /**
   * M5 test hook (`ring-expire`, "M5 ekleri"): the ring of `callId` (every ringing call when absent)
   * reaches its deadline now: rows still ringing become missed, a call nobody answered ends missed,
   * an answered group call goes on; hints and the card follow.
   */
  ringExpire(callId?: string): void {
    this.calls.ringExpire(callId);
  }

  /**
   * M5 test hook (`media-event`, "M5 ekleri"): the call's media node reports `event` (for `userId`'s
   * current seat, or the room's end).
   */
  mediaEvent(event: FlowMediaEvent, callId: string, userId?: string): void {
    this.calls.mediaEvent(event, callId, userId);
  }

  /** M5 test hook: the server's re-announcement of every ringing row (T1 d (i)), same version. */
  reannounceCalls(): void {
    this.calls.reannounce();
  }

  /** M5 test hook: a media node's health, as the node's probe sees it (T6). */
  setMediaNodeHealthy(node: string, healthy: boolean): void {
    this.calls.setNodeHealthy(node, healthy);
  }

  /**
   * M5 ("Arama kartı", T10, P12): the card of an ended call, written in its conversation by the
   * call's starter without a membership check, as one `MESSAGE_KIND_CALL` message. It takes the
   * next seq and flows like every message, but moves nobody's read cursor, mention counter or
   * `lastEveryoneSeq`.
   */
  private writeCallCard(
    conversationId: string,
    senderId: string,
    card: Record<string, unknown>,
  ): void {
    const conversation = this.conversations.get(conversationId);
    if (conversation === undefined) return;
    conversation.lastSeq += 1;
    const now = this.now();
    const message: RefMessage = {
      id: this.newId(),
      conversationId,
      seq: conversation.lastSeq,
      rev: 0,
      senderId,
      clientMsgId: String(card.callId),
      body: '',
      metadata: '',
      createdAt: now,
      mentions: { userIds: [], everyone: false },
      reactions: [],
      reactors: new Map(),
      deletedByModerator: false,
      replyCount: 0,
      lastReplySeq: 0,
      kind: 'MESSAGE_KIND_CALL',
      call: card,
    };
    conversation.messages.push(message);
    conversation.lastMessageAt = now;
    this.publishMessage(conversation, message, 'appended');
  }

  /**
   * M4 test hook (`file-policy`, "M4 ekleri"): the policy's "unscanned downloads allowed" value. The
   * policy is read on every download, preview and `Welcome`, so the next one meets the new value;
   * nothing else changes (no `rev`, no event: "Küçük resim").
   */
  setUnscannedDownloadAllowed(allowed: boolean): void {
    this.filePolicy.unscannedDownloadAllowed = allowed;
  }

  /**
   * M4 test hook (`scan-settle`, "M4 ekleri"): every completed upload without a result ends with
   * `verdict`, in the order completed (opened, for the same instant). A bound file of a message that
   * is not deleted takes a new `rev` and a `MessageChanged` when its state or its preview changes
   * ("Tarama sonucunun yazımı"). The preview ("Küçük resim"): on when a thumbnail ends clean or not
   * scanned and its completed file is neither harmful nor failed (a file's own verdict reads its
   * thumbnail's stored state, so a thumbnail that ended before its file was completed counts then);
   * off when the thumbnail ends harmful or failed, or the file does. A harmful file loses its content
   * and its thumbnail is harmful too.
   */
  scanSettle(verdict: FlowScanVerdict = 'clean'): void {
    const state = VERDICT_STATE[verdict];
    const pending = [...this.uploads.values()]
      .filter((u) => u.completedAt !== undefined && !u.settled && !u.cancelled)
      .sort((x, y) => (x.completedAt ?? 0) - (y.completedAt ?? 0));
    for (const upload of pending) {
      if (upload.settled) continue; // a thumbnail its harmful file settled above
      if (upload.form === 'file') this.settleFile(upload, state);
      else this.settleThumbnail(upload, state);
    }
  }

  private settleFile(file: RefUpload, state: number): void {
    file.settled = true;
    file.state = state;
    const thumbnail = this.thumbnailOf(file);
    if (state === STATE_HARMFUL) {
      file.contentDeleted = true;
      file.parts.clear();
      if (thumbnail !== undefined && thumbnail.state !== STATE_HARMFUL) {
        thumbnail.settled = true;
        thumbnail.state = STATE_HARMFUL;
        thumbnail.contentDeleted = true;
        thumbnail.parts.clear();
      }
    }
    if (isRefused(state)) file.hasPreview = false;
    else if (thumbnail?.settled === true && isUsable(thumbnail.state)) file.hasPreview = true;
    this.restamp(file);
  }

  private settleThumbnail(thumbnail: RefUpload, verdict: number): void {
    const file = this.uploads.get(thumbnail.previewOf ?? '');
    const fileRow = file?.completedAt !== undefined ? file : undefined;
    const state =
      fileRow?.settled === true && fileRow.state === STATE_HARMFUL ? STATE_HARMFUL : verdict;
    thumbnail.settled = true;
    thumbnail.state = state;
    if (state === STATE_HARMFUL) {
      thumbnail.contentDeleted = true;
      thumbnail.parts.clear();
    }
    // A file not completed yet has no row to mark: its own verdict reads this one.
    if (fileRow === undefined) return;
    const preview = isRefused(state)
      ? false
      : !isRefused(fileRow.state) && !fileRow.cancelled
        ? true
        : fileRow.hasPreview;
    if (preview === fileRow.hasPreview) return;
    fileRow.hasPreview = preview;
    this.restamp(fileRow);
  }

  /** A change of a bound file's state: a new rev and the event, unless its message is deleted. */
  private restamp(file: RefUpload): void {
    if (file.messageId === undefined) return;
    const conversation = this.conversations.get(file.conversationId);
    const message = conversation?.messages.find((m) => m.id === file.messageId);
    if (conversation === undefined || message === undefined || message.deletedAt !== undefined)
      return;
    this.nextRev(conversation, message);
    this.publishMessage(conversation, message, 'changed');
  }

  /** `GET …/attachments/{id}` and `…/preview` ("İndirme ve önizleme (T11)"). */
  private download(
    userId: string,
    conversationId: string | null,
    rawId: string | undefined,
    request: ReferenceHttpRequest,
    preview: boolean,
  ): ReferenceHttpResponse {
    const conversation = this.conversations.get(conversationId ?? '');
    const member = conversation?.members.get(userId);
    if (conversation === undefined || member === undefined)
      throw httpError(404, 'not_found', NOT_FOUND_MESSAGE);
    const file = this.uploads.get(canonicalUuid(rawId) ?? '');
    const message = conversation.messages.find((m) => m.id === file?.messageId);
    if (
      file?.form !== 'file' ||
      file.conversationId !== conversation.id ||
      message === undefined ||
      message.deletedAt !== undefined ||
      message.seq < member.visibleFromSeq
    )
      throw httpError(404, 'not_found', 'Attachment not found.');
    let served: RefUpload = file;
    if (preview) {
      // No preview (404, the preview has no 409): no flag, a file harmful or failed, no usable
      // stored thumbnail, or a not-scanned one while the policy refuses unscanned downloads (K5).
      const thumbnail = this.thumbnailOf(file);
      if (
        !file.hasPreview ||
        isRefused(file.state) ||
        thumbnail?.settled !== true ||
        thumbnail.contentDeleted ||
        !isUsable(thumbnail.state) ||
        (thumbnail.state === STATE_NOT_SCANNED && !this.filePolicy.unscannedDownloadAllowed)
      )
        throw httpError(404, 'not_found', 'Attachment not found.');
      served = thumbnail;
    } else if (!(
      file.state === STATE_CLEAN ||
      (file.state === STATE_NOT_SCANNED && this.filePolicy.unscannedDownloadAllowed)
    )) {
      throw httpError(409, 'file_unavailable', 'The file cannot be served in its state.');
    }
    this.shareCheck();
    const content = Buffer.concat(
      [...served.parts.entries()].sort(([x], [y]) => x - y).map(([, p]) => p.bytes),
    );
    const etag = `"${createHash('sha256').update(content).digest('hex')}"`;
    const headers: Record<string, string> = {
      etag,
      'accept-ranges': 'bytes',
      'x-content-type-options': 'nosniff',
      'cache-control': 'private, max-age=31536000, immutable',
    };
    if (preview) {
      headers['content-type'] = served.mediaType;
      headers['content-disposition'] = 'inline';
    } else {
      const name = file.name ?? 'file';
      headers['content-type'] = SERVED_TYPES.has(file.mediaType)
        ? file.mediaType
        : 'application/octet-stream';
      headers['content-disposition'] = attachmentDisposition(name);
    }
    // Range (RFC 9110): one range is served, several are ignored; If-Range with the ETag.
    const range = request.headers?.range;
    const ifRange = request.headers?.['if-range'];
    if (range !== undefined && (ifRange === undefined || ifRange === etag)) {
      const single = /^bytes=(\d*)-(\d*)$/.exec(range.trim());
      // A range whose last byte comes before its first is malformed: ignored (RFC 9110 §14.2),
      // not `416` (that is for a valid range the file cannot satisfy).
      const malformed =
        single !== null &&
        single[1] !== '' &&
        single[2] !== '' &&
        Number(single[2]) < Number(single[1]);
      if (single !== null && !malformed && (single[1] !== '' || single[2] !== '')) {
        const size = content.length;
        let start: number;
        let end: number;
        if (single[1] === '') {
          start = Math.max(0, size - Number(single[2]));
          end = size - 1;
        } else {
          start = Number(single[1]);
          end = single[2] === '' ? size - 1 : Math.min(size - 1, Number(single[2]));
        }
        if (start >= size || start > end || (single[1] === '' && Number(single[2]) === 0)) {
          return {
            status: 416,
            headers: { ...headers, 'content-range': `bytes */${size.toString()}` },
            json: undefined,
          };
        }
        return {
          status: 206,
          headers: {
            ...headers,
            'content-range': `bytes ${start.toString()}-${end.toString()}/${size.toString()}`,
          },
          json: undefined,
          bytes: new Uint8Array(content.subarray(start, end + 1)),
        };
      }
    }
    return { status: 200, headers, json: undefined, bytes: new Uint8Array(content) };
  }

  /** `PATCH /api/v1/conversations/{id}` ("Grup adı (T16)"). */
  private renameGroup(userId: string, conversationId: string | null, body: unknown): Json {
    const { conversation } = this.memberConversation(userId, conversationId);
    if (conversation.type !== 'group') throw badRequest('Only a group is renamed here.');
    const request = this.requireBodyObject(body);
    const title = request.title;
    if (typeof title !== 'string' || title === '') throw badRequest('title is required.');
    if (codePointLength(title) > MAX_GROUP_TITLE_LENGTH) throw limitExceeded('title is too long.');
    this.takeManageToken(userId);
    if (title !== conversation.title) {
      conversation.title = title;
      this.publishHint(
        { conversationUpdated: { conversationId: conversation.id } },
        conversation.members.keys(),
      );
    }
    return { conversation: this.syncRow(conversation, userId) };
  }

  /**
   * "Kanal adı tekilliği (T16)": another channel of the team that the caller sees in its channel
   * list (open ones, private ones it is a member of, every private one for the team's owner;
   * archived included) holds the same folded title → `409 conflict`. The General channel has no
   * stored title. A level below 4 does not check.
   */
  private checkChannelTitle(
    userId: string,
    team: RefTeam,
    title: string,
    except?: RefConversation,
  ): void {
    if (!this.m4) return;
    const owner = team.members.get(userId)?.role === 'owner';
    const folded = foldText(title);
    for (const channel of this.teamChannels(team)) {
      if (channel === except || channel.general || channel.title === undefined) continue;
      if (channel.visibility === 'private' && !owner && !channel.members.has(userId)) continue;
      if (foldText(channel.title) === folded)
        throw new RequestError('ERROR_CODE_CONFLICT', 'A channel of this name exists.');
    }
  }

  private syncRow(conversation: RefConversation, userId: string): Json {
    const member = conversation.members.get(userId);
    const row: Json = {
      id: conversation.id,
      type: conversation.type,
      lastSeq: conversation.lastSeq.toString(),
      lastRev: conversation.lastRev.toString(),
      lastReadSeq: (member?.lastReadSeq ?? 0).toString(),
      visibleFromSeq: (member?.visibleFromSeq ?? 1).toString(),
      membersRev: conversation.membersRev.toString(),
      role: member?.role ?? 'member',
    };
    if (conversation.title !== undefined && !conversation.general) row.title = conversation.title;
    if (conversation.dmPeers !== undefined)
      row.dmPeerId = conversation.dmPeers.find((p) => p !== userId) ?? userId;
    if (conversation.lastMessageAt !== undefined)
      row.lastMessageAt = iso(conversation.lastMessageAt);
    if (!this.m3) return row;
    // M3 fields, omitted at their defaults ("HTTP API (M3)").
    if (conversation.teamId !== undefined) {
      row.teamId = conversation.teamId;
      row.visibility = conversation.visibility ?? 'public';
    }
    if (conversation.general) row.general = true;
    if (conversation.topic !== undefined) row.topic = conversation.topic;
    if (conversation.archived) row.archived = true;
    if (member !== undefined && member.mentionCount > 0) row.mentionCount = member.mentionCount;
    // Not given below the member's visibleFromSeq (docs/protocol.md "Mention ve sayaçlar (T4)", as the server's reader).
    if (
      conversation.lastEveryoneSeq !== undefined &&
      conversation.lastEveryoneSeq >= (member?.visibleFromSeq ?? 1)
    )
      row.lastEveryoneSeq = conversation.lastEveryoneSeq.toString();
    if (member?.muted === true) row.muted = true;
    if (member !== undefined && member.notifyLevel !== 'all') row.notifyLevel = member.notifyLevel;
    // M4 (T16): the join moment of the current membership.
    if (this.m4 && member !== undefined) row.joinedAt = iso(member.joinedAt);
    return row;
  }

  private syncBody(userId: string): Json {
    const conversations = [...this.conversations.values()]
      .filter((c) => c.members.has(userId))
      .map((c) => this.syncRow(c, userId));
    const body: Json = { conversations, serverTime: iso(this.now()) };
    if (this.lineage !== undefined) body.lineage = this.lineage;
    return body;
  }

  private intParam(
    params: URLSearchParams,
    name: string,
    min: number,
    max: number,
    fallback: number,
  ): number {
    const raw = params.get(name);
    if (raw === null) return fallback;
    const value = Number(raw);
    if (!/^\d+$/.test(raw) || !Number.isInteger(value) || value < min || value > max)
      throw badRequest(`${name} is out of range.`);
    return value;
  }

  private limitParam(params: URLSearchParams, fallback: number, max = 100): number {
    return this.intParam(params, 'limit', 1, max, fallback);
  }

  private seqParam(params: URLSearchParams, name: string): number | undefined {
    const raw = params.get(name);
    if (raw === null) return undefined;
    if (!/^\d+$/.test(raw)) throw badRequest(`${name} must be a non-negative integer.`);
    return Number(raw);
  }

  /**
   * One page of the history table ("`GET …/messages`") over `visible` (ascending, already
   * filtered to what is listed); also the thread page's rule.
   */
  private seqPage(
    visible: RefMessage[],
    visibleFrom: number,
    lastSeq: number,
    query: URLSearchParams | SeqQuery,
  ): { selected: RefMessage[]; rangeFrom: number; rangeTo: number; hasMore: boolean } {
    const { before, after, limit } =
      query instanceof URLSearchParams ? this.seqQuery(query) : query;
    if (after !== undefined) {
      const candidates = visible.filter((m) => m.seq > after);
      const selected = candidates.slice(0, limit);
      const hasMore = candidates.length > limit;
      return {
        selected,
        hasMore,
        rangeFrom: Math.max(after + 1, visibleFrom),
        rangeTo: hasMore ? (selected.at(-1)?.seq ?? lastSeq) : lastSeq,
      };
    }
    const upper = before === undefined ? lastSeq : Math.min(before - 1, lastSeq);
    const candidates = visible.filter((m) => m.seq <= upper);
    const selected = candidates.slice(Math.max(0, candidates.length - limit));
    const hasMore = candidates.length > limit;
    return {
      selected,
      hasMore,
      rangeTo: upper,
      rangeFrom: hasMore ? (selected[0]?.seq ?? visibleFrom) : visibleFrom,
    };
  }

  /** The query of a seq page (`beforeSeq` or `afterSeq`, `limit`), parsed; `400` when malformed. */
  private seqQuery(params: URLSearchParams): SeqQuery {
    const before = this.seqParam(params, 'beforeSeq');
    const after = this.seqParam(params, 'afterSeq');
    if (before !== undefined && after !== undefined)
      throw badRequest('beforeSeq and afterSeq are exclusive.');
    return { before, after, limit: this.limitParam(params, 50) };
  }

  /** The `myReactions` envelope ("HTTP API (M3)"): only messages with an incomplete entry. */
  private myReactions(messages: RefMessage[], userId: string): Json {
    const envelope: Json = {};
    for (const message of messages) {
      if (message.reactions.some((g) => g.userIds.length < g.count))
        envelope[message.id] = this.ownEmojis(message, userId);
    }
    return envelope;
  }

  /** `{myReactions}` for a page of an M2 endpoint; an M2 node writes no envelope. */
  private envelope(messages: RefMessage[], userId: string): Json {
    return this.m3 ? { myReactions: this.myReactions(messages, userId) } : {};
  }

  private historyPage(
    userId: string,
    conversationId: string | null,
    params: URLSearchParams,
  ): Json {
    const { conversation, member } = this.memberConversation(userId, conversationId);
    const visible = conversation.messages.filter((m) => m.seq >= member.visibleFromSeq);
    const page = this.seqPage(visible, member.visibleFromSeq, conversation.lastSeq, params);
    return {
      messages: page.selected.map((m) => this.httpMessage(m)),
      rangeFrom: page.rangeFrom.toString(),
      rangeTo: page.rangeTo.toString(),
      hasMore: page.hasMore,
      ...this.envelope(page.selected, userId),
    };
  }

  private changesPage(
    userId: string,
    conversationId: string | null,
    params: URLSearchParams,
  ): Json {
    const { conversation, member } = this.memberConversation(userId, conversationId);
    const sinceRev = this.seqParam(params, 'sinceRev');
    if (sinceRev === undefined) throw badRequest('sinceRev is required.');
    const limit = this.limitParam(params, 100);
    const candidates = conversation.messages
      .filter((m) => m.rev > sinceRev && m.seq >= member.visibleFromSeq)
      .sort((a, b) => a.rev - b.rev);
    const selected = candidates.slice(0, limit);
    const hasMore = candidates.length > limit;
    const rangeToRev = hasMore
      ? (selected.at(-1)?.rev ?? conversation.lastRev)
      : conversation.lastRev;
    return {
      changes: selected.map((m) => this.httpMessage(m)),
      rangeFromRev: (sinceRev + 1).toString(),
      rangeToRev: rangeToRev.toString(),
      hasMore,
      ...this.envelope(selected, userId),
    };
  }

  /**
   * "Okuma: thread sayfası" (T1). Order (docs/m3-plan.md P19 c): the query's format (`400`), then
   * membership, visibility and the read (`404` or `200`); the route has no budget.
   */
  private threadPage(
    userId: string,
    conversationId: string | null,
    rawRootId: string | undefined,
    params: URLSearchParams,
  ): Json {
    const query = this.seqQuery(params);
    const { conversation, member } = this.memberConversation(userId, conversationId);
    const rootId = canonicalUuid(rawRootId);
    const root = conversation.messages.find((m) => m.id === rootId);
    if (root === undefined || root.parentId !== undefined) throw notFound('Thread not found.');
    const replies = conversation.messages.filter(
      (m) => m.parentId === root.id && m.seq >= member.visibleFromSeq,
    );
    const rootVisible = root.seq >= member.visibleFromSeq;
    if (!rootVisible && replies.length === 0) throw notFound('Thread not found.');
    const page = this.seqPage(replies, member.visibleFromSeq, conversation.lastSeq, query);
    const json: Json = {
      replies: page.selected.map((m) => this.httpMessage(m)),
      rangeFrom: page.rangeFrom.toString(),
      rangeTo: page.rangeTo.toString(),
      hasMore: page.hasMore,
      myReactions: this.myReactions(rootVisible ? [root, ...page.selected] : page.selected, userId),
    };
    if (rootVisible) json.root = this.httpMessage(root);
    return json;
  }

  /**
   * "Ayrıntı ucu" of a reaction (T3). Order (docs/m3-plan.md P19 c): format (`400`), the detail
   * budget (`429`; not imitated here), then membership, visibility and the read (`404` or `200`).
   */
  private reactionDetail(
    userId: string,
    conversationId: string | null,
    rawMessageId: string | undefined,
    url: URL,
  ): Json {
    const emoji = url.searchParams.get('emoji');
    if (emoji === null || !reactionEmojiSet().has(emoji))
      throw badRequest('emoji is missing or not a standard emoji.');
    const { limit, offset, key } = this.listPage(url, 200, 100);
    const { conversation, member } = this.memberConversation(userId, conversationId);
    const message = this.visibleMessage(conversation, member, canonicalUuid(rawMessageId) ?? '');
    const all = message.reactors.get(emoji) ?? [];
    const json: Json = { emoji, userIds: all.slice(offset, offset + limit) };
    if (offset + limit < all.length) json.nextCursor = this.encodeCursor(key, offset + limit);
    return json;
  }

  /**
   * "Kayıp denetimi özeti (T12)". Order (docs/m3-plan.md P19 c): format and range (`400`), the
   * budget (`429`; not imitated here), then membership, visibility and the read (`404` or `200`).
   */
  private audit(userId: string, conversationId: string | null, params: URLSearchParams): Json {
    const from = this.seqParam(params, 'fromSeq');
    const to = this.seqParam(params, 'toSeq');
    if (from === undefined || to === undefined) throw badRequest('fromSeq and toSeq are required.');
    if (from < 1 || from > to || to - from + 1 > MAX_AUDIT_RANGE)
      throw badRequest('The range is invalid.');
    const { conversation, member } = this.memberConversation(userId, conversationId);
    const through = Math.min(to, conversation.lastSeq);
    const lines = conversation.messages
      .filter((m) => m.seq >= from && m.seq <= through && m.seq >= member.visibleFromSeq)
      .map((m) => `${m.seq.toString()}:${m.id}:${m.rev.toString()}\n`);
    return {
      fromSeq: from.toString(),
      toSeq: through.toString(),
      lastRev: conversation.lastRev.toString(),
      count: lines.length,
      digest: createHash('sha256').update(lines.join(''), 'utf8').digest('hex'),
    };
  }

  /** `PUT /conversations/{id}/settings`: the caller's own muted / notifyLevel. */
  private settings(userId: string, conversationId: string | null, body: unknown): Json {
    const { conversation, member } = this.memberConversation(userId, conversationId);
    const request = this.requireBodyObject(body);
    const { muted, notifyLevel } = request;
    if (muted !== undefined && typeof muted !== 'boolean') throw badRequest('muted is invalid.');
    if (
      notifyLevel !== undefined &&
      notifyLevel !== 'all' &&
      notifyLevel !== 'mentions' &&
      notifyLevel !== 'none'
    )
      throw badRequest('notifyLevel is invalid.');
    this.takeManageToken(userId);
    let changed = false;
    if (muted !== undefined && muted !== member.muted) {
      member.muted = muted;
      changed = true;
    }
    if (notifyLevel !== undefined && notifyLevel !== member.notifyLevel) {
      member.notifyLevel = notifyLevel;
      changed = true;
    }
    if (changed)
      this.publishHint({ conversationUpdated: { conversationId: conversation.id } }, [userId]);
    return { conversation: this.syncRow(conversation, userId) };
  }

  /** The proto3 JSON of a ChatMessage read from the store (default values omitted). */
  private httpMessage(message: RefMessage): unknown {
    const frame = this.canonical({ messageAppended: { message: this.messageJson(message, true) } });
    return frame.messageAppended?.message;
  }

  private requireBodyObject(body: unknown): Json {
    if (typeof body !== 'object' || body === null || Array.isArray(body))
      throw badRequest('A JSON object body is required.');
    return body as Json;
  }

  /** Format only: an array of well-formed ids, duplicates removed. No user lookup. */
  private parseUserIds(value: unknown): string[] {
    if (!Array.isArray(value)) throw badRequest('A user id list is required.');
    return [...new Set(value.map((v) => this.requireUuid(v, 'userIds')))];
  }

  /** Unknown or inactive users are NOT_FOUND. */
  private requireKnownUsers(ids: string[]): void {
    for (const id of ids) {
      if (this.users.get(id)?.active !== true) throw notFound('User not found.');
    }
  }

  private createDm(userId: string, body: unknown, ok: Ok): ReferenceHttpResponse {
    const peer = this.requireUuid(this.requireBodyObject(body).userId, 'userId');
    if (peer === userId) throw badRequest('A direct message needs another user.');
    this.requireKnownUsers([peer]);
    const key = this.dmKey(userId, peer);
    const existing = this.dmIndex.get(key);
    if (existing !== undefined) {
      const conversation = this.conversations.get(existing);
      if (conversation !== undefined)
        return ok(200, { conversation: this.syncRow(conversation, userId) });
    }
    this.takeCreateToken(userId);
    const conversation = this.createConversation('dm');
    conversation.dmPeers = [userId, peer];
    this.dmIndex.set(key, conversation.id);
    this.addMember(conversation, userId, 'member', 1);
    this.addMember(conversation, peer, 'member', 1);
    conversation.membersRev = 1;
    this.publishMembership(conversation, [userId, peer], []);
    return ok(201, { conversation: this.syncRow(conversation, userId) });
  }

  private createGroup(userId: string, body: unknown, ok: Ok): ReferenceHttpResponse {
    // Order: body format → retry of a known requestId → title limit → rate → cap by list
    // length → user lookup.
    const request = this.requireBodyObject(body);
    const requestId = this.requireUuid(request.requestId, 'requestId');
    const listed = this.parseUserIds(request.memberUserIds ?? []);
    const title = request.title;
    if (title !== undefined && (typeof title !== 'string' || title === ''))
      throw badRequest('title must be a non-empty string.');
    const requestKey = `${userId}|${requestId}`;
    const existing = this.groupByRequestId.get(requestKey);
    if (existing !== undefined) {
      // The first request wins; a retry by a creator who is no longer a member is a non-member.
      const { conversation } = this.memberConversation(userId, existing);
      return ok(200, { conversation: this.syncRow(conversation, userId) });
    }
    if (this.keyUsedElsewhere(requestKey, this.groupByRequestId)) throw notFound();
    if (typeof title === 'string' && codePointLength(title) > MAX_GROUP_TITLE_LENGTH)
      throw limitExceeded('title is too long.');
    this.takeCreateToken(userId);
    const members = [userId, ...listed.filter((id) => id !== userId)];
    if (members.length > this.limits.maxGroupMembers) throw limitExceeded('Too many members.');
    this.requireKnownUsers(listed);
    const conversation = this.createConversation('group', title);
    this.groupByRequestId.set(requestKey, conversation.id);
    for (const member of members)
      this.addMember(conversation, member, member === userId ? 'owner' : 'member', 1);
    conversation.membersRev = 1;
    this.publishMembership(conversation, members, []);
    return ok(201, { conversation: this.syncRow(conversation, userId) });
  }

  private addMembers(userId: string, conversationId: string | null, body: unknown): Json {
    const { conversation, member } = this.memberConversation(userId, conversationId);
    if (conversation.type !== 'group') throw badRequest('Members can only be added to a group.');
    // Order: membership → type → body format → (rate) → cap by list length → user lookup → total cap.
    const request = this.requireBodyObject(body);
    const ids = this.parseUserIds(request.userIds);
    if (ids.length > this.limits.maxGroupMembers) throw limitExceeded('Too many members.');
    this.requireKnownUsers(ids);
    const includeHistory = request.includeHistory === true;
    const added = ids.filter((id) => !conversation.members.has(id));
    if (conversation.members.size + added.length > this.limits.maxGroupMembers)
      throw limitExceeded('Too many members.');
    if (added.length > 0) {
      for (const id of added)
        this.addMember(
          conversation,
          id,
          'member',
          includeHistory ? member.visibleFromSeq : conversation.lastSeq + 1,
          conversation.lastSeq,
        );
      conversation.membersRev += 1;
      this.publishMembership(conversation, added, []);
    }
    return { membersRev: conversation.membersRev.toString(), added };
  }

  private removeMember(
    userId: string,
    conversationId: string | null,
    rawTarget: string | undefined,
  ): Json {
    const { conversation, member } = this.memberConversation(userId, conversationId);
    if (conversation.type !== 'group')
      throw badRequest('Members can only be removed from a group.');
    // A malformed target is treated like a well-formed id of no user: "target not a member".
    const target = canonicalUuid(rawTarget) ?? '';
    if (target !== userId && member.role !== 'owner')
      throw forbidden('Only the owner removes others.');
    this.dropMember(conversation, target);
    return { membersRev: conversation.membersRev.toString() };
  }

  /**
   * Remove one member (no-op when not a member): ownership passes to the oldest member when the
   * last owner leaves ("Sahiplik devri"), membersRev rises, MembershipChanged goes out, and the
   * heir alone also gets ConversationUpdated, in a channel as in a group (P20 as, bs).
   */
  private dropMember(conversation: RefConversation, target: string): void {
    const removed = conversation.members.get(target);
    if (removed === undefined) return;
    conversation.members.delete(target);
    const remaining = [...conversation.members.values()];
    let heir: RefMember | undefined;
    if (removed.role === 'owner' && !remaining.some((m) => m.role === 'owner')) {
      heir = remaining.sort(
        (a, b) => a.joinOrder - b.joinOrder || canonicalCompare(a.userId, b.userId),
      )[0];
      if (heir !== undefined) heir.role = 'owner';
    }
    conversation.membersRev += 1;
    for (const connection of this.connectionsOf(target)) connection.focus.delete(conversation.id);
    this.publishMembership(conversation, [], [target]);
    if (heir !== undefined)
      this.publishHint({ conversationUpdated: { conversationId: conversation.id } }, [heir.userId]);
  }

  /**
   * P20 (au): a creator's request ids form one key space across groups, teams and channels (the
   * server keeps every key on a conversation row); a key already used for another kind is 404.
   */
  private keyUsedElsewhere(requestKey: string, own: Map<string, string>): boolean {
    return [this.groupByRequestId, this.teamByRequestId, this.channelByRequestId].some(
      (map) => map !== own && map.has(requestKey),
    );
  }

  /** Add channel members with full history (K7); returns the ones that were added. */
  private addChannelMemberRows(conversation: RefConversation, ids: string[], role: Role): string[] {
    const added = ids.filter((id) => !conversation.members.has(id));
    if (added.length === 0) return added;
    for (const id of added) this.addMember(conversation, id, role, 1, conversation.lastSeq);
    conversation.membersRev += 1;
    this.publishMembership(conversation, added, []);
    return added;
  }

  // ---------------------------------------------------------------------------------------
  // Paging of the new list endpoints ("HTTP API (M3)", Sayfalama)
  // ---------------------------------------------------------------------------------------

  /** The cursor binds the endpoint and the query (all parameters but `cursor` and `limit`). */
  private cursorKey(url: URL): string {
    const query = [...url.searchParams.entries()]
      .filter(([name]) => name !== 'cursor' && name !== 'limit')
      .sort(([a], [b]) => canonicalCompare(a, b))
      .map(([name, value]) => `${name}=${value}`)
      .join('&');
    return `${url.pathname}?${query}`;
  }

  private encodeCursor(key: string, offset: number): string {
    return Buffer.from(JSON.stringify({ k: key, o: offset }), 'utf8').toString('base64url');
  }

  /** The offset a cursor stands for; a cursor of another query or a malformed one is 400. */
  private decodeCursor(raw: string, key: string): number {
    if (!BASE64URL.test(raw)) throw badRequest('cursor is invalid.');
    let parsed: unknown;
    try {
      parsed = JSON.parse(Buffer.from(raw, 'base64url').toString('utf8'));
    } catch {
      throw badRequest('cursor is invalid.');
    }
    if (typeof parsed !== 'object' || parsed === null) throw badRequest('cursor is invalid.');
    const { k, o } = parsed as { k?: unknown; o?: unknown };
    if (k !== key || typeof o !== 'number' || !Number.isInteger(o) || o < 0)
      throw badRequest('cursor is invalid.');
    return o;
  }

  private listPage(
    url: URL,
    max: number,
    fallback: number,
  ): { limit: number; offset: number; key: string } {
    const limit = this.limitParam(url.searchParams, fallback, max);
    const key = this.cursorKey(url);
    const cursor = url.searchParams.get('cursor');
    return { limit, key, offset: cursor === null ? 0 : this.decodeCursor(cursor, key) };
  }

  private paged<T>(
    items: T[],
    url: URL,
    max: number,
    fallback: number,
  ): { page: T[]; next?: string } {
    const { limit, offset, key } = this.listPage(url, max, fallback);
    const page = items.slice(offset, offset + limit);
    return offset + limit < items.length
      ? { page, next: this.encodeCursor(key, offset + limit) }
      : { page };
  }

  // ---------------------------------------------------------------------------------------
  // Teams and channels ("Takımlar ve kanallar (T5, T6, K4)")
  // ---------------------------------------------------------------------------------------

  private userTeams(userId: string): RefTeam[] {
    return [...this.teams.values()].filter((t) => t.members.has(userId));
  }

  private teamJson(team: RefTeam, userId: string): Json {
    const json: Json = { id: team.id, name: team.name };
    if (team.description !== undefined) json.description = team.description;
    json.role = team.members.get(userId)?.role ?? 'member';
    json.generalChannelId = team.generalId;
    return json;
  }

  /** A team the caller is a member of; otherwise 404 (team endpoints). */
  private memberTeam(
    userId: string,
    rawTeamId: string | undefined,
  ): { team: RefTeam; role: TeamRole } {
    const team = this.teams.get(canonicalUuid(rawTeamId) ?? '');
    const member = team?.members.get(userId);
    if (team === undefined || member === undefined) throw notFound('Team not found.');
    return { team, role: member.role };
  }

  private requireText(value: unknown, field: string, allowEmpty: boolean): string | undefined {
    if (value === undefined) return undefined;
    if (typeof value !== 'string' || (!allowEmpty && value === ''))
      throw badRequest(`${field} is invalid.`);
    return value;
  }

  private teamChannels(team: RefTeam): RefConversation[] {
    return [...this.conversations.values()].filter((c) => c.teamId === team.id);
  }

  private createTeam(userId: string, body: unknown, ok: Ok): ReferenceHttpResponse {
    const request = this.requireBodyObject(body);
    const requestId = this.requireUuid(request.requestId, 'requestId');
    const name = this.requireText(request.name, 'name', false);
    if (name === undefined) throw badRequest('name is required.');
    const description = this.requireText(request.description, 'description', true);
    const requestKey = `${userId}|${requestId}`;
    const existing = this.teams.get(this.teamByRequestId.get(requestKey) ?? '');
    if (existing !== undefined) {
      const { team } = this.memberTeam(userId, existing.id);
      const general = this.conversations.get(team.generalId);
      const json: Json = { team: this.teamJson(team, userId) };
      if (general !== undefined) json.general = this.syncRow(general, userId);
      return ok(200, json);
    }
    if (this.keyUsedElsewhere(requestKey, this.teamByRequestId)) throw notFound();
    if (
      codePointLength(name) > MAX_TEAM_NAME_LENGTH ||
      (description !== undefined && codePointLength(description) > MAX_TEXT_LENGTH)
    )
      throw limitExceeded('name or description is too long.');
    if (this.createTeamsRestrictedToAdmins && !this.orgAdmins.has(userId))
      throw forbidden('Only administrators create teams.');
    this.takeCreateToken(userId);
    const team: RefTeam = { id: this.newId(), name, members: new Map(), generalId: '' };
    if (description !== undefined && description !== '') team.description = description;
    this.joinCounter += 1;
    team.members.set(userId, { role: 'owner', joinOrder: this.joinCounter });
    this.teams.set(team.id, team);
    this.teamByRequestId.set(requestKey, team.id);
    const general = this.createConversation('channel');
    general.teamId = team.id;
    general.general = true;
    general.visibility = 'public';
    team.generalId = general.id;
    this.addMember(general, userId, 'owner', 1);
    general.membersRev = 1;
    this.publishMembership(general, [userId], []);
    this.publishHint({ teamUpdated: { teamId: team.id } }, [userId]);
    return ok(201, { team: this.teamJson(team, userId), general: this.syncRow(general, userId) });
  }

  private patchTeam(userId: string, rawTeamId: string | undefined, body: unknown): Json {
    const { team, role } = this.memberTeam(userId, rawTeamId);
    const request = this.requireBodyObject(body);
    const name = this.requireText(request.name, 'name', false);
    const description = this.requireText(request.description, 'description', true);
    if (role !== 'owner') throw forbidden('Only a team owner changes the team.');
    if (
      (name !== undefined && codePointLength(name) > MAX_TEAM_NAME_LENGTH) ||
      (description !== undefined && codePointLength(description) > MAX_TEXT_LENGTH)
    )
      throw limitExceeded('name or description is too long.');
    this.takeManageToken(userId);
    let changed = false;
    if (name !== undefined && name !== team.name) {
      team.name = name;
      changed = true;
    }
    if (description !== undefined && description !== (team.description ?? '')) {
      if (description === '') delete team.description;
      else team.description = description;
      changed = true;
    }
    if (changed) this.publishHint({ teamUpdated: { teamId: team.id } }, team.members.keys());
    return { team: this.teamJson(team, userId) };
  }

  private teamMembers(userId: string, rawTeamId: string | undefined, url: URL): Json {
    const { team } = this.memberTeam(userId, rawTeamId);
    const all = [...team.members.entries()]
      .sort(([, a], [, b]) => a.joinOrder - b.joinOrder)
      .map(([id, m]) => ({ userId: id, role: m.role }));
    const { page, next } = this.paged(all, url, 1000, 500);
    const json: Json = { members: page };
    if (next !== undefined) json.nextCursor = next;
    return json;
  }

  private addTeamMembers(userId: string, rawTeamId: string | undefined, body: unknown): Json {
    const { team, role } = this.memberTeam(userId, rawTeamId);
    const ids = this.parseUserIds(this.requireBodyObject(body).userIds);
    if (role !== 'owner') throw forbidden('Only a team owner adds members.');
    if (ids.length > MAX_MEMBERS_PER_ADD) throw limitExceeded('Too many ids.');
    this.takeManageToken(userId);
    this.requireKnownUsers(ids);
    const added = ids.filter((id) => !team.members.has(id));
    for (const id of added) {
      this.joinCounter += 1;
      team.members.set(id, { role: 'member', joinOrder: this.joinCounter });
    }
    const general = this.conversations.get(team.generalId);
    if (general !== undefined) this.addChannelMemberRows(general, added, 'member');
    if (added.length > 0) this.publishHint({ teamUpdated: { teamId: team.id } }, added);
    return { added };
  }

  private removeTeamMember(
    userId: string,
    rawTeamId: string | undefined,
    rawTarget: string | undefined,
  ): Json {
    const { team, role } = this.memberTeam(userId, rawTeamId);
    const target = canonicalUuid(rawTarget) ?? '';
    if (target !== userId && role !== 'owner') throw forbidden('Only a team owner removes others.');
    this.takeManageToken(userId);
    const removed = team.members.get(target);
    if (removed === undefined) return {};
    team.members.delete(target);
    // Every channel membership, in lock order (conversation id).
    const channels = this.teamChannels(team)
      .filter((c) => c.members.has(target))
      .sort((a, b) => canonicalCompare(a.id, b.id));
    for (const channel of channels) this.dropMember(channel, target);
    const hinted = [target];
    const remaining = [...team.members.entries()];
    if (removed.role === 'owner' && !remaining.some(([, m]) => m.role === 'owner')) {
      const heir = remaining.sort(
        ([ia, a], [ib, b]) => a.joinOrder - b.joinOrder || canonicalCompare(ia, ib),
      )[0];
      if (heir !== undefined) {
        heir[1].role = 'owner';
        hinted.push(heir[0]);
      }
    }
    this.publishHint({ teamUpdated: { teamId: team.id } }, hinted);
    return {};
  }

  private setTeamRole(
    userId: string,
    rawTeamId: string | undefined,
    rawTarget: string | undefined,
    body: unknown,
  ): Json {
    const { team, role } = this.memberTeam(userId, rawTeamId);
    const next = this.requireBodyObject(body).role;
    if (next !== 'owner' && next !== 'member') throw badRequest('role is invalid.');
    if (role !== 'owner') throw forbidden('Only a team owner gives roles.');
    const targetId = canonicalUuid(rawTarget) ?? '';
    const target = team.members.get(targetId);
    if (target === undefined) throw notFound('User not found.');
    const owners = [...team.members.values()].filter((m) => m.role === 'owner').length;
    if (target.role === 'owner' && next === 'member' && owners === 1)
      throw forbidden('The last owner cannot be demoted.');
    this.takeManageToken(userId);
    if (target.role !== next) {
      target.role = next;
      this.publishHint({ teamUpdated: { teamId: team.id } }, [targetId]);
    }
    return {};
  }

  /** The channel object ("HTTP API (M3)"). */
  private channelJson(channel: RefConversation, userId: string): Json {
    const json: Json = { id: channel.id, teamId: channel.teamId };
    if (channel.title !== undefined && !channel.general) json.title = channel.title;
    if (channel.topic !== undefined) json.topic = channel.topic;
    json.visibility = channel.visibility ?? 'public';
    if (channel.general) json.general = true;
    if (channel.archived) json.archived = true;
    const owner = [...channel.members.values()]
      .filter((m) => m.role === 'owner')
      .sort((a, b) => a.joinOrder - b.joinOrder)[0];
    if (owner !== undefined) json.ownerId = owner.userId;
    json.memberCount = channel.members.size;
    json.isMember = channel.members.has(userId);
    return json;
  }

  private channelList(userId: string, rawTeamId: string | undefined, url: URL): Json {
    const { team, role } = this.memberTeam(userId, rawTeamId);
    const listed = this.teamChannels(team)
      .filter((c) => c.visibility !== 'private' || role === 'owner' || c.members.has(userId))
      .sort((a, b) => {
        if (a.general !== b.general) return a.general ? -1 : 1;
        return (
          canonicalCompare(foldText(a.title ?? ''), foldText(b.title ?? '')) ||
          canonicalCompare(a.id, b.id)
        );
      });
    const { page, next } = this.paged(listed, url, 200, 100);
    const json: Json = { channels: page.map((c) => this.channelJson(c, userId)) };
    if (next !== undefined) json.nextCursor = next;
    return json;
  }

  private createChannel(
    userId: string,
    rawTeamId: string | undefined,
    body: unknown,
    ok: Ok,
  ): ReferenceHttpResponse {
    const { team } = this.memberTeam(userId, rawTeamId);
    const request = this.requireBodyObject(body);
    const requestId = this.requireUuid(request.requestId, 'requestId');
    const title = this.requireText(request.title, 'title', false);
    if (title === undefined) throw badRequest('title is required.');
    const visibility = request.visibility;
    if (visibility !== 'public' && visibility !== 'private')
      throw badRequest('visibility is invalid.');
    const topic = this.requireText(request.topic, 'topic', true);
    const requestKey = `${userId}|${requestId}`;
    const existing = this.channelByRequestId.get(requestKey);
    if (existing !== undefined) {
      // A channel of another team made with this key is "not yours here".
      if (this.conversations.get(existing)?.teamId !== team.id) throw notFound();
      const { conversation } = this.memberConversation(userId, existing);
      return ok(200, { conversation: this.syncRow(conversation, userId) });
    }
    if (this.keyUsedElsewhere(requestKey, this.channelByRequestId)) throw notFound();
    if (
      codePointLength(title) > MAX_GROUP_TITLE_LENGTH ||
      (topic !== undefined && codePointLength(topic) > MAX_TEXT_LENGTH)
    )
      throw limitExceeded('title or topic is too long.');
    this.takeCreateToken(userId);
    if (this.teamChannels(team).length >= MAX_CHANNELS_PER_TEAM)
      throw limitExceeded('The team has too many channels.');
    this.checkChannelTitle(userId, team, title);
    const channel = this.createConversation('channel', title);
    channel.teamId = team.id;
    channel.visibility = visibility;
    if (topic !== undefined && topic !== '') channel.topic = topic;
    this.channelByRequestId.set(requestKey, channel.id);
    this.addMember(channel, userId, 'owner', 1);
    channel.membersRev = 1;
    this.publishMembership(channel, [userId], []);
    return ok(201, { conversation: this.syncRow(channel, userId) });
  }

  /** A team channel (an M2 channel without a team, a DM or a group is "no channel"). */
  private teamChannel(
    rawId: string | undefined,
  ): { channel: RefConversation; team: RefTeam } | null {
    const channel = this.conversations.get(canonicalUuid(rawId) ?? '');
    const team = channel?.teamId === undefined ? undefined : this.teams.get(channel.teamId);
    if (channel?.type !== 'channel' || team === undefined) return null;
    return { channel, team };
  }

  /**
   * Channel endpoints other than join and leave: the channel exists and the caller is a member
   * or the team owner; otherwise 404.
   */
  private channelForWrite(
    userId: string,
    rawId: string | undefined,
  ): { channel: RefConversation; team: RefTeam; isMember: boolean } {
    const found = this.teamChannel(rawId);
    if (found === null) throw notFound();
    const isMember = found.channel.members.has(userId);
    const teamOwner = found.team.members.get(userId)?.role === 'owner';
    if (!isMember && !teamOwner) throw notFound();
    return { ...found, isMember };
  }

  private patchChannel(userId: string, rawId: string | undefined, body: unknown): Json {
    const { channel, team } = this.channelForWrite(userId, rawId);
    const request = this.requireBodyObject(body);
    if (request.visibility !== undefined) throw badRequest('visibility cannot change.');
    const title = this.requireText(request.title, 'title', false);
    const topic = this.requireText(request.topic, 'topic', true);
    const archived = request.archived;
    if (archived !== undefined && typeof archived !== 'boolean')
      throw badRequest('archived is invalid.');
    const role = this.effectiveRole(channel, userId);
    if (role !== 'owner' && role !== 'admin') throw forbidden('The role is not enough.');
    if (channel.general && (title !== undefined || archived !== undefined))
      throw forbidden('The General channel cannot be renamed or archived.');
    if (
      (title !== undefined && codePointLength(title) > MAX_GROUP_TITLE_LENGTH) ||
      (topic !== undefined && codePointLength(topic) > MAX_TEXT_LENGTH)
    )
      throw limitExceeded('title or topic is too long.');
    this.takeManageToken(userId);
    if (title !== undefined && title !== channel.title)
      this.checkChannelTitle(userId, team, title, channel);
    let changed = false;
    if (title !== undefined && title !== channel.title) {
      channel.title = title;
      changed = true;
    }
    if (topic !== undefined && topic !== (channel.topic ?? '')) {
      if (topic === '') delete channel.topic;
      else channel.topic = topic;
      changed = true;
    }
    if (archived !== undefined && archived !== channel.archived) {
      channel.archived = archived;
      changed = true;
    }
    if (changed)
      this.publishHint(
        { conversationUpdated: { conversationId: channel.id } },
        channel.members.keys(),
      );
    return { channel: this.channelJson(channel, userId) };
  }

  private joinChannel(userId: string, rawId: string | undefined): Json {
    const found = this.teamChannel(rawId);
    const teamRole = found?.team.members.get(userId)?.role;
    const isMember = found?.channel.members.has(userId) === true;
    if (found === null || teamRole === undefined) throw notFound();
    const { channel } = found;
    // Already a member (public or private): 200, no event, no management budget spent.
    if (isMember) return { conversation: this.syncRow(channel, userId) };
    if (channel.visibility === 'private') {
      if (teamRole === 'owner')
        throw forbidden('A team owner cannot add itself to a private channel.');
      throw notFound();
    }
    this.takeManageToken(userId);
    this.addChannelMemberRows(channel, [userId], 'member');
    return { conversation: this.syncRow(channel, userId) };
  }

  private leaveChannel(userId: string, rawId: string | undefined): Json {
    const found = this.teamChannel(rawId);
    if (found?.channel.members.has(userId) !== true) throw notFound();
    if (found.channel.general) throw forbidden('The General channel cannot be left.');
    this.takeManageToken(userId);
    this.dropMember(found.channel, userId);
    return {};
  }

  private addChannelMembers(userId: string, rawId: string | undefined, body: unknown): Json {
    const { channel, team, isMember } = this.channelForWrite(userId, rawId);
    const ids = this.parseUserIds(this.requireBodyObject(body).userIds);
    if (!isMember) throw forbidden('Only a channel member writes the channel membership.');
    const role = this.effectiveRole(channel, userId);
    if (role !== 'owner' && role !== 'admin') throw forbidden('The role is not enough.');
    if (ids.length > MAX_MEMBERS_PER_ADD) throw limitExceeded('Too many ids.');
    this.takeManageToken(userId);
    this.requireKnownUsers(ids);
    for (const id of ids) if (!team.members.has(id)) throw notFound('User not found.');
    const added = this.addChannelMemberRows(channel, ids, 'member');
    return { membersRev: channel.membersRev.toString(), added };
  }

  private removeChannelMember(
    userId: string,
    rawId: string | undefined,
    rawTarget: string | undefined,
  ): Json {
    const { channel, isMember } = this.channelForWrite(userId, rawId);
    if (!isMember) throw forbidden('Only a channel member writes the channel membership.');
    const target = canonicalUuid(rawTarget) ?? '';
    if (target === userId) {
      this.leaveChannel(userId, channel.id);
      return { membersRev: channel.membersRev.toString() };
    }
    if (channel.general) throw forbidden('Nobody is removed from the General channel.');
    const role = this.effectiveRole(channel, userId);
    if (role !== 'owner' && role !== 'admin') throw forbidden('The role is not enough.');
    // The channel's stored owner goes by leaving, by leaving the team or through the admin panel.
    if (channel.members.get(target)?.role === 'owner')
      throw forbidden("The channel's owner cannot be removed.");
    this.takeManageToken(userId);
    this.dropMember(channel, target);
    return { membersRev: channel.membersRev.toString() };
  }

  private setChannelRole(
    userId: string,
    rawId: string | undefined,
    rawTarget: string | undefined,
    body: unknown,
  ): Json {
    const { channel, isMember } = this.channelForWrite(userId, rawId);
    const next = this.requireBodyObject(body).role;
    if (next !== 'admin' && next !== 'member') throw badRequest('role is invalid.');
    if (!isMember) throw forbidden('Only a channel member writes the channel membership.');
    if (this.effectiveRole(channel, userId) !== 'owner')
      throw forbidden('Only the channel owner gives roles.');
    const targetId = canonicalUuid(rawTarget) ?? '';
    const target = channel.members.get(targetId);
    if (target === undefined) throw notFound('User not found.');
    if (target.role === 'owner' || targetId === userId)
      throw forbidden("The owner's or one's own role does not change.");
    this.takeManageToken(userId);
    if (target.role !== next) {
      target.role = next;
      channel.membersRev += 1;
      this.publishMembership(channel, [], []);
      // The frame names nobody: the person whose role changed is told alone.
      this.publishHint({ conversationUpdated: { conversationId: channel.id } }, [targetId]);
    }
    return { membersRev: channel.membersRev.toString() };
  }

  // ---------------------------------------------------------------------------------------
  // User directory ("Kullanıcı dizini (T7, K11 b)")
  // ---------------------------------------------------------------------------------------

  private userJson(user: RefUser): Json {
    const json: Json = { id: user.id, displayName: user.displayName };
    if (user.upn !== undefined) json.upn = user.upn;
    json.active = user.active;
    return json;
  }

  private resolveUsers(body: unknown): Json {
    const ids = this.parseUserIds(this.requireBodyObject(body).userIds);
    if (ids.length === 0 || ids.length > MAX_RESOLVE_IDS)
      throw badRequest('userIds must hold 1 to 200 ids.');
    const users: Json[] = [];
    for (const id of ids) {
      const user = this.users.get(id);
      if (user !== undefined) users.push(this.userJson(user));
    }
    return { users };
  }

  private searchUsers(params: URLSearchParams): Json {
    const q = (params.get('q') ?? '').trim();
    const length = codePointLength(q);
    if (length < 1 || length > 100) throw badRequest('q must be 1 to 100 code points.');
    const limit = this.limitParam(params, 20, 50);
    const folded = foldText(q);
    const users = [...this.users.values()]
      .filter(
        (u) =>
          u.active &&
          (foldText(u.displayName).startsWith(folded) ||
            (u.upn !== undefined && foldText(u.upn).startsWith(folded))),
      )
      .sort(
        (a, b) =>
          canonicalCompare(foldText(a.displayName), foldText(b.displayName)) ||
          canonicalCompare(a.id, b.id),
      )
      .slice(0, limit);
    return { users: users.map((u) => this.userJson(u)) };
  }

  // ---------------------------------------------------------------------------------------
  // Search ("Arama (M3, T10)"): a synchronous in-memory index, the wire rules literally
  // ---------------------------------------------------------------------------------------

  private search(userId: string, params: URLSearchParams): Json {
    // Format.
    const from = params.getAll('from').map((id) => this.requireUuid(id, 'from'));
    const inRaw = params.get('in');
    const inId = inRaw === null ? undefined : this.requireUuid(inRaw, 'in');
    const time = (name: string): number | undefined => {
      const raw = params.get(name);
      if (raw === null) return undefined;
      if (!RFC3339.test(raw) || Number.isNaN(Date.parse(raw)))
        throw badRequest(`${name} is not an RFC 3339 instant.`);
      return Date.parse(raw);
    };
    const after = time('after');
    const before = time('before');
    // M4 (T15): `has=file`; an M3 node does not know the parameter and ignores it.
    const hasRaw = this.m4 ? params.get('has') : null;
    if (hasRaw !== null && hasRaw !== 'file') throw badRequest('has is not file.');
    const hasFile = hasRaw !== null;
    const limit = this.limitParam(params, 20, 50);
    const cursor = params.get('cursor');
    if (cursor !== null && (!BASE64URL.test(cursor) || cursor.length > MAX_SEARCH_CURSOR_LENGTH))
      throw badRequest('cursor is invalid.');
    const q = (params.get('q') ?? '').trim();
    const { groups, terms } = parseSearchQuery(q);
    if (
      terms === 0 &&
      from.length === 0 &&
      inId === undefined &&
      after === undefined &&
      before === undefined &&
      !hasFile
    )
      throw badRequest('A query or a filter is required.');
    // Length, terms, from count.
    if (
      q.length > MAX_SEARCH_QUERY_LENGTH ||
      terms > MAX_SEARCH_TERMS ||
      from.length > MAX_SEARCH_FROM
    )
      throw limitExceeded('The query is too long.');
    // `in` membership.
    if (inId !== undefined) this.memberConversation(userId, inId);
    // The search node: the cursor.
    const key = `search?${JSON.stringify({ q, from: [...from].sort(), in: inId, after, before, hasFile })}`;
    const offset = cursor === null ? 0 : this.decodeCursor(cursor, key);
    const termTokens = groups
      .map((group) => group.flatMap((word) => searchTokens(word).map((t) => t.text)))
      .filter((tokens) => tokens.length > 0);
    // M4 (T15): a name marks the query's words as the node's tokenizer reads them (`joinedTokens`).
    const queryWords = new Set(
      groups.flatMap((group) => group.flatMap((word) => joinedTokens(word).map((t) => t.text))),
    );
    const fromSet = new Set(from);
    // M4 (T15): a file message's names are found like its body, each a field of its own: no
    // phrase runs from the caption into a name or from one name into the next.
    const hits: { message: RefMessage; spans: SearchToken[][]; files: RefUpload[] }[] = [];
    for (const conversation of this.conversations.values()) {
      const member = conversation.members.get(userId);
      if (member === undefined || (inId !== undefined && conversation.id !== inId)) continue;
      for (const message of conversation.messages) {
        if (message.seq < member.visibleFromSeq || message.deletedAt !== undefined) continue;
        if (fromSet.size > 0 && !fromSet.has(message.senderId)) continue;
        if (after !== undefined && message.createdAt < after) continue;
        if (before !== undefined && message.createdAt >= before) continue;
        const files = this.m4 ? (message.attachments ?? []).map((id) => this.upload(id)) : [];
        if (hasFile && files.length === 0) continue;
        const fields = [message.body, ...files.map((file) => file.name ?? '')].map(searchTokens);
        const spans: SearchToken[][] = fields.map(() => []);
        const matched = termTokens.every((group) =>
          fields.some((tokens, field) => {
            for (let i = 0; i + group.length <= tokens.length; i += 1) {
              const window = tokens.slice(i, i + group.length);
              if (window.every((t, j) => t.text === group[j])) {
                spans[field]?.push(...window);
                return true;
              }
            }
            return false;
          }),
        );
        if (matched) hits.push({ message, spans, files });
      }
    }
    const ranges = (spans: SearchToken[] = [], length = Infinity): Json[] =>
      [...new Map(spans.map((s) => [s.start, s])).values()]
        .filter((s) => s.end <= length)
        .sort((a, b) => a.start - b.start)
        .map((s) => ({ start: s.start, end: s.end }));
    hits.sort(
      (a, b) =>
        b.message.createdAt - a.message.createdAt ||
        canonicalCompare(a.message.conversationId, b.message.conversationId) ||
        b.message.seq - a.message.seq,
    );
    const page = hits.slice(offset, offset + limit);
    const results = page.map(({ message, spans, files }) => {
      const snippet = message.body.slice(0, MAX_SNIPPET_LENGTH);
      const highlights = ranges(spans[0], snippet.length);
      const result: Json = {
        messageId: message.id,
        conversationId: message.conversationId,
        seq: message.seq.toString(),
        senderId: message.senderId,
        createdAt: iso(message.createdAt),
      };
      if (message.parentId !== undefined) result.parentId = message.parentId;
      result.snippet = snippet;
      result.highlights = highlights;
      if (files.length > 0)
        result.attachments = files.map((file) => ({
          name: file.name ?? '',
          mediaType: file.mediaType,
          size: file.size.toString(),
          highlights: nameHighlights(file.name ?? '', queryWords),
        }));
      return result;
    });
    const json: Json = { results };
    if (offset + limit < hits.length) json.nextCursor = this.encodeCursor(key, offset + limit);
    return json;
  }
}

/** The endpoints M3 added ("Duyuru ve sürüm uyumu (T8)", M3 HTTP uçları); an M2 node has none. */
const M3_CONVERSATION_ROUTES: ReadonlySet<string> = new Set([
  'GET conversations/*/messages/*/reactions',
  'GET conversations/*/threads/*',
  'GET conversations/*/audit',
  'PUT conversations/*/settings',
]);

/** The routes M4 adds (feature level 4). */
function isM4Route(resource: string | undefined, route: string): boolean {
  return (
    resource === 'uploads' ||
    route === 'PATCH conversations/*' ||
    route.startsWith('GET conversations/*/attachments/')
  );
}

function isM3Route(resource: string | undefined, route: string): boolean {
  return (
    resource === 'teams' ||
    resource === 'channels' ||
    resource === 'users' ||
    resource === 'search' ||
    M3_CONVERSATION_ROUTES.has(route)
  );
}

interface AppendOptions {
  parentId?: string;
  mentions?: { userIds: string[]; everyone: boolean };
  createdAt?: number;
}
