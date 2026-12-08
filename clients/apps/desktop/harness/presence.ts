// Whether the person sees the window, and leaving in order (docs/m4-plan.md, `m4-desktop-leave`; README "Pencereye
// bakılıyor mu", "Çıkış"). The shell decides whether its window can be seen and used; the page obeys. Each flow here
// shows one of the lead's effects and fails without the change (an earlier test build: `DESKTOP_SHELL_EXE`):
//
// - `presence`: a message arriving while the window is shown but not the active one, the session is locked or
//   disconnected, the window is minimized or hidden in the tray is not marked read, raises the counter and the
//   notification; when the window is the active one again the conversation is marked read and the counter returns.
// - `traylong`: ten minutes in the tray (`TRAY_MINUTES`), the realtime connection is the same one and a message still
//   arrives at once.
// - `draftquit`: a draft typed just before a quit from the tray is there at the next start; what the page needs of the
//   bounded moment is measured (the local store's writes after the page became hidden).
// - `sessionend`: Windows sign-out and shutdown through the shell's handler (a test switch): an end called off gives
//   the page back; a draft typed just before an end that goes ahead (the process then ended the hard way) is there at
//   the next start.
// - `updatewait`: the updater postpones its restart while an upload runs and goes ahead when it ends; a page whose
//   work never ends holds it only up to the bound (shortened here), and the next start names the file to add again.
// - `focus` (a CI runner only, `DESKTOP_REAL_FOCUS=1`): the window really takes the foreground and loses it to another
//   program. Here the shell's window may never take the focus, so the flow says it was skipped.
//
// What the page believes is read through a DevTools connection of our own (observer.ts): Playwright emulates the focus
// of the pages it attaches to. The server's read position (`/api/v1/sync`) says whether a message was marked read.
import { cpSync, rmSync, writeFileSync } from 'node:fs';
import { randomBytes } from 'node:crypto';
import { join } from 'node:path';
import { execFileSync, spawn } from 'node:child_process';
import { setTimeout as sleep } from 'node:timers/promises';
import { chatList, composer, send, startDirectChat } from '../../web/e2e/flows/chat.ts';
import { newestMessage } from '../../web/e2e/flows/files.ts';
import { texts } from '../../web/e2e/flows/text.ts';
import { freePort } from '../../web/e2e/rig/server.ts';
import {
  Failure,
  attach,
  expect,
  invoke,
  launchShell,
  updaterRelaunch,
  waitUntil,
  withShell,
} from './lib.ts';
import type { Entry, Shell } from './lib.ts';
import { chooseFromDisk } from './cut.ts';
import { startCutProxy } from './cutproxy.ts';
import { closeWindow } from './flows.ts';
import { Observer } from './observer.ts';
import { edgePerson, proxyArgs, serverAs, signIn, textsOf, who } from './people.ts';
import { conversationsOf } from './rig.ts';
import type { Rig } from './rig.ts';
import type { Context } from './scenarios.ts';
import { sessionTag } from './servers.ts';
import { envelope, makeKey, manifest, randomish } from './update.ts';

/** Seeded users of these flows (rig.ts seeds them). */
const PEOPLE = {
  presence: [20, 21],
  traylong: [22, 23],
  draft: 24,
  update: 25,
  focus: [18, 19],
} as const;

const OFF_SCREEN = '20000,20000,1200,800';

const kinds = (shell: Shell, kind: string, since = 0) =>
  shell.entries().filter((e) => e.kind === kind && e.t >= since);

/** The tray counter as the shell last set it. */
const trayCount = (shell: Shell) => Number(kinds(shell, 'tray.unread').at(-1)?.count ?? 0);

/** A conversation's last message and the reader's read position, as the server has them. */
async function readState(
  rig: Rig,
  ordinal: number,
  conversationId: string,
): Promise<{ lastSeq: number; lastReadSeq: number }> {
  const sync = await rig.api(ordinal, '/api/v1/sync');
  const c = (
    sync.body as { conversations: { id: string; lastSeq: string; lastReadSeq: string }[] }
  ).conversations.find((x) => x.id === conversationId);
  return { lastSeq: Number(c?.lastSeq ?? -1), lastReadSeq: Number(c?.lastReadSeq ?? -1) };
}

/**
 * A data folder signed in as `ordinal` with the application's notifications on (as the person turns them on, in the
 * settings); the window placed off the screens. Copied for each start that needs it (`copyOf`).
 */
async function template(
  ctx: Context,
  name: string,
  ordinal: number,
  notifications: boolean,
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
      await shell.waitFor('bridge.granted', () => true, 60_000);
      const { browser, context, page } = await attach(port, rig.front.origin);
      await signIn(context, rig, ordinal);
      const mark = Date.now();
      await page.goto(`${rig.front.origin}/`);
      await shell.waitFor('bridge.hello', (e) => e.t >= mark, 30_000);
      const t = await textsOf(page);
      await chatList(page, t).waitFor({ timeout: 30_000 });
      if (notifications) {
        await page.goto(`${rig.front.origin}/settings`);
        const enable = page.getByRole('switch', { name: t.settingsPage('notifyEnable') });
        await enable.click();
        await waitUntil('notifications on', () => enable.isChecked());
      }
      await shell.second(['--test-bounds', OFF_SCREEN]);
      await shell.waitFor('test.bounds');
      await sleep(1000);
      await browser.close();
    },
  );
  for (const sub of ['logs', 'state.json'])
    rmSync(join(data, sub), { recursive: true, force: true });
  return data;
}

function copyOf(ctx: Context, from: string, name: string): string {
  const to = join(ctx.out, name);
  rmSync(to, { recursive: true, force: true });
  cpSync(from, to, { recursive: true });
  return to;
}

/** The shell's arguments for a start in `path` of the node, with a DevTools port. */
function args(rig: Rig, port: number, path: string, extra: readonly string[] = []): string[] {
  return [
    '--test-installed-url',
    `${rig.front.origin}${path}`,
    '--test-debug-port',
    String(port),
    ...extra,
  ];
}

/** Shows the window off the screens without activation (it never takes the focus here). */
async function showOffScreen(shell: Shell): Promise<void> {
  const at = Date.now();
  await shell.second(['--test-bounds', OFF_SCREEN]);
  await shell.second(['--test-show']);
  await shell.waitFor('test.shown', (e) => e.t >= at);
}

/**
 * A build without the shell's decision (an earlier test build, `DESKTOP_SHELL_EXE`) has neither the switch nor the log:
 * the flow then goes on to the effect, which is what must fail without the change.
 */
const decides = (shell: Shell) => kinds(shell, 'presence.installed').length > 0;

async function say(shell: Shell, what: string): Promise<number> {
  const at = Date.now();
  await shell.second(['--test-presence', what]);
  if (decides(shell)) await shell.waitFor('test.presence', (e) => e.t >= at && e.what === what);
  else await sleep(500);
  return at;
}

/** The latest presence decision the shell logged since `since` (waits for one that satisfies `want`). */
async function presenceAfter(
  shell: Shell,
  since: number,
  want: (e: Record<string, unknown>) => boolean,
): Promise<void> {
  if (decides(shell)) await shell.waitFor('presence', (e) => e.t >= since && want(e), 15_000);
}

interface Room {
  readonly rig: Rig;
  readonly shell: Shell;
  readonly observer: Observer;
  readonly reader: number;
  readonly conversationId: string;
  send(body: string): Promise<void>;
}

/**
 * A message arrives while the page is not looked at: not marked read, the counter rises by this conversation, the
 * notification is raised for it.
 */
async function arrivesUnread(room: Room, label: string): Promise<Record<string, unknown>> {
  const { rig, shell, reader, conversationId } = room;
  const before = await readState(rig, reader, conversationId);
  expect(before.lastReadSeq === before.lastSeq, `${label}: unread before the message`);
  const counter = trayCount(shell);
  const at = Date.now();
  await room.send(`${label} ${String(at)}`);
  await waitUntil(
    `${label}: the message reached the server`,
    async () => (await readState(rig, reader, conversationId)).lastSeq > before.lastSeq,
    15_000,
  );
  const notice = await shell
    .waitFor('seam.notify', (e) => e.t >= at && e.tag === conversationId, 15_000)
    .catch(() => undefined);
  await waitUntil(
    `${label}: the counter rose`,
    () => trayCount(shell) === counter + 1,
    15_000,
  ).catch(() => undefined);
  // Time for a wrong "read" to reach the server.
  await sleep(3000);
  const after = await readState(rig, reader, conversationId);
  const page = await room.observer.state();
  const seen = {
    page,
    read: after.lastReadSeq >= after.lastSeq,
    counter: { before: counter, after: trayCount(shell) },
    notified: notice !== undefined,
  };
  expect(!seen.read, `${label}: the message was marked read: ${JSON.stringify(seen)}`);
  expect(seen.notified, `${label}: no notification: ${JSON.stringify(seen)}`);
  expect(seen.counter.after === counter + 1, `${label}: the counter: ${JSON.stringify(seen)}`);
  return seen;
}

/** The page is looked at again: the open conversation is marked read and the counter returns. */
async function readAgain(
  room: Room,
  label: string,
  counter: number,
): Promise<Record<string, unknown>> {
  const { rig, shell, reader, conversationId } = room;
  const at = Date.now();
  await waitUntil(
    `${label}: marked read`,
    async () => {
      const s = await readState(rig, reader, conversationId);
      return s.lastReadSeq === s.lastSeq;
    },
    20_000,
  );
  await waitUntil(
    `${label}: the counter returned`,
    () => trayCount(shell) === counter,
    15_000,
  ).catch((e: unknown) => {
    throw new Failure(
      `${e instanceof Error ? e.message : String(e)} to ${String(counter)} (it is ${String(trayCount(shell))})`,
    );
  });
  return { readAfterMs: Date.now() - at, page: await room.observer.state() };
}

/** Each state in which the page must not count as looked at, and the way back (see the top). */
async function presence(ctx: Context): Promise<Record<string, unknown>> {
  const { rig } = ctx;
  const [reader, sender] = PEOPLE.presence;
  const data = await template(ctx, 'presence-template', reader, true);
  const edge = await edgePerson(rig, sender, join(ctx.out, 'edge'));
  try {
    const te = await textsOf(edge.page);
    await chatList(edge.page, te).waitFor({ timeout: 30_000 });
    const conversationId = await startDirectChat(
      edge.page,
      te,
      (await who(rig, reader)).displayName,
    );
    await send(edge.page, te, 'ilk');
    const port = await freePort();
    return await withShell(
      {
        name: 'presence',
        data: copyOf(ctx, data, 'presence'),
        args: args(rig, port, `/chat/${conversationId}`),
      },
      async (shell) => {
        await shell.waitFor('bridge.hello', () => true, 60_000);
        const observer = await Observer.open(port, rig.front.origin);
        const room: Room = {
          rig,
          shell,
          observer,
          reader,
          conversationId,
          send: (body) => send(edge.page, te, body),
        };
        const result: Record<string, unknown> = {};
        try {
          // Shown off the screens, the active window as far as the shell is told: read; the counter's base.
          await showOffScreen(shell);
          // The session as the flow says it (the owner's may be locked or disconnected while the flow runs).
          await say(shell, 'unlock');
          await say(shell, 'connect');
          await say(shell, 'foreground');
          // The counter with this conversation read: its starting value is the rest of the seeded conversations.
          await waitUntil(
            'read',
            async () => {
              const s = await readState(rig, reader, conversationId);
              return s.lastReadSeq === s.lastSeq;
            },
            20_000,
          );
          await sleep(2000);
          const base = trayCount(shell);
          result.start = { counter: base, page: await observer.state() };
          const rounds: [string, string, string][] = [
            ['another window in front', 'background', 'foreground'],
            ['the session locked', 'lock', 'unlock'],
            ['the remote session dropped', 'disconnect', 'connect'],
            ['minimized', 'minimize', 'restore'],
          ];
          // The page itself is hidden only when the window is minimized (as in the tray, below); behind another
          // window, locked or disconnected it stays visible and only the shell's word changes.
          const pageIs = (label: string, visibility: 'hidden' | 'visible') =>
            waitUntil(
              `${label}: the page is ${visibility}`,
              async () => (await observer.state()).visibilityState === visibility,
              10_000,
            );
          for (const [label, away, back] of rounds) {
            const at = await say(shell, away);
            await presenceAfter(shell, at, (e) => e.active === false);
            if (away === 'minimize') await pageIs(label, 'hidden');
            const unread = await arrivesUnread(room, label);
            const backAt = await say(shell, back);
            await presenceAfter(shell, backAt, (e) => e.active === true);
            if (away === 'minimize') await pageIs(`${label}, restored`, 'visible');
            result[label] = { unread, again: await readAgain(room, label, base) };
          }
          // Closed to the tray as the person closes it; opened again from the tray.
          const closedAt = Date.now();
          const answer = await closeWindow(shell.child.pid ?? 0);
          await shell.waitFor('window.hidden', (e) => e.t >= closedAt, 15_000);
          await presenceAfter(
            shell,
            closedAt,
            (e) => e.active === false && e.webviewVisible === false,
          );
          await waitUntil(
            'the page is hidden in the tray',
            async () => (await observer.state()).visibilityState === 'hidden',
            10_000,
          );
          const unread = await arrivesUnread(room, 'in the tray');
          await showOffScreen(shell);
          result['in the tray'] = {
            closeMainWindow: answer,
            unread,
            again: await readAgain(room, 'in the tray', base),
          };
          result.pageEvents = observer.events.map((e) => `${e.name}:${e.vis}`);
          return result;
        } finally {
          observer.close();
        }
      },
    );
  } finally {
    await edge.close();
  }
}

/** Ten minutes in the tray (`TRAY_MINUTES`): the same realtime connection, a message at once. */
async function trayLong(ctx: Context): Promise<Record<string, unknown>> {
  const { rig } = ctx;
  const [reader, sender] = PEOPLE.traylong;
  const minutes = Number(process.env.TRAY_MINUTES ?? '10');
  const data = await template(ctx, 'traylong-template', reader, true);
  const edge = await edgePerson(rig, sender, join(ctx.out, 'edge-long'));
  try {
    const te = await textsOf(edge.page);
    await chatList(edge.page, te).waitFor({ timeout: 30_000 });
    const conversationId = await startDirectChat(
      edge.page,
      te,
      (await who(rig, reader)).displayName,
    );
    await send(edge.page, te, 'ilk');
    const port = await freePort();
    return await withShell(
      {
        name: 'traylong',
        data: copyOf(ctx, data, 'traylong'),
        args: args(rig, port, `/chat/${conversationId}`),
      },
      async (shell) => {
        await shell.waitFor('bridge.hello', () => true, 60_000);
        const observer = await Observer.open(port, rig.front.origin);
        try {
          await showOffScreen(shell);
          // The session as the flow says it (the owner's may be locked or disconnected), the window in front.
          await say(shell, 'unlock');
          await say(shell, 'connect');
          await say(shell, 'foreground');
          await waitUntil(
            'read before the tray',
            async () => {
              const s = await readState(rig, reader, conversationId);
              return s.lastReadSeq === s.lastSeq;
            },
            20_000,
          );
          await sleep(2000);
          // The reader's own realtime connections (the sender's Edge goes through the same front).
          const mine = sessionTag(rig.token(reader));
          const sockets = () =>
            rig.front.upgrades.filter(
              (u) => u.path === '/ws' && u.session === mine && u.at >= shell.spawnedAt,
            );
          const open = () => sockets().filter((u) => u.closedAt === undefined);
          expect(open().length === 1, `realtime connections open: ${JSON.stringify(sockets())}`);
          const connection = open()[0];
          const closedAt = Date.now();
          await closeWindow(shell.child.pid ?? 0);
          await shell.waitFor('window.hidden', (e) => e.t >= closedAt, 15_000);
          const samples: Record<string, unknown>[] = [];
          const until = Date.now() + minutes * 60_000;
          while (Date.now() < until) {
            await sleep(30_000);
            samples.push({
              minute: Math.round(((Date.now() - closedAt) / 60_000) * 10) / 10,
              visibility: (await observer.state()).visibilityState,
              realtime: sockets().length,
              open: open().length,
            });
          }
          const counter = trayCount(shell);
          const at = Date.now();
          await send(edge.page, te, `on dakika sonra ${String(at)}`);
          const notice = await shell
            .waitFor('seam.notify', (e) => e.t >= at && e.tag === conversationId, 60_000)
            .catch(() => undefined);
          const raised = await shell
            .waitFor('tray.unread', (e) => e.t >= at && Number(e.count) === counter + 1, 30_000)
            .catch(() => undefined);
          const after = await readState(rig, reader, conversationId);
          const result = {
            minutes,
            noticeMs: notice === undefined ? null : notice.t - at,
            counterMs: raised === undefined ? null : raised.t - at,
            read: after.lastReadSeq >= after.lastSeq,
            sameConnection: connection?.closedAt === undefined && sockets().length === 1,
            realtime: sockets().map((u) => ({
              openedMinute: Math.round(((u.at - closedAt) / 60_000) * 10) / 10,
              closedMinute:
                u.closedAt === undefined
                  ? null
                  : Math.round(((u.closedAt - closedAt) / 60_000) * 10) / 10,
            })),
            samples,
          };
          ctx.log(JSON.stringify(result));
          expect(
            result.sameConnection,
            `the realtime connection changed: ${JSON.stringify(result)}`,
          );
          expect(
            result.noticeMs !== null && result.noticeMs < 5000 && result.counterMs !== null,
            `the message: ${JSON.stringify(result)}`,
          );
          expect(!result.read, 'the message was marked read in the tray');
          return result;
        } finally {
          observer.close();
        }
      },
    );
  } finally {
    await edge.close();
  }
}

/**
 * The writing field of the open conversation, through our own DevTools connection: Playwright is not attached here,
 * because its focus emulation also keeps the page "visible" in a window that went (the page would never be hidden).
 */
async function field(observer: Observer): Promise<string> {
  const lang = String(await observer.eval('document.documentElement.lang'));
  const label = texts(lang.startsWith('en') ? 'en' : 'tr').composer('fieldLabel');
  return `document.querySelector(${JSON.stringify(`[aria-label="${label}"]`)})`;
}

/** The open conversation is drawn and the writing field takes text (the engine and the drafts are loaded). */
async function ready(observer: Observer, selector: string): Promise<void> {
  await waitUntil(
    'the conversation is drawn and the writing field takes text',
    async () =>
      (await observer.eval(
        `!!document.querySelector('[role="feed"] [data-row]') && !!${selector} && !${selector}.disabled`,
      )) === true,
    30_000,
  );
  await sleep(1000);
}

/**
 * A draft typed just before a quit from the tray is there at the next start, also from a page that is busy for a moment
 * on its way out (`DRAFT_BUSY_MS`, default 150 ms of script when it becomes hidden): the old quit ended the process
 * about 110 ms after the page became hidden, whatever the page was doing. `DRAFT_GRACE_MS` gives the shell another
 * bounded moment (`--test-leave-grace-ms`) and `DRAFT_BUSY_MS=0` an idle page, to measure what the page needs.
 */
async function draftQuit(ctx: Context): Promise<Record<string, unknown>> {
  const { rig } = ctx;
  const ordinal = PEOPLE.draft;
  const conversationId = (await conversationsOf(rig, ordinal))[0];
  expect(conversationId !== undefined, 'the user has no conversation');
  const data = copyOf(ctx, await template(ctx, 'draft-template', ordinal, false), 'draft');
  const grace = process.env.DRAFT_GRACE_MS;
  const extra = grace === undefined ? [] : ['--test-leave-grace-ms', grace];
  const busy = Number(process.env.DRAFT_BUSY_MS ?? '150');
  const draft = `çıkmadan hemen önce ${String(Date.now())}`;
  const port = await freePort();
  const first = await withShell(
    { name: 'draft-1', data, args: args(rig, port, `/chat/${conversationId}`, extra) },
    async (shell) => {
      await shell.waitFor('bridge.hello', () => true, 60_000);
      const observer = await Observer.open(port, rig.front.origin);
      try {
        const selector = await field(observer);
        await ready(observer, selector);
        // Runs before the application's own listener (capture on the window).
        await observer.eval(
          `addEventListener('visibilitychange', () => { if (document.visibilityState !== 'hidden') return; const end = performance.now() + ${String(busy)}; while (performance.now() < end); }, true)`,
        );
        await observer.eval(`${selector}.focus()`);
        await observer.send('Input.insertText', { text: draft });
        const typed = await observer.eval(`${selector}.value`);
        expect(typed === draft, `typed: ${String(typed)}`);
        const typedAt = Date.now();
        const quit = shell.second(['--test-tray-item', 'quit']);
        await waitUntil('the shell exited', () => shell.exitCode() !== null, 30_000);
        await quit;
        const exitedMs = Date.now() - typedAt;
        await sleep(300);
        const hidden = observer.events.find(
          (e) => e.name === 'visibilitychange' && e.vis === 'hidden',
        );
        const exit = kinds(shell, 'process.exit').at(-1);
        return {
          busyMs: busy,
          quitToExitMs: exitedMs,
          graceMs: kinds(shell, 'process.quit').at(-1)?.graceMs,
          hiddenAfterTypingMs: hidden === undefined ? null : Math.round(hidden.t - typedAt),
          hiddenToExitMs:
            hidden === undefined || exit === undefined ? null : Math.round(exit.t - hidden.t),
        };
      } finally {
        observer.close();
      }
    },
  );
  const port2 = await freePort();
  const kept = await withShell(
    { name: 'draft-2', data, args: args(rig, port2, `/chat/${conversationId}`) },
    async (shell) => {
      await shell.waitFor('bridge.hello', () => true, 60_000);
      const observer = await Observer.open(port2, rig.front.origin);
      try {
        const selector = await field(observer);
        await ready(observer, selector);
        return String(await observer.eval(`${selector}.value`));
      } finally {
        observer.close();
      }
    },
  );
  const result = { ...first, kept: kept === draft };
  ctx.log(JSON.stringify(result));
  expect(result.kept, `the draft was lost: ${JSON.stringify({ ...result, found: kept })}`);
  return result;
}

/**
 * Windows sign-out and shutdown (README "Çıkış"). The test switch calls the shell's own handler of `WM_QUERYENDSESSION`
 * and `WM_ENDSESSION` (`--test-presence session-query|session-end|session-called-off`); nothing is sent to Windows.
 * 1. An end called off gives the page back: hidden and not active at the query, visible and active after the call-off
 *    (the case that could leave the window stuck in "leaving").
 * 2. An end that goes ahead: a draft typed just before, the query, the end `SESSION_GAP_MS` later (300 ms: Windows
 *    sends it once every program answered; the shell itself waits only what is left of its 300 ms moment since the
 *    query, which is nothing here: an installer's close request, where both words come together, is the update
 *    round's case), then the process ended the hard way as
 *    Windows ends it (no quit, no grace): the draft is there at the next start. The page is busy for a moment on its way
 *    out (`SESSION_BUSY_MS`, 150 ms, as `DRAFT_BUSY_MS` in `draftquit`). A build without the handler
 *    (`DESKTOP_SHELL_EXE`) ignores the switch: the page learns it is hidden only when the process is gone, and the busy
 *    page's draft is lost. (An idle page keeps it on both builds: WebView2 hides the page when its host goes and the
 *    page's write starts at once.)
 */
async function sessionEnd(ctx: Context): Promise<Record<string, unknown>> {
  const { rig } = ctx;
  const ordinal = PEOPLE.draft;
  const conversationId = (await conversationsOf(rig, ordinal))[0];
  expect(conversationId !== undefined, 'the user has no conversation');
  // Short folder names: the WebView2 profile's deepest files come near the 260-character path limit.
  const data = copyOf(ctx, await template(ctx, 'end-template', ordinal, false), 'end');
  const busy = Number(process.env.SESSION_BUSY_MS ?? '150');
  const gap = Number(process.env.SESSION_GAP_MS ?? '300');
  const draft = `oturum kapanmadan hemen önce ${String(Date.now())}`;
  const port = await freePort();
  const first = await withShell(
    { name: 'sessionend-1', data, args: args(rig, port, `/chat/${conversationId}`) },
    async (shell) => {
      await shell.waitFor('bridge.hello', () => true, 60_000);
      const observer = await Observer.open(port, rig.front.origin);
      try {
        const selector = await field(observer);
        await ready(observer, selector);
        await showOffScreen(shell);
        await say(shell, 'unlock');
        await say(shell, 'connect');
        const frontAt = await say(shell, 'foreground');
        await presenceAfter(shell, frontAt, (e) => e.active === true);
        const pageIs = async (visibility: string) => {
          await waitUntil(
            `the page is ${visibility}`,
            async () => (await observer.state()).visibilityState === visibility,
            10_000,
          ).catch(() => undefined);
          return (await observer.state()).visibilityState;
        };
        const word = (since: number) =>
          kinds(shell, 'presence', since)
            .map((e) => ({ active: e.active, webviewVisible: e.webviewVisible }))
            .at(-1);
        // 1. Asked, then called off.
        const queryAt = await say(shell, 'session-query');
        const handled = await shell
          .waitFor('presence.session-end', (e) => e.t >= queryAt, 5_000)
          .then(() => true)
          .catch(() => false);
        if (handled)
          await presenceAfter(
            shell,
            queryAt,
            (e) => e.active === false && e.webviewVisible === false,
          );
        const asked = { shell: word(queryAt), page: await pageIs('hidden') };
        const offAt = await say(shell, 'session-called-off');
        if (handled)
          await presenceAfter(shell, offAt, (e) => e.active === true && e.webviewVisible === true);
        const calledOff = { shell: word(offAt), page: await pageIs('visible') };
        // 2. A draft, the end, the process ended.
        await observer.eval(
          `addEventListener('visibilitychange', () => { if (document.visibilityState !== 'hidden') return; const end = performance.now() + ${String(busy)}; while (performance.now() < end); }, true)`,
        );
        await observer.eval(`${selector}.focus()`);
        await observer.send('Input.insertText', { text: draft });
        const typed = await observer.eval(`${selector}.value`);
        expect(typed === draft, `typed: ${String(typed)}`);
        const typedAt = Date.now();
        await say(shell, 'session-query');
        // Windows says the session ends once every program has answered its question: the gap is Windows's, not the
        // shell's (it adds none).
        await sleep(gap);
        await say(shell, 'session-end');
        // As Windows ends a process at the end of the session: at once, without asking it.
        const killedAt = Date.now();
        shell.child.kill();
        await waitUntil('the shell ended', () => shell.exitCode() !== null, 10_000);
        const hidden = observer.events.find(
          (e) => e.name === 'visibilitychange' && e.vis === 'hidden' && e.t >= typedAt,
        );
        return {
          handled,
          asked,
          calledOff,
          busyMs: busy,
          gapMs: gap,
          typedToKillMs: killedAt - typedAt,
          hiddenToKillMs: hidden === undefined ? null : Math.round(killedAt - hidden.t),
        };
      } finally {
        observer.close();
      }
    },
  );
  const port2 = await freePort();
  const kept = await withShell(
    { name: 'sessionend-2', data, args: args(rig, port2, `/chat/${conversationId}`) },
    async (shell) => {
      await shell.waitFor('bridge.hello', () => true, 60_000);
      const observer = await Observer.open(port2, rig.front.origin);
      try {
        const selector = await field(observer);
        await ready(observer, selector);
        return String(await observer.eval(`${selector}.value`));
      } finally {
        observer.close();
      }
    },
  );
  const result = { ...first, kept: kept === draft };
  ctx.log(JSON.stringify(result));
  expect(result.kept, `the draft was lost: ${JSON.stringify({ ...result, found: kept })}`);
  expect(
    result.asked.shell?.active === false &&
      result.asked.shell.webviewVisible === false &&
      result.asked.page === 'hidden',
    `asked whether the session may end, the page is not left: ${JSON.stringify(result)}`,
  );
  expect(
    result.calledOff.shell?.active === true &&
      result.calledOff.shell.webviewVisible === true &&
      result.calledOff.page === 'visible',
    `the end called off did not give the page back: ${JSON.stringify(result)}`,
  );
  return result;
}

/**
 * The updater waits for the page's work in hand: an upload held at the test proxy postpones the restart; when it ends,
 * the restart goes ahead. Then a page whose upload never ends: the restart goes ahead after the bound (15 s here, four
 * hours in the product), and the next start names the file to add again.
 */
async function updateWait(ctx: Context): Promise<Record<string, unknown>> {
  const { rig } = ctx;
  const ordinal = PEOPLE.update;
  const conversationId = (await conversationsOf(rig, ordinal))[0];
  expect(conversationId !== undefined, 'the user has no conversation');
  const key = makeKey();
  const release = {
    version: '0.2.0',
    bytes: Buffer.from(randomish(256 * 1024)),
    publishedAt: new Date().toISOString(),
  };
  const env = envelope(key, manifest(1, release));
  const write = (name: string, bytes: Buffer | Uint8Array) => {
    const path = join(ctx.out, name);
    writeFileSync(path, bytes);
    return path;
  };
  const published = await rig.cli(
    [
      'updates',
      'publish',
      '--envelope',
      write('envelope-1.json', env.file),
      '--package',
      write('package-0.2.0.bin', release.bytes),
    ],
    [`Yanki:Updates:TrustedKeyIds:0=${key.keyId}`],
  );
  expect(published.code === 0, `publish failed:\n${published.output}`);
  const proxy = await startCutProxy();
  const api = await serverAs(rig, ordinal);
  const template0 = await template(ctx, 'update-template', ordinal, false);
  const updateArgs = (extra: readonly string[]) => [
    ...proxyArgs(proxy.port),
    '--test-update-key',
    key.spki.toString('base64'),
    // The look starts when the flow asks (the page's "look now"), not on the shell's own schedule.
    '--test-update-first-look-ms',
    '3600000',
    '--test-update-install-kind',
    'user',
    '--test-update-trust-package',
    '--test-update-pending-poll-ms',
    '1000',
    ...extra,
  ];
  /** Starts an upload that waits at the proxy; returns when the page has told the shell it has work in hand. */
  const holdUpload = async (shell: Shell, port: number, name: string) => {
    await shell.waitFor('bridge.hello', () => true, 60_000);
    const person = await attach(port, rig.front.origin);
    const t = await textsOf(person.page);
    await waitUntil(
      'the writing field is enabled',
      () => composer(person.page, t).isEnabled(),
      30_000,
    );
    proxy.holdParts = true;
    const at = Date.now();
    const path = write(name, randomBytes(2 * 1024 * 1024));
    await chooseFromDisk(person.page, t, path);
    await waitUntil('a part held at the proxy', () => proxy.parts.some((p) => p.at >= at), 30_000);
    if (decides(shell))
      await shell.waitFor('page.pending', (e) => e.t >= at && e.pending === true, 20_000);
    else await sleep(6000);
    return { ...person, t };
  };
  try {
    // 1. The upload ends: the restart waits for it, then goes ahead.
    const port = await freePort();
    const waits = await withShell(
      {
        name: 'updatewait-1',
        data: copyOf(ctx, template0, 'updatewait-1'),
        args: args(rig, port, `/chat/${conversationId}`, updateArgs([])),
      },
      async (shell) => {
        const { browser, page, t } = await holdUpload(shell, port, 'bekleyen.bin');
        const look = await invoke(page, 'desktop_update_check');
        expect(look.ok, `look: ${JSON.stringify(look)}`);
        // Postponed, or (a build without the wait) handed over while the upload runs.
        let first: Entry | undefined;
        await waitUntil(
          'the look postponed the restart or handed over',
          () => {
            first = shell
              .entries()
              .find((e) => e.kind === 'update.postponed' || e.kind === 'update.installer-recorded');
            return first !== undefined;
          },
          90_000,
        );
        expect(first?.kind === 'update.postponed', 'handed over while the upload ran');
        const postponed = first;
        await sleep(5000);
        expect(
          kinds(shell, 'update.installer-recorded').length === 0,
          'handed over while the upload ran',
        );
        const caption = `güncelleme bekledi ${String(Date.now())}`;
        await composer(page, t).fill(caption);
        await composer(page, t).press('Enter');
        const releasedAt = Date.now();
        proxy.holdParts = false;
        await waitUntil(
          'the file sent',
          async () => (await newestMessage(api.view, conversationId))?.body === caption,
          60_000,
        );
        const done = await shell.waitFor(
          'page.pending',
          (e) => e.t >= releasedAt && e.pending === false,
          30_000,
        );
        const ended = await shell.waitFor('update.postpone-ended', () => true, 30_000);
        const handed = await shell.waitFor('update.installer-recorded', () => true, 30_000);
        await waitUntil(
          'the shell exited after the hand-over',
          () => shell.exitCode() !== null,
          30_000,
        );
        await browser.close().catch(() => undefined);
        const quit = kinds(shell, 'process.quit').at(-1);
        expect(ended.reason === 'work done', `ended: ${JSON.stringify(ended)}`);
        expect(handed.t >= done.t, 'handed over before the page said its work ended');
        expect(typeof quit?.graceMs === 'number', 'the restart did not quit in order');
        return {
          postponedAfterLookMs: postponed.t - (kinds(shell, 'update.look')[0]?.t ?? postponed.t),
          heldMs: ended.heldMs,
          handedOverAfterWorkEndedMs: handed.t - done.t,
          quitGraceMs: quit.graceMs,
        };
      },
    );

    // 2. The upload never ends: the restart goes ahead after the bound; the next start names the file.
    const boundMs = 15_000;
    const data2 = copyOf(ctx, template0, 'updatewait-2');
    const port2 = await freePort();
    const bound = await withShell(
      {
        name: 'updatewait-2',
        data: data2,
        args: args(
          rig,
          port2,
          `/chat/${conversationId}`,
          updateArgs(['--test-update-pending-bound-ms', String(boundMs)]),
        ),
      },
      async (shell) => {
        const { browser, page } = await holdUpload(shell, port2, 'takilan.bin');
        expect((await invoke(page, 'desktop_update_check')).ok, 'look');
        await shell.waitFor('update.postponed', () => true, 90_000);
        const ended = await shell.waitFor('update.postpone-ended', () => true, boundMs + 30_000);
        await shell.waitFor('update.installer-recorded', () => true, 30_000);
        await waitUntil(
          'the shell exited after the hand-over',
          () => shell.exitCode() !== null,
          30_000,
        );
        await browser.close().catch(() => undefined);
        expect(ended.reason === 'bound', `ended: ${JSON.stringify(ended)}`);
        expect(Number(ended.heldMs) >= boundMs, `held ${String(ended.heldMs)} ms`);
        return {
          heldMs: ended.heldMs,
          pendingWhenEnded: kinds(shell, 'page.pending').at(-1)?.pending,
        };
      },
    );
    proxy.holdParts = false;
    const port3 = await freePort();
    const named = await withShell(
      {
        name: 'updatewait-3',
        data: data2,
        args: args(rig, port3, `/chat/${conversationId}`, proxyArgs(proxy.port)),
      },
      async (shell) => {
        await shell.waitFor('bridge.hello', () => true, 60_000);
        const { browser, page } = await attach(port3, rig.front.origin);
        const t = await textsOf(page);
        await page
          .getByText(t.files('interrupted', { names: 'takilan.bin' }))
          .waitFor({ timeout: 30_000 });
        await browser.close();
        return true;
      },
    );
    return { waits, bound, nextStartNamesTheFile: named };
  } finally {
    proxy.holdParts = false;
    await api.dispose();
    await proxy.close();
  }
}

/** The image name of a process (`tasklist`), or `undefined`. */
export function processName(pid: number): string | undefined {
  if (pid === 0) return undefined;
  try {
    const out = execFileSync('tasklist', ['/FI', `PID eq ${String(pid)}`, '/FO', 'CSV', '/NH'], {
      encoding: 'utf8',
      windowsHide: true,
    });
    return /^"([^"]+)"/.exec(out.trim())?.[1];
  } catch {
    return undefined;
  }
}

const isNotepad = (pid: number) => /^notepad\.exe$/i.test(processName(pid) ?? '');

/** The shell's own probe, now (`--test-probe`). */
async function probeNow(shell: Shell): Promise<Entry> {
  const at = Date.now();
  await shell.second(['--test-probe']);
  return shell.waitFor('probe', (e) => e.t >= at, 15_000);
}

/** Who holds the foreground by a probe of the shell. */
function holder(probe: Entry): Record<string, unknown> {
  const pid = typeof probe.foregroundPid === 'number' ? probe.foregroundPid : 0;
  return {
    shellInFront: probe.foreground,
    foregroundPid: pid,
    foregroundProcess: processName(pid),
    shellPid: probe.pid,
  };
}

/** The shell's last presence decision, as logged. */
const lastWord = (shell: Shell) => kinds(shell, 'presence').at(-1);

/** Another program the flow started (notepad.exe, as `basics` in scenarios.ts), to stand in front of the window. */
interface Other {
  readonly started: number;
  /** The Notepad process the shell's probe saw holding the foreground (0: not yet seen). */
  front: number;
  error: Error | undefined;
  /** Ends the program and the Notepad process seen in front; safe to call more than once. */
  end(): void;
}

function startOther(): Other {
  const child = spawn('notepad.exe', [], { stdio: 'ignore' });
  const other: Other = {
    started: child.pid ?? 0,
    front: 0,
    error: undefined,
    end: () => {
      child.kill();
      // notepad.exe may hand its window to another Notepad process: the one seen in front is ended too.
      if (other.front !== 0 && other.front !== other.started && isNotepad(other.front)) {
        try {
          process.kill(other.front);
        } catch {
          // Already gone.
        }
      }
    },
  };
  child.on('error', (e) => {
    other.error = e;
  });
  return other;
}

/**
 * Waits until the shell's own probe says that `other` holds the foreground (not the shell), and the shell's last
 * decision says the window is not active. A failure here is the harness's (it could not set the stage), and says so.
 */
async function seenInFront(
  shell: Shell,
  other: Other,
  label: string,
  log: (line: string) => void,
): Promise<Record<string, unknown> & { wordAt: number }> {
  const deadline = Date.now() + 15_000;
  let probe: Entry | undefined;
  for (;;) {
    if (other.error !== undefined)
      throw new Failure(
        `${label}: the harness could not start another program (notepad.exe: ${other.error.message}); the window was not judged`,
      );
    probe = await probeNow(shell);
    const pid = typeof probe.foregroundPid === 'number' ? probe.foregroundPid : 0;
    if (probe.foreground !== true && pid !== 0 && (pid === other.started || isNotepad(pid))) {
      other.front = pid;
      break;
    }
    if (Date.now() > deadline)
      throw new Failure(
        `${label}: the harness could not put another program in front: 15 s after notepad.exe started (pid ${String(other.started)}) the shell's probe says ${JSON.stringify(holder(probe))}; the window was not judged`,
      );
    await sleep(500);
  }
  await waitUntil(
    `${label}: the shell's decision says the window is not active (another program holds the foreground: ${JSON.stringify(holder(probe))})`,
    () => lastWord(shell)?.active === false,
    15_000,
  );
  const word = lastWord(shell);
  const seen = { label, ...holder(probe), word, wordAt: word?.t ?? Date.now() };
  log(`in front ${JSON.stringify(seen)}`);
  return seen;
}

/**
 * The window has not been looked at since `since` (another program in front): no decision of the shell said active, so
 * the page cannot have marked the conversation read, and the server says it is still unread.
 */
async function notLookedAt(
  room: Room,
  since: number,
  label: string,
): Promise<{ lastSeq: number; lastReadSeq: number }> {
  const active = kinds(room.shell, 'presence', since).filter((e) => e.active === true);
  expect(
    active.length === 0,
    `${label}: the window was active while another program was meant to be in front: ${JSON.stringify(active)}`,
  );
  const s = await readState(room.rig, room.reader, room.conversationId);
  expect(
    s.lastReadSeq < s.lastSeq,
    `${label}: the conversation is already read: ${JSON.stringify(s)}`,
  );
  return s;
}

/**
 * A second launch, as a person's (the Start menu, a shortcut) while another program is in front: the shell shows the
 * window and makes its one request for the foreground (`ui::ask_foreground`). Waits for the shell's decision "active,
 * in front" made after the launch, then reads the show's answer (`window.shown`) and asks the shell's probe which
 * process holds the foreground, and logs all of it. The probe's answer is in the error when the decision does not
 * come, so that a request Windows refused (the other program still in front) is told apart from a fault of the shell
 * (the shell in front, its decision not following).
 */
async function launchAgain(
  shell: Shell,
  label: string,
  log: (line: string) => void,
): Promise<Record<string, unknown>> {
  const since = Date.now();
  // The second instance hands its start over to the running shell and exits 0 (as `basics` checks); anything else is a
  // fault of the hand-over, not of the window's activation, and is said so before any decision is awaited.
  const secondLaunch = await shell.second([]);
  if (secondLaunch !== 0)
    throw new Failure(
      `${label}: the second launch did not hand over (exit ${String(secondLaunch)}); in front: ${JSON.stringify(holder(await probeNow(shell)))}`,
    );
  let failure: unknown;
  try {
    await presenceAfter(shell, since, (e) => e.active === true && e.foreground === true);
  } catch (e) {
    failure = e;
  }
  // The show is logged when its steps are done; the decision follows the activation's messages, usually after it.
  const shown = await shell
    .waitFor('window.shown', (e) => e.t >= since, 5_000)
    .catch(() => undefined);
  const probe = await probeNow(shell);
  const word = lastWord(shell);
  const seen = {
    label,
    secondLaunch,
    cause: shown?.cause,
    foregroundGranted: shown?.foregroundGranted,
    ...holder(probe),
    word:
      word === undefined
        ? undefined
        : {
            t: word.t,
            active: word.active,
            foreground: word.foreground,
            locked: word.locked,
            disconnected: word.disconnected,
          },
  };
  log(`hand-off ${JSON.stringify(seen)}`);
  if (failure !== undefined) {
    // The runner's own reason not to activate: the shell never decides active in a locked or disconnected session.
    const runner =
      word?.locked === true || word?.disconnected === true
        ? ' (the shell reads the session as locked or disconnected: the runner, not the product)'
        : '';
    throw new Failure(
      `${label}: ${failure instanceof Error ? failure.message : 'no decision'}${runner}; in front: ${JSON.stringify(seen)}`,
    );
  }
  return seen;
}

/**
 * A second launch is a person's act: its show makes one explicit request for the foreground (`ui::ask_foreground`),
 * and on the runner (no input ever, so the foreground lock time-out has expired) Windows grants it. A refusal fails the
 * flow even when the window came to the front another way: that request is the one a person's act relies on. The
 * runner's own reason to refuse would be a locked or disconnected session; the shell then never decides active, so
 * that case ends in `launchAgain`, whose message names it.
 */
function granted(seen: Record<string, unknown>): Record<string, unknown> {
  if (seen.foregroundGranted !== true)
    throw new Failure(
      `${String(seen.label)}: the shell's one request for the foreground was not granted: ${JSON.stringify(seen)}`,
    );
  expect(
    seen.shellInFront === true,
    `${String(seen.label)}: granted and decided active, but the shell's probe says another window holds the foreground: ${JSON.stringify(seen)}`,
  );
  return seen;
}

/**
 * How many of `reader`'s conversations other than `conversationId` the page counts as unread, from the server's rows
 * by the page's rule (`countsAsUnread` in @yanki/hooks; a conversation never opened holds no message, so its unread
 * count is `lastSeq - lastReadSeq`). The seed leaves some of the reader's conversations unread; nobody writes to them
 * in this flow, so this is the counter once the open conversation is read.
 */
async function countedElsewhere(rig: Rig, reader: number, conversationId: string): Promise<number> {
  const sync = await rig.api(reader, '/api/v1/sync');
  const rows = (
    sync.body as {
      conversations: {
        id: string;
        lastSeq: string;
        lastReadSeq: string;
        muted?: boolean;
        notifyLevel?: string;
        mentionCount?: number;
        lastEveryoneSeq?: string;
      }[];
    }
  ).conversations;
  return rows.filter((c) => {
    if (c.id === conversationId || c.muted === true) return false;
    switch (c.notifyLevel ?? 'all') {
      case 'none':
        return false;
      case 'mentions':
        return (c.mentionCount ?? 0) > 0 || Number(c.lastEveryoneSeq ?? 0) > Number(c.lastReadSeq);
      default:
        return Number(c.lastSeq) > Number(c.lastReadSeq);
    }
  }).length;
}

/**
 * The window really activated by a person's second launch, with another program in front each time (a CI runner only:
 * `DESKTOP_REAL_FOCUS=1`; on the owner's machine the shell's window never takes the focus and nothing is started).
 * 1. The person works in another program (Notepad, started before the shell) when the updater relaunches the shell: the
 *    window is shown without the foreground, the open conversation stays unread and counted.
 * 2. A second launch: the window comes to the front by the shell's one request, granted; the conversation is marked
 *    read because of it and the counter drops to the other conversations' count (`countedElsewhere`).
 * 3. Another program comes in front (a second Notepad): a message to the open conversation is not marked read, the
 *    counter rises, the notification is raised.
 * 4. A second launch again, the other program still in front (it is never ended before: ending it gives the
 *    foreground to some other window, possibly the shell's, which would read the message before the launch asks):
 *    granted, read, the counter back.
 */
async function focus(ctx: Context): Promise<Record<string, unknown>> {
  if (process.env.DESKTOP_REAL_FOCUS !== '1')
    return {
      skipped:
        'needs a desktop session where the window may take the foreground (the CI runner, DESKTOP_REAL_FOCUS=1); this machine is not one',
    };
  const { rig } = ctx;
  const log = (line: string) => {
    ctx.log(line);
  };
  const [reader, sender] = PEOPLE.focus;
  const data = await template(ctx, 'focus-template', reader, true);
  const edge = await edgePerson(rig, sender, join(ctx.out, 'edge-focus'));
  const others: Other[] = [];
  try {
    const te = await textsOf(edge.page);
    await chatList(edge.page, te).waitFor({ timeout: 30_000 });
    const conversationId = await startDirectChat(
      edge.page,
      te,
      (await who(rig, reader)).displayName,
    );
    await send(edge.page, te, 'ilk');
    const base = await countedElsewhere(rig, reader, conversationId);
    const port = await freePort();
    // Started as the updater's relaunch: the first paint shows the window without asking for the foreground, so the
    // second launch below is a person's first activating show after a quiet one (README, "Pencerenin gösterilmesi ve
    // ön plan": the repaint to look for on that path).
    const focusData = copyOf(ctx, data, 'focus');
    const first = startOther();
    others.push(first);
    const shell = await launchShell({
      name: 'focus',
      data: focusData,
      args: args(rig, port, `/chat/${conversationId}`, updaterRelaunch(focusData)),
      visible: true,
    });
    try {
      await shell.waitFor('bridge.hello', () => true, 60_000);
      const observer = await Observer.open(port, rig.front.origin);
      try {
        const room: Room = {
          rig,
          shell,
          observer,
          reader,
          conversationId,
          send: (b) => send(edge.page, te, b),
        };
        // 1. Shown quietly behind the other program; the page has the conversation and counts it.
        await shell.waitFor('window.shown', (e) => e.cause === 'UpdaterRelaunch', 30_000);
        const inFront: Record<string, unknown>[] = [];
        inFront.push(await seenInFront(shell, first, 'before the second launch', log));
        await waitUntil(
          `before the second launch: the counter counts the open conversation and the ${String(base)} others`,
          () => trayCount(shell) === base + 1,
          30_000,
        ).catch((e: unknown) => {
          throw new Failure(
            `${e instanceof Error ? e.message : String(e)} (the counter is ${String(trayCount(shell))})`,
          );
        });
        const unreadBefore = await notLookedAt(room, shell.spawnedAt, 'before the second launch');
        // 2. Activated by a second launch.
        const handOffs: Record<string, unknown>[] = [];
        handOffs.push(granted(await launchAgain(shell, 'activated', log)));
        const read = await readAgain(room, 'activated', base);
        // 3. Another program in front; a message stays unread.
        const second = startOther();
        others.push(second);
        const away = await seenInFront(shell, second, 'another program in front', log);
        inFront.push(away);
        const unread = await arrivesUnread(room, 'another program in front');
        // From the decision "not active" on (the window was active until the other program came in front).
        await notLookedAt(room, away.wordAt, 'another program in front');
        // 4. Activated again by a second launch, the other program still in front.
        handOffs.push(granted(await launchAgain(shell, 'activated again', log)));
        const again = await readAgain(room, 'activated again', base);
        return { base, unreadBefore, inFront, handOffs, read, unread, again };
      } finally {
        observer.close();
      }
    } finally {
      await shell.quit();
    }
  } finally {
    for (const other of others) other.end();
    await edge.close();
  }
}

export const presenceFlows: Record<string, (ctx: Context) => Promise<Record<string, unknown>>> = {
  presence,
  traylong: trayLong,
  draftquit: draftQuit,
  sessionend: sessionEnd,
  updatewait: updateWait,
  focus,
};
