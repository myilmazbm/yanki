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
}

export interface FlowSeedConversation {
  name: string;
  type: 'dm' | 'group' | 'channel';
  owner?: string;
  title?: string;
  members: FlowSeedMember[];
  /** Appended in order; body `seed <seq>`. */
  messages: { sender: string; count: number }[];
  /** Seqs deleted after the messages, in this order; each takes the next rev. */
  deleted: number[];
  /** Read cursors, applied with MarkRead semantics. */
  lastRead: Record<string, number>;
}

export interface FlowSeed {
  users: string[];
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
}

export interface FlowHttpResponse {
  status: number;
  json?: unknown;
  headers?: Record<string, string>;
}

export type FlowStep =
  | { dir: 'c2s'; actor: string; json: Record<string, unknown> }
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
  | { dir: 'server-action'; action: FlowServerAction; actor?: string };

export type FlowServerAction =
  'drain' | 'revoke-session' | 'pause-replay' | 'pause-replay-after-bound' | 'resume-replay';

/** Fixture knobs a runner maps onto its own options (docs/protocol.md, "Kök"). */
export const FLOW_LIMIT_KEYS = [
  'userSendBurst',
  'userSendPerSecond',
  'replayLiveBufferCapacity',
  'maxBodyLength',
  'maxFocus',
  'maxPresenceSubscriptions',
  'maxGroupMembers',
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
  steps: FlowStep[];
}

const SERVER_ACTIONS: ReadonlySet<string> = new Set([
  'drain',
  'revoke-session',
  'pause-replay',
  'pause-replay-after-bound',
  'resume-replay',
]);
const ACTOR_ACTIONS: ReadonlySet<string> = new Set([
  'revoke-session',
  'pause-replay',
  'pause-replay-after-bound',
  'resume-replay',
]);

/** `{{kind:arg[:arg]}}` inside any string. */
const TOKEN_PATTERN = /\{\{([^{}]*)\}\}/g;
const PRODUCER_KINDS: ReadonlySet<string> = new Set(['user', 'conv', 'msg', 'token', 'ref']);
const MATCHER_KINDS: ReadonlySet<string> = new Set(['bind', 'absent', 'unordered']);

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

function parseSeed(raw: unknown, where: string): FlowSeed {
  if (raw === undefined) return { users: [], conversations: [] };
  if (!isPlainObject(raw)) fail(where, '"seed" must be an object');
  const usersRaw = raw.users ?? [];
  if (!Array.isArray(usersRaw)) fail(where, '"seed.users" must be an array');
  const users = usersRaw.map((u, i) => requireString(u, where, `seed.users[${i.toString()}]`));
  if (new Set(users).size !== users.length) fail(where, 'duplicate seed user');
  const userSet = new Set(users);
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
    const messagesRaw = c.messages ?? [];
    if (!Array.isArray(messagesRaw)) fail(at, '"messages" must be an array');
    let total = 0;
    conversation.messages = messagesRaw.map((m, mi) => {
      const mat = `${at}.messages[${mi.toString()}]`;
      if (!isPlainObject(m)) fail(mat, 'must be an object');
      const sender = requireString(m.sender, mat, 'sender');
      if (!memberUsers.has(sender)) fail(mat, `sender "${sender}" is not a member`);
      const count = requirePositiveInt(m.count, mat, 'count');
      total += count;
      return { sender, count };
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
  return { users, conversations };
}

function parseActors(
  raw: unknown,
  seed: FlowSeed,
  where: string,
): Record<string, { user?: string }> {
  if (raw === undefined) {
    return Object.fromEntries(seed.users.map((user) => [user, { user }]));
  }
  if (!isPlainObject(raw)) fail(where, '"actors" must be an object');
  const users = new Set(seed.users);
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
    case 'c2s':
      return { dir, actor: actorOf(), json: requireObject(raw.json, where, 'json') };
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
      if (response.headers !== undefined) {
        const headers = requireObject(response.headers, where, 'response.headers');
        parsedResponse.headers = {};
        for (const [key, value] of Object.entries(headers)) {
          if (key !== key.toLowerCase()) fail(where, `header "${key}" must be lower case`);
          parsedResponse.headers[key] = requireString(value, where, `response.headers.${key}`);
        }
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
      return step;
    }
    default:
      fail(where, '"dir" must be c2s, s2c, http, barrier, drop or server-action');
  }
}

interface ReferenceContext {
  users: ReadonlySet<string>;
  actors: ReadonlySet<string>;
  conversations: ReadonlyMap<string, number>;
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
      checkTokens(key, where, context, false);
      checkTokens(child, where, context, expectation);
    }
  }
}

function validateReferences(fixture: FlowFixture): void {
  const context: ReferenceContext = {
    users: new Set(fixture.seed.users),
    actors: new Set(Object.keys(fixture.actors)),
    conversations: new Map(
      fixture.seed.conversations.map((c) => [c.name, c.messages.reduce((n, m) => n + m.count, 0)]),
    ),
    bound: new Set(),
  };
  fixture.steps.forEach((step, index) => {
    const where = `${fixture.file}: steps[${index.toString()}]`;
    switch (step.dir) {
      case 'c2s':
        checkTokens(step.json, where, context, false);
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
        checkTokens(step.response.json, where, context, true);
        checkTokens(step.response.headers, where, context, true);
        break;
      case 'barrier':
      case 'drop':
      case 'server-action':
        break;
    }
  });
  if (fixture.clientActor !== undefined && !(fixture.clientActor in fixture.actors)) {
    fail(fixture.file, `clientActor "${fixture.clientActor}" is not an actor`);
  }
}

/** Parse one v2 file (`api/fixtures/chat/*.json`). Throws with the file and the step on error. */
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
    seed: { users: [], conversations: [] },
    actors: { [V1_ACTOR]: {} },
    limits: {},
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
