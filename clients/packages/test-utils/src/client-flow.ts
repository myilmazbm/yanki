import type { FlowFixture, FlowMessagesExpectation, FlowStep } from './flow.js';
import { EXACT_KEY } from './flow.js';
import { substitute } from './flow-match.js';
import type { FlowValues } from './flow-match.js';
import { createIdSource, timestampJson } from './frames.js';
import { ReferenceServer } from './reference-server.js';
import type { ReferenceLimits } from './reference-server.js';
import { DEFAULT_CLOCK_START_MS } from './clock.js';

/**
 * The harness side of the client flow runner (docs/protocol.md "Koşucular", "M3 ekleri"): what a
 * runner that replays a flow as its `clientActor` needs besides the client itself. It does not
 * depend on `@yanki/core`; the runner (in `@yanki/core`'s tests) maps steps onto app actions and
 * reads the client's view.
 *
 * - {@link clientFlowGate}: whether a client of a given feature level runs the flow, and if not, why.
 * - {@link clientFlowSteps}: the steps the client runner plays, in order.
 * - {@link seedClientFlow}: the ids the seed names and an oracle that knows the seeded state the
 *   way the server would hold it (the reference server, seeded with the same rules), so a
 *   `messages` step expands into the exact frames a level-3 server sends (M3 fields included).
 * - {@link ClientFlowValues}: placeholder materialization with every rule of "Yer tutucular" and
 *   "M3 ekleri" (keys, `{{exact}}`, `{{audit:…}}`, `{{team:…}}`, the client's own ids).
 * - `CLIENT_VIEW_KEYS` (in `flow.ts`): the client view dictionary; the parser rejects other keys.
 */

/** The package that turns on the client side of the flows above feature level 2. */
export const CLIENT_FLOW_WAITING_PACKAGE = 'm3-client-engine';

export type ClientFlowGate = { run: true } | { run: false; reason: string };

/**
 * Whether a client runner of `clientFeatureLevel` replays the flow. A flow without a client actor
 * is server-side only; a flow above the client's level waits for {@link CLIENT_FLOW_WAITING_PACKAGE}.
 */
export function clientFlowGate(fixture: FlowFixture, clientFeatureLevel: number): ClientFlowGate {
  if (fixture.featureLevel > clientFeatureLevel)
    return { run: false, reason: `waiting for ${CLIENT_FLOW_WAITING_PACKAGE}` };
  if (fixture.clientActor === undefined) return { run: false, reason: 'server-side only' };
  return { run: true };
}

/** The steps of the client actor the client runner plays (it skips every other step). */
export type ClientFlowStep = Extract<
  FlowStep,
  { dir: 'c2s' | 's2c' | 'http' | 'drop' | 'client-action' | 'client-expect' }
>;

export function clientFlowSteps(fixture: FlowFixture): ClientFlowStep[] {
  const actor = fixture.clientActor;
  if (actor === undefined) return [];
  return fixture.steps.filter(
    (step): step is ClientFlowStep =>
      'actor' in step &&
      step.actor === actor &&
      (step.dir === 'c2s' ||
        step.dir === 's2c' ||
        step.dir === 'http' ||
        step.dir === 'drop' ||
        step.dir === 'client-action' ||
        step.dir === 'client-expect'),
  );
}

type Json = Record<string, unknown>;

export interface ClientFlowSeed {
  /** Seed names → ids (the oracle's), actor tokens `token-<actor>`, an empty bind table. */
  values: FlowValues;
  /** The reference server, seeded with the flow's seed and limits on a frozen clock. */
  oracle: ReferenceServer;
  /**
   * The frames an s2c `messages` step stands for, as a level-3 server sends them to the client
   * actor: each message's state as the seed left it (rev, edited body, deleted, parentId,
   * mentions, reaction summary), a root's thread summary on a store-read path (replay,
   * rebroadcast). Throws when a seq of the range is not visible to the client actor.
   */
  messageFrames(range: FlowMessagesExpectation): Json[];
  /** A seeded message as `user` reads it on a history page (`undefined` when not visible). */
  message(conversation: string, seq: number, user: string): Json | undefined;
  /**
   * Fill the identity fields a fixture's partial message leaves out (`id`, `conversationId`,
   * `seq`, `senderId`, `clientMsgId`, `createdAt`) from the seeded message it names by `id` or
   * `seq`, so the client can parse an HTTP page the fixture wrote as a subset. State fields
   * (`rev`, `body`, `deletedAt`, every M3 field) are never filled: in a fixture an absent state
   * field is its default (an unchanged message, an M2 node). A message that is not seeded comes
   * back unchanged.
   */
  complete(conversationId: string, partial: Json): Json;
}

const IDENTITY_FIELDS = ['id', 'conversationId', 'seq', 'senderId', 'clientMsgId', 'createdAt'];

/**
 * Seed the oracle with the flow and read back the ids. `seed` picks the id source; the same flow
 * and seed give the same ids. The oracle's clock is frozen at `now` (default the fake clock's
 * start), which is also every seeded message's `createdAt` (less `ageSeconds`).
 */
export function seedClientFlow(
  fixture: FlowFixture,
  options: { seed?: number; now?: number } = {},
): ClientFlowSeed {
  const now = options.now ?? DEFAULT_CLOCK_START_MS;
  const limits: Partial<ReferenceLimits> = {};
  for (const [key, value] of Object.entries(fixture.limits)) {
    limits[key as keyof ReferenceLimits] = value;
  }
  const oracle = new ReferenceServer(limits, { now: () => now, seed: options.seed ?? 1 });
  const ids = oracle.seed(fixture);
  const tokens = new Map<string, string>();
  for (const actor of Object.keys(fixture.actors)) tokens.set(actor, `token-${actor}`);
  const values: FlowValues = {
    users: ids.users,
    teams: ids.teams,
    conversations: ids.conversations,
    messages: ids.messages,
    tokens,
    bound: new Map(),
    seed: fixture.seed,
  };
  const oracleTokens = new Map<string, string>();
  const tokenOf = (user: string): string => {
    let token = oracleTokens.get(user);
    if (token === undefined) {
      const userId = ids.users.get(user);
      if (userId === undefined) throw new Error(`unknown user ${user}`);
      token = oracle.issueToken(userId);
      oracleTokens.set(user, token);
    }
    return token;
  };
  const message = (conversation: string, seq: number, user: string): Json | undefined => {
    const id = ids.conversations.get(conversation);
    if (id === undefined) throw new Error(`unknown conversation ${conversation}`);
    const page = oracle.probe(
      tokenOf(user),
      `/api/v1/conversations/${id}/messages?afterSeq=${(seq - 1).toString()}&limit=1`,
    );
    if (page.status !== 200) return undefined;
    const found = (page.json as { messages: Json[] }).messages[0];
    return found !== undefined && String(found.seq) === seq.toString() ? found : undefined;
  };
  const viewer = (): string => {
    const user = fixture.actors[fixture.clientActor ?? '']?.user;
    if (user === undefined) throw new Error(`${fixture.name}: no client actor user`);
    return user;
  };
  return {
    values,
    oracle,
    message,
    complete(conversationId, partial) {
      const seedConversation = fixture.seed.conversations.find(
        (c) => ids.conversations.get(c.name) === conversationId,
      );
      if (seedConversation === undefined) return partial;
      const name = seedConversation.name;
      let seq = typeof partial.seq === 'string' ? Number(partial.seq) : undefined;
      if (seq === undefined && typeof partial.id === 'string') {
        for (const [key, id] of ids.messages)
          if (id === partial.id && key.startsWith(`${name}:`))
            seq = Number(key.slice(name.length + 1));
      }
      if (seq === undefined) return partial;
      for (const member of seedConversation.members) {
        const full = message(name, seq, member.user);
        if (full === undefined) continue;
        if (typeof partial.id === 'string' && partial.id !== full.id) return partial;
        const out: Json = { ...partial };
        for (const field of IDENTITY_FIELDS) out[field] ??= full[field];
        return out;
      }
      return partial;
    },
    messageFrames(range) {
      const user = viewer();
      const frames: Json[] = [];
      const storeRead =
        range.path === 'DELIVERY_PATH_REPLAY' || range.path === 'DELIVERY_PATH_REBROADCAST';
      for (let seq = range.fromSeq; seq <= range.toSeq; seq += 1) {
        const found = message(range.conversation, seq, user);
        if (found === undefined)
          throw new Error(
            `${fixture.name}: ${range.conversation}:${seq.toString()} is not visible to ${user}`,
          );
        const copy: Json = { ...found };
        if (!storeRead) delete copy.thread;
        const body: Json = { message: copy };
        if (range.path !== undefined) body.path = range.path;
        frames.push({ id: oracle.newId(), [range.event]: body });
      }
      return frames;
    },
  };
}

const WILDCARDS: ReadonlySet<string> = new Set(['…', '...']);
const TOKEN = /\{\{([^{}]*)\}\}/g;

function isPlainObject(value: unknown): value is Json {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

/**
 * Placeholder values from the client runner's side (it plays the server): `"…"` and a bind no
 * earlier step defined are generated by field name, `{{absent}}` fields and `{{unordered}}` and
 * `{{exact}}` markers disappear, value placeholders are produced (also in object keys), and a
 * literal the fixture wrote for an id the client chooses (`rid`, `clientMsgId`, `requestId`) is
 * replaced by the client's value once {@link literals} knows it.
 */
export class ClientFlowValues {
  /** Fixture literal → the value the client actually used. */
  readonly literals = new Map<string, string>();
  private readonly newId: () => string;

  constructor(
    readonly fixture: FlowFixture,
    readonly flow: FlowValues,
    private readonly now: () => number,
    seed = 7,
  ) {
    this.newId = createIdSource(seed, now);
  }

  /** A value for a field the server fills, by the field's name. */
  generate(key: string): string | number {
    if (key === 'serverTime' || key.endsWith('Time') || key.endsWith('At'))
      return timestampJson(this.now());
    if (key === 'id' || key.endsWith('Id') || key === 'rid') return this.newId();
    if (key.endsWith('Ms')) return 1_000;
    return 'placeholder';
  }

  /** The concrete JSON a fixture value stands for (see the class comment). */
  materialize(value: unknown, key = ''): unknown {
    if (typeof value === 'string') {
      if (WILDCARDS.has(value)) return this.generate(key);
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
        if (childKey === EXACT_KEY || child === '{{absent}}') continue;
        out[this.text(childKey, childKey)] = this.materialize(child, childKey);
      }
      return out;
    }
    return value;
  }

  /** The seed name of a conversation id. */
  conversationName(id: string): string | undefined {
    for (const [name, value] of this.flow.conversations) if (value === id) return name;
    return undefined;
  }

  private text(value: string, key: string): string {
    return value.replace(TOKEN, (whole, token: string) => {
      const [kind = '', ...rest] = token.split(':');
      if (kind === 'bind' || kind === 'ref') {
        const name = rest.join(':');
        let bound = this.flow.bound.get(name);
        if (bound === undefined) {
          // Bound in a step of another actor, which the client runner skips: invent it here.
          bound = String(this.generate(key));
          this.flow.bound.set(name, bound);
        }
        return bound;
      }
      return substitute(whole, this.flow) as string;
    });
  }
}
