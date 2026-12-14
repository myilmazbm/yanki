import { existsSync, readdirSync, readFileSync } from 'node:fs';
import { basename, dirname, join, resolve } from 'node:path';
import { loadWsFixtures } from './fixtures.js';
import type { WsFixture, WsFixtureClose } from './fixtures.js';

/**
 * Golden flow fixtures, format v2 (docs/protocol.md "Altın fixture biçimi v2").
 *
 * A v2 flow has several actors (one actor = one connection), a seeded initial state, HTTP steps
 * and server actions. v1 files (`api/fixtures/ws`) are read through the same parser and come
 * out as a single-actor flow, so one runner covers both.
 */

/** Seeded conversation member: a user name, optionally with its own visibility boundary. */
export interface FlowSeedMember {
  user: string;
  visibleFromSeq?: number;
  role?: 'member' | 'admin' | 'owner';
  /** M3. */
  muted?: boolean;
  /** M3. */
  notifyLevel?: 'all' | 'mentions' | 'none';
}

/** One batch of seeded messages (docs/protocol.md "M3 ekleri", Tohum). */
export interface FlowSeedMessageBatch {
  sender: string;
  count: number;
  /** M3: the seq of an earlier seeded root; the batch's messages are its replies. */
  parent?: number;
  /** M3: user names listed in `mentions.userIds`. */
  mentions?: string[];
  /** M3: `mentions.everyone`. */
  everyone?: boolean;
  /** M3: `createdAt` this many seconds before seeding. */
  ageSeconds?: number;
}

export interface FlowSeedConversation {
  name: string;
  type: 'dm' | 'group' | 'channel';
  owner?: string;
  title?: string;
  members: FlowSeedMember[];
  /** Appended in order; body `seed <seq>`. */
  messages: FlowSeedMessageBatch[];
  /** Seqs deleted after the messages, in this order; each takes the next rev. */
  deleted: number[];
  /** Read cursors, applied with MarkRead semantics. */
  lastRead: Record<string, number>;
  /** M3: the channel's team (seed team name). */
  team?: string;
  /** M3: the team's General channel. */
  general?: boolean;
  /** M3: channel visibility; `public` when absent on a channel. */
  visibility?: 'public' | 'private';
  topic?: string;
  /** M3: archived after every other seed step. */
  archived?: boolean;
  /** M3: added after the messages, in order; each takes the next rev. */
  reactions: { seq: number; user: string; emoji: string }[];
  /** M3: applied after the reactions, in order, as the sender's edit; each takes the next rev. */
  edits: { seq: number; body: string }[];
}

/** M3: a seeded user's directory entry. */
export interface FlowSeedUserInfo {
  displayName: string;
  upn: string;
  active: boolean;
}

/** M3: a seeded team. */
export interface FlowSeedTeam {
  name: string;
  members: { user: string; role: 'member' | 'owner' }[];
}

export interface FlowSeed {
  users: string[];
  /** M3: directory entries of every user (defaults when the seed names a plain string). */
  userInfo: Record<string, FlowSeedUserInfo>;
  /** M3. */
  teams: FlowSeedTeam[];
  conversations: FlowSeedConversation[];
}

export interface FlowMessagesExpectation {
  conversation: string;
  fromSeq: number;
  toSeq: number;
  event: 'messageAppended' | 'messageChanged';
  path?: string;
}

export interface FlowHttpRequest {
  method: string;
  path: string;
  json?: unknown;
  /** M4: request headers, lower-case names (docs/protocol.md "M4 ekleri"). */
  headers?: Record<string, string>;
  /** M4: a body sent as the UTF-8 bytes of `text` instead of `json` (an upload part). */
  body?: { text: string };
}

export interface FlowHttpResponse {
  status: number;
  json?: unknown;
  headers?: Record<string, string>;
  /** M4: the exact body as UTF-8 text instead of `json` (a download). */
  text?: string;
}

/** M4: the verdicts of `scan-settle` (docs/protocol.md "M4 ekleri"). */
export type FlowScanVerdict = 'clean' | 'harmful' | 'failed' | 'not-scanned';
const SCAN_VERDICTS: ReadonlySet<string> = new Set(['clean', 'harmful', 'failed', 'not-scanned']);

/** M5: the events of `media-event` (docs/protocol.md "M5 ekleri"). */
export type FlowMediaEvent = 'participant-joined' | 'participant-left' | 'room-finished';
const MEDIA_EVENTS: ReadonlySet<string> = new Set([
  'participant-joined',
  'participant-left',
  'room-finished',
]);

/** M3: `client-expect.view` (docs/protocol.md "M3 ekleri", İstemci görünümünün sözlüğü). */
export interface FlowClientView {
  conversation: string;
  seq?: number;
  clientMsgId?: string;
  expect: Record<string, unknown>;
}

export type FlowStep =
  | { dir: 'c2s'; actor: string; json: Record<string, unknown>; queued?: boolean }
  | { dir: 'client-action'; actor: string; json: Record<string, unknown> }
  | { dir: 'client-expect'; actor: string; quiet?: boolean; view?: FlowClientView }
  | {
      dir: 's2c';
      actor: string;
      json?: Record<string, unknown>;
      unordered?: Record<string, unknown>[];
      messages?: FlowMessagesExpectation;
      close?: WsFixtureClose;
    }
  | { dir: 'http'; actor: string; request: FlowHttpRequest; response: FlowHttpResponse }
  | { dir: 'barrier'; actor: string }
  | { dir: 'drop'; actor: string }
  | {
      dir: 'server-action';
      action: FlowServerAction;
      actor?: string;
      verdict?: FlowScanVerdict;
      /** M4: the value `file-policy` sets ("M4 ekleri"). */
      unscannedDownloadAllowed?: boolean;
      /** M5: the call `ring-expire` or `media-event` names, a `{{ref:…}}` bound earlier ("M5 ekleri"). */
      call?: string;
      /** M5: what `media-event` delivers. */
      event?: FlowMediaEvent;
      /** M5: the seed user whose seat a participant's `media-event` concerns. */
      user?: string;
    };

export type FlowServerAction =
  | 'drain'
  | 'revoke-session'
  | 'pause-replay'
  | 'pause-replay-after-bound'
  | 'resume-replay'
  | 'unavailable-next'
  | 'lose-next-live'
  | 'index-sync'
  | 'scan-settle'
  | 'file-policy'
  | 'ring-expire'
  | 'media-event';

/** Fixture knobs a runner maps onto its own options (docs/protocol.md, "Kök", "M3 ekleri"). */
export const FLOW_LIMIT_KEYS = [
  'userSendBurst',
  'userSendPerSecond',
  'replayLiveBufferCapacity',
  'maxBodyLength',
  'maxFocus',
  'maxPresenceSubscriptions',
  'maxGroupMembers',
  'maxMentionsPerMessage',
  'maxReactionsPerMessage',
  'editWindowSeconds',
  'everyoneMaxMembers',
  'userReactionBurst',
  'userReactionPerSecond',
  'userCreateBurst',
  'userCreatePerMinute',
  'userManageBurst',
  'userManagePerMinute',
  // M5 ("M5 ekleri"): the ring limit, the participant limit, the start bucket, web push on (1).
  'ringMaxMembers',
  'maxCallParticipants',
  'userCallStartBurst',
  'userCallStartPerMinute',
  'webPushEnabled',
] as const;
export type FlowLimitKey = (typeof FLOW_LIMIT_KEYS)[number];

export interface FlowFixture {
  /** File name without the extension. */
  name: string;
  file: string;
  /** 1 for a normalised `api/fixtures/ws` file, 2 for `api/fixtures/chat`. */
  format: 1 | 2;
  description: string;
  seed: FlowSeed;
  /** actor → user. `user` is absent for a v1 flow, whose token is a literal. */
  actors: Record<string, { user?: string }>;
  limits: Partial<Record<FlowLimitKey, number>>;
  /** The actor a client runner may replay; absent means "server-side only". */
  clientActor?: string;
  /** M3: the feature level the flow needs (absent = an M2 flow, 0). */
  featureLevel: number;
  /** M3: `false` = only the client runner replays the flow. */
  serverReplay: boolean;
  steps: FlowStep[];
}

const SERVER_ACTIONS: ReadonlySet<string> = new Set([
  'drain',
  'revoke-session',
  'pause-replay',
  'pause-replay-after-bound',
  'resume-replay',
  'unavailable-next',
  'lose-next-live',
  'index-sync',
  'scan-settle',
  'file-policy',
  'ring-expire',
  'media-event',
]);
const ACTOR_ACTIONS: ReadonlySet<string> = new Set([
  'revoke-session',
  'pause-replay',
  'pause-replay-after-bound',
  'resume-replay',
  'unavailable-next',
  'lose-next-live',
]);

/** `{{kind:arg[:arg]}}` inside any string. */
const TOKEN_PATTERN = /\{\{([^{}]*)\}\}/g;
const PRODUCER_KINDS: ReadonlySet<string> = new Set([
  'user',
  'conv',
  'msg',
  'token',
  'ref',
  'team',
  'audit',
]);
const MATCHER_KINDS: ReadonlySet<string> = new Set(['bind', 'absent', 'unordered']);
/** The key of an expected object that forbids keys the expectation does not name. */
export const EXACT_KEY = '{{exact}}';

/**
 * "İstemci görünümünün sözlüğü" (docs/protocol.md "M3 ekleri"): the keys a
 * `client-expect.view.expect` may use, for a conversation view and for a message view.
 */
export const CLIENT_VIEW_KEYS = {
  conversation: [
    'seqWatermark',
    'revWatermark',
    'historyFrontier',
    'lastReadSeq',
    'unread',
    'mentionCount',
    'everyoneMention',
  ],
  message: [
    'id',
    'rev',
    'body',
    'parentId',
    'editedAt',
    'reactions',
    'mentions',
    'deleted',
    'deletedByModerator',
    'displayBody',
    'thread',
    'myReactions',
    'pending',
    'failed',
  ],
} as const;

function isPlainObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

class FlowParseError extends Error {}

function fail(where: string, message: string): never {
  throw new FlowParseError(`${where}: ${message}`);
}

function requireString(value: unknown, where: string, field: string): string {
  if (typeof value !== 'string' || value === '')
    fail(where, `"${field}" must be a non-empty string`);
  return value;
}

function requirePositiveInt(value: unknown, where: string, field: string, min = 1): number {
  if (typeof value !== 'number' || !Number.isInteger(value) || value < min) {
    fail(where, `"${field}" must be an integer >= ${min.toString()}`);
  }
  return value;
}

function parseClose(value: unknown, where: string): WsFixtureClose {
  if (!isPlainObject(value)) fail(where, '"close" must be an object');
  const close: WsFixtureClose = {};
  if (typeof value.code === 'number') close.code = value.code;
  if (typeof value.reason === 'string') close.reason = value.reason;
  return close;
}

function optionalBoolean(value: unknown, where: string, field: string): boolean | undefined {
  if (value === undefined) return undefined;
  if (typeof value !== 'boolean') fail(where, `"${field}" must be a boolean`);
  return value;
}

function parseSeedUsers(
  raw: unknown,
  where: string,
): { users: string[]; userInfo: Record<string, FlowSeedUserInfo> } {
  const usersRaw = raw ?? [];
  if (!Array.isArray(usersRaw)) fail(where, '"seed.users" must be an array');
  const users: string[] = [];
  const userInfo: Record<string, FlowSeedUserInfo> = {};
  usersRaw.forEach((u, i) => {
    const at = `seed.users[${i.toString()}]`;
    if (typeof u === 'string') {
      const name = requireString(u, where, at);
      users.push(name);
      userInfo[name] = { displayName: name, upn: `${name}@corp.example`, active: true };
      return;
    }
    if (!isPlainObject(u)) fail(where, `"${at}" must be a name or an object`);
    const name = requireString(u.name, where, `${at}.name`);
    users.push(name);
    userInfo[name] = {
      displayName:
        u.displayName === undefined
          ? name
          : requireString(u.displayName, where, `${at}.displayName`),
      upn: u.upn === undefined ? `${name}@corp.example` : requireString(u.upn, where, `${at}.upn`),
      active: optionalBoolean(u.active, where, `${at}.active`) ?? true,
    };
  });
  if (new Set(users).size !== users.length) fail(where, 'duplicate seed user');
  return { users, userInfo };
}

function parseSeedTeams(raw: unknown, where: string, userSet: ReadonlySet<string>): FlowSeedTeam[] {
  if (raw === undefined) return [];
  if (!Array.isArray(raw)) fail(where, '"seed.teams" must be an array');
  const names = new Set<string>();
  return raw.map((t, index) => {
    const at = `${where}: seed.teams[${index.toString()}]`;
    if (!isPlainObject(t)) fail(at, 'must be an object');
    const name = requireString(t.name, at, 'name');
    if (names.has(name)) fail(at, `duplicate team name "${name}"`);
    names.add(name);
    if (!Array.isArray(t.members) || t.members.length === 0)
      fail(at, '"members" must be a non-empty array');
    const members = t.members.map((m, mi) => {
      const mat = `${at}.members[${mi.toString()}]`;
      const user = typeof m === 'string' ? m : isPlainObject(m) ? m.user : undefined;
      const role = isPlainObject(m) ? (m.role ?? 'member') : 'member';
      if (typeof user !== 'string' || !userSet.has(user))
        fail(mat, `unknown user "${String(user)}"`);
      if (role !== 'member' && role !== 'owner') fail(mat, '"role" must be "member" or "owner"');
      const member: FlowSeedTeam['members'][number] = { user, role };
      return member;
    });
    if (new Set(members.map((m) => m.user)).size !== members.length) fail(at, 'duplicate member');
    if (!members.some((m) => m.role === 'owner')) fail(at, 'a team needs at least one owner');
    return { name, members };
  });
}

function parseSeed(raw: unknown, where: string): FlowSeed {
  if (raw === undefined) return { users: [], userInfo: {}, teams: [], conversations: [] };
  if (!isPlainObject(raw)) fail(where, '"seed" must be an object');
  const { users, userInfo } = parseSeedUsers(raw.users, where);
  const userSet = new Set(users);
  const teams = parseSeedTeams(raw.teams, where, userSet);
  const conversationsRaw = raw.conversations ?? [];
  if (!Array.isArray(conversationsRaw)) fail(where, '"seed.conversations" must be an array');
  const names = new Set<string>();
  const conversations = conversationsRaw.map((c, index) => {
    const at = `${where}: seed.conversations[${index.toString()}]`;
    if (!isPlainObject(c)) fail(at, 'must be an object');
    const name = requireString(c.name, at, 'name');
    if (names.has(name)) fail(at, `duplicate conversation name "${name}"`);
    names.add(name);
    const type = c.type;
    if (type !== 'dm' && type !== 'group' && type !== 'channel') {
      fail(at, '"type" must be "dm", "group" or "channel"');
    }
    if (!Array.isArray(c.members)) fail(at, '"members" must be an array');
    const members: FlowSeedMember[] = c.members.map((m, mi) => {
      const mat = `${at}.members[${mi.toString()}]`;
      if (typeof m === 'string') {
        if (!userSet.has(m)) fail(mat, `unknown user "${m}"`);
        return { user: m };
      }
      if (!isPlainObject(m)) fail(mat, 'must be a user name or an object');
      const user = requireString(m.user, mat, 'user');
      if (!userSet.has(user)) fail(mat, `unknown user "${user}"`);
      const member: FlowSeedMember = { user };
      if (m.visibleFromSeq !== undefined) {
        member.visibleFromSeq = requirePositiveInt(m.visibleFromSeq, mat, 'visibleFromSeq');
      }
      if (m.role !== undefined) {
        if (m.role !== 'member' && m.role !== 'admin' && m.role !== 'owner') {
          fail(mat, '"role" must be "member", "admin" or "owner"');
        }
        member.role = m.role;
      }
      const muted = optionalBoolean(m.muted, mat, 'muted');
      if (muted !== undefined) member.muted = muted;
      if (m.notifyLevel !== undefined) {
        if (m.notifyLevel !== 'all' && m.notifyLevel !== 'mentions' && m.notifyLevel !== 'none')
          fail(mat, '"notifyLevel" must be "all", "mentions" or "none"');
        member.notifyLevel = m.notifyLevel;
      }
      return member;
    });
    const memberUsers = new Set(members.map((m) => m.user));
    if (memberUsers.size !== members.length) fail(at, 'duplicate member');
    const conversation: FlowSeedConversation = {
      name,
      type,
      members,
      messages: [],
      deleted: [],
      lastRead: {},
      reactions: [],
      edits: [],
    };
    if (type === 'dm') {
      if (members.length !== 2) fail(at, 'a dm has exactly two members');
      if (c.owner !== undefined) fail(at, 'a dm has no owner');
    } else if (c.owner !== undefined) {
      const owner = requireString(c.owner, at, 'owner');
      if (!memberUsers.has(owner)) fail(at, `owner "${owner}" is not a member`);
      conversation.owner = owner;
    } else if (type === 'group') {
      fail(at, 'a group needs an "owner"');
    }
    if (c.title !== undefined) conversation.title = requireString(c.title, at, 'title');
    // M3: teams and channels.
    if (c.team !== undefined) {
      if (type !== 'channel') fail(at, '"team" is only for a channel');
      const team = teams.find((t) => t.name === c.team);
      if (team === undefined) fail(at, `unknown team ${JSON.stringify(c.team)}`);
      conversation.team = team.name;
      const teamUsers = new Set(team.members.map((m) => m.user));
      for (const member of members)
        if (!teamUsers.has(member.user))
          fail(at, `channel member "${member.user}" is not in the team`);
    }
    const general = optionalBoolean(c.general, at, 'general');
    if (general === true) {
      if (conversation.team === undefined) fail(at, 'a General channel needs a "team"');
      if (conversation.title !== undefined) fail(at, 'the General channel has no title');
      if (c.visibility === 'private') fail(at, 'the General channel is public');
      conversation.general = true;
    }
    if (c.visibility !== undefined) {
      if (type !== 'channel') fail(at, '"visibility" is only for a channel');
      if (c.visibility !== 'public' && c.visibility !== 'private')
        fail(at, '"visibility" must be "public" or "private"');
      conversation.visibility = c.visibility;
    }
    if (c.topic !== undefined) conversation.topic = requireString(c.topic, at, 'topic');
    const archived = optionalBoolean(c.archived, at, 'archived');
    if (archived === true) conversation.archived = true;
    const messagesRaw = c.messages ?? [];
    if (!Array.isArray(messagesRaw)) fail(at, '"messages" must be an array');
    let total = 0;
    const replies = new Set<number>();
    conversation.messages = messagesRaw.map((m, mi) => {
      const mat = `${at}.messages[${mi.toString()}]`;
      if (!isPlainObject(m)) fail(mat, 'must be an object');
      const sender = requireString(m.sender, mat, 'sender');
      if (!memberUsers.has(sender)) fail(mat, `sender "${sender}" is not a member`);
      const count = requirePositiveInt(m.count, mat, 'count');
      const batch: FlowSeedMessageBatch = { sender, count };
      if (m.parent !== undefined) {
        const parent = requirePositiveInt(m.parent, mat, 'parent');
        if (parent > total) fail(mat, '"parent" must be an earlier seeded message');
        if (replies.has(parent)) fail(mat, '"parent" must not be a reply');
        batch.parent = parent;
      }
      if (m.mentions !== undefined) {
        if (!Array.isArray(m.mentions)) fail(mat, '"mentions" must be an array of user names');
        batch.mentions = m.mentions.map((u, ui) => {
          const user = requireString(u, mat, `mentions[${ui.toString()}]`);
          if (!userSet.has(user)) fail(mat, `unknown user "${user}" in mentions`);
          return user;
        });
      }
      const everyone = optionalBoolean(m.everyone, mat, 'everyone');
      if (everyone === true) batch.everyone = true;
      if (m.ageSeconds !== undefined)
        batch.ageSeconds = requirePositiveInt(m.ageSeconds, mat, 'ageSeconds', 0);
      for (let i = 1; i <= count; i += 1) if (batch.parent !== undefined) replies.add(total + i);
      total += count;
      return batch;
    });
    const deletedRaw = c.deleted ?? [];
    if (!Array.isArray(deletedRaw)) fail(at, '"deleted" must be an array');
    conversation.deleted = deletedRaw.map((s, si) => {
      const seq = requirePositiveInt(s, at, `deleted[${si.toString()}]`);
      if (seq > total)
        fail(at, `deleted seq ${seq.toString()} is beyond the ${total.toString()} seeded messages`);
      return seq;
    });
    if (new Set(conversation.deleted).size !== conversation.deleted.length) {
      fail(at, 'a seq is deleted twice');
    }
    const reactionsRaw = c.reactions ?? [];
    if (!Array.isArray(reactionsRaw)) fail(at, '"reactions" must be an array');
    conversation.reactions = reactionsRaw.map((r, ri) => {
      const rat = `${at}.reactions[${ri.toString()}]`;
      if (!isPlainObject(r)) fail(rat, 'must be an object');
      const seq = requirePositiveInt(r.seq, rat, 'seq');
      if (seq > total) fail(rat, '"seq" is beyond the seeded messages');
      const user = requireString(r.user, rat, 'user');
      if (!memberUsers.has(user)) fail(rat, `"${user}" is not a member`);
      return { seq, user, emoji: requireString(r.emoji, rat, 'emoji') };
    });
    const editsRaw = c.edits ?? [];
    if (!Array.isArray(editsRaw)) fail(at, '"edits" must be an array');
    conversation.edits = editsRaw.map((e, ei) => {
      const eat = `${at}.edits[${ei.toString()}]`;
      if (!isPlainObject(e)) fail(eat, 'must be an object');
      const seq = requirePositiveInt(e.seq, eat, 'seq');
      if (seq > total) fail(eat, '"seq" is beyond the seeded messages');
      return { seq, body: requireString(e.body, eat, 'body') };
    });
    const lastReadRaw = c.lastRead ?? {};
    if (!isPlainObject(lastReadRaw)) fail(at, '"lastRead" must be an object');
    for (const [user, seq] of Object.entries(lastReadRaw)) {
      if (!memberUsers.has(user)) fail(at, `lastRead for non-member "${user}"`);
      conversation.lastRead[user] = requirePositiveInt(seq, at, `lastRead.${user}`, 0);
    }
    for (const member of members) {
      if (member.visibleFromSeq !== undefined && member.visibleFromSeq > total + 1) {
        fail(at, `visibleFromSeq of "${member.user}" is beyond lastSeq + 1`);
      }
    }
    return conversation;
  });
  for (const team of teams) {
    const generals = conversations.filter((c) => c.team === team.name && c.general === true);
    if (generals.length !== 1) fail(where, `team "${team.name}" needs exactly one General channel`);
    const general = generals[0];
    const teamUsers = team.members.map((m) => m.user).sort();
    const generalUsers = (general?.members ?? []).map((m) => m.user).sort();
    if (teamUsers.join('|') !== generalUsers.join('|'))
      fail(where, `the General channel of "${team.name}" must have exactly the team's members`);
  }
  return { users, userInfo, teams, conversations };
}

function parseActors(
  raw: unknown,
  seed: FlowSeed,
  where: string,
): Record<string, { user?: string }> {
  // An inactive user is neither a default actor nor an actor at all (M3 ekleri, Tohum).
  const active = seed.users.filter((user) => seed.userInfo[user]?.active !== false);
  if (raw === undefined) {
    return Object.fromEntries(active.map((user) => [user, { user }]));
  }
  if (!isPlainObject(raw)) fail(where, '"actors" must be an object');
  const users = new Set(active);
  const actors: Record<string, { user?: string }> = {};
  for (const [name, value] of Object.entries(raw)) {
    if (!isPlainObject(value)) fail(where, `actor "${name}" must be an object`);
    const user = requireString(value.user, where, `actors.${name}.user`);
    if (!users.has(user)) fail(where, `actor "${name}" names unknown user "${user}"`);
    actors[name] = { user };
  }
  return actors;
}

function parseLimits(raw: unknown, where: string): Partial<Record<FlowLimitKey, number>> {
  if (raw === undefined) return {};
  if (!isPlainObject(raw)) fail(where, '"limits" must be an object');
  const limits: Partial<Record<FlowLimitKey, number>> = {};
  for (const [key, value] of Object.entries(raw)) {
    if (!(FLOW_LIMIT_KEYS as readonly string[]).includes(key))
      fail(where, `unknown limit "${key}"`);
    if (typeof value !== 'number' || !(value > 0))
      fail(where, `limit "${key}" must be a positive number`);
    // Burst knobs count tokens; rate knobs (…PerSecond, …PerMinute) are real numbers.
    if (key.endsWith('Burst') && !Number.isInteger(value))
      fail(where, `limit "${key}" must be an integer`);
    if (key === 'webPushEnabled' && value !== 1)
      fail(where, 'limit "webPushEnabled" is written only as 1');
    limits[key as FlowLimitKey] = value;
  }
  return limits;
}

function requireObject(value: unknown, where: string, field: string): Record<string, unknown> {
  if (!isPlainObject(value)) fail(where, `"${field}" must be an object`);
  return value;
}

function parseStep(raw: unknown, where: string, actors: Record<string, unknown>): FlowStep {
  if (!isPlainObject(raw)) fail(where, 'must be an object');
  const dir = raw.dir;
  const actorOf = (): string => {
    const actor = requireString(raw.actor, where, 'actor');
    if (!(actor in actors)) fail(where, `unknown actor "${actor}"`);
    return actor;
  };
  switch (dir) {
    case 'c2s': {
      const step: Extract<FlowStep, { dir: 'c2s' }> = {
        dir,
        actor: actorOf(),
        json: requireObject(raw.json, where, 'json'),
      };
      const queued = optionalBoolean(raw.queued, where, 'queued');
      if (queued === true) step.queued = true;
      return step;
    }
    case 'client-action': {
      const json = requireObject(raw.json, where, 'json');
      // A ClientFrame body: exactly one member (`{"editMessage": {…}}`), no rid.
      if (Object.keys(json).length !== 1)
        fail(where, 'a client-action json must have exactly one ClientFrame body member');
      return { dir, actor: actorOf(), json };
    }
    case 'client-expect': {
      const step: Extract<FlowStep, { dir: 'client-expect' }> = { dir, actor: actorOf() };
      if (raw.quiet === true) step.quiet = true;
      if (raw.view !== undefined) {
        const view = requireObject(raw.view, where, 'view');
        const parsed: FlowClientView = {
          conversation: requireString(view.conversation, where, 'view.conversation'),
          expect: requireObject(view.expect, where, 'view.expect'),
        };
        if (view.seq !== undefined) parsed.seq = requirePositiveInt(view.seq, where, 'view.seq');
        if (view.clientMsgId !== undefined)
          parsed.clientMsgId = requireString(view.clientMsgId, where, 'view.clientMsgId');
        if (parsed.seq !== undefined && parsed.clientMsgId !== undefined)
          fail(where, '"view" names a seq or a clientMsgId, not both');
        step.view = parsed;
      }
      if ((step.quiet === true) === (step.view !== undefined))
        fail(where, 'a client-expect step needs exactly one of "quiet: true" and "view"');
      return step;
    }
    case 's2c': {
      const step: Extract<FlowStep, { dir: 's2c' }> = { dir, actor: actorOf() };
      let forms = 0;
      if (raw.json !== undefined) {
        step.json = requireObject(raw.json, where, 'json');
        forms += 1;
      }
      if (raw.unordered !== undefined) {
        if (!Array.isArray(raw.unordered) || raw.unordered.length < 2) {
          fail(where, '"unordered" must be an array of at least two frames');
        }
        step.unordered = raw.unordered.map((f, i) =>
          requireObject(f, where, `unordered[${i.toString()}]`),
        );
        forms += 1;
      }
      if (raw.messages !== undefined) {
        const m = requireObject(raw.messages, where, 'messages');
        const fromSeq = requirePositiveInt(m.fromSeq, where, 'messages.fromSeq');
        const toSeq = requirePositiveInt(m.toSeq, where, 'messages.toSeq');
        if (toSeq < fromSeq) fail(where, '"messages.toSeq" is below "fromSeq"');
        const event = m.event ?? 'messageAppended';
        if (event !== 'messageAppended' && event !== 'messageChanged') {
          fail(where, '"messages.event" must be "messageAppended" or "messageChanged"');
        }
        step.messages = {
          conversation: requireString(m.conversation, where, 'messages.conversation'),
          fromSeq,
          toSeq,
          event,
        };
        if (m.path !== undefined)
          step.messages.path = requireString(m.path, where, 'messages.path');
        forms += 1;
      }
      if (raw.close !== undefined) {
        step.close = parseClose(raw.close, where);
        forms += 1;
      }
      if (forms !== 1)
        fail(where, 'an s2c step needs exactly one of "json", "unordered", "messages", "close"');
      return step;
    }
    case 'http': {
      const request = requireObject(raw.request, where, 'request');
      const response = requireObject(raw.response, where, 'response');
      const method = requireString(request.method, where, 'request.method');
      if (!['GET', 'POST', 'PUT', 'PATCH', 'DELETE'].includes(method)) {
        fail(where, `unsupported method "${method}"`);
      }
      const path = requireString(request.path, where, 'request.path');
      if (!path.startsWith('/')) fail(where, '"request.path" must start with "/"');
      const parsedRequest: FlowHttpRequest = { method, path };
      if (request.json !== undefined) parsedRequest.json = request.json;
      const parsedResponse: FlowHttpResponse = {
        status: requirePositiveInt(response.status, where, 'response.status', 100),
      };
      if (response.json !== undefined) parsedResponse.json = response.json;
      if (response.headers !== undefined)
        parsedResponse.headers = parseHeaders(response.headers, where, 'response.headers');
      // M4 ("M4 ekleri"): request headers, a text body instead of json, a text response.
      if (request.headers !== undefined)
        parsedRequest.headers = parseHeaders(request.headers, where, 'request.headers');
      if (request.body !== undefined) {
        if (request.json !== undefined) fail(where, '"request" takes "json" or "body", not both');
        const body = requireObject(request.body, where, 'request.body');
        if (Object.keys(body).length !== 1 || typeof body.text !== 'string')
          fail(where, '"request.body" must be {"text": "…"}');
        parsedRequest.body = { text: body.text };
      }
      if (response.text !== undefined) {
        if (response.json !== undefined) fail(where, '"response" takes "json" or "text", not both');
        parsedResponse.text = requireString(response.text, where, 'response.text');
      }
      return { dir, actor: actorOf(), request: parsedRequest, response: parsedResponse };
    }
    case 'barrier':
    case 'drop':
      return { dir, actor: actorOf() };
    case 'server-action': {
      const action = requireString(raw.action, where, 'action');
      if (!SERVER_ACTIONS.has(action)) fail(where, `unknown server action "${action}"`);
      const step: Extract<FlowStep, { dir: 'server-action' }> = {
        dir,
        action: action as FlowServerAction,
      };
      if (raw.actor !== undefined) step.actor = actorOf();
      if (ACTOR_ACTIONS.has(action) && step.actor === undefined) {
        fail(where, `server action "${action}" needs an "actor"`);
      }
      if (raw.verdict !== undefined) {
        if (action !== 'scan-settle') fail(where, '"verdict" belongs to scan-settle');
        if (typeof raw.verdict !== 'string' || !SCAN_VERDICTS.has(raw.verdict))
          fail(where, '"verdict" must be clean, harmful, failed or not-scanned');
        step.verdict = raw.verdict as FlowScanVerdict;
      }
      // M4 ("M4 ekleri"): file-policy sets the policy's unscanned-downloads value; nothing else carries it.
      if (raw.unscannedDownloadAllowed !== undefined && action !== 'file-policy')
        fail(where, '"unscannedDownloadAllowed" belongs to file-policy');
      if (action === 'file-policy') {
        if (typeof raw.unscannedDownloadAllowed !== 'boolean')
          fail(where, 'file-policy needs "unscannedDownloadAllowed": true or false');
        step.unscannedDownloadAllowed = raw.unscannedDownloadAllowed;
      }
      // M5 ("M5 ekleri"): ring-expire takes an optional call, media-event an event, a call and (for a
      // participant's event) a user; nothing else carries them.
      if (raw.call !== undefined) {
        if (action !== 'ring-expire' && action !== 'media-event')
          fail(where, '"call" belongs to ring-expire and media-event');
        if (typeof raw.call !== 'string' || raw.call.length === 0)
          fail(where, '"call" must be a string (a {{ref:…}})');
        step.call = raw.call;
      }
      if (raw.event !== undefined && action !== 'media-event')
        fail(where, '"event" belongs to media-event');
      if (raw.user !== undefined && action !== 'media-event')
        fail(where, '"user" belongs to media-event');
      if (action === 'media-event') {
        if (typeof raw.event !== 'string' || !MEDIA_EVENTS.has(raw.event))
          fail(
            where,
            'media-event needs "event": participant-joined, participant-left or room-finished',
          );
        step.event = raw.event as FlowMediaEvent;
        if (step.call === undefined) fail(where, 'media-event needs "call"');
        const participantEvent = step.event !== 'room-finished';
        if ((raw.user !== undefined) !== participantEvent)
          fail(
            where,
            participantEvent
              ? 'a participant\'s media-event needs "user"'
              : 'room-finished takes no "user"',
          );
        if (raw.user !== undefined) step.user = requireString(raw.user, where, 'user');
      }
      return step;
    }
    default:
      fail(
        where,
        '"dir" must be c2s, s2c, http, barrier, drop, server-action, client-action or client-expect',
      );
  }
}

interface ReferenceContext {
  users: ReadonlySet<string>;
  teams: ReadonlySet<string>;
  actors: ReadonlySet<string>;
  conversations: ReadonlyMap<string, number>;
  /** conversation → its seeded member user names */
  members: ReadonlyMap<string, ReadonlySet<string>>;
  bound: Set<string>;
}

/**
 * Checks every `{{…}}` token of a value: known kind, known names, seeded message seqs, and that a
 * `ref` follows the `bind` that defines it. `expectation` says whether matcher-only tokens are
 * allowed (they are not in what the runner sends).
 */
function checkTokens(
  value: unknown,
  where: string,
  context: ReferenceContext,
  expectation: boolean,
): void {
  if (typeof value === 'string') {
    for (const match of value.matchAll(TOKEN_PATTERN)) {
      const body = match[1] ?? '';
      const [kind = '', ...args] = body.split(':');
      const whole = match[0] === value;
      if (MATCHER_KINDS.has(kind)) {
        if (!expectation) fail(where, `"${match[0]}" may only appear in an expectation`);
        if (!whole) fail(where, `"${match[0]}" must be the whole string`);
        if (kind === 'bind') {
          const name = args.join(':');
          if (name === '') fail(where, '"{{bind:…}}" needs a name');
          context.bound.add(name);
        }
        continue;
      }
      if (!PRODUCER_KINDS.has(kind)) fail(where, `unknown placeholder "${match[0]}"`);
      const arg = args[0] ?? '';
      switch (kind) {
        case 'user':
          if (!context.users.has(arg)) fail(where, `"${match[0]}" names an unknown user`);
          break;
        case 'token':
          if (!context.actors.has(arg)) fail(where, `"${match[0]}" names an unknown actor`);
          break;
        case 'team':
          if (!context.teams.has(arg)) fail(where, `"${match[0]}" names an unknown team`);
          break;
        case 'conv':
          if (!context.conversations.has(arg))
            fail(where, `"${match[0]}" names an unknown conversation`);
          break;
        case 'msg': {
          const count = context.conversations.get(arg);
          const seq = Number(args[1]);
          if (count === undefined || !Number.isInteger(seq) || seq < 1 || seq > count) {
            fail(where, `"${match[0]}" is not a seeded message`);
          }
          break;
        }
        case 'audit': {
          if (!expectation) fail(where, `"${match[0]}" may only appear in an expectation`);
          const [conv = '', user = '', from = '', to = '', ...extra] = args;
          const fromSeq = Number(from);
          const toSeq = Number(to);
          if (extra.length > 0 || args.length !== 4)
            fail(where, '"{{audit:…}}" must be {{audit:<conv>:<user>:<fromSeq>:<toSeq>}}');
          if (!context.conversations.has(conv))
            fail(where, `"${match[0]}" names an unknown conversation`);
          if (context.members.get(conv)?.has(user) !== true)
            fail(where, `"${match[0]}" names a user who is not a member`);
          if (
            !Number.isInteger(fromSeq) ||
            !Number.isInteger(toSeq) ||
            fromSeq < 1 ||
            fromSeq > toSeq
          )
            fail(where, `"${match[0]}" needs 1 <= fromSeq <= toSeq`);
          break;
        }
        case 'ref':
          if (!context.bound.has(args.join(':')))
            fail(where, `"${match[0]}" is used before its bind`);
          break;
        default:
          break;
      }
    }
    return;
  }
  if (Array.isArray(value)) {
    value.forEach((item, i) => {
      if (item === '{{unordered}}' && i !== 0)
        fail(where, '"{{unordered}}" must be the first array item');
      checkTokens(item, where, context, expectation);
    });
    return;
  }
  if (isPlainObject(value)) {
    for (const [key, child] of Object.entries(value)) {
      if (key === EXACT_KEY) {
        if (!expectation) fail(where, `"${EXACT_KEY}" may only appear in an expectation`);
        if (child !== true) fail(where, `"${EXACT_KEY}" must be true`);
        continue;
      }
      checkTokens(key, where, context, false);
      checkTokens(child, where, context, expectation);
    }
  }
}

function validateReferences(fixture: FlowFixture): void {
  const context: ReferenceContext = {
    users: new Set(fixture.seed.users),
    teams: new Set(fixture.seed.teams.map((t) => t.name)),
    actors: new Set(Object.keys(fixture.actors)),
    conversations: new Map(
      fixture.seed.conversations.map((c) => [c.name, c.messages.reduce((n, m) => n + m.count, 0)]),
    ),
    members: new Map(
      fixture.seed.conversations.map((c) => [c.name, new Set(c.members.map((m) => m.user))]),
    ),
    bound: new Set(),
  };
  fixture.steps.forEach((step, index) => {
    const where = `${fixture.file}: steps[${index.toString()}]`;
    switch (step.dir) {
      case 'c2s':
      case 'client-action':
        checkTokens(step.json, where, context, false);
        if (step.dir === 'client-action' && step.actor !== fixture.clientActor)
          fail(where, 'a client-action belongs to the clientActor');
        break;
      case 'client-expect':
        if (step.actor !== fixture.clientActor)
          fail(where, 'a client-expect belongs to the clientActor');
        if (step.view !== undefined) {
          if (!context.conversations.has(step.view.conversation))
            fail(where, `unknown conversation "${step.view.conversation}"`);
          const ofMessage = step.view.seq !== undefined || step.view.clientMsgId !== undefined;
          const allowed: readonly string[] = ofMessage
            ? CLIENT_VIEW_KEYS.message
            : CLIENT_VIEW_KEYS.conversation;
          for (const key of Object.keys(step.view.expect))
            if (!allowed.includes(key))
              fail(
                where,
                `"${key}" is not a key of the ${ofMessage ? 'message' : 'conversation'} view`,
              );
          checkTokens(step.view.expect, where, context, true);
        }
        break;
      case 's2c':
        if (step.json !== undefined) checkTokens(step.json, where, context, true);
        step.unordered?.forEach((frame) => {
          checkTokens(frame, where, context, true);
        });
        if (step.messages !== undefined) {
          const count = context.conversations.get(step.messages.conversation);
          if (count === undefined)
            fail(where, `unknown conversation "${step.messages.conversation}"`);
          if (step.messages.toSeq > count)
            fail(where, '"messages" goes beyond the seeded messages');
        }
        break;
      case 'http':
        checkTokens(step.request.path, where, context, false);
        checkTokens(step.request.json, where, context, false);
        checkTokens(step.request.headers, where, context, false);
        checkTokens(step.request.body?.text, where, context, false);
        checkTokens(step.response.json, where, context, true);
        checkTokens(step.response.headers, where, context, true);
        break;
      case 'server-action':
        // M5 ("M5 ekleri"): a call named by a value bound earlier, a user by its seed name.
        checkTokens(step.call, where, context, false);
        if (step.user !== undefined && !context.users.has(step.user))
          fail(where, `unknown user "${step.user}"`);
        break;
      case 'barrier':
      case 'drop':
        break;
    }
  });
  if (fixture.clientActor !== undefined && !(fixture.clientActor in fixture.actors)) {
    fail(fixture.file, `clientActor "${fixture.clientActor}" is not an actor`);
  }
}

/** M4: an object of lower-case header names with string values. */
function parseHeaders(value: unknown, where: string, name: string): Record<string, string> {
  const headers = requireObject(value, where, name);
  const parsed: Record<string, string> = {};
  for (const [key, header] of Object.entries(headers)) {
    if (key !== key.toLowerCase()) fail(where, `header "${key}" must be lower case`);
    parsed[key] = requireString(header, where, `${name}.${key}`);
  }
  return parsed;
}

/** Parse one v2 file (`api/fixtures/chat/*.json`). Throws with the file and the step on error. */
function parseFeatureLevel(value: unknown, where: string): number {
  if (value === undefined) return 0;
  if (typeof value !== 'number' || !Number.isInteger(value) || value < 0)
    fail(where, '"featureLevel" must be a non-negative integer');
  return value;
}

export function parseFlowFixture(file: string): FlowFixture {
  const parsed: unknown = JSON.parse(readFileSync(file, 'utf8'));
  if (!isPlainObject(parsed)) fail(file, 'fixture root must be an object');
  if (parsed.format !== 2) fail(file, '"format" must be 2');
  const description = requireString(parsed.description, file, 'description');
  const seed = parseSeed(parsed.seed, file);
  const actors = parseActors(parsed.actors, seed, file);
  if (Object.keys(actors).length === 0) fail(file, 'a flow needs at least one actor');
  if (!Array.isArray(parsed.steps) || parsed.steps.length === 0)
    fail(file, '"steps" must be a non-empty array');
  const steps = parsed.steps.map((raw, index) =>
    parseStep(raw, `${file}: steps[${index.toString()}]`, actors),
  );
  const fixture: FlowFixture = {
    name: basename(file).replace(/\.json$/, ''),
    file,
    format: 2,
    description,
    seed,
    actors,
    limits: parseLimits(parsed.limits, file),
    featureLevel: parseFeatureLevel(parsed.featureLevel, file),
    serverReplay: optionalBoolean(parsed.serverReplay, file, 'serverReplay') ?? true,
    steps,
  };
  if (parsed.clientActor !== undefined) {
    fixture.clientActor = requireString(parsed.clientActor, file, 'clientActor');
  }
  validateReferences(fixture);
  return fixture;
}

/** The single actor of a normalised v1 flow. */
export const V1_ACTOR = 'client';

/** Express a v1 fixture as a single-actor v2 flow (docs/protocol.md, "v1'in v2 karşılığı"). */
export function flowFromWsFixture(fixture: WsFixture): FlowFixture {
  const steps: FlowStep[] = fixture.frames.map((entry): FlowStep => {
    if (entry.dir === 'server-action') {
      const action = entry.action ?? '';
      if (!SERVER_ACTIONS.has(action)) fail(fixture.file, `unknown server action "${action}"`);
      return ACTOR_ACTIONS.has(action)
        ? { dir: 'server-action', action: action as FlowServerAction, actor: V1_ACTOR }
        : { dir: 'server-action', action: action as FlowServerAction };
    }
    if (entry.dir === 'c2s') return { dir: 'c2s', actor: V1_ACTOR, json: entry.json ?? {} };
    if (entry.close !== undefined) return { dir: 's2c', actor: V1_ACTOR, close: entry.close };
    return { dir: 's2c', actor: V1_ACTOR, json: entry.json ?? {} };
  });
  if (fixture.close !== undefined)
    steps.push({ dir: 's2c', actor: V1_ACTOR, close: fixture.close });
  const flow: FlowFixture = {
    name: fixture.name,
    file: fixture.file,
    format: 1,
    description: fixture.description ?? '',
    seed: { users: [], userInfo: {}, teams: [], conversations: [] },
    actors: { [V1_ACTOR]: {} },
    limits: {},
    featureLevel: 0,
    serverReplay: true,
    steps,
  };
  if (fixture.clientReplay) flow.clientActor = V1_ACTOR;
  return flow;
}

/** Locate `api/fixtures` by walking up from `startDir`. */
export function findFixturesRoot(startDir: string = process.cwd()): string | null {
  let dir = resolve(startDir);
  for (;;) {
    const candidate = join(dir, 'api', 'fixtures');
    if (existsSync(join(candidate, 'ws'))) return candidate;
    const parent = dirname(dir);
    if (parent === dir) return null;
    dir = parent;
  }
}

/**
 * Load every flow: the v1 files of `ws/` (normalised) and the v2 files of `chat/`, each group
 * sorted by name.
 */
export function loadFlowFixtures(root: string | null = findFixturesRoot()): FlowFixture[] {
  if (root === null) return [];
  const v1 = loadWsFixtures(join(root, 'ws')).map(flowFromWsFixture);
  const chatDir = join(root, 'chat');
  const v2 = existsSync(chatDir)
    ? readdirSync(chatDir)
        .filter((name) => name.endsWith('.json'))
        .sort((a, b) => a.localeCompare(b))
        .map((name) => parseFlowFixture(join(chatDir, name)))
    : [];
  return [...v1, ...v2];
}
