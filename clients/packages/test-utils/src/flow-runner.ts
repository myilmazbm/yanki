import { fromJson } from '@bufbuild/protobuf';
import type { JsonValue } from '@bufbuild/protobuf';
import { ClientFrameSchema } from '@yanki/protocol/v1';
import type {
  FlowFixture,
  FlowHttpRequest,
  FlowMediaEvent,
  FlowScanVerdict,
  FlowServerAction,
  FlowStep,
} from './flow.js';
import { matchFlow, substitute } from './flow-match.js';
import type { FlowValues } from './flow-match.js';
import { ReferenceServer } from './reference-server.js';

/**
 * Server-side flow runner (docs/protocol.md "Koşucular"): drives a server through a v2 flow the
 * way the xUnit runner drives the real host. Any server that implements {@link FlowTarget} can be
 * driven; {@link referenceFlowTarget} is the in-memory reference server.
 */

/** One item read from a connection: a server frame or the close the server performed. */
export type FlowInbound = { frame: Record<string, unknown> } | { close: { code: number } };

export interface FlowConnection {
  send(text: string): Promise<void>;
  /** The next frame or close; rejects when nothing arrives in time. */
  next(): Promise<FlowInbound>;
  /** Abrupt client-side drop. */
  drop(): Promise<void>;
  /** Graceful end of the flow. */
  close(): Promise<void>;
}

export interface FlowSeedIds {
  users: ReadonlyMap<string, string>;
  teams: ReadonlyMap<string, string>;
  conversations: ReadonlyMap<string, string>;
  messages: ReadonlyMap<string, string>;
}

export interface FlowHttpResult {
  status: number;
  headers: Record<string, string>;
  json: unknown;
  /** M4: the body as UTF-8 text, for a step that expects `response.text`. */
  text?: string;
}

export interface FlowTarget {
  /** Apply the flow's limits and seed; return the ids the seed names map to. */
  start(fixture: FlowFixture): Promise<FlowSeedIds>;
  /** A session token for an actor of a seeded user (one session per actor). */
  tokenFor(actor: string, userId: string): Promise<string>;
  connect(actor: string): Promise<FlowConnection>;
  http(token: string | undefined, request: FlowHttpRequest): Promise<FlowHttpResult>;
  /**
   * `connection` is the actor's current connection, `token` its session, when the action names an
   * actor; `detail` carries M4's `scan-settle` verdict and `file-policy` value, and M5's call (the
   * resolved id), media event and user (the seeded user's id) of `ring-expire` and `media-event`.
   */
  serverAction(
    action: FlowServerAction,
    actor?: { connection?: FlowConnection; token?: string },
    detail?: FlowServerActionDetail,
  ): Promise<void>;
  stop(): Promise<void>;
}

/** What a server action carries besides its actor (M4, M5). */
export interface FlowServerActionDetail {
  verdict?: FlowScanVerdict;
  unscannedDownloadAllowed?: boolean;
  /** M5: the call's id, resolved from the step's `{{ref:…}}`. */
  callId?: string;
  /** M5: the event of `media-event`. */
  event?: FlowMediaEvent;
  /** M5: the user id of a participant's `media-event`. */
  userId?: string;
}

export interface FlowRunResult {
  fixture: FlowFixture;
  steps: number;
  framesMatched: number;
}

function describe(step: FlowStep): string {
  const actor = 'actor' in step ? (step.actor as string | undefined) : undefined;
  return actor === undefined ? step.dir : `${step.dir} (${actor})`;
}

/** Run one flow against a target. Throws with the fixture name and step index on the first mismatch. */
export async function runFlow(fixture: FlowFixture, target: FlowTarget): Promise<FlowRunResult> {
  const ids = await target.start(fixture);
  const tokens = new Map<string, string>();
  for (const [actor, { user }] of Object.entries(fixture.actors)) {
    if (user === undefined) continue;
    const userId = ids.users.get(user);
    if (userId === undefined) throw new Error(`${fixture.name}: actor ${actor} has no seeded user`);
    tokens.set(actor, await target.tokenFor(actor, userId));
  }
  const values: FlowValues = {
    users: ids.users,
    teams: ids.teams,
    conversations: ids.conversations,
    messages: ids.messages,
    tokens,
    bound: new Map(),
    seed: fixture.seed,
  };
  const connections = new Map<string, FlowConnection>();
  let barrierCounter = 0;
  let framesMatched = 0;

  const nextFrame = async (actor: string, where: string): Promise<Record<string, unknown>> => {
    const connection = connections.get(actor);
    if (connection === undefined)
      throw new Error(`${where}: actor ${actor} has no open connection`);
    const inbound = await connection.next();
    if ('close' in inbound) {
      connections.delete(actor);
      throw new Error(
        `${where}: expected a frame but the server closed with ${inbound.close.code.toString()}`,
      );
    }
    return inbound.frame;
  };

  try {
    for (const [index, step] of fixture.steps.entries()) {
      const where = `${fixture.name} steps[${index.toString()}] ${describe(step)}`;
      switch (step.dir) {
        case 'c2s': {
          const json = substitute(step.json, values) as Record<string, unknown>;
          try {
            fromJson(ClientFrameSchema, json as JsonValue, { ignoreUnknownFields: false });
          } catch (error) {
            throw new Error(`${where}: the c2s frame is not a valid ClientFrame: ${String(error)}`);
          }
          let connection = connections.get(step.actor);
          if (connection === undefined) {
            connection = await target.connect(step.actor);
            connections.set(step.actor, connection);
          }
          await connection.send(JSON.stringify(json));
          break;
        }
        case 's2c': {
          if (step.close !== undefined) {
            const connection = connections.get(step.actor);
            if (connection === undefined)
              throw new Error(`${where}: actor ${step.actor} has no open connection`);
            const inbound = await connection.next();
            if (!('close' in inbound)) {
              throw new Error(
                `${where}: expected close ${String(step.close.code)}, got ${JSON.stringify(inbound.frame)}`,
              );
            }
            if (step.close.code !== undefined && inbound.close.code !== step.close.code) {
              throw new Error(
                `${where}: expected close ${step.close.code.toString()}, got ${inbound.close.code.toString()}`,
              );
            }
            connections.delete(step.actor);
            break;
          }
          const expectations: unknown[] = [];
          if (step.json !== undefined) expectations.push(step.json);
          if (step.unordered !== undefined) expectations.push(...step.unordered);
          if (step.messages !== undefined)
            expectations.push(...messageExpectations(fixture, step.messages));
          const frames: Record<string, unknown>[] = [];
          for (const _expectation of expectations) frames.push(await nextFrame(step.actor, where));
          const expected =
            step.unordered !== undefined ? ['{{unordered}}', ...expectations] : expectations;
          const mismatch = matchFlow(expected, frames, values, '$');
          if (mismatch !== null) {
            throw new Error(
              `${where}: ${mismatch}\n  expected: ${JSON.stringify(expected)}\n  actual:   ${JSON.stringify(frames)}`,
            );
          }
          framesMatched += frames.length;
          break;
        }
        case 'http': {
          const request: FlowHttpRequest = {
            method: step.request.method,
            path: substitute(step.request.path, values) as string,
          };
          if (step.request.json !== undefined) request.json = substitute(step.request.json, values);
          if (step.request.headers !== undefined)
            request.headers = substitute(step.request.headers, values) as Record<string, string>;
          if (step.request.body !== undefined)
            request.body = { text: substitute(step.request.body.text, values) as string };
          const response = await target.http(tokens.get(step.actor), request);
          if (response.status !== step.response.status) {
            throw new Error(
              `${where}: expected HTTP ${step.response.status.toString()}, got ${response.status.toString()} ${JSON.stringify(response.json)}`,
            );
          }
          if (step.response.json !== undefined) {
            const mismatch = matchFlow(step.response.json, response.json, values, '$body');
            if (mismatch !== null) {
              throw new Error(`${where}: ${mismatch}\n  actual: ${JSON.stringify(response.json)}`);
            }
          }
          if (step.response.headers !== undefined) {
            const mismatch = matchFlow(step.response.headers, response.headers, values, '$headers');
            if (mismatch !== null) throw new Error(`${where}: ${mismatch}`);
          }
          if (step.response.text !== undefined && response.text !== step.response.text) {
            throw new Error(
              `${where}: expected the body ${JSON.stringify(step.response.text)}, got ${JSON.stringify(response.text)}`,
            );
          }
          break;
        }
        case 'barrier': {
          barrierCounter += 1;
          const ts = (9_000_000_000_000 + barrierCounter).toString();
          const connection = connections.get(step.actor);
          if (connection === undefined)
            throw new Error(`${where}: actor ${step.actor} has no open connection`);
          await connection.send(JSON.stringify({ ping: { ts } }));
          const frame = await nextFrame(step.actor, where);
          const mismatch = matchFlow({ pong: { ts } }, frame, values);
          if (mismatch !== null) {
            throw new Error(
              `${where}: a frame arrived before the barrier's Pong: ${JSON.stringify(frame)}`,
            );
          }
          break;
        }
        case 'drop': {
          const connection = connections.get(step.actor);
          if (connection === undefined)
            throw new Error(`${where}: actor ${step.actor} has no open connection`);
          await connection.drop();
          connections.delete(step.actor);
          break;
        }
        case 'client-action':
        case 'client-expect':
          // Client runner only (docs/protocol.md, "M3 ekleri").
          break;
        case 'server-action': {
          if (step.action === 'ring-expire' || step.action === 'media-event') {
            // M5 ("M5 ekleri"): the call resolved from its {{ref:…}}, the user from its seed name.
            const detail: FlowServerActionDetail = {};
            if (step.call !== undefined) detail.callId = substitute(step.call, values) as string;
            if (step.event !== undefined) detail.event = step.event;
            if (step.user !== undefined) {
              const userId = ids.users.get(step.user);
              if (userId === undefined) throw new Error(`${where}: unknown user ${step.user}`);
              detail.userId = userId;
            }
            await target.serverAction(step.action, undefined, detail);
          } else if (step.verdict !== undefined) {
            await target.serverAction(step.action, undefined, { verdict: step.verdict });
          } else if (step.unscannedDownloadAllowed !== undefined) {
            await target.serverAction(step.action, undefined, {
              unscannedDownloadAllowed: step.unscannedDownloadAllowed,
            });
          } else if (step.actor === undefined) {
            await target.serverAction(step.action);
          } else {
            const actor: { connection?: FlowConnection; token?: string } = {};
            const connection = connections.get(step.actor);
            if (connection !== undefined) actor.connection = connection;
            const token = tokens.get(step.actor);
            if (token !== undefined) actor.token = token;
            await target.serverAction(step.action, actor);
          }
          break;
        }
      }
    }
  } finally {
    for (const connection of connections.values()) await connection.close();
    await target.stop();
  }
  return { fixture, steps: fixture.steps.length, framesMatched };
}

/** The frames a `messages` range stands for (docs/protocol.md, "Adımlar"). */
function messageExpectations(
  fixture: FlowFixture,
  range: NonNullable<Extract<FlowStep, { dir: 's2c' }>['messages']>,
): Record<string, unknown>[] {
  const seed = fixture.seed.conversations.find((c) => c.name === range.conversation);
  if (seed === undefined)
    throw new Error(`${fixture.name}: unknown conversation ${range.conversation}`);
  const senders: string[] = [];
  const parents: (number | undefined)[] = [];
  for (const batch of seed.messages)
    for (let i = 0; i < batch.count; i += 1) {
      senders.push(batch.sender);
      parents.push(batch.parent);
    }
  const deleted = new Set(seed.deleted);
  const edited = new Map<number, string>();
  for (const edit of seed.edits) edited.set(edit.seq, edit.body);
  const frames: Record<string, unknown>[] = [];
  for (let seq = range.fromSeq; seq <= range.toSeq; seq += 1) {
    const sender = senders[seq - 1] ?? '';
    const message: Record<string, unknown> = {
      id: `{{msg:${range.conversation}:${seq.toString()}}}`,
      conversationId: `{{conv:${range.conversation}}}`,
      seq: seq.toString(),
      senderId: `{{user:${sender}}}`,
      body: deleted.has(seq) ? '{{absent}}' : (edited.get(seq) ?? `seed ${seq.toString()}`),
    };
    const parent = parents[seq - 1];
    if (parent !== undefined)
      message.parentId = `{{msg:${range.conversation}:${parent.toString()}}}`;
    const body: Record<string, unknown> = { message };
    if (range.path !== undefined) body.path = range.path;
    frames.push({ id: '…', [range.event]: body });
  }
  return frames;
}

/** A {@link FlowTarget} backed by a fresh {@link ReferenceServer}. */
export function referenceFlowTarget(): FlowTarget & { server(): ReferenceServer } {
  let server: ReferenceServer | null = null;
  const current = (): ReferenceServer => {
    if (server === null) throw new Error('the reference target has not been started');
    return server;
  };
  const ids = new WeakMap<FlowConnection, number>();
  return {
    server: current,
    start(fixture) {
      server = ReferenceServer.forFlow(fixture);
      return Promise.resolve(server.seed(fixture));
    },
    tokenFor(_actor, userId) {
      return Promise.resolve(current().issueToken(userId));
    },
    connect() {
      const reference = current();
      const id = reference.connect();
      const connection: FlowConnection = {
        send(text) {
          reference.receive(id, text);
          return Promise.resolve();
        },
        next() {
          const item = reference.take(id);
          if (item === undefined)
            return Promise.reject(
              new Error('the reference server queued nothing for this connection'),
            );
          if ('close' in item) return Promise.resolve({ close: { code: item.close.code } });
          return Promise.resolve({ frame: item.frame });
        },
        drop() {
          reference.drop(id);
          return Promise.resolve();
        },
        close() {
          reference.drop(id);
          return Promise.resolve();
        },
      };
      ids.set(connection, id);
      return Promise.resolve(connection);
    },
    http(token, request) {
      // M4 ("M4 ekleri"): headers, a text body sent as its UTF-8 bytes, a binary answer as text.
      const response = current().request(token, {
        method: request.method,
        path: request.path,
        ...(request.json === undefined ? {} : { json: request.json }),
        ...(request.body === undefined
          ? {}
          : { body: new TextEncoder().encode(request.body.text) }),
        ...(request.headers === undefined ? {} : { headers: request.headers }),
      });
      const result: FlowHttpResult = {
        status: response.status,
        headers: response.headers,
        json: response.json,
      };
      if (response.bytes !== undefined) result.text = new TextDecoder().decode(response.bytes);
      return Promise.resolve(result);
    },
    serverAction(action, actor, detail) {
      const reference = current();
      switch (action) {
        case 'drain':
          reference.drain();
          break;
        case 'revoke-session': {
          const id = actor?.connection === undefined ? undefined : ids.get(actor.connection);
          if (id === undefined) throw new Error('revoke-session needs the actor to be connected');
          reference.revokeSession(id);
          break;
        }
        case 'pause-replay':
          if (actor?.token === undefined) throw new Error('pause-replay needs a seeded actor');
          reference.pauseReplay(actor.token);
          break;
        case 'pause-replay-after-bound':
          if (actor?.token === undefined)
            throw new Error('pause-replay-after-bound needs a seeded actor');
          reference.pauseReplay(actor.token, 'after-bound');
          break;
        case 'resume-replay':
          if (actor?.token === undefined) throw new Error('resume-replay needs a seeded actor');
          reference.resumeReplay(actor.token);
          break;
        case 'unavailable-next':
          if (actor?.token === undefined) throw new Error('unavailable-next needs a seeded actor');
          reference.unavailableNext(actor.token);
          break;
        case 'lose-next-live':
          // The reference server has no live path or sequencer: internal_ flows are not run on it.
          throw new Error('lose-next-live is not supported by the reference server');
        case 'index-sync':
          // The reference index is synchronous.
          break;
        case 'scan-settle':
          reference.scanSettle(detail?.verdict);
          break;
        case 'file-policy':
          // The reference server reads its policy on every request: no cache stands between.
          if (detail?.unscannedDownloadAllowed === undefined)
            throw new Error('file-policy needs unscannedDownloadAllowed');
          reference.setUnscannedDownloadAllowed(detail.unscannedDownloadAllowed);
          break;
        case 'ring-expire':
          // M5 ("M5 ekleri"): the reference server's ring clock (m5-client-core-calls fills it).
          reference.ringExpire(detail?.callId);
          break;
        case 'media-event':
          // M5 ("M5 ekleri"): a simulated media node event (m5-client-core-calls fills it).
          if (detail?.event === undefined || detail.callId === undefined)
            throw new Error('media-event needs an event and a call');
          reference.mediaEvent(detail.event, detail.callId, detail.userId);
          break;
      }
      return Promise.resolve();
    },
    stop() {
      server = null;
      return Promise.resolve();
    },
  };
}
