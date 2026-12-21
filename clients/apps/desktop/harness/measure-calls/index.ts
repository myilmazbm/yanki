// The call measurements as scenarios of the desktop harness (README.md beside this file): each gets the node with real
// media (callrig.ts) like the real-call scenarios. Started as
//   DESKTOP_OUT=<scratch folder> YANKIE2E_LIVEKIT=<livekit-server.exe> node harness/main.ts <scenario>
import { writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { pinnedLiveKitVersion } from '../../../web/e2e/rig/media.ts';
import type { CallRig } from '../callrig.ts';
import { Failure } from '../lib.ts';
import { runCycles } from './calls.ts';
import { logicalProcessors } from './machine.ts';
import { meeting } from './meeting.ts';
import { drawing, edgeParty, fresh, shellParty } from './parties.ts';
import type { Party } from './parties.ts';

interface Ctx {
  readonly call?: CallRig | null;
  readonly out: string;
  log(line: string): void;
}

type Scenario = (ctx: Ctx) => Promise<Record<string, unknown>>;

/** Seeded users of the media node used here (139 seeded, RIG_USERS; the real-call scenarios use 70-83). */
const PEOPLE = { a: 100, b: 101, meeting: 102 } as const;

function need(ctx: Ctx): CallRig {
  if (ctx.call === undefined || ctx.call === null)
    throw new Failure('this run started no node with real media (main.ts, CALL_NODE)');
  return ctx.call;
}

const cycles = (fallback: number) => Number(process.env.MEASURE_CYCLES ?? String(fallback));

/** The conditions a reader needs beside the numbers, written by the tool itself. */
async function conditions(parties: readonly Party[]): Promise<Record<string, unknown>> {
  const seen: Record<string, unknown> = {
    logicalProcessors: logicalProcessors(),
    liveKit: pinnedLiveKitVersion(),
    devices: 'fake (Chromium --use-fake-device-for-media-stream), muted',
    node: process.env.YANKIE2E_CONFIGURATION ?? 'Debug',
  };
  for (const p of parties) seen[p.label] = await drawing(p.context, p.page, p.browser);
  return seen;
}

async function pair(
  ctx: Ctx,
  kind: 'web' | 'shell',
  body: (a: Party, b: Party) => Promise<Record<string, unknown>>,
): Promise<Record<string, unknown>> {
  const rig = need(ctx);
  const b = await edgeParty(rig, PEOPLE.b, fresh('mb'));
  try {
    const a =
      kind === 'web'
        ? await edgeParty(rig, PEOPLE.a, fresh('ma'))
        : await shellParty(rig, PEOPLE.a, 'measure-shell', fresh('ms'));
    try {
      const seen = await conditions([a, b]);
      writeFileSync(join(ctx.out, 'conditions.json'), JSON.stringify(seen, null, 2));
      ctx.log(`conditions: ${JSON.stringify(seen)}`);
      return { conditions: seen, ...(await body(a, b)) };
    } finally {
      await a.close();
    }
  } finally {
    await b.close();
  }
}

export const measureScenarios: Record<string, Scenario> = {
  /** Lines 2 and 3, web and web: MEASURE_CYCLES (100) cycles, A calls B. */
  'measure-calls-web': (ctx) =>
    pair(ctx, 'web', (a, b) =>
      runCycles(need(ctx), a, b, {
        cycles: cycles(100),
        direction: () => 'a-calls',
        out: ctx.out,
        log: (l) => {
          ctx.log(l);
        },
      }),
    ),
  /** Lines 2 and 3, the shell answers: MEASURE_CYCLES (100) cycles, Edge calls the shell. */
  'measure-calls-shell-answers': (ctx) =>
    pair(ctx, 'shell', (shell, edge) =>
      runCycles(need(ctx), shell, edge, {
        cycles: cycles(100),
        direction: () => 'b-calls',
        out: ctx.out,
        log: (l) => {
          ctx.log(l);
        },
      }),
    ),
  /** Line 2, the shell calls: MEASURE_CYCLES (55) cycles, the shell calls Edge. */
  'measure-calls-shell-calls': (ctx) =>
    pair(ctx, 'shell', (shell, edge) =>
      runCycles(need(ctx), shell, edge, {
        cycles: cycles(55),
        direction: () => 'a-calls',
        out: ctx.out,
        log: (l) => {
          ctx.log(l);
        },
      }),
    ),
  /** Lines 5 and 6: the meeting of 25 (24 browser pages and the shell); MEASURE_DRAWING hardware | software. */
  'measure-meeting': (ctx) => meeting(need(ctx), PEOPLE.meeting, ctx),
};

/** All of them need the node with real media. */
export const MEASURE_NODE: ReadonlySet<string> = new Set(Object.keys(measureScenarios));
/** Those that start no shell. */
export const MEASURE_NO_SHELL: ReadonlySet<string> = new Set(['measure-calls-web']);
