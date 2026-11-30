import { createHash } from 'node:crypto';
import type { FlowSeed } from './flow.js';

/**
 * Placeholder substitution and structural matching for v2 flows
 * (docs/protocol.md, "Yer tutucular").
 */

/** The values a runner learned while seeding and running a flow. */
export interface FlowValues {
  /** seed user name → user id */
  users: ReadonlyMap<string, string>;
  /** seed team name → team id */
  teams: ReadonlyMap<string, string>;
  /** seed conversation name → conversation id */
  conversations: ReadonlyMap<string, string>;
  /** `${conversation}:${seq}` → message id, for seeded messages */
  messages: ReadonlyMap<string, string>;
  /** actor → session token */
  tokens: ReadonlyMap<string, string>;
  /** `{{bind:x}}` results */
  bound: Map<string, string>;
  /** The flow's seed, for `{{audit:…}}`; absent where no such placeholder is produced. */
  seed?: FlowSeed;
}

/** One line of the loss-audit digest (docs/protocol.md "Kayıp denetimi özeti (T12)"). */
export interface AuditRow {
  seq: string;
  /** Canonical form: lowercase, hyphenated, 36 characters. */
  id: string;
  rev: string;
}

/** The digest's input text: one `<seq>:<id>:<rev>
` line per row, the last one included. */
export function auditDigestText(rows: readonly AuditRow[]): string {
  return rows
    .map(
      (r) => `${r.seq}:${r.id}:${r.rev}
`,
    )
    .join('');
}

/** Lowercase hex SHA-256 of the UTF-8 digest text. */
export function auditDigest(rows: readonly AuditRow[]): string {
  return createHash('sha256').update(auditDigestText(rows), 'utf8').digest('hex');
}

/**
 * The rows of a seeded conversation as `user` sees them in [fromSeq, toSeq], from the seed alone
 * (docs/protocol.md "M3 ekleri", `{{audit:…}}`): revs follow the seed order (reactions, edits,
 * deleted), a message's rev is that of its last seeded change, 0 when none.
 */
export function seedAuditRows(
  seed: FlowSeed,
  messages: ReadonlyMap<string, string>,
  conversation: string,
  user: string,
  fromSeq: number,
  toSeq: number,
): AuditRow[] {
  const c = seed.conversations.find((x) => x.name === conversation);
  if (c === undefined) throw new Error(`unknown conversation ${conversation}`);
  const total = c.messages.reduce((n, m) => n + m.count, 0);
  const visibleFrom = c.members.find((m) => m.user === user)?.visibleFromSeq ?? 1;
  const revs = new Map<number, number>();
  let rev = 0;
  for (const r of c.reactions) revs.set(r.seq, (rev += 1));
  for (const e of c.edits) revs.set(e.seq, (rev += 1));
  for (const d of c.deleted) revs.set(d, (rev += 1));
  const rows: AuditRow[] = [];
  for (let seq = Math.max(fromSeq, visibleFrom); seq <= Math.min(toSeq, total); seq += 1) {
    const id = messages.get(`${conversation}:${seq.toString()}`);
    if (id === undefined) throw new Error(`no id for ${conversation}:${seq.toString()}`);
    rows.push({ seq: seq.toString(), id: id.toLowerCase(), rev: (revs.get(seq) ?? 0).toString() });
  }
  return rows;
}

const TOKEN_PATTERN = /\{\{([^{}]*)\}\}/g;
const WILDCARDS: ReadonlySet<string> = new Set(['…', '...']);
const ABSENT = '{{absent}}';
const UNORDERED = '{{unordered}}';
const EXACT = '{{exact}}';
const BIND_PATTERN = /^\{\{bind:(.+)\}\}$/;

function isPlainObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function produce(token: string, values: FlowValues): string {
  const [kind = '', ...args] = token.split(':');
  const lookup = (map: ReadonlyMap<string, string>, key: string): string => {
    const value = map.get(key);
    if (value === undefined) throw new Error(`placeholder "{{${token}}}" has no value`);
    return value;
  };
  switch (kind) {
    case 'user':
      return lookup(values.users, args.join(':'));
    case 'conv':
      return lookup(values.conversations, args.join(':'));
    case 'team':
      return lookup(values.teams, args.join(':'));
    case 'audit': {
      if (values.seed === undefined) throw new Error(`placeholder "{{${token}}}" needs the seed`);
      const [conversation = '', user = '', from = '', to = ''] = args;
      return auditDigest(
        seedAuditRows(values.seed, values.messages, conversation, user, Number(from), Number(to)),
      );
    }
    case 'msg':
      return lookup(values.messages, args.join(':'));
    case 'token':
      return lookup(values.tokens, args.join(':'));
    case 'ref':
      return lookup(values.bound, args.join(':'));
    default:
      throw new Error(`placeholder "{{${token}}}" is not a value placeholder`);
  }
}

function substituteString(value: string, values: FlowValues): string {
  return value.replace(TOKEN_PATTERN, (_whole, token: string) => produce(token, values));
}

/**
 * Replace every value placeholder in `value`, recursively: in strings (also inside a path) and
 * in object keys (a `Hello.since` map is keyed by `{{conv:…}}`).
 */
export function substitute(value: unknown, values: FlowValues): unknown {
  if (typeof value === 'string') return substituteString(value, values);
  if (Array.isArray(value)) return value.map((item) => substitute(item, values));
  if (isPlainObject(value)) {
    return Object.fromEntries(
      Object.entries(value)
        .filter(([k]) => k !== EXACT)
        .map(([k, v]) => [substituteString(k, values), substitute(v, values)]),
    );
  }
  return value;
}

function scalarEquals(expected: unknown, actual: unknown): boolean {
  if (expected === actual) return true;
  const numericish = (v: unknown): boolean => typeof v === 'string' || typeof v === 'number';
  return numericish(expected) && numericish(actual) && String(expected) === String(actual);
}

function typeName(value: unknown): string {
  if (value === null) return 'null';
  if (Array.isArray(value)) return 'array';
  return typeof value;
}

/**
 * Match `actual` against the expectation. Binds made by a successful match are written to
 * `values.bound`; a failed match leaves `values.bound` untouched.
 *
 * @returns `null` on a match, otherwise a human-readable explanation.
 */
export function matchFlow(
  expected: unknown,
  actual: unknown,
  values: FlowValues,
  path = '$',
): string | null {
  const scratch = new Map(values.bound);
  const result = matchInto(expected, actual, { ...values, bound: scratch }, path);
  if (result === null) {
    for (const [key, value] of scratch) values.bound.set(key, value);
  }
  return result;
}

function matchInto(
  expected: unknown,
  actual: unknown,
  values: FlowValues,
  path: string,
): string | null {
  if (typeof expected === 'string') {
    if (WILDCARDS.has(expected)) {
      return actual === undefined || actual === null
        ? `${path}: expected any value, got ${String(actual)}`
        : null;
    }
    if (expected === ABSENT) {
      return actual === undefined || actual === null
        ? null
        : `${path}: expected no value, got ${JSON.stringify(actual)}`;
    }
    const bind = BIND_PATTERN.exec(expected);
    if (bind !== null) {
      const name = bind[1] ?? '';
      if (actual === undefined || actual === null)
        return `${path}: expected a value to bind as "${name}"`;
      const text = typeof actual === 'string' ? actual : JSON.stringify(actual);
      const previous = values.bound.get(name);
      if (previous !== undefined) {
        return previous === text
          ? null
          : `${path}: "${name}" was bound to ${previous}, got ${text}`;
      }
      values.bound.set(name, text);
      return null;
    }
    const concrete = substitute(expected, values);
    return scalarEquals(concrete, actual)
      ? null
      : `${path}: expected ${JSON.stringify(concrete)}, got ${JSON.stringify(actual)}`;
  }
  if (Array.isArray(expected)) {
    if (!Array.isArray(actual)) return `${path}: expected an array, got ${typeName(actual)}`;
    if (expected[0] === UNORDERED) return matchUnordered(expected.slice(1), actual, values, path);
    if (expected.length !== actual.length) {
      return `${path}: expected ${expected.length.toString()} items, got ${actual.length.toString()}`;
    }
    for (let i = 0; i < expected.length; i += 1) {
      const mismatch = matchInto(expected[i], actual[i], values, `${path}[${i.toString()}]`);
      if (mismatch !== null) return mismatch;
    }
    return null;
  }
  if (isPlainObject(expected)) {
    if (!isPlainObject(actual)) return `${path}: expected an object, got ${typeName(actual)}`;
    const exact = expected[EXACT] === true;
    const seen = new Set<string>();
    for (const [rawKey, value] of Object.entries(expected)) {
      if (rawKey === EXACT) continue;
      const key = substituteString(rawKey, values);
      seen.add(key);
      const mismatch = matchInto(value, actual[key], values, `${path}.${key}`);
      if (mismatch !== null) return mismatch;
    }
    if (exact) {
      // An exact object carries no key besides the expected ones; null counts as absent.
      const extra = Object.keys(actual).filter((k) => !seen.has(k) && actual[k] != null);
      if (extra.length > 0) return `${path}: unexpected keys ${extra.join(', ')}`;
    }
    return null;
  }
  return scalarEquals(expected, actual)
    ? null
    : `${path}: expected ${JSON.stringify(expected)}, got ${JSON.stringify(actual)}`;
}

/** Multiset match by backtracking (the arrays in fixtures are small). */
function matchUnordered(
  expected: unknown[],
  actual: unknown[],
  values: FlowValues,
  path: string,
): string | null {
  if (expected.length !== actual.length) {
    return `${path}: expected ${expected.length.toString()} items (any order), got ${actual.length.toString()}`;
  }
  const used = new Array<boolean>(actual.length).fill(false);
  const search = (index: number, bound: Map<string, string>): Map<string, string> | null => {
    if (index === expected.length) return bound;
    for (let j = 0; j < actual.length; j += 1) {
      if (used[j] === true) continue;
      const scratch = new Map(bound);
      if (matchInto(expected[index], actual[j], { ...values, bound: scratch }, path) !== null)
        continue;
      used[j] = true;
      const result = search(index + 1, scratch);
      if (result !== null) return result;
      used[j] = false;
    }
    return null;
  };
  const result = search(0, values.bound);
  if (result === null) {
    return `${path}: no assignment matches ${JSON.stringify(expected)} to ${JSON.stringify(actual)} in any order`;
  }
  for (const [key, value] of result) values.bound.set(key, value);
  return null;
}
