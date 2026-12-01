import { readFileSync } from 'node:fs';
import { dirname, join, relative, sep } from 'node:path';
import type { FlowFixture } from './flow.js';

/**
 * The v1 contract freeze, `api/fixtures/v1.lock.json` (docs/m3-plan.md T15): the frozen flows and
 * files by repository-relative path (forward slashes) with their digests, and the fixtures left
 * out with the reason. The server's `ContractLockTests` checks the digests and that every frozen
 * flow a server can replay is run; this side checks the frozen client-only flows.
 */
export interface ContractLock {
  format: number;
  /** Repository-relative path → SHA-256 of the text. */
  flows: Record<string, string>;
  files: Record<string, string>;
  /** Repository-relative path → why the fixture is not frozen. */
  excluded: Record<string, string>;
}

function stringRecord(value: unknown, file: string, key: string): Record<string, string> {
  if (typeof value !== 'object' || value === null || Array.isArray(value))
    throw new Error(`${file}: "${key}" must be an object`);
  const result: Record<string, string> = {};
  for (const [name, entry] of Object.entries(value)) {
    if (typeof entry !== 'string') throw new Error(`${file}: "${key}.${name}" must be a string`);
    result[name] = entry;
  }
  return result;
}

/** Read the lock next to the fixtures (`<fixturesRoot>/v1.lock.json`). */
export function loadContractLock(fixturesRoot: string): ContractLock {
  const file = join(fixturesRoot, 'v1.lock.json');
  const parsed: unknown = JSON.parse(readFileSync(file, 'utf8'));
  if (typeof parsed !== 'object' || parsed === null || Array.isArray(parsed))
    throw new Error(`${file}: the root must be an object`);
  const root = parsed as Record<string, unknown>;
  if (root.format !== 1) throw new Error(`${file}: unknown format ${String(root.format)}`);
  return {
    format: root.format,
    flows: stringRecord(root.flows, file, 'flows'),
    files: stringRecord(root.files, file, 'files'),
    excluded: stringRecord(root.excluded, file, 'excluded'),
  };
}

/** A flow's path as the lock writes it: relative to the repository root, forward slashes. */
export function lockPath(fixturesRoot: string, flow: FlowFixture): string {
  // fixturesRoot is <repository>/api/fixtures.
  const repository = dirname(dirname(fixturesRoot));
  return relative(repository, flow.file).split(sep).join('/');
}

/**
 * The frozen flows that only a client runner replays (`serverReplay: false`): nothing on the
 * server runs them, so the client core's harness must. Throws when a frozen flow path names no
 * loaded flow (the server side reports a missing file; here it would hide a flow from the check).
 */
export function frozenClientOnlyFlows(
  lock: ContractLock,
  fixturesRoot: string,
  flows: readonly FlowFixture[],
): FlowFixture[] {
  const byPath = new Map(flows.map((flow) => [lockPath(fixturesRoot, flow), flow]));
  const result: FlowFixture[] = [];
  for (const path of Object.keys(lock.flows).sort()) {
    const flow = byPath.get(path);
    if (flow === undefined) throw new Error(`frozen flow ${path} is not among the loaded flows`);
    if (!flow.serverReplay) result.push(flow);
  }
  return result;
}
