// Bundle-size dry run for @yanki/core.
//
//   pnpm --filter @yanki/core run size
//
// "core only" is what @yanki/core itself adds to an app that already ships protobuf-es; "with
// deps" is the whole subtree, for an app that has no other protobuf-es user.
//
// Budgets (gzip, core only):
//   * the chat client entry (`createChatClient`): 38 kB (25 kB for the M2 engine; raised to 34 kB when the
//     M3 engine merged at 31.6 kB, docs/m3-plan.md P20; to 34.5 kB for the Activity view's "passed unseen"
//     mark, P20 (hc); to 35 kB for the same mark on the own send, P20 (hd) (a); to 36 kB for M4,
//     docs/m4-plan.md T12: 35.53 kB measured with the attachment in the message state and the file-send rules
//     (about 0.5 kB) and the group rename, the join moment, the newer-store path and the pending-work hook
//     (about 0.2 kB); the upload path itself is the separate entry below; to 37 kB for the fixes before
//     the pilot, 2026-12-25: 36.05 kB measured before m5-fix-sync-roles, 36.22 kB after; to 37.5 kB
//     for the loss audit's undecided conversations, the same day: 36.82 kB before, 37.25 kB after; to 38 kB for
//     the report of a difference whose range a skip took away, the same day: 37.25 kB before, 37.76 kB
//     after);
//   * the upload entry (`@yanki/core/uploads`, `createFileSender`): 7 kB (M4, docs/m4-plan.md T12: a
//     separate, lazily loaded entry with its own budget; 5.90 kB when it was written, 6.56 kB after its
//     review's fixes, 0.16 kB of which is checking a caption's mentions and thread root at selection; a
//     proposal for the lead). Nothing of it may reach the chat client entry (checked by that entry's budget);
//   * the calls entry (`@yanki/core/calls`, `createCallsClient`): 7 kB (M5, docs/m5-plan.md T12: a
//     separate entry with its own budget, like the uploads entry; nothing of it reaches the chat client
//     entry, and the chat client entry grew only by the call card's read-cursor rule, P12, 27 bytes; 5.87 kB when it
//     was written, 6.02 kB after its review's fixes, a proposal for the lead);
//   * the WebSocket-only entry (`createWsClient`): 15 kB, the M0 budget it was set for. It is
//     measured in the same run at no extra cost and also checks tree-shaking: an app that only
//     imports `createWsClient` must not drag in the sync engine or `MemoryStorage`.
// The full public API rows are reported, not budgeted. Over a budget, the script exits non-zero.

import { brotliCompressSync, constants, gzipSync } from 'node:zlib';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { build } from 'esbuild';

const packageRoot = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const EXTERNALS = [
  '@bufbuild/protobuf',
  '@bufbuild/protobuf/*',
  '@yanki/protocol',
  '@yanki/protocol/*',
];

/** @param {{ entry: string, external: string[] }} options */
async function measure({ entry, external }) {
  const result = await build({
    entryPoints: [entry],
    bundle: true,
    minify: true,
    format: 'esm',
    platform: 'neutral',
    target: 'es2022',
    external,
    write: false,
    legalComments: 'none',
  });
  const output = result.outputFiles[0];
  if (output === undefined) throw new Error('esbuild produced no output');
  const raw = Buffer.from(output.contents);
  return {
    raw: raw.byteLength,
    gzip: gzipSync(raw, { level: 9 }).byteLength,
    brotli: brotliCompressSync(raw, {
      params: { [constants.BROTLI_PARAM_QUALITY]: 11 },
    }).byteLength,
  };
}

const kb = (bytes) => `${(bytes / 1024).toFixed(2)} kB`;

const scratch = mkdtempSync(join(tmpdir(), 'yanki-core-size-'));
try {
  /** An entry file that re-exports one name, as an app importing only that name would. */
  const entryFor = (name, exported, source) => {
    const path = join(scratch, `${name}.ts`);
    const target = JSON.stringify(join(packageRoot, source).replace(/\\/g, '/'));
    writeFileSync(path, `export { ${exported} } from ${target};\n`, 'utf8');
    return path;
  };

  const rows = [
    {
      label: 'createChatClient, core only',
      budget: 38 * 1024,
      size: await measure({
        entry: entryFor('chat-client', 'createChatClient', 'src/sync/chat.ts'),
        external: EXTERNALS,
      }),
    },
    {
      label: 'uploads entry, core only',
      budget: 7 * 1024,
      size: await measure({
        entry: entryFor('uploads', 'createFileSender', 'src/uploads/index.ts'),
        external: EXTERNALS,
      }),
    },
    {
      label: 'calls entry, core only',
      budget: 7 * 1024,
      size: await measure({
        entry: entryFor('calls', 'createCallsClient', 'src/calls/index.ts'),
        external: EXTERNALS,
      }),
    },
    {
      label: 'createWsClient only, core only',
      budget: 15 * 1024,
      size: await measure({
        entry: entryFor('ws-client', 'createWsClient', 'src/ws/client.ts'),
        external: EXTERNALS,
      }),
    },
    {
      label: 'full public API, core only',
      size: await measure({ entry: join(packageRoot, 'src/index.ts'), external: EXTERNALS }),
    },
    {
      label: 'full public API, with deps',
      size: await measure({ entry: join(packageRoot, 'src/index.ts'), external: [] }),
    },
  ];

  console.info('\n@yanki/core bundle size (esbuild --bundle --minify, esm/es2022)\n');
  console.info(
    ['entry'.padEnd(32), 'raw'.padStart(11), 'gzip'.padStart(11), 'brotli'.padStart(11)].join(''),
  );
  console.info('-'.repeat(65));
  for (const { label, size } of rows) {
    console.info(
      [
        label.padEnd(32),
        kb(size.raw).padStart(11),
        kb(size.gzip).padStart(11),
        kb(size.brotli).padStart(11),
      ].join(''),
    );
  }
  console.info('');
  for (const { label, budget, size } of rows) {
    if (budget === undefined) continue;
    const verdict = size.gzip <= budget ? 'within' : 'OVER';
    console.info(`Budget ${kb(budget)} gzip for "${label}": ${verdict} (${kb(size.gzip)}).`);
    if (size.gzip > budget) process.exitCode = 1;
  }
  console.info('');
} finally {
  rmSync(scratch, { recursive: true, force: true });
}
