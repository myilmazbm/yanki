import { fromJson, toJson } from '@bufbuild/protobuf';
import type { JsonValue } from '@bufbuild/protobuf';
import { ClientFrameSchema, ServerFrameSchema } from '@yanki/protocol/v1';
import type { ClientFrameJson } from '@yanki/protocol/v1';
import type { FlowFixture, FlowStep, MemoryServer } from '@yanki/test-utils';
import {
  ClientFlowValues,
  clientFlowSteps,
  createFakeClock,
  flush,
  matchFlow,
  seedClientFlow,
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
  MessageMentions,
  SendExtras,
  MessageRef,
  MessageView,
  SearchQuery,
  StoredConversation,
} from '../src/index.js';

/**
 * The client runner of the v2 flows (docs/protocol.md "Koşucular", "M3 ekleri"): it replays the
 * `clientActor`'s steps against the real `@yanki/core` chat client. `s2c` frames are played by a
 * passive in-process server; `c2s` frames are produced by the client and matched as a subset
 * (`rid`, `ping.ts` and the ids the client generates — `clientMsgId`, `requestId` — are bound,
 * not compared); `http` steps make the client issue the request through its API module, check it,
 * answer with the fixture's response and let the engine apply the result. `client-action` calls
 * the app action without waiting for a frame; `client-expect` checks that nothing was sent
 * (`quiet`) or matches the client's view (the view dictionary of "M3 ekleri"); a `queued` `c2s`
 * frame is the next frame an earlier action produced. Other actors' steps, `barrier` and
 * `server-action` are skipped. The seed's ids and the seeded state come from the harness of
 * `@yanki/test-utils` (`seedClientFlow`: the reference server seeded the same way).
 *
 * A `c2s` frame the client produces on an app action is triggered through the app API. A frame a
 * conforming app action cannot produce — a body over the announced limit, a reused `clientMsgId`,
 * a frame without `rid`, a backwards `MarkRead` — is sent through the protocol layer
 * (`WsClient.request`/`send`). An HTTP request the API modules cannot express (a malformed query
 * that the server answers with `400` or `422`) is sent as written.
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

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/** A string field of fixture JSON, `''` when absent or not a string. */
function text(value: unknown): string {
  return typeof value === 'string' ? value : '';
}

function isPlainObject(value: unknown): value is Json {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function ids(value: unknown): string[] {
  return Array.isArray(value) ? value.map(String) : [];
}

function mentionsOf(value: unknown): MessageMentions | undefined {
  if (!isPlainObject(value)) return undefined;
  return { userIds: ids(value.userIds), everyone: value.everyone === true };
}

function bigintOrUndefined(params: URLSearchParams, name: string): bigint | undefined {
  const raw = params.get(name);
  return raw === null ? undefined : BigInt(raw);
}

function numberOrUndefined(params: URLSearchParams, name: string): number | undefined {
  const raw = params.get(name);
  return raw === null ? undefined : Number(raw);
}

function historyQuery(params: URLSearchParams): HistoryQuery {
  const query: HistoryQuery = {};
  const after = bigintOrUndefined(params, 'afterSeq');
  const before = bigintOrUndefined(params, 'beforeSeq');
  const limit = numberOrUndefined(params, 'limit');
  if (after !== undefined) query.afterSeq = after;
  if (before !== undefined) query.beforeSeq = before;
  if (limit !== undefined) query.limit = limit;
  return query;
}

/** The view of a message as the client view dictionary names its keys ("M3 ekleri"). */
function messageViewJson(view: MessageView): Json {
  const stored = view.stored;
  const out: Json = {
    displayBody: view.displayBody,
    pending: [...view.pending],
    failed: view.failed,
    reactions: (stored?.reactions ?? []).map((g) => ({
      emoji: g.emoji,
      count: g.count,
      userIds: [...g.userIds],
    })),
    deleted: stored?.deletedAt !== undefined,
    deletedByModerator: stored?.deletedByModerator === true,
  };
  if (stored !== undefined) {
    out.id = stored.id;
    out.rev = stored.rev.toString();
    if (stored.deletedAt === undefined) out.body = stored.body;
    if (stored.parentId !== undefined) out.parentId = stored.parentId;
    if (stored.editedAt !== undefined) out.editedAt = timestampJson(stored.editedAt);
    if (stored.mentions !== undefined) {
      const mentions: Json = { userIds: [...stored.mentions.userIds] };
      if (stored.mentions.everyone) mentions.everyone = true;
      out.mentions = mentions;
    }
  }
  if (view.thread !== undefined) {
    out.thread = {
      replyCount: view.thread.replyCount,
      lastReplySeq: view.thread.lastReplySeq.toString(),
    };
  }
  return out;
}

/** Run one v2 flow as its client actor. Throws with the step on the first mismatch. */
export async function runClientFlow(
  fixture: FlowFixture,
  inspect?: (run: FlowRun) => Promise<void> | void,
): Promise<FlowRun> {
  const actor = fixture.clientActor;
  if (actor === undefined) throw new Error(`${fixture.name}: no clientActor`);
  const clock = createFakeClock();
  const seed = seedClientFlow(fixture, { now: clock.now() });
  const values = new ClientFlowValues(fixture, seed.values, () => clock.now());
  const flow = values.flow;
  const steps = clientFlowSteps(fixture);
  // A client actor without a Hello only makes HTTP calls: the client never opens its socket
  // (docs/protocol.md "M3 ekleri", Koşucuların M3 sorumlulukları).
  const firstHello = steps.find((step) => step.dir === 'c2s' && isPlainObject(step.json.hello));
  const httpOnly = firstHello === undefined;
  if (httpOnly && steps.some((step) => step.dir !== 'http'))
    throw new Error(`${fixture.name}: the client actor never says Hello`);
  const hello =
    firstHello?.dir === 'c2s'
      ? (values.materialize(firstHello.json.hello) as Json)
      : { token: flow.tokens.get(actor) ?? '' };
  const user = fixture.actors[actor]?.user;
  const userId = user === undefined ? undefined : flow.users.get(user);
  if (userId === undefined) throw new Error(`${fixture.name}: the client actor has no seeded user`);

  // The client's prior state, as its first Hello reveals it: the conversations it resumes.
  const storage = new MemoryStorage();
  const since = (isPlainObject(hello.since) ? hello.since : {}) as Record<string, string>;
  const sinceRev = (isPlainObject(hello.sinceRev) ? hello.sinceRev : {}) as Record<string, string>;
  const resumed: StoredConversation[] = [];
  for (const id of new Set([...Object.keys(since), ...Object.keys(sinceRev)])) {
    const seeded = fixture.seed.conversations.find((c) => flow.conversations.get(c.name) === id);
    const w = BigInt(since[id] ?? '0');
    const wr = BigInt(sinceRev[id] ?? '0');
    resumed.push({
      id,
      synced: true,
      type: seeded?.type ?? 'group',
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
  const respond = (response: {
    status: number;
    json: unknown;
    headers: Record<string, string>;
  }): ReturnType<HttpFetch> =>
    Promise.resolve({
      status: response.status,
      headers: { get: (name: string) => response.headers[name.toLowerCase()] ?? null },
      text: () => Promise.resolve(JSON.stringify(response.json)),
    });
  const fetch: HttpFetch = (url, init) => {
    requests.push({
      url,
      method: init.method,
      ...(init.body === undefined ? {} : { body: init.body }),
    });
    const response = pendingResponse;
    pendingResponse = null;
    if (response === null) return new Promise(() => undefined); // spontaneous: never answered
    return respond(response);
  };
  /** Every frame the client wrote, in order. */
  const sent: ClientFrameJson[] = [];
  const client = createChatClient({
    endpoints: ['ws://flow.corp.example/ws'],
    baseUrl: 'https://flow.corp.example',
    fetch,
    getToken: () => Promise.resolve(typeof hello.token === 'string' ? hello.token : ''),
    deviceId: typeof hello.deviceId === 'string' ? hello.deviceId : testUuidV7(),
    userId,
    client: { platform: 'web', appVersion: '0.1.0', os: 'flow', locale: 'tr-TR' },
    storage,
    webSocketFactory: (url) => {
      // Every frame the client writes is recorded here, then reaches the passive server.
      const socket = server.webSocketFactory(url);
      const write = socket.send.bind(socket);
      socket.send = (data: string): void => {
        sent.push(JSON.parse(data) as ClientFrameJson);
        write(data);
      };
      return socket;
    },
    timers: clock,
    random: () => 0.5,
  });

  const settle = async (rounds = 8): Promise<void> => {
    for (let i = 0; i < rounds; i += 1) await flush();
  };
  let cursor = 0;
  /**
   * The next frame the client wrote. With `later`, the frame comes after a delay of the client's own
   * (an outbox retry after its backoff, a reconnect after a drop), so virtual time runs on, in
   * small steps, until it is written (at most a minute).
   */
  const nextClientFrame = async (where: string, later = false): Promise<ClientFrameJson> => {
    for (let i = 0; i < 50 && sent.length <= cursor; i += 1) await settle(2);
    for (let waited = 0; later && sent.length <= cursor && waited < 60_000; waited += 250) {
      await clock.advanceAsync(250);
      await settle(2);
    }
    const frame = sent[cursor];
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
  /** A message reference: a fixture `clientMsgId` literal of a send names that send. */
  const refOf = (original: unknown, concrete: string): MessageRef => {
    const literal = text(original);
    const mapped = values.literals.get(literal);
    if (mapped !== undefined && sendLiterals.has(literal)) return { clientMsgId: mapped };
    return { messageId: concrete };
  };
  /** Fixture literals of `clientMsgId`s the client generated. */
  const sendLiterals = new Set<string>();

  /**
   * Trigger the app action of a client frame. `frameExpected`: a `c2s` step (the frame is matched
   * next); otherwise a `client-action`, whose frame (if any) a later `queued` step matches.
   */
  const trigger = async (original: Json, json: Json, frameExpected: boolean): Promise<void> => {
    const ignore = (): undefined => undefined;
    if (isPlainObject(json.sendMessage) && isPlainObject(original.sendMessage)) {
      const send = json.sendMessage;
      const literal = text(original.sendMessage.clientMsgId);
      const reused = values.literals.has(literal);
      if ((json.rid !== undefined || !frameExpected) && UUID.test(literal) && !reused) {
        try {
          const extras: SendExtras = {};
          if (typeof send.parentId === 'string') extras.parentId = send.parentId;
          const mentions = mentionsOf(send.mentions);
          if (mentions !== undefined) extras.mentions = mentions;
          // M4: the frame names the files by id; the queue keeps their description, which a flow
          // does not carry (only the ids reach the wire).
          if (Array.isArray(send.attachmentIds) && send.attachmentIds.length > 0)
            extras.attachments = send.attachmentIds.map((id) => ({
              id: text(id),
              name: 'file',
              mediaType: 'application/octet-stream',
              size: 1,
            }));
          const clientMsgId = await client.send(
            text(send.conversationId),
            text(send.body),
            text(send.metadata),
            extras,
          );
          values.literals.set(literal, clientMsgId);
          sendLiterals.add(literal);
          return;
        } catch (error) {
          if (!isYankiSendError(error)) throw error;
          // Refused locally (over a limit, malformed): only the protocol layer can send it.
        }
      }
      raw(json);
      return;
    }
    const target = (key: string): { conversationId: string; ref: MessageRef } | undefined => {
      const value = json[key];
      const before = original[key];
      if (!isPlainObject(value) || !isPlainObject(before)) return undefined;
      return {
        conversationId: text(value.conversationId),
        ref: refOf(before.messageId, text(value.messageId)),
      };
    };
    const del = target('deleteMessage');
    if (del !== undefined) {
      void client.deleteMessage(del.conversationId, del.ref).catch(ignore);
      return;
    }
    const local = async (action: () => Promise<void>): Promise<void> => {
      try {
        await action();
      } catch (error) {
        // Refused locally (an empty body, a non-standard emoji): only the protocol layer sends it.
        if (!isYankiSendError(error) || !frameExpected) throw error;
        raw(json);
      }
    };
    const edit = target('editMessage');
    if (edit !== undefined && isPlainObject(json.editMessage)) {
      const body = json.editMessage;
      await local(() =>
        client.editMessage(
          edit.conversationId,
          edit.ref,
          text(body.body),
          mentionsOf(body.mentions),
        ),
      );
      return;
    }
    for (const [key, add] of [
      ['addReaction', true],
      ['removeReaction', false],
    ] as const) {
      const reaction = target(key);
      const body = json[key];
      if (reaction === undefined || !isPlainObject(body)) continue;
      const emoji = text(body.emoji);
      await local(() =>
        add
          ? client.addReaction(reaction.conversationId, reaction.ref, emoji)
          : client.removeReaction(reaction.conversationId, reaction.ref, emoji),
      );
      return;
    }
    if (isPlainObject(json.focus)) {
      void client.focus(ids(json.focus.conversationIds)).catch(ignore);
      return;
    }
    if (isPlainObject(json.presenceSubscribe)) {
      void client.subscribePresence(ids(json.presenceSubscribe.userIds)).catch(ignore);
      return;
    }
    if (isPlainObject(json.bye)) {
      client.stop();
      return;
    }
    if (!frameExpected)
      throw new Error(`${fixture.name}: no app action for ${JSON.stringify(json)}`);
    raw(json);
  };

  /** Complete what a partial fixture message leaves out (identity from the seed). */
  const completeMessage = (raw: unknown, conversationId: string): Json => {
    const message = seed.complete(conversationId, isPlainObject(raw) ? { ...raw } : {});
    message.conversationId ??= conversationId;
    message.id ??= testUuidV7(clock.now());
    message.seq ??= '0';
    message.senderId ??= testUuidV7(clock.now());
    message.clientMsgId ??= testUuidV7(clock.now());
    message.createdAt ??= timestampJson(clock.now());
    return message;
  };

  /** A message of a played frame, completed like a page's (the fixture may name it by id only). */
  const completeFrameMessage = (message: Json): Json => {
    let conversationId = text(message.conversationId);
    if (conversationId === '' && typeof message.id === 'string') {
      for (const [key, id] of flow.messages) {
        if (id !== message.id) continue;
        conversationId = flow.conversations.get(key.slice(0, key.lastIndexOf(':'))) ?? '';
      }
    }
    return completeMessage(message, conversationId);
  };

  const completeRow = (row: unknown, kind?: 'dm' | 'group'): Json => {
    const r = isPlainObject(row) ? { ...row } : {};
    const seeded = fixture.seed.conversations.find((c) => flow.conversations.get(c.name) === r.id);
    r.type ??= kind ?? seeded?.type ?? 'group';
    r.role ??= kind === 'group' ? 'owner' : 'member';
    r.lastSeq ??= '0';
    r.lastRev ??= '0';
    r.lastReadSeq ??= '0';
    r.visibleFromSeq ??= '1';
    r.membersRev ??= '1';
    return r;
  };

  const completeResponse = (path: string, rawBody: unknown): unknown => {
    if (!isPlainObject(rawBody)) return rawBody;
    const body: Json = { ...rawBody };
    const segments = path.split('?')[0]?.split('/') ?? [];
    if (path.startsWith('/api/v1/sync')) {
      body.conversations = (Array.isArray(body.conversations) ? body.conversations : []).map(
        (row) => completeRow(row),
      );
      body.serverTime ??= timestampJson(clock.now());
      return body;
    }
    if (isPlainObject(body.conversation)) {
      body.conversation = completeRow(
        body.conversation,
        segments[4] === 'dm' ? 'dm' : segments[4] === 'group' ? 'group' : undefined,
      );
    }
    if (isPlainObject(body.general)) body.general = completeRow(body.general);
    const conversationId = segments[4] ?? '';
    if (segments[3] === 'conversations' && segments[5] === 'messages' && segments.length === 6) {
      body.messages = (Array.isArray(body.messages) ? body.messages : []).map((m) =>
        completeMessage(m, conversationId),
      );
      body.hasMore ??= false;
    } else if (segments[5] === 'changes') {
      body.changes = (Array.isArray(body.changes) ? body.changes : []).map((m) =>
        completeMessage(m, conversationId),
      );
      body.hasMore ??= false;
    } else if (segments[5] === 'threads') {
      body.replies = (Array.isArray(body.replies) ? body.replies : []).map((m) =>
        completeMessage(m, conversationId),
      );
      if (body.root !== undefined) body.root = completeMessage(body.root, conversationId);
      body.hasMore ??= false;
    } else if (
      segments[3] === 'channels' &&
      segments.length === 5 &&
      !isPlainObject(body.channel)
    ) {
      // PATCH answers a channel object; nothing to complete.
    } else if (segments[3] === 'channels' && segments[5] === 'join') {
      return completeRow(body);
    } else if (segments[5] === 'settings') {
      if (isPlainObject(body.conversation)) body.conversation = completeRow(body.conversation);
    }
    return body;
  };

  const http = async (step: Extract<FlowStep, { dir: 'http' }>, where: string): Promise<void> => {
    const path = values.materialize(step.request.path) as string;
    const url = new URL(path, 'https://flow.corp.example');
    const segments = url.pathname.split('/');
    const response = {
      status: step.response.status,
      json: completeResponse(path, values.materialize(step.response.json ?? {})),
      headers: values.materialize(step.response.headers ?? {}) as Record<string, string>,
    };
    pendingResponse = response;
    const before = requests.length;
    const body = (): Json =>
      isPlainObject(step.request.json) ? (values.materialize(step.request.json) as Json) : {};
    const p = url.searchParams;
    const method = step.request.method;
    const [, , , area = '', id = '', sub = '', subId = '', leaf = ''] = segments;
    const conversationId = id;
    const call = async (): Promise<void> => {
      if (area === 'sync' && method === 'GET') {
        await client.engine.applySync(await client.api.sync());
      } else if (area === 'conversations' && id === 'dm' && method === 'POST') {
        await client.createDm(text(body().userId));
      } else if (area === 'conversations' && id === 'group' && method === 'POST') {
        const group = body();
        await client.createGroup(
          ids(group.memberUserIds),
          typeof group.title === 'string' ? group.title : undefined,
          typeof group.requestId === 'string' ? group.requestId : undefined,
        );
      } else if (area === 'conversations' && sub === 'members' && segments.length === 6) {
        if (method === 'GET') await client.members(conversationId);
        else {
          const add = body();
          await client.addMembers(conversationId, ids(add.userIds), add.includeHistory === true);
        }
      } else if (area === 'conversations' && sub === 'members' && method === 'DELETE') {
        await client.removeMember(conversationId, decodeURIComponent(subId));
      } else if (area === 'conversations' && sub === 'messages' && segments.length === 6) {
        const query = historyQuery(p);
        await client.engine.applyHistoryPage(
          conversationId,
          query,
          await client.api.history(conversationId, query),
        );
      } else if (area === 'conversations' && sub === 'messages' && leaf === 'reactions') {
        const page: { limit?: number; cursor?: string } = {};
        const limit = numberOrUndefined(p, 'limit');
        if (limit !== undefined) page.limit = limit;
        if (p.get('cursor') !== null) page.cursor = p.get('cursor') ?? '';
        await client.api.reactionUsers(conversationId, subId, p.get('emoji') ?? '', page);
      } else if (area === 'conversations' && sub === 'changes') {
        const limit = numberOrUndefined(p, 'limit');
        const sinceRevValue = bigintOrUndefined(p, 'sinceRev') ?? 0n;
        await client.engine.applyChangesPage(
          conversationId,
          sinceRevValue,
          await client.api.changes(conversationId, sinceRevValue, limit),
        );
      } else if (area === 'conversations' && sub === 'threads') {
        await client.loadThread(conversationId, subId, historyQuery(p));
      } else if (area === 'conversations' && sub === 'audit') {
        await client.api.auditDigest(
          conversationId,
          bigintOrUndefined(p, 'fromSeq') ?? 0n,
          bigintOrUndefined(p, 'toSeq') ?? 0n,
        );
      } else if (area === 'conversations' && sub === 'settings') {
        const settings = body();
        await client.updateConversationSettings(conversationId, settings);
      } else if (area === 'teams') {
        await teamsCall(method, id, sub, subId, leaf, p, body);
      } else if (area === 'channels') {
        await channelsCall(method, id, sub, subId, body);
      } else if (area === 'users' && id === 'resolve') {
        await client.directoryApi.resolve(ids(body().userIds));
      } else if (area === 'users' && id === 'search') {
        await client.directoryApi.search(p.get('q') ?? '', numberOrUndefined(p, 'limit'));
      } else if (area === 'search') {
        const query: SearchQuery = {};
        if (p.get('q') !== null) query.q = p.get('q') ?? '';
        if (p.get('in') !== null) query.in = p.get('in') ?? '';
        if (p.getAll('from').length > 0) query.from = p.getAll('from');
        const limit = numberOrUndefined(p, 'limit');
        if (limit !== undefined) query.limit = limit;
        if (p.get('cursor') !== null) query.cursor = p.get('cursor') ?? '';
        const after = p.get('after');
        const beforeTime = p.get('before');
        if (after !== null) query.after = Date.parse(after);
        if (beforeTime !== null) query.before = Date.parse(beforeTime);
        await client.searchApi.search(query);
      } else {
        throw new Error(`${where}: the runner has no client call for ${method} ${url.pathname}`);
      }
    };
    const teamsCall = async (
      verb: string,
      teamId: string,
      part: string,
      userPart: string,
      tail: string,
      params: URLSearchParams,
      json: () => Json,
    ): Promise<void> => {
      const page: { limit?: number; cursor?: string } = {};
      const limit = numberOrUndefined(params, 'limit');
      if (limit !== undefined) page.limit = limit;
      if (params.get('cursor') !== null) page.cursor = params.get('cursor') ?? '';
      const api = client.teamsApi;
      if (teamId === '' && verb === 'GET') await client.refreshTeams();
      else if (teamId === '' && verb === 'POST') {
        const b = json();
        await client.createTeam(
          text(b.name),
          typeof b.description === 'string' ? b.description : undefined,
          typeof b.requestId === 'string' ? b.requestId : undefined,
        );
      } else if (part === '' && verb === 'GET') await api.get(teamId);
      else if (part === '' && verb === 'PATCH') await api.update(teamId, json());
      else if (part === 'members' && userPart === '' && verb === 'GET')
        await api.members(teamId, page);
      else if (part === 'members' && userPart === '' && verb === 'POST')
        await api.addMembers(teamId, ids(json().userIds));
      else if (part === 'members' && tail === 'role')
        await api.setRole(teamId, userPart, json().role as 'owner' | 'member');
      else if (part === 'members' && verb === 'DELETE') await api.removeMember(teamId, userPart);
      else if (part === 'channels' && verb === 'GET') await api.channels(teamId, page);
      else if (part === 'channels' && verb === 'POST') {
        const b = json();
        await client.createChannel(
          teamId,
          {
            title: text(b.title),
            visibility: b.visibility === 'private' ? 'private' : 'public',
            ...(typeof b.topic === 'string' ? { topic: b.topic } : {}),
          },
          typeof b.requestId === 'string' ? b.requestId : undefined,
        );
      } else throw new Error(`no teams call for ${verb} ${part}`);
    };
    const channelsCall = async (
      verb: string,
      channelId: string,
      part: string,
      userPart: string,
      json: () => Json,
    ): Promise<void> => {
      const api = client.teamsApi;
      if (part === 'join') await client.joinChannel(channelId);
      else if (part === 'leave') await api.leaveChannel(channelId);
      else if (part === '' && verb === 'PATCH') await api.updateChannel(channelId, json());
      else if (part === 'members' && userPart === '')
        await api.addChannelMembers(channelId, ids(json().userIds));
      else if (part === 'members' && verb === 'PUT')
        await api.setChannelRole(channelId, userPart, json().role as 'admin' | 'member');
      else if (part === 'members' && verb === 'DELETE')
        await api.removeChannelMember(channelId, userPart);
      else throw new Error(`no channels call for ${verb} ${part}`);
    };

    let sentRaw = false;
    try {
      await call();
      if (step.response.status >= 400) throw new Error(`${where}: expected the call to fail`);
    } catch (error) {
      if (!isYankiApiError(error) || error.status !== step.response.status) {
        // A malformed request the module refuses or cannot express: sent as written.
        if (step.response.status !== 400 && step.response.status !== 422) throw error;
        sentRaw = true;
      }
    }
    let request = requests[before];
    const matches = (r: typeof request): boolean => {
      if (r === undefined) return false;
      const actual = new URL(r.url);
      return r.method === method && actual.pathname + actual.search === path;
    };
    if (!matches(request) && (step.response.status === 400 || step.response.status === 422)) {
      sentRaw = true;
    }
    if (sentRaw) {
      pendingResponse = response;
      const answer = await fetch(url.toString(), {
        method,
        headers: {},
        credentials: 'omit',
        ...(step.request.json === undefined ? {} : { body: JSON.stringify(body()) }),
      });
      if (answer.status !== step.response.status)
        throw new Error(`${where}: expected HTTP ${step.response.status.toString()}`);
      request = requests.at(-1);
    }
    pendingResponse = null;
    if (request === undefined) throw new Error(`${where}: the client made no request`);
    if (!matches(request)) {
      const actual = new URL(request.url);
      throw new Error(
        `${where}: the client requested ${request.method} ${actual.pathname}${actual.search}, expected ${method} ${path}`,
      );
    }
    if (step.request.json !== undefined) {
      const mismatch = matchFlow(
        step.request.json,
        JSON.parse(request.body ?? 'null'),
        flow,
        '$request',
      );
      if (mismatch !== null) throw new Error(`${where}: ${mismatch}`);
    }
  };

  /** Fixture literals in an expectation stand for the client's values. */
  const withLiterals = (value: unknown): unknown => {
    if (typeof value === 'string') return values.literals.get(value) ?? value;
    if (Array.isArray(value)) return value.map(withLiterals);
    if (isPlainObject(value)) {
      const out: Json = {};
      for (const [key, child] of Object.entries(value)) out[key] = withLiterals(child);
      return out;
    }
    return value;
  };

  const view = async (
    step: Extract<FlowStep, { dir: 'client-expect' }>,
    where: string,
  ): Promise<void> => {
    const expectation = step.view;
    if (expectation === undefined) return;
    const conversationId = flow.conversations.get(expectation.conversation) ?? '';
    let actual: Json;
    if (expectation.seq === undefined && expectation.clientMsgId === undefined) {
      const stored = client.engine.conversation(conversationId);
      const shown = client.store.conversation(conversationId);
      if (stored === undefined || shown === undefined)
        throw new Error(`${where}: the client holds no conversation ${expectation.conversation}`);
      actual = {
        seqWatermark: stored.seqWatermark.toString(),
        revWatermark: stored.revWatermark.toString(),
        historyFrontier: stored.historyFrontier.toString(),
        lastReadSeq: stored.lastReadSeq.toString(),
        unread: Number(shown.unread),
        mentionCount: shown.mentionCount,
        everyoneMention: shown.everyoneMention,
      };
    } else {
      let found: MessageView | undefined;
      if (expectation.seq !== undefined) {
        const seq = BigInt(expectation.seq);
        const [message] = await client.listMessages(conversationId, {
          afterSeq: seq - 1n,
          limit: 1,
        });
        if (message?.seq === seq)
          found = await client.messageView(conversationId, { messageId: message.id });
      } else {
        const literal = expectation.clientMsgId ?? '';
        found = await client.messageView(conversationId, {
          clientMsgId: values.literals.get(literal) ?? literal,
        });
      }
      if (found === undefined) throw new Error(`${where}: the client holds no such message`);
      actual = messageViewJson(found);
      const wanted = isPlainObject(expectation.expect.myReactions)
        ? Object.keys(expectation.expect.myReactions)
        : [];
      if (wanted.length > 0) {
        const mine: Json = {};
        for (const emoji of wanted) {
          // An emoji the view does not list: the stored summary says "no" when there is one.
          mine[emoji] =
            found.myReactions.get(emoji) ?? (found.stored === undefined ? 'unknown' : 'no');
        }
        actual.myReactions = mine;
      }
    }
    const mismatch = matchFlow(withLiterals(expectation.expect), actual, flow, '$view');
    if (mismatch !== null) {
      throw new Error(`${where}: ${mismatch}\n  actual: ${JSON.stringify(actual)}`);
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
          if (!isHello && step.queued !== true)
            await trigger(step.json, values.materialize(step.json) as Json, true);
          const actual = await nextClientFrame(where, isHello || step.queued === true);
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
          const mismatch = matchFlow(expected, actual, flow, '$');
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
            sendLiterals.add(literalId);
          }
          break;
        }
        case 'client-action':
          await trigger(step.json, values.materialize(step.json) as Json, false);
          await settle();
          break;
        case 'client-expect':
          await settle();
          if (step.quiet === true) {
            if (sent.length > cursor) {
              throw new Error(`${where}: the client sent ${JSON.stringify(sent[cursor])}`);
            }
          } else {
            await view(step, where);
          }
          break;
        case 's2c': {
          if (step.close !== undefined) {
            server.latest().close(step.close.code ?? 1000, step.close.reason ?? '');
            await settle();
            break;
          }
          const frames: Json[] = [];
          if (step.json !== undefined) frames.push(values.materialize(step.json) as Json);
          for (const item of step.unordered ?? []) frames.push(values.materialize(item) as Json);
          if (step.messages !== undefined) frames.push(...seed.messageFrames(step.messages));
          for (const frame of frames) {
            for (const key of ['messageAppended', 'messageChanged']) {
              const event = frame[key];
              if (isPlainObject(event) && isPlainObject(event.message))
                event.message = completeFrameMessage(event.message);
            }
            if (fixture.serverReplay) {
              try {
                fromJson(ServerFrameSchema, frame as JsonValue, { ignoreUnknownFields: false });
              } catch (error) {
                throw new Error(
                  `${where}: not a ServerFrame after materialization: ${String(error)}\n  ${JSON.stringify(frame)}`,
                );
              }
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
      conversations: flow.conversations,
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
