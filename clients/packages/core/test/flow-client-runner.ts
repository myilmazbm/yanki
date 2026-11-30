import { fromJson, toJson } from '@bufbuild/protobuf';
import type { JsonValue } from '@bufbuild/protobuf';
import { ClientFrameSchema, ServerFrameSchema } from '@yanki/protocol/v1';
import type { ClientFrameJson } from '@yanki/protocol/v1';
import type { FlowFixture, FlowStep, FlowValues, MemoryServer } from '@yanki/test-utils';
import {
  createFakeClock,
  flush,
  matchFlow,
  startMemoryServer,
  testUuidV7,
  timestampJson,
} from '@yanki/test-utils';
import {
  createChatClient,
  isYankiApiError,
  isYankiSendError,
  MemoryStorage,
} from '../src/index.js';
import type {
  ChatClient,
  ClientFrameBody,
  HistoryQuery,
  HttpFetch,
  StoredConversation,
} from '../src/index.js';

/**
 * The client runner of the v2 flows (docs/protocol.md "Koşucular"): it replays the
 * `clientActor`'s steps against the real `@yanki/core` chat client. `s2c` frames are played
 * by a passive in-process server; `c2s` frames are produced by the client and matched as a
 * subset (`rid`, `ping.ts` and the ids the client generates — `clientMsgId`, `requestId` — are
 * bound, not compared); `http` steps make the client issue the request through its API module,
 * check it, answer with the fixture's response and let the engine apply the result. Other
 * actors' steps, `barrier` and `server-action` are skipped. Placeholder values are generated
 * here.
 *
 * A `c2s` frame the client produces on an app action is triggered through the app API (the
 * outbox for `sendMessage`, `deleteMessage`, `focus`, `presenceSubscribe`). A frame a conforming
 * app action cannot produce — a body over the announced limit, a reused `clientMsgId`, a frame
 * without `rid`, a backwards `MarkRead` — is sent through the protocol layer
 * (`WsClient.request`/`send`), the same hook the v1 runner uses for `bye`.
 */

export interface FlowRun {
  fixture: FlowFixture;
  client: ChatClient;
  storage: MemoryStorage;
  /** Seed name → generated id. */
  conversations: ReadonlyMap<string, string>;
  /** Steps of the client actor that were executed. */
  executed: number;
}

type Json = Record<string, unknown>;

const WILDCARDS: ReadonlySet<string> = new Set(['…', '...']);
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const TOKEN = /\{\{([^{}]*)\}\}/g;

/** A string field of fixture JSON, `''` when absent or not a string. */
function text(value: unknown): string {
  return typeof value === 'string' ? value : '';
}

function isPlainObject(value: unknown): value is Json {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

/** A value for a field the server fills (`"…"`, an unbound `{{bind:…}}` or `{{ref:…}}`). */
function generate(key: string, nowMs: number): string | number {
  if (key === 'serverTime' || key.endsWith('Time') || key.endsWith('At'))
    return timestampJson(nowMs);
  if (key === 'id' || key.endsWith('Id') || key === 'rid') return testUuidV7(nowMs);
  if (key.endsWith('Ms')) return 1_000;
  return 'placeholder';
}

class Values {
  readonly users = new Map<string, string>();
  readonly teams = new Map<string, string>();
  readonly conversations = new Map<string, string>();
  readonly messages = new Map<string, string>();
  readonly tokens = new Map<string, string>();
  readonly bound = new Map<string, string>();
  /** Fixture literal → the value the client actually used (`rid`, `clientMsgId`). */
  readonly literals = new Map<string, string>();

  constructor(
    readonly fixture: FlowFixture,
    private readonly now: () => number,
  ) {
    for (const user of fixture.seed.users) this.users.set(user, testUuidV7());
    for (const team of fixture.seed.teams) this.teams.set(team.name, testUuidV7());
    for (const seed of fixture.seed.conversations) {
      this.conversations.set(seed.name, testUuidV7());
      let seq = 0;
      for (const batch of seed.messages) {
        for (let i = 0; i < batch.count; i += 1) {
          seq += 1;
          this.messages.set(`${seed.name}:${seq.toString()}`, testUuidV7());
        }
      }
    }
    for (const actor of Object.keys(fixture.actors)) this.tokens.set(actor, `token-${actor}`);
  }

  get flow(): FlowValues {
    return {
      users: this.users,
      teams: this.teams,
      conversations: this.conversations,
      messages: this.messages,
      tokens: this.tokens,
      bound: this.bound,
    };
  }

  private produce(token: string, key: string): string {
    const [kind = '', ...rest] = token.split(':');
    const arg = rest.join(':');
    const lookup = (map: ReadonlyMap<string, string>): string => {
      const value = map.get(arg);
      if (value === undefined) throw new Error(`placeholder {{${token}}} has no value`);
      return value;
    };
    switch (kind) {
      case 'user':
        return lookup(this.users);
      case 'conv':
        return lookup(this.conversations);
      case 'team':
        return lookup(this.teams);
      case 'msg':
        return lookup(this.messages);
      case 'token':
        return lookup(this.tokens);
      case 'ref':
      case 'bind': {
        let value = this.bound.get(arg);
        if (value === undefined) {
          // Bound in a step of another actor, which this runner skips: invent it here.
          value = String(generate(key, this.now()));
          this.bound.set(arg, value);
        }
        return value;
      }
      default:
        throw new Error(`placeholder {{${token}}} is not a value`);
    }
  }

  private text(value: string, key: string): string {
    return value.replace(TOKEN, (_all, token: string) => this.produce(token, key));
  }

  /**
   * The concrete JSON a placeholder-bearing fixture value stands for: `"…"` and unbound binds
   * generated by field name, `{{absent}}` fields removed, `{{unordered}}` markers dropped, and
   * the client's own ids put in place of the fixture's literals.
   */
  materialize(value: unknown, key = ''): unknown {
    if (typeof value === 'string') {
      if (WILDCARDS.has(value)) return generate(key, this.now());
      const concrete = this.text(value, key);
      return this.literals.get(concrete) ?? concrete;
    }
    if (Array.isArray(value)) {
      return value
        .filter((item) => item !== '{{unordered}}')
        .map((item) => this.materialize(item, key));
    }
    if (isPlainObject(value)) {
      const out: Json = {};
      for (const [childKey, child] of Object.entries(value)) {
        if (child === '{{absent}}') continue;
        out[this.text(childKey, childKey)] = this.materialize(child, childKey);
      }
      return out;
    }
    return value;
  }

  conversationName(id: string): string | undefined {
    for (const [name, value] of this.conversations) if (value === id) return name;
    return undefined;
  }
}

/** The frames a `messages` expectation stands for, as the server would send them. */
function seededFrames(
  values: Values,
  range: NonNullable<Extract<FlowStep, { dir: 's2c' }>['messages']>,
  nowMs: number,
): Json[] {
  const seed = values.fixture.seed.conversations.find((c) => c.name === range.conversation);
  if (seed === undefined) throw new Error(`unknown conversation ${range.conversation}`);
  const senders: string[] = [];
  for (const batch of seed.messages)
    for (let i = 0; i < batch.count; i += 1) senders.push(batch.sender);
  const frames: Json[] = [];
  for (let seq = range.fromSeq; seq <= range.toSeq; seq += 1) {
    const deletedAt = seed.deleted.indexOf(seq);
    const message: Json = {
      id: values.messages.get(`${range.conversation}:${seq.toString()}`),
      conversationId: values.conversations.get(range.conversation),
      seq: seq.toString(),
      senderId: values.users.get(senders[seq - 1] ?? ''),
      clientMsgId: testUuidV7(nowMs),
      createdAt: timestampJson(nowMs),
    };
    if (deletedAt >= 0) {
      message.rev = (deletedAt + 1).toString();
      message.deletedAt = timestampJson(nowMs);
    } else {
      message.body = `seed ${seq.toString()}`;
    }
    const body: Json = { message };
    if (range.path !== undefined) body.path = range.path;
    frames.push({ id: testUuidV7(nowMs), [range.event]: body });
  }
  return frames;
}

/** Fill what a partial (subset) fixture response leaves out, so the client can parse it. */
function completeMessage(
  values: Values,
  raw: unknown,
  conversationId: string,
  nowMs: number,
): Json {
  const message = isPlainObject(raw) ? { ...raw } : {};
  const name = values.conversationName(conversationId) ?? '';
  // A change row may name a seeded message by id only: its seq follows from the seed.
  let seq = typeof message.seq === 'string' ? message.seq : '0';
  if (typeof message.seq !== 'string' && typeof message.id === 'string') {
    for (const [key, id] of values.messages)
      if (id === message.id && key.startsWith(`${name}:`)) seq = key.slice(name.length + 1);
    message.seq = seq;
  }
  const seed = values.fixture.seed.conversations.find((c) => c.name === name);
  const senders: string[] = [];
  for (const batch of seed?.messages ?? [])
    for (let i = 0; i < batch.count; i += 1) senders.push(batch.sender);
  message.conversationId ??= conversationId;
  message.id ??= values.messages.get(`${name}:${seq}`) ?? testUuidV7(nowMs);
  message.senderId ??= values.users.get(senders[Number(seq) - 1] ?? '') ?? testUuidV7(nowMs);
  message.clientMsgId ??= testUuidV7(nowMs);
  message.createdAt ??= timestampJson(nowMs);
  return message;
}

function completeResponse(values: Values, path: string, raw: unknown, nowMs: number): unknown {
  if (!isPlainObject(raw)) return raw;
  const body: Json = { ...raw };
  const segments = path.split('?')[0]?.split('/') ?? [];
  if (path.startsWith('/api/v1/sync')) {
    const rows = Array.isArray(body.conversations) ? body.conversations : [];
    body.conversations = rows.map((row) => {
      const r = isPlainObject(row) ? { ...row } : {};
      const seed = values.fixture.seed.conversations.find(
        (c) => values.conversations.get(c.name) === r.id,
      );
      r.type ??= seed?.type ?? 'group';
      r.role ??= 'member';
      r.lastSeq ??= '0';
      r.lastRev ??= '0';
      r.lastReadSeq ??= '0';
      r.visibleFromSeq ??= '1';
      r.membersRev ??= '1';
      return r;
    });
    body.serverTime ??= timestampJson(nowMs);
    return body;
  }
  if (isPlainObject(body.conversation) && segments[3] === 'conversations') {
    // POST /conversations/dm and /conversations/group: a row like a /sync row.
    const r = { ...body.conversation };
    r.type ??= segments[4] === 'dm' ? 'dm' : 'group';
    r.role ??= segments[4] === 'dm' ? 'member' : 'owner';
    r.lastSeq ??= '0';
    r.lastRev ??= '0';
    r.lastReadSeq ??= '0';
    r.visibleFromSeq ??= '1';
    r.membersRev ??= '1';
    body.conversation = r;
    return body;
  }
  const conversationId = segments[4] ?? '';
  if (segments[5] === 'messages') {
    body.messages = (Array.isArray(body.messages) ? body.messages : []).map((m) =>
      completeMessage(values, m, conversationId, nowMs),
    );
    body.hasMore ??= false;
  } else if (segments[5] === 'changes') {
    body.changes = (Array.isArray(body.changes) ? body.changes : []).map((m) =>
      completeMessage(values, m, conversationId, nowMs),
    );
    body.hasMore ??= false;
  }
  return body;
}

function bigintOrUndefined(params: URLSearchParams, name: string): bigint | undefined {
  const raw = params.get(name);
  return raw === null ? undefined : BigInt(raw);
}

/** Run one v2 flow as its client actor. Throws with the step on the first mismatch. */
export async function runClientFlow(
  fixture: FlowFixture,
  inspect?: (run: FlowRun) => Promise<void> | void,
): Promise<FlowRun> {
  const actor = fixture.clientActor;
  if (actor === undefined) throw new Error(`${fixture.name}: no clientActor`);
  const clock = createFakeClock();
  const values = new Values(fixture, () => clock.now());
  const steps = fixture.steps.filter(
    (step): step is Extract<FlowStep, { dir: 'c2s' | 's2c' | 'http' | 'drop' }> =>
      'actor' in step &&
      step.actor === actor &&
      (step.dir === 'c2s' || step.dir === 's2c' || step.dir === 'http' || step.dir === 'drop'),
  );
  // A client actor without a Hello only makes HTTP calls: the client never opens its socket
  // (docs/protocol.md "M3 ekleri", Koşucuların M3 sorumlulukları).
  const firstHello = steps.find((step) => step.dir === 'c2s' && isPlainObject(step.json.hello));
  const httpOnly = firstHello === undefined;
  if (httpOnly && steps.some((step) => step.dir !== 'http'))
    throw new Error(`${fixture.name}: the client actor never says Hello`);
  const hello =
    firstHello?.dir === 'c2s'
      ? (values.materialize(firstHello.json.hello) as Json)
      : { token: values.tokens.get(actor) ?? '' };
  const user = fixture.actors[actor]?.user;
  const userId = user === undefined ? undefined : values.users.get(user);
  if (userId === undefined) throw new Error(`${fixture.name}: the client actor has no seeded user`);

  // The client's prior state, as its first Hello reveals it: the conversations it resumes.
  const storage = new MemoryStorage();
  const since = (isPlainObject(hello.since) ? hello.since : {}) as Record<string, string>;
  const sinceRev = (isPlainObject(hello.sinceRev) ? hello.sinceRev : {}) as Record<string, string>;
  const resumed: StoredConversation[] = [];
  for (const id of new Set([...Object.keys(since), ...Object.keys(sinceRev)])) {
    const seed = fixture.seed.conversations.find((c) => values.conversations.get(c.name) === id);
    const w = BigInt(since[id] ?? '0');
    const wr = BigInt(sinceRev[id] ?? '0');
    resumed.push({
      id,
      synced: true,
      type: seed?.type ?? 'group',
      role: 'member',
      lastSeq: w,
      lastRev: wr,
      lastReadSeq: 0n,
      visibleFromSeq: 1n,
      membersRev: 1n,
      historyFrontier: w,
      seqWatermark: w,
      revWatermark: wr,
      seqApplied: [],
      revApplied: [],
      membersStale: false,
    });
  }
  if (resumed.length > 0) await storage.write({ putConversations: resumed });

  // A passive server: it plays what the runner hands it and answers nothing by itself.
  const server: MemoryServer = startMemoryServer({ autoWelcome: false, autoPong: false });
  let pendingResponse: { status: number; json: unknown; headers: Record<string, string> } | null =
    null;
  const requests: { url: string; method: string; body?: string }[] = [];
  const fetch: HttpFetch = (url, init) => {
    requests.push({
      url,
      method: init.method,
      ...(init.body === undefined ? {} : { body: init.body }),
    });
    const response = pendingResponse;
    pendingResponse = null;
    if (response === null) return new Promise(() => undefined); // spontaneous: never answered
    return Promise.resolve({
      status: response.status,
      headers: { get: (name: string) => response.headers[name.toLowerCase()] ?? null },
      text: () => Promise.resolve(JSON.stringify(response.json)),
    });
  };
  const client = createChatClient({
    endpoints: ['ws://flow.corp.example/ws'],
    baseUrl: 'https://flow.corp.example',
    fetch,
    getToken: () => Promise.resolve(typeof hello.token === 'string' ? hello.token : ''),
    deviceId: typeof hello.deviceId === 'string' ? hello.deviceId : testUuidV7(),
    userId,
    client: { platform: 'web', appVersion: '0.1.0', os: 'flow', locale: 'tr-TR' },
    storage,
    webSocketFactory: server.webSocketFactory,
    timers: clock,
    random: () => 0.5,
  });

  const settle = async (rounds = 8): Promise<void> => {
    for (let i = 0; i < rounds; i += 1) await flush();
  };
  let cursor = 0;
  const nextClientFrame = async (where: string): Promise<ClientFrameJson> => {
    for (let i = 0; i < 50 && server.received.length <= cursor; i += 1) await settle(2);
    const frame = server.received[cursor]?.frame;
    if (frame === undefined) throw new Error(`${where}: the client sent nothing`);
    cursor += 1;
    return frame;
  };
  const raw = (json: Json): void => {
    const frame = fromJson(ClientFrameSchema, json as JsonValue);
    const body = frame.body as ClientFrameBody;
    if (frame.rid === '') client.ws.send(body);
    else client.ws.request(body).catch(() => undefined);
  };

  /** `original` is the fixture's frame, `json` its materialized form. */
  const trigger = async (original: Json, json: Json): Promise<void> => {
    const ignore = (): undefined => undefined;
    if (isPlainObject(json.sendMessage) && isPlainObject(original.sendMessage)) {
      const send = json.sendMessage;
      const literal = text(original.sendMessage.clientMsgId);
      const reused = [...values.literals.keys()].includes(literal);
      if (json.rid !== undefined && UUID.test(literal) && !reused) {
        try {
          await client.send(text(send.conversationId), text(send.body), text(send.metadata));
          return;
        } catch (error) {
          if (!isYankiSendError(error)) throw error;
          // Refused locally (over a limit, malformed): only the protocol layer can send it.
        }
      }
      raw(json);
      return;
    }
    if (isPlainObject(json.deleteMessage)) {
      const del = json.deleteMessage;
      void client.deleteMessage(text(del.conversationId), text(del.messageId)).catch(ignore);
      return;
    }
    if (isPlainObject(json.focus)) {
      const ids = Array.isArray(json.focus.conversationIds) ? json.focus.conversationIds : [];
      void client.focus(ids.map(String)).catch(ignore);
      return;
    }
    if (isPlainObject(json.presenceSubscribe)) {
      const ids = Array.isArray(json.presenceSubscribe.userIds)
        ? json.presenceSubscribe.userIds
        : [];
      void client.subscribePresence(ids.map(String)).catch(ignore);
      return;
    }
    if (isPlainObject(json.bye)) {
      client.stop();
      return;
    }
    raw(json);
  };

  const http = async (step: Extract<FlowStep, { dir: 'http' }>, where: string): Promise<void> => {
    const path = values.materialize(step.request.path) as string;
    const url = new URL(path, 'https://flow.corp.example');
    const segments = url.pathname.split('/');
    pendingResponse = {
      status: step.response.status,
      json: completeResponse(
        values,
        path,
        values.materialize(step.response.json ?? {}),
        clock.now(),
      ),
      headers: values.materialize(step.response.headers ?? {}) as Record<string, string>,
    };
    const before = requests.length;
    const conversationId = segments[4] ?? '';
    const body = (): Json =>
      isPlainObject(step.request.json) ? (values.materialize(step.request.json) as Json) : {};
    const ids = (value: unknown): string[] => (Array.isArray(value) ? value.map(String) : []);
    const sent = { raw: false };
    const call = async (): Promise<void> => {
      const method = step.request.method;
      if (method === 'POST' && url.pathname === '/api/v1/conversations/dm') {
        await client.createDm(text(body().userId));
      } else if (method === 'POST' && url.pathname === '/api/v1/conversations/group') {
        const group = body();
        await client.createGroup(
          ids(group.memberUserIds),
          typeof group.title === 'string' ? group.title : undefined,
          typeof group.requestId === 'string' ? group.requestId : undefined,
        );
      } else if (method === 'POST' && segments[5] === 'members' && segments.length === 6) {
        const add = body();
        await client.addMembers(conversationId, ids(add.userIds), add.includeHistory === true);
      } else if (method === 'DELETE' && segments[5] === 'members' && segments.length === 7) {
        await client.removeMember(conversationId, decodeURIComponent(segments[6] ?? ''));
      } else if (
        method === 'GET' &&
        segments[5] === 'changes' &&
        !url.searchParams.has('sinceRev')
      ) {
        // A request the API module cannot express: sent as is, like a raw WS frame.
        const response = await fetch(url.toString(), { method, headers: {}, credentials: 'omit' });
        if (response.status !== step.response.status)
          throw new Error(`${where}: expected HTTP ${step.response.status.toString()}`);
        sent.raw = true;
      } else if (step.request.method === 'GET' && url.pathname === '/api/v1/sync') {
        await client.engine.applySync(await client.api.sync());
      } else if (step.request.method === 'GET' && segments[5] === 'messages') {
        const query: HistoryQuery = {};
        const after = bigintOrUndefined(url.searchParams, 'afterSeq');
        const beforeSeq = bigintOrUndefined(url.searchParams, 'beforeSeq');
        const limit = url.searchParams.get('limit');
        if (after !== undefined) query.afterSeq = after;
        if (beforeSeq !== undefined) query.beforeSeq = beforeSeq;
        if (limit !== null) query.limit = Number(limit);
        await client.engine.applyHistoryPage(
          conversationId,
          query,
          await client.api.history(conversationId, query),
        );
      } else if (step.request.method === 'GET' && segments[5] === 'changes') {
        const sinceRevValue = bigintOrUndefined(url.searchParams, 'sinceRev') ?? 0n;
        const limit = url.searchParams.get('limit');
        const page = await client.api.changes(
          conversationId,
          sinceRevValue,
          limit === null ? undefined : Number(limit),
        );
        await client.engine.applyChangesPage(conversationId, sinceRevValue, page);
      } else if (step.request.method === 'GET' && segments[5] === 'members') {
        await client.members(conversationId);
      } else {
        throw new Error(
          `${where}: the runner has no client call for ${step.request.method} ${url.pathname}`,
        );
      }
    };
    try {
      await call();
      if (step.response.status >= 400 && !sent.raw)
        throw new Error(`${where}: expected the call to fail`);
    } catch (error) {
      if (!isYankiApiError(error) || error.status !== step.response.status) throw error;
    }
    const request = requests[before];
    if (request === undefined) throw new Error(`${where}: the client made no request`);
    const actual = new URL(request.url);
    if (request.method !== step.request.method || actual.pathname + actual.search !== path) {
      throw new Error(
        `${where}: the client requested ${request.method} ${actual.pathname}${actual.search}, expected ${step.request.method} ${path}`,
      );
    }
    if (step.request.json !== undefined) {
      const mismatch = matchFlow(
        step.request.json,
        JSON.parse(request.body ?? 'null'),
        values.flow,
        '$request',
      );
      if (mismatch !== null) throw new Error(`${where}: ${mismatch}`);
    }
  };

  let executed = 0;
  try {
    if (!httpOnly) await client.start();
    for (const [index, step] of steps.entries()) {
      const where = `${fixture.name} [${actor} ${index.toString()}] ${step.dir}`;
      executed += 1;
      switch (step.dir) {
        case 'c2s': {
          const isHello = isPlainObject(step.json.hello);
          if (!isHello) await trigger(step.json, values.materialize(step.json) as Json);
          const actual = await nextClientFrame(where);
          // The client chooses rid, ping.ts and the ids it generates: bind them, do not compare.
          const literalId = isPlainObject(step.json.sendMessage)
            ? step.json.sendMessage.clientMsgId
            : undefined;
          const reused = typeof literalId === 'string' && values.literals.has(literalId);
          const concrete = values.materialize(step.json) as Json;
          delete concrete.rid;
          if (isPlainObject(concrete.ping)) delete concrete.ping.ts;
          if (isPlainObject(concrete.sendMessage) && !reused)
            delete concrete.sendMessage.clientMsgId;
          // Compare in canonical proto3 JSON: an empty string and an absent field are the same.
          const expected = toJson(
            ClientFrameSchema,
            fromJson(ClientFrameSchema, concrete as JsonValue),
          ) as Json;
          const mismatch = matchFlow(expected, actual, values.flow, '$');
          if (mismatch !== null) {
            throw new Error(
              `${where}: ${mismatch}\n  expected: ${JSON.stringify(step.json)}\n  actual:   ${JSON.stringify(actual)}`,
            );
          }
          if (typeof step.json.rid === 'string' && typeof actual.rid === 'string') {
            values.literals.set(step.json.rid, actual.rid);
          }
          const actualId = actual.sendMessage?.clientMsgId;
          if (typeof literalId === 'string' && actualId !== undefined && literalId !== actualId) {
            values.literals.set(literalId, actualId);
          }
          break;
        }
        case 's2c': {
          if (step.close !== undefined) {
            server.latest().close(step.close.code ?? 1000, step.close.reason ?? '');
            await settle();
            break;
          }
          const frames: Json[] = [];
          if (step.json !== undefined) frames.push(values.materialize(step.json) as Json);
          for (const item of step.unordered ?? []) frames.push(values.materialize(item) as Json);
          if (step.messages !== undefined)
            frames.push(...seededFrames(values, step.messages, clock.now()));
          for (const frame of frames) {
            try {
              fromJson(ServerFrameSchema, frame as JsonValue, { ignoreUnknownFields: false });
            } catch (error) {
              throw new Error(
                `${where}: not a ServerFrame after materialization: ${String(error)}\n  ${JSON.stringify(frame)}`,
              );
            }
            server.latest().send(frame);
          }
          await settle();
          break;
        }
        case 'http':
          await http(step, where);
          await settle();
          break;
        case 'drop':
          server.latest().drop();
          await settle();
          break;
      }
    }
    await settle();
    const run: FlowRun = {
      fixture,
      client,
      storage,
      conversations: values.conversations,
      executed,
    };
    await inspect?.(run);
    return run;
  } finally {
    client.stop();
    clock.clearAll();
    await server.close();
  }
}
