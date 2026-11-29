import { spawn } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';

/** One node of `cluster.json` (format `yanki-cluster/1`), the fields the probe reads. */
export interface ClusterNode {
  index: number;
  nodeId: string;
  state: string;
  httpUrl: string;
  wsUrl: string;
}

export interface Cluster {
  root: string;
  users: number;
  /** In node order: the client's endpoint list. */
  nodes: ClusterNode[];
}

/** Reads `<root>/cluster.json`; throws when it is missing or not a `yanki-cluster/1` file. */
export function readCluster(root: string): Cluster {
  const raw = JSON.parse(readFileSync(join(root, 'cluster.json'), 'utf8')) as {
    format?: unknown;
    users?: { count?: unknown };
    nodes?: unknown;
  };
  if (raw.format !== 'yanki-cluster/1' || !Array.isArray(raw.nodes)) {
    throw new Error('cluster.json is not a yanki-cluster/1 description');
  }
  const nodes = (raw.nodes as Record<string, unknown>[]).map((node) => {
    const { index, nodeId, state, httpUrl, wsUrl } = node;
    if (
      typeof index !== 'number' ||
      typeof nodeId !== 'string' ||
      typeof state !== 'string' ||
      typeof httpUrl !== 'string' ||
      typeof wsUrl !== 'string'
    ) {
      throw new Error('cluster.json has a node without index, nodeId, state, httpUrl or wsUrl');
    }
    return { index, nodeId, state, httpUrl, wsUrl };
  });
  nodes.sort((a, b) => a.index - b.index);
  return { root, users: typeof raw.users?.count === 'number' ? raw.users.count : 0, nodes };
}

/** Result of one `yanki-cluster` command; its output stays on the probe's stderr only. */
export interface ToolResult {
  code: number;
  ms: number;
}

/**
 * Runs `yanki-cluster <command> <index> --root <root>`. The run secret reaches it through the
 * inherited environment; its output goes to stderr (it carries pids and local addresses, which
 * never enter the report).
 */
export function runClusterTool(
  tool: string,
  root: string,
  command: 'kill' | 'start',
  index: number,
): Promise<ToolResult> {
  const started = performance.now();
  return new Promise<ToolResult>((resolve, reject) => {
    const child = spawn(tool, [command, index.toString(), '--root', root], {
      stdio: ['ignore', 'pipe', 'pipe'],
      windowsHide: true,
    });
    const forward = (chunk: Buffer): void => {
      for (const line of chunk.toString('utf8').split(/\r?\n/)) {
        if (line.trim() !== '') process.stderr.write(`  [yanki-cluster ${command}] ${line}\n`);
      }
    };
    child.stdout.on('data', forward);
    child.stderr.on('data', forward);
    child.on('error', reject);
    child.on('close', (code) => {
      resolve({ code: code ?? -1, ms: performance.now() - started });
    });
  });
}
