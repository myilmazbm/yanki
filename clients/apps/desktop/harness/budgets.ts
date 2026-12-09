// The two desktop budgets of exit line 7 (docs/m4-plan.md §1.3, §6): start-up, from the process's start to the first
// painted message row (warm start, the median of five), and memory while messaging (the sum of the private working
// sets of the application's process tree after five conversations were opened, with the working-set sum and private
// bytes beside it). Used by the `startup` scenario and by the measurement tool (measure.ts), which adds the conditions.
//
// What "first painted" is here: the shell's test build adds one script to every page of the node (main.rs,
// TEST_MEASURE_SCRIPT) that notes when the first row of the timeline entered the document and, two animation frames
// later, when it was painted. "Process start" is the moment the harness spawned the process (`spawnToPaintMs`); the
// shell's own first log line (`processStartToPaintMs`) is written once its `main` runs, a few milliseconds later.
//
// Window states (the lead's decision on exit line 7): the start is timed with the window hidden, which is the product's
// own state until the first paint. Memory is read with the window shown, as it is while a person messages: after the
// first paint, outside any timed interval, the window is placed off every screen and shown without activation
// (`showOffScreen`), then the five conversations are opened. The result says which state each number was taken in.
//
// With long histories (`history`, the measurement tool's default since m4-desktop-budgets-history; the lead's definition
// of "while messaging", docs/m4-plan.md "Liderin ölçüm kararları" 6): the five conversations the memory run opens get
// 2,000 more messages each through the product's send path (history.ts) before the template is made, twenty picture
// messages in one of them go through the product's own upload path from the person's shell (a paste into the writing
// field, as a person sends a picture; the sender's client makes the preview), and in each opened conversation the person
// scrolls the timeline up with the mouse wheel until at least ten older pages were read and drawn, then back down to the
// newest message. Memory is read after the fifth conversation exactly as without them.
import { cpSync, rmSync } from 'node:fs';
import { cpus, totalmem } from 'node:os';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { spawn } from 'node:child_process';
import { freePort } from '../../web/e2e/rig/server.ts';
import { attach, expect, median, profileProcesses, withShell } from './lib.ts';
import type { Page } from 'playwright-core';
import { composer } from '../../web/e2e/flows/chat.ts';
import { filesSettled, pastePicture, picture } from '../../web/e2e/flows/files.ts';
import type { Shell } from './lib.ts';
import { waitUntil } from './lib.ts';
import { ADDED, ADDED_LATE, addMessages, ordinals, syncOf } from './history.ts';
import type { LongConversation, SyncConversation } from './history.ts';
import { serverAs, signIn, textsOf } from './people.ts';
import { conversationsOf, USERS } from './rig.ts';
import type { Rig } from './rig.ts';
import type { Context } from './scenarios.ts';

/** History pages the memory run goes back in each conversation (the web application reads 50 messages a page). */
export const PAGES_BACK = 10;
const PAGE = 50;
/**
 * One turn of the wheel in the memory run: 250 px every 100 ms (with the page's own read between turns, about 2,000
 * px a second), less than the timeline's visible height, so no row passes between two looks without being in view.
 */
const STEP_PX = 250;
const STEP_MS = 100;

const kinds = (shell: Shell, kind: string) => shell.entries().filter((e) => e.kind === kind);

/** Runs PowerShell 5.1 with `script` (read-only queries) and returns its standard output. */
export function powershell(script: string): Promise<string> {
  return new Promise((ok, fail) => {
    const ps = spawn('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', script], {
      windowsHide: true,
    });
    let text = '';
    ps.stdout.on('data', (d: Buffer) => (text += d.toString()));
    ps.on('error', fail);
    ps.on('exit', () => {
      ok(text);
    });
  });
}

/**
 * A data folder signed in as `ordinal` (the session cookie only), the window placed; nothing else kept. `signedIn` runs
 * in the signed-in page before the shell quits (the pictures of the long histories are sent there); whatever it leaves
 * in the profile's caches and site storage is dropped with them by every copy the runs start from.
 */
export async function signedInTemplate(
  ctx: Context,
  name: string,
  ordinal: number,
  signedIn?: (page: Page) => Promise<void>,
): Promise<string> {
  const { rig } = ctx;
  const data = join(ctx.out, name);
  rmSync(data, { recursive: true, force: true });
  const port = await freePort();
  await withShell(
    {
      name,
      data,
      args: ['--test-installed-url', `${rig.front.origin}/`, '--test-debug-port', String(port)],
    },
    async (shell) => {
      await shell.waitFor('bridge.granted');
      const { browser, context, page } = await attach(port, rig.front.origin);
      await signIn(context, rig, ordinal);
      if (signedIn !== undefined) await signedIn(page);
      await shell.second(['--test-bounds', '160,120,1200,800']);
      await shell.waitFor('test.bounds');
      await sleep(1500);
      await browser.close();
    },
  );
  // The address is given on every run; keep the cookie store and the window state, drop caches and site storage.
  for (const sub of ['logs', 'state.json'])
    rmSync(join(data, sub), { recursive: true, force: true });
  return data;
}

function coldCopy(template: string, to: string): void {
  rmSync(to, { recursive: true, force: true });
  cpSync(template, to, {
    recursive: true,
    filter: (src) =>
      !/(Cache|Code Cache|GPUCache|IndexedDB|Service Worker|Local Storage|Session Storage|ShaderCache|GrShaderCache|DawnCache)$/i.test(
        src,
      ) && !/\.tmp$/i.test(src),
  });
}

/** The newest message of a conversation as the node holds it (seq and files). */
async function newest(
  rig: Rig,
  ordinal: number,
  conversationId: string,
): Promise<{ id: string; seq: string; attachments?: unknown[] } | undefined> {
  const r = await rig.api(ordinal, `/api/v1/conversations/${conversationId}/messages?limit=1`);
  return (
    r.body as { messages?: { id: string; seq: string; attachments?: unknown[] }[] }
  ).messages?.at(-1);
}

/**
 * Sends `count` picture messages into `conversationId` from the person's own page: each a picture the page draws
 * (web flows' `picture`), pasted into the writing field with a short caption and sent with Enter; the next one waits
 * until the node holds this one clean with its preview (the sender's client made it). Returns their seqs.
 */
async function sendPictures(
  page: Page,
  rig: Rig,
  ordinal: number,
  conversationId: string,
  count: number,
): Promise<number[]> {
  await page.goto(`${rig.front.origin}/chat/${conversationId}`);
  const t = await textsOf(page);
  const field = composer(page, t);
  await field.waitFor({ timeout: 60_000 });
  const api = await serverAs(rig, ordinal);
  const sizes = [
    [1600, 1200],
    [1200, 1600],
    [1920, 1080],
    [1024, 768],
  ] as const;
  const seqs: number[] = [];
  try {
    for (let i = 0; i < count; i++) {
      const before = (await newest(rig, ordinal, conversationId))?.id;
      const [width, height] = sizes[i % sizes.length] ?? [1600, 1200];
      await field.fill(`Fotoğraf ${String(i + 1)}`);
      await pastePicture(field, await picture(page, `foto-${String(i + 1)}.png`, width, height));
      await sleep(500);
      await field.press('Enter');
      let sent: { id: string; seq: string; attachments?: unknown[] } | undefined;
      await waitUntil(
        `picture ${String(i + 1)} is a message`,
        async () => {
          sent = await newest(rig, ordinal, conversationId);
          return sent !== undefined && sent.id !== before && (sent.attachments?.length ?? 0) === 1;
        },
        60_000,
      );
      await filesSettled(api.view, conversationId, 'ATTACHMENT_STATE_CLEAN', { preview: true });
      seqs.push(Number(sent?.seq));
    }
  } finally {
    await api.dispose();
  }
  return seqs;
}

/** What the long histories are, as the result writes them. */
export interface LongHistories {
  readonly conversations: readonly LongConversation[];
  /** The conversation that got the pictures, and their seqs. */
  readonly pictures: { readonly conversationId: string; readonly seqs: readonly number[] } | null;
  readonly addedPerConversation: number;
  /** Seconds the messages and the pictures took to write (outside every measured interval). */
  readonly seconds: number;
}

/** The rows of the open conversation's timeline as drawn: lowest and highest seq, count, rows with a decoded picture. */
interface Drawn {
  readonly min: number;
  readonly max: number;
  readonly rows: number;
  readonly pictures: number[];
  /** The rows inside the timeline's visible box (the rest of the document's rows are the list's margin). */
  readonly visible: number[];
  readonly atBottom: boolean;
}

function drawn(page: Page): Promise<Drawn> {
  return page.evaluate(() => {
    const feed = document.querySelector('[role="feed"]');
    const rows = feed === null ? [] : [...feed.querySelectorAll('[data-seq]')];
    const seqs = rows.map((r) => Number(r.getAttribute('data-seq')));
    const scroller = feed?.closest('[data-virtuoso-scroller]');
    const box = scroller instanceof HTMLElement ? scroller.getBoundingClientRect() : null;
    return {
      visible:
        box === null
          ? []
          : rows
              .filter((r) => {
                const b = r.getBoundingClientRect();
                return b.bottom > box.top && b.top < box.bottom;
              })
              .map((r) => Number(r.getAttribute('data-seq'))),
      min: seqs.length > 0 ? Math.min(...seqs) : Number.NaN,
      max: seqs.length > 0 ? Math.max(...seqs) : Number.NaN,
      rows: rows.length,
      // A picture counts as drawn once its pixels are decoded, not when its element exists (the element is there as
      // soon as the preview has a source).
      pictures: rows
        .filter((r) =>
          [...r.querySelectorAll('img')].some((img) => img.complete && img.naturalWidth > 0),
        )
        .map((r) => Number(r.getAttribute('data-seq'))),
      atBottom:
        scroller instanceof HTMLElement &&
        scroller.scrollTop + scroller.clientHeight >= scroller.scrollHeight - 2,
    };
  });
}

/** One opened conversation of the memory run with long histories. */
export interface HistoryVisit {
  readonly conversationId: string;
  /** Messages the node holds for it (`lastSeq - visibleFromSeq + 1` of /sync; nothing is deleted in the rig). */
  readonly messagesOnServer: number;
  readonly picturesOnServer: number;
  /** Older pages the page read from the node while going back (`beforeSeq` history requests), and their messages. */
  readonly olderPagesRead: number;
  readonly olderMessagesRead: number;
  /** The oldest message drawn on the way back, and how many pages of 50 that is below the newest. */
  readonly oldestSeqDrawn: number;
  readonly pagesBack: number;
  /** The conversation's picture messages drawn with their picture at some moment while going back or returning. */
  readonly picturesDrawn: number;
  /**
   * Picture messages the person stopped at for the full five seconds without their picture being drawn, then went on
   * (each may still have been drawn later; `picturesDrawn` counts it then).
   */
  readonly picturesWaitedOut: number;
  /** Rows of the timeline in the document when the newest message was drawn again at the bottom. */
  readonly rowsDrawn: number;
  readonly seconds: number;
}

/**
 * In the open conversation, the person goes back: the mouse over the timeline, the wheel turned up until at least
 * `PAGES_BACK` older pages were read from the node and the oldest message drawn is that many pages below the newest;
 * then down again until the newest message is drawn at the bottom. On the way back the person stops at a picture
 * message in view until its picture is drawn (at most five seconds each), as one does to look at it. Older pages load
 * as they do for a person (the timeline asks for the next page when its top comes near); nothing of the product is
 * called directly.
 */
async function goBackAndReturn(
  page: Page,
  conversation: SyncConversation,
  pictureSeqs: readonly number[],
): Promise<HistoryVisit> {
  const started = Date.now();
  const id = conversation.id;
  const lastSeq = Number(conversation.lastSeq);
  let olderPages = 0;
  let olderMessages = 0;
  const onResponse = (r: { url(): string; ok(): boolean; json(): Promise<unknown> }) => {
    const url = r.url();
    if (!url.includes(`/api/v1/conversations/${id}/messages?`) || !url.includes('beforeSeq='))
      return;
    if (!r.ok()) return;
    olderPages++;
    void r.json().then(
      (b) => {
        olderMessages += (b as { messages?: unknown[] }).messages?.length ?? 0;
      },
      () => undefined,
    );
  };
  page.on('response', onResponse);
  try {
    // The pointer over the middle of the timeline's visible box (its scroller; the feed inside it is as tall as the
    // rows the list drew, most of them above the window).
    const box = await page.evaluate(() => {
      const scroller = document.querySelector('[role="feed"]')?.closest('[data-virtuoso-scroller]');
      if (!(scroller instanceof HTMLElement)) return null;
      const r = scroller.getBoundingClientRect();
      return { x: r.left + r.width / 2, y: r.top + r.height / 2 };
    });
    if (box === null) throw new Error('the timeline has no scroller');
    await page.mouse.move(box.x, box.y);
    let oldest = Number.POSITIVE_INFINITY;
    const pictures = new Set<number>();
    const waitedSince = new Map<number, number>();
    const notDrawn = new Set<number>();
    const target = lastSeq - PAGES_BACK * PAGE;
    let deadline = Date.now() + 240_000;
    for (;;) {
      const d = await drawn(page);
      if (!Number.isNaN(d.min)) oldest = Math.min(oldest, d.min);
      for (const p of d.pictures) pictures.add(p);
      // A picture message in view whose picture is not drawn yet: the person stops (five seconds at most).
      const pending = pictureSeqs.filter(
        (seq) => d.visible.includes(seq) && !pictures.has(seq) && !notDrawn.has(seq),
      );
      if (pending.length > 0) {
        const now = Date.now();
        for (const seq of pending) if (!waitedSince.has(seq)) waitedSince.set(seq, now);
        for (const seq of pending)
          if (now - (waitedSince.get(seq) ?? now) > 5000) notDrawn.add(seq);
        await sleep(100);
        continue;
      }
      if (olderPages >= PAGES_BACK && oldest <= target) break;
      if (Date.now() > deadline)
        throw new Error(
          `going back: ${String(olderPages)} older pages read, oldest drawn ${String(oldest)} of ${String(lastSeq)} in 240 s`,
        );
      await page.mouse.wheel(0, -STEP_PX);
      await sleep(STEP_MS);
    }
    deadline = Date.now() + 240_000;
    let last: Drawn | undefined;
    for (;;) {
      last = await drawn(page);
      for (const p of last.pictures) pictures.add(p);
      if (last.max === lastSeq && last.atBottom) break;
      if (Date.now() > deadline)
        throw new Error(
          `returning: newest drawn ${String(last.max)} of ${String(lastSeq)} in 240 s`,
        );
      await page.mouse.wheel(0, STEP_PX);
      await sleep(STEP_MS);
    }
    await sleep(800);
    return {
      conversationId: id,
      messagesOnServer: lastSeq - Number(conversation.visibleFromSeq) + 1,
      picturesOnServer: pictureSeqs.length,
      olderPagesRead: olderPages,
      olderMessagesRead: olderMessages,
      oldestSeqDrawn: oldest,
      pagesBack: Math.floor((lastSeq - oldest + 1) / PAGE),
      picturesDrawn: pictureSeqs.filter((seq) => pictures.has(seq)).length,
      picturesWaitedOut: notDrawn.size,
      rowsDrawn: (await drawn(page)).rows,
      seconds: Math.round((Date.now() - started) / 100) / 10,
    };
  } finally {
    page.off('response', onResponse);
  }
}

/** The messages the page's local store (IndexedDB `yanki-chat-<user>`) holds of each conversation, read once. */
function heldLocally(page: Page, ids: readonly string[]): Promise<Record<string, number>> {
  return page.evaluate(async (list) => {
    const names = (await indexedDB.databases())
      .map((d) => d.name ?? '')
      .filter((n) => n.startsWith('yanki-chat-'));
    const name = names[0];
    if (name === undefined || names.length !== 1)
      throw new Error(`local chat databases: ${String(names.length)}`);
    const db = await new Promise<IDBDatabase>((ok, fail) => {
      const open = indexedDB.open(name);
      open.onsuccess = () => {
        ok(open.result);
      };
      open.onerror = () => {
        fail(open.error ?? new Error('open'));
      };
    });
    try {
      const index = db
        .transaction('messages', 'readonly')
        .objectStore('messages')
        .index('[conversationId+seqKey]');
      const out: Record<string, number> = {};
      for (const id of list)
        out[id] = await new Promise<number>((ok, fail) => {
          const q = index.count(IDBKeyRange.bound([id, ''], [id, '\uffff']));
          q.onsuccess = () => {
            ok(q.result);
          };
          q.onerror = () => {
            fail(q.error ?? new Error('count'));
          };
        });
      return out;
    } finally {
      db.close();
    }
  }, ids);
}

interface Proc {
  pid: number;
  name: string;
  workingSet: number;
  privateWorkingSet: number;
  privateBytes: number;
}

/**
 * The processes under `rootPid` (itself included), with working set, private working set (what Task Manager shows as
 * an application's memory) and private bytes, from the performance counters.
 */
export async function processTree(rootPid: number): Promise<Proc[]> {
  const out = await powershell(
    [
      '$p = Get-CimInstance Win32_Process | Select-Object ProcessId,ParentProcessId,Name',
      '$f = Get-CimInstance Win32_PerfFormattedData_PerfProc_Process | Select-Object IDProcess,WorkingSet,WorkingSetPrivate,PrivateBytes',
      '@{ p = $p; f = $f } | ConvertTo-Json -Compress -Depth 3',
    ].join('; '),
  );
  const parsed = JSON.parse(out) as {
    p: { ProcessId: number; ParentProcessId: number; Name: string }[];
    f: { IDProcess: number; WorkingSet: number; WorkingSetPrivate: number; PrivateBytes: number }[];
  };
  const children = new Map<number, typeof parsed.p>();
  for (const p of parsed.p) {
    const list = children.get(p.ParentProcessId) ?? [];
    list.push(p);
    children.set(p.ParentProcessId, list);
  }
  const ids: { pid: number; name: string }[] = [];
  const root = parsed.p.find((p) => p.ProcessId === rootPid);
  if (root) ids.push({ pid: root.ProcessId, name: root.Name });
  const walk = (pid: number) => {
    for (const c of children.get(pid) ?? []) {
      if (c.ProcessId === pid) continue;
      ids.push({ pid: c.ProcessId, name: c.Name });
      walk(c.ProcessId);
    }
  };
  walk(rootPid);
  const perf = new Map(parsed.f.map((f) => [f.IDProcess, f]));
  return ids.map(({ pid, name }) => {
    const f = perf.get(pid);
    return {
      pid,
      name,
      workingSet: f?.WorkingSet ?? 0,
      privateWorkingSet: f?.WorkingSetPrivate ?? 0,
      privateBytes: f?.PrivateBytes ?? 0,
    };
  });
}

export interface BudgetOptions {
  /** Warm runs (the median is taken). Default 5. */
  readonly runs?: number;
  /** Also five cold runs (caches and site storage dropped from a signed-in copy). */
  readonly cold?: boolean;
  /** Called before and after each measured run (the measurement tool samples the machine there). */
  readonly around?: (phase: string) => Promise<void>;
  /** Long histories in the five conversations, gone through in the memory run (see the head of this file). */
  readonly history?: boolean;
  /** Picture messages in the last of the five (the test node only: files need its share and scanner). Default 0. */
  readonly pictures?: number;
}

export interface StartRun {
  readonly spawnToPaintMs: number;
  readonly processStartToPaintMs: number;
  readonly spawnToDomMs: number;
  readonly navToContentMs: number | null;
  readonly visibility: string;
}

/** The window state a memory number was read in. */
export interface WindowState {
  readonly state:
    'shown off-screen without focus' | 'shown off-screen, in the foreground' | 'hidden';
  /** Why the window stayed hidden, when it did. */
  readonly reason?: string;
  /** The shell's own probe after the show: shown, foreground, where. */
  readonly probe?: Record<string, unknown>;
}

/**
 * Shows the window the way a person messaging has it, without disturbing the machine: placed off every screen, then
 * shown through a second instance (`--test-bounds`, `--test-show`, as the `leaving` flow does; the shell shows it
 * without activation), then the shell's probe says whether it is shown and whether it took the foreground. A window
 * that did not show, or took the foreground, is reported as such; the shell is not changed for it.
 */
export async function showOffScreen(shell: Shell): Promise<WindowState> {
  const at = Date.now();
  try {
    await shell.second(['--test-bounds', '20000,20000,1200,800']);
    await shell.waitFor('test.bounds', (e) => e.t >= at, 15_000);
    await shell.second(['--test-show']);
    await shell.waitFor('test.shown', (e) => e.t >= at, 15_000);
    await sleep(500);
    const probeAt = Date.now();
    await shell.second(['--test-probe']);
    const probe = await shell.waitFor('probe', (e) => e.t >= probeAt, 15_000);
    const { visible, foreground, position, size } = probe;
    const seen = { visible, foreground, position, size };
    if (visible !== true)
      return { state: 'hidden', reason: 'the shell did not show the window', probe: seen };
    if (foreground === true)
      // Not expected (the shell shows without activation); said, not hidden again.
      return { state: 'shown off-screen, in the foreground', probe: seen };
    return { state: 'shown off-screen without focus', probe: seen };
  } catch (error) {
    return {
      state: 'hidden',
      reason: `showing it off-screen failed: ${error instanceof Error ? error.message : String(error)}`,
    };
  }
}

/** Start-up and memory, as `docs/m4-plan.md` §6 defines them. */
export async function measureBudgets(
  ctx: Context,
  options: BudgetOptions = {},
): Promise<Record<string, unknown>> {
  const { rig } = ctx;
  const log = (line: string) => {
    ctx.log(line);
  };
  const ordinal = 4;
  const runs = options.runs ?? 5;
  const history = options.history === true;
  const pictureCount = options.pictures ?? 0;
  expect(
    pictureCount === 0 || (history && rig.node === 'test'),
    'pictures need the long histories and the test node',
  );
  // The order the first set used: /sync's; the start opens the first, the memory run the first five.
  const conversations = await conversationsOf(rig, ordinal);
  expect(conversations.length >= 5, 'the seeded user has fewer than five conversations');
  const target = `${rig.front.origin}/chat/${conversations[0] ?? ''}`;
  let long: LongHistories | null = null;
  let template: string;
  if (history) {
    const written = Date.now();
    const users = await ordinals(rig, USERS);
    const five = (await syncOf(rig, ordinal)).slice(0, 5);
    const chosen = five.map((c) => {
      const peer = users.get(c.dmPeerId ?? '');
      expect(c.type === 'dm' && peer !== undefined, `not a seeded direct conversation: ${c.type}`);
      return { id: c.id, peer };
    });
    await addMessages(rig, ordinal, chosen, ADDED - ADDED_LATE, 1, log);
    const pictured = chosen.at(-1)?.id ?? '';
    let seqs: number[] = [];
    template = await signedInTemplate(
      ctx,
      'startup-template',
      ordinal,
      pictureCount > 0
        ? async (page) => {
            seqs = await sendPictures(page, rig, ordinal, pictured, pictureCount);
            log(
              `[history] ${String(seqs.length)} pictures sent (seq ${String(seqs[0])}-${String(seqs.at(-1))})`,
            );
          }
        : undefined,
    );
    await addMessages(rig, ordinal, chosen, ADDED_LATE, 2, log);
    long = {
      conversations: chosen,
      pictures: pictureCount > 0 ? { conversationId: pictured, seqs } : null,
      addedPerConversation: ADDED,
      seconds: Math.round((Date.now() - written) / 1000),
    };
  } else template = await signedInTemplate(ctx, 'startup-template', ordinal);
  // What the node holds now, for the memory run (the five must be the person's longest, nothing unread).
  const synced = await syncOf(rig, ordinal);
  if (long !== null) {
    const longest = [...synced]
      .sort((a, b) => Number(b.lastSeq) - Number(a.lastSeq))
      .slice(0, 5)
      .map((c) => c.id);
    expect(
      long.conversations.every((c) => longest.includes(c.id)),
      "the five long conversations are not the person's longest",
    );
    expect(
      synced.filter((c) => longest.includes(c.id)).every((c) => c.lastReadSeq === c.lastSeq),
      'a long conversation has unread messages',
    );
  }

  const runOnce = async (name: string, data: string): Promise<StartRun> => {
    const port = await freePort();
    await options.around?.(`${name}:before`);
    const run = await withShell(
      { name, data, args: ['--test-installed-url', target, '--test-debug-port', String(port)] },
      async (shell) => {
        const start = await shell.waitFor('process.start');
        await shell.waitFor('page.first-paint', (e) => e.origin === rig.front.origin, 60_000);
        const { browser, page } = await attach(port, rig.front.origin);
        await page.waitForFunction(
          () =>
            (window as unknown as { __yankiShellTest?: { firstRow?: { paint?: number } } })
              .__yankiShellTest?.firstRow?.paint,
          undefined,
          { timeout: 60_000 },
        );
        const row = await page.evaluate(
          () =>
            (
              window as unknown as {
                __yankiShellTest: { firstRow: { dom: number; paint: number; visibility: string } };
              }
            ).__yankiShellTest.firstRow,
        );
        const nav = kinds(shell, 'nav.start').find((e) => e.origin === rig.front.origin);
        const content = kinds(shell, 'page.content').find((e) => e.origin === rig.front.origin);
        await browser.close();
        return {
          spawnToPaintMs: Math.round(row.paint - shell.spawnedAt),
          processStartToPaintMs: Math.round(row.paint - start.t),
          spawnToDomMs: Math.round(row.dom - shell.spawnedAt),
          navToContentMs: nav && content ? Math.round(content.t - nav.t) : null,
          visibility: row.visibility,
        };
      },
    );
    await options.around?.(`${name}:after`);
    return run;
  };

  const cold: StartRun[] = [];
  const warmData = join(ctx.out, 'startup-warm');
  rmSync(warmData, { recursive: true, force: true });
  if (options.cold === true) {
    for (let i = 0; i < 5; i++) {
      const data = join(ctx.out, `startup-cold-${String(i)}`);
      coldCopy(template, data);
      cold.push(await runOnce(`startup-cold-${String(i)}`, data));
      if (i === 0) cpSync(data, warmData, { recursive: true });
      rmSync(data, { recursive: true, force: true });
    }
  } else {
    // The warm profile: one start from the signed-in copy fills the caches and the local store; not counted.
    coldCopy(template, warmData);
    await runOnce('startup-first', warmData);
  }
  const warm: StartRun[] = [];
  for (let i = 0; i < runs; i++) warm.push(await runOnce(`startup-warm-${String(i)}`, warmData));

  const memPort = await freePort();
  const memory = await withShell(
    {
      name: 'startup-memory',
      data: warmData,
      args: ['--test-installed-url', target, '--test-debug-port', String(memPort)],
    },
    async (shell) => {
      const start = await shell.waitFor('process.start');
      await shell.waitFor('bridge.granted', () => true, 60_000);
      await shell.waitFor('page.first-paint', (e) => e.origin === rig.front.origin, 60_000);
      const windowState = await showOffScreen(shell);
      const { browser, page } = await attach(memPort, rig.front.origin);
      const visibility = await page.evaluate(() => document.visibilityState);
      // Each conversation counts as opened once its own timeline is in: the timeline is keyed by the conversation
      // (Timeline.tsx), so the previous one's feed leaves the document first; its history answer is awaited when the
      // page asks for one (a conversation the local store already holds may not ask).
      const opened: { history: boolean; rows: number }[] = [];
      const visits: HistoryVisit[] = [];
      for (const id of conversations.slice(0, 5)) {
        const path = `/chat/${id}`;
        const previous =
          new URL(page.url()).pathname === path ? null : await page.$('[role="feed"]');
        const history = page
          .waitForResponse(
            (r) => r.url().includes(`/api/v1/conversations/${id}/messages`) && r.ok(),
            { timeout: 10_000 },
          )
          .then(
            () => true,
            () => false,
          );
        await page.evaluate((to) => {
          window.history.pushState({}, '', to);
          dispatchEvent(new PopStateEvent('popstate'));
        }, path);
        if (previous !== null)
          await page.waitForFunction((el) => !el.isConnected, previous, { timeout: 30_000 });
        await page.waitForSelector('[role="feed"] [data-row]', { timeout: 30_000 });
        const asked = await history;
        await sleep(800);
        opened.push({
          history: asked,
          rows: await page.locator('[role="feed"] [data-row]').count(),
        });
        if (long !== null) {
          const c = synced.find((x) => x.id === id);
          expect(c !== undefined, 'an opened conversation is not in /sync');
          visits.push(
            await goBackAndReturn(
              page,
              c,
              long.pictures?.conversationId === id ? long.pictures.seqs : [],
            ),
          );
        }
      }
      // What the client holds when memory is read: its local store, per conversation (a read, before the settle).
      const held = long === null ? null : await heldLocally(page, conversations.slice(0, 5));
      const cdp = await browser.newBrowserCDPSession();
      const gpu = (await cdp.send('SystemInfo.getInfo')) as {
        gpu?: { featureStatus?: Record<string, string>; devices?: { deviceString: string }[] };
      };
      const version = await cdp.send('Browser.getVersion');
      await browser.close();
      await sleep(3000);
      const tree = await processTree(Number(start.pid));
      // Every WebView2 process of this profile must be in the tree (none started outside it, none missed).
      const ofProfile = await profileProcesses(join(warmData, 'WebView2'));
      const inTree = tree.filter((p) => p.name.toLowerCase() === 'msedgewebview2.exe').length;
      const mb = (n: number) => +(n / 1048576).toFixed(1);
      return {
        window: { ...windowState, visibilityState: visibility },
        processes: tree.length,
        opened,
        ...(long === null
          ? {}
          : {
              history: visits.map((v) => ({
                ...v,
                heldLocally: held?.[v.conversationId] ?? null,
              })),
            }),
        webview2InTree: inTree,
        webview2OfProfile: ofProfile,
        privateWorkingSetMB: mb(tree.reduce((a, p) => a + p.privateWorkingSet, 0)),
        workingSetMB: mb(tree.reduce((a, p) => a + p.workingSet, 0)),
        privateBytesMB: mb(tree.reduce((a, p) => a + p.privateBytes, 0)),
        byProcess: tree.map((p) => ({
          name: p.name,
          privateWorkingSetMB: mb(p.privateWorkingSet),
          workingSetMB: mb(p.workingSet),
        })),
        gpuCompositing: gpu.gpu?.featureStatus?.gpu_compositing,
        gpuDevices: gpu.gpu?.devices?.map((d) => d.deviceString),
        webview2: version.product,
      };
    },
  );
  rmSync(warmData, { recursive: true, force: true });
  rmSync(template, { recursive: true, force: true });
  expect(
    memory.webview2InTree === memory.webview2OfProfile,
    `the process tree misses WebView2 processes of the profile: ${JSON.stringify(memory)}`,
  );
  return {
    ...(long === null ? {} : { longHistories: long }),
    ...(cold.length > 0 ? { cold } : {}),
    warm,
    median: {
      ...(cold.length > 0
        ? {
            coldSpawnToPaint: median(cold.map((c) => c.spawnToPaintMs)),
            coldProcessStartToPaint: median(cold.map((c) => c.processStartToPaintMs)),
          }
        : {}),
      warmSpawnToPaint: median(warm.map((c) => c.spawnToPaintMs)),
      warmProcessStartToPaint: median(warm.map((c) => c.processStartToPaintMs)),
    },
    memory,
    machine: {
      cpus: cpus().length,
      model: cpus()[0]?.model,
      totalGB: Math.round(totalmem() / 2 ** 30),
    },
  };
}
