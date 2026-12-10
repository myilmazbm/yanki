// The product's flows inside the shell (docs/m4-plan.md T18; README "Ürünün akışları kabukta"): the subset of the web
// flows where the shell can behave differently from a browser tab, run in the test build's WebView2 against the test
// node, with the web flows' own steps (e2e/flows: chat.ts, files.ts, text.ts) where the page is the same. Each flow
// says, at its head, which difference it guards; each fails when the shell does the wrong thing, not only when the
// page does. The other end of a conversation is a seeded user in the installed Edge (people.ts).
//
// Also here, the shell's scenarios that came with this package: the first-run page that asks for the server address,
// a link clicked before the origin is confirmed, two downloads of one name started together, and what happens to an
// upload in flight when the window goes (`leaving`, with the lead's rules since m4-desktop-leave; the window and the
// quit themselves: presence.ts).
import { createHash, randomBytes } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { spawn } from 'node:child_process';
import { setTimeout as sleep } from 'node:timers/promises';
import type { Page } from 'playwright-core';
import {
  chatList,
  composer,
  localChatDatabases,
  messageRows,
  send,
  startDirectChat,
} from '../../web/e2e/flows/chat.ts';
import { filesSettled, newestMessage, pastePicture, picture } from '../../web/e2e/flows/files.ts';
import type { ServerAttachment } from '../../web/e2e/flows/files.ts';
import type { ServerView } from '../../web/e2e/flows/fixtures.ts';
import type { Texts } from '../../web/e2e/flows/text.ts';
import { freePort } from '../../web/e2e/rig/server.ts';
import { attach, expect, Failure, invoke, waitUntil, withShell } from './lib.ts';
import type { Entry, Shell } from './lib.ts';
import { chooseFromDisk } from './cut.ts';
import { withTimelineDump } from './dump.ts';
import { startCutProxy } from './cutproxy.ts';
import { edgePerson, inShell, proxyArgs, serverAs, shellArgs, textsOf, who } from './people.ts';
import { conversationsOf } from './rig.ts';
import type { Rig } from './rig.ts';
import { startSide } from './servers.ts';
import type { Context } from './scenarios.ts';

const LOCAL = 'http://tauri.localhost';
const sha256 = (bytes: Buffer) => createHash('sha256').update(bytes).digest('hex');
const kinds = (shell: Shell, kind: string, since = 0) =>
  shell.entries().filter((e) => e.kind === kind && e.t >= since);

/** Seeded users of the flows (rig.ts seeds 26; 0-5 belong to the shell's scenarios). */
const PEOPLE = {
  session: 6,
  message: [7, 8],
  files: [9, 1],
  reconnect: [10, 11],
  leaving: 12,
  earlyLink: [16, 17],
} as const;

function freshFolder(ctx: Context, name: string): string {
  const path = join(ctx.out, name);
  rmSync(path, { recursive: true, force: true });
  mkdirSync(path, { recursive: true });
  return path;
}

/** Opens a conversation by its address and waits until its writing field takes text. */
async function openChat(page: Page, rig: Rig, t: Texts, conversationId: string): Promise<void> {
  await page.goto(`${rig.front.origin}/chat/${conversationId}`);
  await composer(page, t).waitFor({ timeout: 30_000 });
  await waitUntil('the writing field is enabled', () => composer(page, t).isEnabled(), 30_000);
}

/** The shell's state as it logs it (`--test-probe`): drops, its download window, visibility, focus. */
export async function probe(shell: Shell): Promise<Entry> {
  const at = Date.now();
  await shell.second(['--test-probe']);
  return shell.waitFor('probe', (e) => e.t >= at);
}

/** Files of a folder with their SHA-256. */
function saved(folder: string): { name: string; sha256: string }[] {
  if (!existsSync(folder)) return [];
  return readdirSync(folder).map((name) => ({
    name,
    sha256: sha256(readFileSync(join(folder, name))),
  }));
}

/**
 * Drops files from disk on `selector` with DevTools `Input.dispatchDragEvent`. The event enters Chromium's input
 * pipeline inside WebView2; it does not pass through the window's OS drop target, where a drop handler of the shell
 * (WRY's) would sit. So it checks the page's path for files from disk, not the shell: the shell's part is guarded by
 * the probe (`allowExternalDrop`). That guard holds because WRY (0.58, src/webview2/mod.rs) turns WebView2's external
 * drop off whenever its own drop handler is on; a WRY that stopped doing so would leave the flow green.
 */
async function dropFromDisk(page: Page, selector: string, paths: readonly string[]): Promise<void> {
  const box = await page.locator(selector).first().boundingBox();
  expect(box !== null, `nothing to drop on: ${selector}`);
  const x = box.x + box.width / 2;
  const y = box.y + box.height / 2;
  const session = await page.context().newCDPSession(page);
  try {
    const data = { items: [], files: [...paths], dragOperationsMask: 1 };
    for (const type of ['dragEnter', 'dragOver', 'drop'] as const)
      await session.send('Input.dispatchDragEvent', { type, x, y, data });
  } finally {
    await session.detach().catch(() => undefined);
  }
}

/**
 * Signing in and staying signed in across a restart of the shell. Guards: the session cookie and the local chat
 * database live in the shell's WebView2 profile and survive the shell's own quit (`--quit`) and a new process; the
 * second start goes to the application, not to a sign-in page, with nothing set by the flow in between.
 */
async function session(ctx: Context): Promise<Record<string, unknown>> {
  const { rig } = ctx;
  const data = freshFolder(ctx, 'shell');
  const firstPort = await freePort();
  const first = await withShell(
    { name: 'session-1', data, args: shellArgs(rig, firstPort) },
    async (shell) => {
      const person = await inShell(rig, shell, firstPort, PEOPLE.session);
      const t = await textsOf(person.page);
      await chatList(person.page, t).waitFor({ timeout: 30_000 });
      await waitUntil(
        'the local chat database',
        async () => (await localChatDatabases(person.page)).length > 0,
      );
      const databases = await localChatDatabases(person.page);
      person.guard.check();
      await person.browser.close();
      return { databases, userId: person.who.userId };
    },
  );
  const port = await freePort();
  const second = await withShell(
    { name: 'session-2', data, args: shellArgs(rig, port) },
    async (shell) => {
      await shell.waitFor('bridge.granted', () => true, 60_000);
      const { browser, page } = await attach(port, rig.front.origin);
      const t = await textsOf(page);
      await chatList(page, t).waitFor({ timeout: 30_000 });
      const sessionNow = await page.evaluate(async () => {
        const r = await fetch('/api/v1/auth/session', { credentials: 'same-origin' });
        return r.ok
          ? ((await r.json()) as { userId?: string }).userId
          : `status ${String(r.status)}`;
      });
      const databases = await localChatDatabases(page);
      await browser.close();
      return { sessionUserId: sessionNow, databases, path: new URL(page.url()).pathname };
    },
  );
  expect(
    second.sessionUserId === first.userId,
    `not signed in after the restart: ${JSON.stringify(second)}`,
  );
  expect(
    first.databases.every((d) => second.databases.includes(d)),
    `local data lost across the restart: ${JSON.stringify({ first, second })}`,
  );
  return { first, second };
}

/** Whether ordinal has read conversationId to its end (the server's read position). */
async function conversationRead(
  rig: Rig,
  ordinal: number,
  conversationId: string,
): Promise<boolean> {
  const sync = await rig.api(ordinal, '/api/v1/sync');
  const c = (
    sync.body as { conversations: { id: string; lastSeq: string; lastReadSeq: string }[] }
  ).conversations.find((x) => x.id === conversationId);
  return c !== undefined && c.lastReadSeq === c.lastSeq;
}

/**
 * A message in both directions, and its notification. Guards: a message arriving while the window is not shown goes
 * to the shell's notification seam through the bridge (not the browser's `Notification`), naming the conversation; the
 * tray counter follows the page's; the reply goes out from WebView2 and arrives in a browser.
 */
async function message(ctx: Context): Promise<Record<string, unknown>> {
  const { rig } = ctx;
  const [inDesktop, inEdge] = PEOPLE.message;
  const edge = await edgePerson(rig, inEdge, join(ctx.out, 'edge'));
  try {
    const port = await freePort();
    return await withShell(
      { name: 'message', data: freshFolder(ctx, 'shell'), args: shellArgs(rig, port) },
      async (shell) => {
        const person = await inShell(rig, shell, port, inDesktop);
        const t = await textsOf(person.page);
        const te = await textsOf(edge.page);
        // Notifications on, as the person turns them on: the switch in the settings; the shell answers "granted".
        await person.page.goto(`${rig.front.origin}/settings`);
        const enable = person.page.getByRole('switch', { name: t.settingsPage('notifyEnable') });
        await enable.click();
        await waitUntil('notifications on', () => enable.isChecked());
        await person.page.getByRole('link', { name: t.shell('navChat') }).click();
        await chatList(person.page, t).waitFor();

        const conversationId = await startDirectChat(edge.page, te, person.who.displayName);
        // The window shown (off the screens, without activation) and, as far as the shell is told, the active one in an
        // unlocked session: the person reads what the seeded conversation already held, then goes back to the list and
        // another window comes in front (since m4-desktop-leave the shell, not Playwright's focus, says who looks).
        await shell.second(['--test-bounds', '20000,20000,1200,800']);
        await shell.second(['--test-show']);
        await shell.waitFor('test.shown');
        await shell.second(['--test-presence', 'unlock']);
        await shell.second(['--test-presence', 'connect']);
        await shell.second(['--test-presence', 'foreground']);
        await openChat(person.page, rig, t, conversationId);
        await waitUntil('the conversation read', () =>
          conversationRead(rig, inDesktop, conversationId),
        );
        await person.page.goto(`${rig.front.origin}/`);
        await chatList(person.page, t).waitFor();
        await shell.second(['--test-presence', 'background']);
        // The other seeded conversations bring their own unread: the counter is compared with its value before.
        const counter = () => Number(kinds(shell, 'tray.unread').at(-1)?.count ?? 0);
        await sleep(1000);
        const unreadBefore = counter();
        const sentAt = Date.now();
        const body = 'masaüstüne merhaba';
        await send(edge.page, te, body);
        const notice = await shell.waitFor(
          'seam.notify',
          (e) => e.t >= sentAt && e.tag === conversationId,
          30_000,
        );
        const unread = await shell.waitFor(
          'tray.unread',
          (e) => e.t >= sentAt && Number(e.count) === unreadBefore + 1,
        );
        expect(
          notice.titleChars === edge.who.displayName.length && notice.bodyChars === body.length,
          `the notice: ${JSON.stringify(notice)}`,
        );

        await openChat(person.page, rig, t, conversationId);
        await shell.second(['--test-presence', 'foreground']);
        await messageRows(person.page, t, body).waitFor({ timeout: 30_000 });
        const reply = 'masaüstünden yanıt';
        await send(person.page, t, reply);
        await messageRows(edge.page, te, reply).waitFor({ timeout: 30_000 });
        // Read: the counter goes back to what it was.
        const cleared = await shell.waitFor(
          'tray.unread',
          (e) => e.t > unread.t && Number(e.count) === unreadBefore,
          30_000,
        );
        person.guard.check();
        edge.guard.check();
        await person.browser.close();
        return {
          notice: {
            group: notice.group,
            titleChars: notice.titleChars,
            bodyChars: notice.bodyChars,
          },
          unreadBefore,
          unreadRaised: unread.count,
          unreadCleared: cleared.count,
          notices: kinds(shell, 'seam.notify').length,
        };
      },
    );
  } finally {
    await edge.close();
  }
}

/**
 * The product defect this flow found (m4-shell-files-flow), fixed by m4-timeline-file-state: a file whose verdicts were
 * all written before the person sent it (for a picture, its thumbnail's too) arrives in its own `MessageAppended` at
 * rev 0 already clean; the client's store takes that exact state, and the timeline kept the row it drew from the send's
 * `Ack` (the upload's estimate, "scanning", the same rev 0), because `sameView` (packages/hooks/src/timeline.ts) did not
 * compare the files. It compares every field of the view, of its stored state and of each file now; this check stays as
 * the guard against the defect's return. Returns the failure that names it when that is what the node and the page show
 * now (the node's message still at rev 0), a neutral failure when a row says "scanning" while the node holds the file
 * clean at a later rev (some other stale row: that is not this defect), else nothing.
 */
async function keptEstimate(
  page: Page,
  t: Texts,
  view: ServerView,
  conversationId: string,
  name: string,
): Promise<Failure | undefined> {
  const held = await view.get<{ messages: { rev?: string; attachments?: ServerAttachment[] }[] }>(
    `/api/v1/conversations/${conversationId}/messages?limit=10`,
  );
  const message = held.messages.find((m) => m.attachments?.some((a) => a.name === name));
  const file = message?.attachments?.find((a) => a.name === name);
  if (message === undefined || file?.state !== 'ATTACHMENT_STATE_CLEAN') return undefined;
  const labels = await page
    .locator('[role="group"][aria-label]')
    .evaluateAll((groups) => groups.map((g) => g.getAttribute('aria-label') ?? ''));
  const scanning = t.fileView('scanning');
  if (!labels.some((label) => label.startsWith(`${name}, `) && label.endsWith(scanning)))
    return undefined;
  // The node's rev of the message (omitted on the wire when 0); only at rev 0 is it the Ack's estimate kept.
  const rev = message.rev ?? '0';
  if (rev !== '0')
    return new Failure(
      `${name}: a row says "${scanning}" while the node holds the file clean at rev ${rev}`,
    );
  return new Failure(
    `product defect back (fixed by m4-timeline-file-state: the timeline keeps the Ack's file estimate at rev 0, sameView ` +
      `no longer tells the files' states apart): ` +
      `${name} is clean on the node, its row still says "${scanning}"`,
  );
}

/**
 * Attaching by button, by drop and by paste; the viewer; the download. Guards: the shell turned its own drop handler
 * off (WebView2 takes outside drops: the probe, which is the only guard of the shell's part here) and files from disk
 * dropped into the page reach it (a DevTools drag event: it does not go through the OS drop target, so a drop the shell
 * swallowed there would not show in this step); the picker of the attach button is WebView2's; a download goes where the shell chose, through the shell
 * (its log; WebView2's own download window stays closed) with a free name for a second file of the same name.
 * The paste is the page's own path (a synthetic paste event): the shell has no part in it, and it is here only so the
 * three ways are checked in one place.
 */
async function files(ctx: Context): Promise<Record<string, unknown>> {
  const { rig } = ctx;
  const [inDesktop, inEdge] = PEOPLE.files;
  const downloads = freshFolder(ctx, 'downloads');
  const disk = freshFolder(ctx, 'disk');
  const edge = await edgePerson(rig, inEdge, join(ctx.out, 'edge'));
  const api = await serverAs(rig, inDesktop);
  try {
    const port = await freePort();
    return await withShell(
      {
        name: 'files',
        data: freshFolder(ctx, 'shell'),
        args: shellArgs(rig, port, ['--test-download-dir', downloads]),
      },
      async (shell) => {
        const person = await inShell(rig, shell, port, inDesktop);
        const { page } = person;
        const t = await textsOf(page);
        return withTimelineDump(page, ctx.out, 'files', async () => {
          const conversationId = await startDirectChat(page, t, edge.who.displayName);
          const tray = page.getByRole('region', { name: t.files('trayLabel') });

          // 1. The attach button: the picker (intercepted), a file from disk, a caption, Enter.
          const note = Buffer.from(randomBytes(300_000));
          const notePath = join(disk, 'not.txt');
          writeFileSync(notePath, note);
          await chooseFromDisk(page, t, notePath);
          await tray.getByText('not.txt').waitFor();
          await composer(page, t).fill('düğmeyle');
          await composer(page, t).press('Enter');
          const [byButton] = await filesSettled(api.view, conversationId, 'ATTACHMENT_STATE_CLEAN');

          // 2. A drop: the probe shows the shell leaves outside drops to WebView2 (the shell's guard); the DevTools drop
          // then shows files from disk reach the page (the page's path; it does not pass the OS drop target).
          const before = await probe(shell);
          expect(
            before.allowExternalDrop === 1,
            `WebView2 refuses outside drops: ${JSON.stringify(before)}`,
          );
          const photo = await picture(page, 'manzara.png', 640, 360);
          const photoPath = join(disk, 'manzara.png');
          writeFileSync(photoPath, photo.buffer);
          await dropFromDisk(page, '[role="feed"]', [photoPath]);
          await tray.getByText('manzara.png').waitFor({ timeout: 15_000 });
          await page.getByRole('button', { name: t.composer('send') }).click();
          await waitUntil(
            'the dropped file is a message',
            async () =>
              (await newestMessage(api.view, conversationId))?.attachments?.[0]?.name ===
              'manzara.png',
          );
          const [dropped] = await filesSettled(api.view, conversationId, 'ATTACHMENT_STATE_CLEAN');
          expect(dropped?.name === 'manzara.png', `dropped: ${JSON.stringify(dropped)}`);

          // 3. A paste (the page's path).
          await composer(page, t).fill('yapıştırılan');
          await pastePicture(composer(page, t), await picture(page, 'x.png', 64, 48));
          await composer(page, t).press('Enter');
          await waitUntil('the pasted picture is a message', async () => {
            const newest = await newestMessage(api.view, conversationId);
            return newest?.body === 'yapıştırılan' && newest.attachments?.length === 1;
          });

          // A file's own control, drawn once the page holds the file clean; a wait that fails says whether it is the
          // known defect (keptEstimate).
          const drawn = (what: string, name: string, check: () => Promise<boolean>) =>
            waitUntil(what, check).catch(async (error: unknown) => {
              // A failing check (the node's answer, a closed page) must not hide the wait that failed.
              const named = await keptEstimate(page, t, api.view, conversationId, name).catch(
                () => undefined,
              );
              throw named ?? error;
            });

          // The viewer: the dropped picture's whole file. The wait is for its own opener with its own preview inside,
          // not for any preview of the page: in the failures reproduced for m4-shell-files-flow the pasted picture's
          // preview was there while this picture's row still said "scanning".
          const opener = page.getByRole('button', {
            name: t.fileView('openPicture', { name: 'manzara.png' }),
          });
          await drawn(
            "the dropped picture's opener with its preview",
            'manzara.png',
            async () => (await opener.locator('img[src^="blob:"]').count()) === 1,
          );
          await opener.click();
          const viewer = page.getByRole('dialog', { name: 'manzara.png' });
          await viewer.waitFor();
          await waitUntil(
            'the whole picture',
            async () =>
              (await viewer
                .locator('img')
                .evaluate((image: HTMLImageElement) => image.naturalWidth)) === 640,
          );
          await page.keyboard.press('Escape');
          await waitUntil(
            'the viewer closed',
            async () => (await page.getByRole('dialog').count()) === 0,
          );

          // The download, twice: the shell's folder, the same bytes, a free name for the second.
          const link = messageRows(page, t, 'düğmeyle').getByRole('link', {
            name: t.fileView('downloadFile', { name: 'not.txt' }),
          });
          await drawn('the download link', 'not.txt', async () => (await link.count()) === 1);
          const mark = Date.now();
          await link.click();
          const one = await shell.waitFor('download.finished', (e) => e.t >= mark, 30_000);
          await link.click();
          const two = await shell.waitFor(
            'download.finished',
            (e) => e.t >= mark && e.id !== one.id,
            30_000,
          );
          const after = await probe(shell);
          const got = saved(downloads);
          expect(
            one.completed === true && two.completed === true,
            `downloads: ${JSON.stringify([one, two])}`,
          );
          expect(
            got
              .map((f) => f.name)
              .sort()
              .join('|') === 'not (1).txt|not.txt' && got.every((f) => f.sha256 === sha256(note)),
            `saved: ${JSON.stringify(got)}`,
          );
          expect(after.defaultDownloadDialogOpen === 0, "WebView2's own download window opened");
          expect(
            kinds(shell, 'download.start', mark).length === 2,
            'not two downloads through the shell',
          );

          // The other end got them.
          await openChat(edge.page, rig, await textsOf(edge.page), conversationId);
          await messageRows(edge.page, await textsOf(edge.page), 'düğmeyle').waitFor({
            timeout: 30_000,
          });
          person.guard.check();
          edge.guard.check();
          await person.browser.close();
          return {
            byButton: byButton?.name,
            dropped: dropped.name,
            allowExternalDrop: before.allowExternalDrop,
            downloads: got.map((f) => f.name),
            defaultDownloadDialogOpen: after.defaultDownloadDialogOpen,
          };
        });
      },
    );
  } finally {
    await api.dispose();
    await edge.close();
  }
}

/**
 * Reconnect after the network returns. Guards: the shell's WebView2 loses its connections when the network goes (the
 * test proxy cuts them for real, the shell's own proxy switch sends everything through it) and the application comes
 * back by itself: what the other person wrote during the cut arrives, what was written in the shell during the cut
 * goes out, each once.
 */
async function reconnect(ctx: Context): Promise<Record<string, unknown>> {
  const { rig } = ctx;
  const [inDesktop, inEdge] = PEOPLE.reconnect;
  const proxy = await startCutProxy();
  const edge = await edgePerson(rig, inEdge, join(ctx.out, 'edge'));
  const api = await serverAs(rig, inDesktop);
  try {
    const port = await freePort();
    return await withShell(
      {
        name: 'reconnect',
        data: freshFolder(ctx, 'shell'),
        args: shellArgs(rig, port, proxyArgs(proxy.port)),
      },
      async (shell) => {
        const person = await inShell(rig, shell, port, inDesktop);
        const t = await textsOf(person.page);
        const te = await textsOf(edge.page);
        const conversationId = await startDirectChat(person.page, t, edge.who.displayName);
        await openChat(edge.page, rig, te, conversationId);
        await send(person.page, t, 'kesintiden önce');
        await messageRows(edge.page, te, 'kesintiden önce').waitFor({ timeout: 30_000 });

        const cutMs = 12_000;
        const cut = proxy.cut('manual', cutMs);
        await send(edge.page, te, 'kesintide gelen');
        // Written in the shell while the network is gone: the field empties (the send is queued).
        await send(person.page, t, 'kesintide giden');
        await sleep(cutMs - 3000);
        const arrivedDuringCut = await messageRows(person.page, t, 'kesintide gelen').count();
        await cut;
        await messageRows(person.page, t, 'kesintide gelen').waitFor({ timeout: 60_000 });
        await messageRows(edge.page, te, 'kesintide giden').waitFor({ timeout: 60_000 });
        const record = proxy.cuts[0];
        const history = await api.view.get<{ messages: { body?: string }[] }>(
          `/api/v1/conversations/${conversationId}/messages?limit=20`,
        );
        const once = (body: string) => history.messages.filter((m) => m.body === body).length;
        expect(arrivedDuringCut === 0, 'a message arrived while the network was cut');
        expect(
          record !== undefined && record.socketsDestroyed > 0 && record.refused > 0,
          `the cut: ${JSON.stringify(record)}`,
        );
        expect(
          once('kesintide gelen') === 1 && once('kesintide giden') === 1,
          'a message is missing or twice',
        );
        person.guard.check();
        edge.guard.check();
        await person.browser.close();
        return {
          cut: record,
          reconnectedWithinMs: Date.now() - (record.endedAt ?? Date.now()),
        };
      },
    );
  } finally {
    await api.dispose();
    await edge.close();
    await proxy.close();
  }
}

/** Closes the shell's window as the user does (WM_CLOSE to its main window; it must be shown to have one). */
export function closeWindow(pid: number): Promise<string> {
  const script = `$p = Get-Process -Id ${String(pid)}; if ($p.MainWindowHandle -eq 0) { 'no window' } else { [string]$p.CloseMainWindow() }`;
  return new Promise((ok) => {
    const ps = spawn('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', script], {
      windowsHide: true,
    });
    let text = '';
    ps.stdout.on('data', (d: Buffer) => (text += d.toString()));
    ps.on('exit', () => {
      ok(text.trim());
    });
    ps.on('error', () => {
      ok('error');
    });
  });
}

/**
 * An upload in flight when the window goes (m4-web-files left it to this package): a second launch handing over,
 * closing the window, quitting from the tray. For each: whether the person was asked, whether the upload went on,
 * what the next start showed (`results/leaving.json`), and the lead's rules for them (m4-desktop-leave, at the end).
 * The updater's restart ends the process the same orderly way and waits for the upload first: `updatewait`
 * (presence.ts); a draft typed just before the quit: `draftquit`.
 */
async function leaving(ctx: Context): Promise<Record<string, unknown>> {
  const { rig } = ctx;
  const ordinal = PEOPLE.leaving;
  const conversationId = (await conversationsOf(rig, ordinal))[0];
  expect(conversationId !== undefined, 'the user has no conversation');
  const proxy = await startCutProxy();
  const api = await serverAs(rig, ordinal);
  const disk = freshFolder(ctx, 'disk');
  const data = freshFolder(ctx, 'shell');
  const file = (name: string) => {
    const path = join(disk, name);
    writeFileSync(path, randomBytes(3 * 1024 * 1024));
    return path;
  };
  const result: Record<string, unknown> = {};
  try {
    // One shell for the second launch and the closed window.
    const port = await freePort();
    await withShell(
      { name: 'leaving-1', data, args: shellArgs(rig, port, proxyArgs(proxy.port)) },
      async (shell) => {
        const person = await inShell(rig, shell, port, ordinal, {
          path: `/chat/${conversationId}`,
        });
        const { page } = person;
        const t = await textsOf(page);
        await waitUntil(
          'the writing field is enabled',
          () => composer(page, t).isEnabled(),
          30_000,
        );
        const dialogs: string[] = [];
        page.on('dialog', (d) => {
          dialogs.push(d.type());
          void d.dismiss();
        });
        const tray = page.getByRole('region', { name: t.files('trayLabel') });
        const inFlight = async (name: string) => {
          proxy.holdParts = true;
          const at = Date.now();
          await chooseFromDisk(page, t, file(name));
          await waitUntil(`a part of ${name} held at the proxy`, () =>
            proxy.parts.some((p) => p.at >= at),
          );
          return at;
        };
        const goesOn = async (name: string, caption: string) => {
          proxy.holdParts = false;
          await tray.getByText(t.files('uploaded')).waitFor({ timeout: 60_000 });
          await composer(page, t).fill(caption);
          await composer(page, t).press('Enter');
          await waitUntil(`${name} sent`, async () => {
            const newest = await newestMessage(api.view, conversationId);
            return newest?.body === caption && newest.attachments?.[0]?.name === name;
          });
          return true;
        };

        // A second launch hands over while the part waits.
        await inFlight('ikinci.bin');
        const second = Date.now();
        const code = await shell.second([]);
        await shell.waitFor('instance.second', (e) => e.t >= second);
        result.secondLaunch = {
          exitCode: code,
          asked: dialogs.length > 0,
          continued: await goesOn('ikinci.bin', 'ikinci başlatma'),
        };

        // The window is shown (off the screen, without the focus), then closed as the user closes it.
        await inFlight('kapat.bin');
        await shell.second(['--test-bounds', '20000,20000,900,640']);
        await shell.second(['--test-show']);
        await shell.waitFor('test.shown');
        await sleep(500);
        const shown = await page.evaluate(() => document.visibilityState);
        const closedAt = Date.now();
        const answer = await closeWindow(shell.child.pid ?? 0);
        await shell.waitFor('window.hidden', (e) => e.t >= closedAt, 15_000);
        await sleep(1000);
        // Visibility only: Playwright emulates the focus of every page it attaches to, so `hasFocus` says nothing here.
        const hidden = await page.evaluate(() => document.visibilityState);
        result.closeWindow = {
          closeMainWindow: answer,
          visibilityShown: shown,
          visibilityAfterClose: hidden,
          processAlive: shell.exitCode() === null,
          asked: dialogs.length > 0,
          continued: await goesOn('kapat.bin', 'pencere kapandı'),
        };
        person.guard.check();
        await person.browser.close();
      },
    );

    // Quit from the tray menu while the part waits; then the next start.
    let uploadId = '';
    const port2 = await freePort();
    await withShell(
      { name: 'leaving-2', data, args: shellArgs(rig, port2, proxyArgs(proxy.port)) },
      async (shell) => {
        const person = await inShell(rig, shell, port2, ordinal, {
          path: `/chat/${conversationId}`,
          signedIn: true,
        });
        const { page } = person;
        const t = await textsOf(page);
        await waitUntil(
          'the writing field is enabled',
          () => composer(page, t).isEnabled(),
          30_000,
        );
        const dialogs: string[] = [];
        page.on('dialog', (d) => {
          dialogs.push(d.type());
          void d.dismiss();
        });
        proxy.holdParts = true;
        const at = Date.now();
        await chooseFromDisk(page, t, file('cik.bin'));
        await waitUntil('a part held at the proxy', () => proxy.parts.some((p) => p.at >= at));
        uploadId = proxy.parts.find((p) => p.at >= at)?.uploadId ?? '';
        const quitAt = Date.now();
        await shell.second(['--test-tray-item', 'quit']);
        await waitUntil('the shell exited', () => shell.exitCode() !== null, 30_000);
        result.trayQuit = {
          exitCode: shell.exitCode(),
          msToExit: Date.now() - quitAt,
          asked: dialogs.length > 0,
          uploadStateRightAfter: await api.view.status('GET', `/api/v1/uploads/${uploadId}`),
        };
        await person.browser.close().catch(() => undefined);
      },
    );
    proxy.holdParts = false;
    // The next start, as the person starts it: the home page first (no reload by the flow, which would be a second
    // page), then the conversation from within the application.
    const port3 = await freePort();
    await withShell(
      { name: 'leaving-3', data, args: shellArgs(rig, port3, proxyArgs(proxy.port)) },
      async (shell) => {
        await shell.waitFor('bridge.hello', () => true, 60_000);
        const { browser, page } = await attach(port3, rig.front.origin);
        const t = await textsOf(page);
        await chatList(page, t).waitFor({ timeout: 30_000 });
        await page.evaluate((path) => {
          history.pushState({}, '', path);
          dispatchEvent(new PopStateEvent('popstate'));
        }, `/chat/${conversationId}`);
        await composer(page, t).waitFor({ timeout: 30_000 });
        const notice = page.getByText(t.files('interrupted', { names: 'cik.bin' }));
        const shownNotice = await notice
          .waitFor({ timeout: 20_000 })
          .then(() => true)
          .catch(() => false);
        let uploadStatus = 0;
        await waitUntil(
          'the server forgot the upload',
          async () => {
            uploadStatus = await api.view.status('GET', `/api/v1/uploads/${uploadId}`);
            return uploadStatus === 404;
          },
          30_000,
        ).catch(() => undefined);
        result.nextStart = { saysInterrupted: shownNotice, uploadStatus };
        await browser.close();
      },
    );
    // What the lead decided (m4-desktop-leave): no question at any of the three; a second launch and a closed window
    // leave the upload running; after a quit the next start asks for the file again, in words that name no cause. (That the
    // page is hidden in the tray is presence's: Playwright, attached here, keeps the page visible and focused.)
    const r = result as {
      secondLaunch: { asked: boolean; continued: boolean };
      closeWindow: { asked: boolean; continued: boolean };
      trayQuit: { asked: boolean };
      nextStart: { saysInterrupted: boolean };
    };
    expect(
      !r.secondLaunch.asked && r.secondLaunch.continued,
      `second launch: ${JSON.stringify(r)}`,
    );
    expect(!r.closeWindow.asked && r.closeWindow.continued, `closed window: ${JSON.stringify(r)}`);
    expect(!r.trayQuit.asked && r.nextStart.saysInterrupted, `quit: ${JSON.stringify(r)}`);
    return result;
  } finally {
    await api.dispose();
    await proxy.close();
  }
}

/**
 * The first-run page (no address from the installer, the policy or an earlier run): it asks for the server address;
 * nothing leaves the machine before one is given; an address that is not https (and not loopback) is refused with the
 * page's own words; the node's address is pinned, kept, and the next start goes straight to it.
 */
async function setup(ctx: Context): Promise<Record<string, unknown>> {
  const { rig } = ctx;
  const data = freshFolder(ctx, 'shell');
  const port = await freePort();
  const first = await withShell(
    { name: 'setup-1', data, args: ['--test-debug-port', String(port)] },
    async (shell) => {
      await shell.waitFor('page.content', (e) => e.origin === LOCAL, 30_000);
      const { browser, context } = await attach(port, `${LOCAL}/setup.html`);
      const page = context.pages().find((p) => p.url().startsWith(`${LOCAL}/setup.html`));
      expect(page !== undefined, 'no setup page');
      const hello = await invoke(page, 'desktop_hello');
      expect(!hello.ok, 'the setup page has the bridge');
      const before = rig.front.requests.filter((r) => r.at >= shell.spawnedAt).length;
      await page.fill('#address', 'http://yanki.corp.example');
      await page.click('button[type="submit"]');
      await page.locator('#error').waitFor({ state: 'visible' });
      const refusal = await page.locator('#error').textContent();
      await sleep(500);
      expect(
        kinds(shell, 'address.user-set').length === 0,
        'an http address that is not loopback was taken',
      );
      const given = Date.now();
      await page.fill('#address', `${rig.front.origin}/`);
      await page.click('button[type="submit"]').catch(() => undefined);
      const grant = await shell.waitFor('bridge.granted', (e) => e.t >= given, 60_000);
      await browser.close();
      return { requestsBeforeAddress: before, refusal, pinned: grant.origin };
    },
  );
  const settings = JSON.parse(readFileSync(join(data, 'settings.json'), 'utf8')) as {
    serverUrl?: string;
  };
  const second = await withShell({ name: 'setup-2', data, args: [] }, async (shell) => {
    const grant = await shell.waitFor('bridge.granted', () => true, 60_000);
    return {
      pinned: grant.origin,
      setupShown: kinds(shell, 'page.content').some((e) => e.origin === LOCAL),
    };
  });
  expect(
    first.requestsBeforeAddress === 0,
    'a request reached the node before an address was given',
  );
  expect(
    typeof first.refusal === 'string' && first.refusal.includes('https'),
    `the refusal: ${String(first.refusal)}`,
  );
  expect(first.pinned === rig.front.origin, `pinned ${String(first.pinned)}`);
  expect(settings.serverUrl === `${rig.front.origin}/`, `kept ${JSON.stringify(settings)}`);
  expect(
    second.pinned === rig.front.origin && !second.setupShown,
    `next start ${JSON.stringify(second)}`,
  );
  return { first, kept: settings.serverUrl, second };
}

/**
 * A link clicked before the origin is confirmed: the application is drawn (the confirmation is held back), a message's
 * outside link is clicked in four ways; nothing opens, no request leaves for the outside address, the window stays on
 * the node; nothing is handed over late once the origin is pinned.
 */
async function earlyLink(ctx: Context): Promise<Record<string, unknown>> {
  const { rig } = ctx;
  const [writer, peer] = PEOPLE.earlyLink;
  const outside = await startSide();
  const data = freshFolder(ctx, 'shell');
  const href = (way: string) => `${outside.origin}/once/${way}?token=${way}-one-time`;
  const ways = ['left', 'keyboard', 'ctrl', 'middle'] as const;
  try {
    // A first run signs in and writes the message with the links.
    const port = await freePort();
    const conversationId = await withShell(
      { name: 'earlylink-1', data, args: shellArgs(rig, port) },
      async (shell) => {
        const person = await inShell(rig, shell, port, writer);
        const t = await textsOf(person.page);
        const id = await startDirectChat(person.page, t, (await who(rig, peer)).displayName);
        await send(person.page, t, ways.map((w) => `[${w}](${href(w)})`).join(' '));
        await person.page
          .locator(`a[href="${href('middle')}"]`)
          .last()
          .waitFor();
        await person.browser.close();
        return id;
      },
    );
    // The next start: the origin's confirmation is held back while the application is drawn.
    rig.front.pingMode = 'delay';
    rig.front.pingDelayMs = 25_000;
    const port2 = await freePort();
    return await withShell(
      {
        name: 'earlylink-2',
        data,
        args: [
          '--test-installed-url',
          `${rig.front.origin}/chat/${conversationId}`,
          '--test-debug-port',
          String(port2),
        ],
      },
      async (shell) => {
        const { browser, page } = await attach(port2, rig.front.origin);
        const link = (way: string) => page.locator(`a[href="${href(way)}"]`).last();
        await link('middle').waitFor({ timeout: 20_000 });
        expect(kinds(shell, 'bridge.granted').length === 0, 'pinned before the links were drawn');
        await link('left').click();
        await link('keyboard').focus();
        await page.keyboard.press('Enter');
        await link('ctrl').click({ modifiers: ['Control'] });
        await link('middle').click({ button: 'middle' });
        await sleep(2000);
        const beforePin = {
          pinned: kinds(shell, 'bridge.granted').length > 0,
          requests: outside.hits.length,
          handedOver: kinds(shell, 'seam.open-url').length,
          refusedWindows: kinds(shell, 'window.new-refused').map((e) => e.fromPinned),
          stillOnNode: page.url().startsWith(rig.front.origin),
        };
        rig.front.pingMode = 'pass';
        await shell.waitFor('bridge.granted', () => true, 60_000);
        await sleep(3000);
        const afterPin = {
          requests: outside.hits.length,
          handedOver: kinds(shell, 'seam.open-url').length,
        };
        await browser.close();
        expect(!beforePin.pinned, 'the origin was pinned before the clicks ended');
        expect(
          beforePin.requests === 0 && afterPin.requests === 0,
          'a request reached the outside address',
        );
        expect(beforePin.handedOver === 0 && afterPin.handedOver === 0, 'a link was handed over');
        expect(beforePin.stillOnNode, 'the window left the node');
        return { beforePin, afterPin };
      },
    );
  } finally {
    rig.front.pingMode = 'pass';
    await outside.close();
  }
}

/** Two downloads of one name started together: two files, the second under a free name, each with its own bytes. */
async function sameName(ctx: Context): Promise<Record<string, unknown>> {
  const { rig } = ctx;
  const a = randomBytes(3 * 1024 * 1024);
  const b = randomBytes(3 * 1024 * 1024);
  rig.front.files.set('same-a', { bytes: a, name: 'ayni.bin' });
  rig.front.files.set('same-b', { bytes: b, name: 'ayni.bin' });
  const target = freshFolder(ctx, 'downloads');
  const port = await freePort();
  return withShell(
    {
      name: 'samename',
      data: freshFolder(ctx, 'shell'),
      args: shellArgs(rig, port, ['--test-download-dir', target]),
    },
    async (shell) => {
      await shell.waitFor('bridge.granted');
      const { browser, page } = await attach(port, rig.front.origin);
      const mark = Date.now();
      await page.evaluate(() => {
        for (const path of ['/test-files/same-a', '/test-files/same-b']) {
          const link = document.createElement('a');
          link.href = path;
          link.download = '';
          document.body.append(link);
          link.click();
          link.remove();
        }
      });
      await waitUntil(
        'both downloads ended',
        () => kinds(shell, 'download.finished', mark).length === 2,
        40_000,
      );
      const after = await probe(shell);
      await browser.close();
      const ended = kinds(shell, 'download.finished', mark);
      const got = saved(target);
      const names = got.map((f) => f.name).sort();
      const shas = new Set(got.map((f) => f.sha256));
      expect(
        ended.every((e) => e.completed === true),
        `ended ${JSON.stringify(ended)}`,
      );
      expect(names.join('|') === 'ayni (1).bin|ayni.bin', `saved ${names.join(', ')}`);
      expect(shas.has(sha256(a)) && shas.has(sha256(b)), 'a file holds the other download');
      expect(after.defaultDownloadDialogOpen === 0, "WebView2's own download window opened");
      return { saved: names, starts: kinds(shell, 'download.start', mark).length };
    },
  );
}

export const flows: Record<string, (ctx: Context) => Promise<Record<string, unknown>>> = {
  session,
  message,
  files,
  reconnect,
  leaving,
  setup,
  earlylink: earlyLink,
  samename: sameName,
};
