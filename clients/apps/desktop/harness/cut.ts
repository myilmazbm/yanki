// The cut flow (docs/m4-plan.md §1.3 exit line 2, §6): a 100 MB file the flow makes, uploaded while the test proxy
// (cutproxy.ts) cuts the client's network three times for thirty seconds: in the middle of a part, between two
// parts, and on the completion request. The same flow runs on two surfaces: `cut-desktop` (the shell's test build,
// its WebView2 sent through the proxy with the shell's test switch for an own proxy) and `cut-web` (the installed
// Edge, sent through the same proxy). Afterwards the flow counts and checks, itself:
// - the part bytes the proxy received (also of the request it cut) are at most the file plus two parts, and no part
//   reached the node twice;
// - the file on the node's share has the source's SHA-256;
// - one message carries the file (its caption and size), the scan ended (clean, on the test node) and the sender's
//   tile shows it;
// - each cut was real: sockets were destroyed and the client's connections were refused while it lasted.
// Five passing runs in a row on each surface are the exit criterion; the recorded runs are `m4-measure`'s (after the
// pilot week). `CUT_SECONDS` shortens the cuts for a quick look (default 30).
//
// `CUT_MODE` chooses the kind of cut (cutproxy.ts). `loud` (the default) also closes the proxy's connections to the
// node, so the node learns of every cut at once. `silent` drops only the client's side and leaves the node's
// connections open and idle, as a network lost without a reset does. In that mode the part cut half way stays
// half-read at the node, which holds the part's gate while it waits for the rest (Kestrel's minimum body rate is
// averaged over the whole body, so with half a part read it fires only after hours); the client's resend of that part
// waits at the gate. The node's stall rule (m4-upload-stall: a part's body that brings no byte for 30 s ends its
// request, event 4012) frees it; the silent mode asserts that: the node logged a stalled part, and the resend was
// accepted within `silentAcceptBoundMs` of the cut. Before the rule the gate was freed only by a timeout of the test
// front itself (Node's `requestTimeout`, 300 s, answering 408), 324 s after a 10 s cut; the front and the proxy now
// have none, so without the rule the drill does not pass at all.
//
// Each leg's report carries `conditions`, the block the budgets reports carry (measure.ts): the commit and whether
// the checkout had uncommitted changes, the shell's test build (which file ran, whether `DESKTOP_SHELL_EXE` named it
// instead of the checkout's own build, its SHA-256 and build time, and the version: the checkout's, labelled as such
// when the build was named from outside, since the harness cannot know another build's commit) or, on the web
// surface, the browser and its version, the WebView2 version the shell's page runs in, the cut's mode and length, and
// the node (program, scanner, the runtime facts the rig read).
import { execFileSync } from 'node:child_process';
import { createHash, randomBytes } from 'node:crypto';
import {
  createReadStream,
  openSync,
  writeSync,
  closeSync,
  readdirSync,
  readFileSync,
  rmSync,
  statSync,
} from 'node:fs';
import { basename, isAbsolute, join, relative } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import type { Page } from 'playwright-core';
import { composer, messageRows, startDirectChat } from '../../web/e2e/flows/chat.ts';
import { newestMessage } from '../../web/e2e/flows/files.ts';
import { freePort } from '../../web/e2e/rig/server.ts';
import { desktopRoot, expect, shellExe, waitUntil, withShell } from './lib.ts';
import { partSummary, startCutProxy } from './cutproxy.ts';
import type { CutProxy } from './cutproxy.ts';
import { edgePerson, inShell, proxyArgs, serverAs, shellArgs, textsOf, who } from './people.ts';
import type { Texts } from '../../web/e2e/flows/text.ts';
import type { Rig } from './rig.ts';
import type { Context } from './scenarios.ts';

/** FileContract.PartBytes. */
export const PART_BYTES = 8 * 1024 * 1024;
/** "100 MB": under the default file limit (100 MiB), twelve parts. */
const FILE_BYTES = 100_000_000;
const FILE_NAME = 'kesinti-100mb.bin';

/** The kind of cut (see the top): `loud` unless `CUT_MODE=silent`. */
function cutMode(): 'loud' | 'silent' {
  const mode = process.env.CUT_MODE ?? 'loud';
  if (mode !== 'loud' && mode !== 'silent')
    throw new Error(`CUT_MODE is loud or silent, not ${mode}`);
  return mode;
}

/** The node's stall limit (FileContract.PartStallTimeout) and the confirmation look after it (PartBodyWatch). */
const STALL_MS = 30_000 + 1_000;

/**
 * The silent mode's bound from the cut to the node accepting the resend of the part that was cut half way: the
 * later of the cut's end (when the client can resend) and the stall limit (when the node ends the first request and
 * frees the part's gate), plus 60 s for the client's back-off and the part's 8 MiB (with 30 s cuts the resend was
 * accepted 31.0 to 58.5 s after the cut in Edge and 32.6 to 65.1 s in the shell: about 26 s left at the slowest). Without the rule nothing ends the first request for minutes (README, "Kesinti tatbikatı").
 * `CUT_SILENT_BOUND_MS` overrides it.
 */
function silentAcceptBoundMs(cutMs: number): number {
  const given = Number(process.env.CUT_SILENT_BOUND_MS ?? '');
  return Number.isFinite(given) && given > 0 ? given : Math.max(cutMs, STALL_MS) + 60_000;
}

/**
 * Stalled parts the node logged since `since` (event 4012; its compact JSON log in the run's log folder, one entry per
 * line with its time in `@t`). A leg counts only its own: both legs of a run share the node.
 */
function stalledPartsLogged(rig: Rig, since: number): number {
  const folder = join(rig.runDir, 'logs');
  let count = 0;
  for (const name of readdirSync(folder)) {
    if (!name.endsWith('.log')) continue;
    for (const line of readFileSync(join(folder, name), 'utf8').split('\n')) {
      if (!/"Id":4012\b/.test(line)) continue;
      const at = Date.parse((/"@t":"([^"]+)"/.exec(line) ?? [])[1] ?? '');
      if (at >= since) count += 1;
    }
  }
  return count;
}

/** The silent mode's record: how the part cut half way ended at the node, and when its resend was accepted. */
function silentSummary(rig: Rig, proxy: CutProxy, uploadId: string) {
  const cut = proxy.cuts.find((c) => c.place === 'mid-part');
  const attempts = proxy.parts.filter((p) => p.uploadId === uploadId && p.part === cut?.part);
  const first = attempts.find((p) => p.cut === 'mid-part');
  const accepted = attempts.find(
    (p) =>
      p !== first &&
      p.nodeAt !== undefined &&
      p.nodeStatus !== undefined &&
      p.nodeStatus >= 200 &&
      p.nodeStatus < 300,
  );
  const since = (t: number | undefined) =>
    t === undefined || cut === undefined ? null : t - cut.at;
  return {
    part: cut?.part ?? null,
    /** How the first request of that part ended at the node, and when (ms after the cut). */
    firstEndedMs: since(first?.nodeEndedAt),
    firstEnd: first?.nodeError ?? first?.nodeStatus ?? null,
    resendAttempts: attempts.length - 1,
    resendAcceptedMs: since(accepted?.nodeAt),
    stalledParts: cut === undefined ? 0 : stalledPartsLogged(rig, cut.at - 1000),
  };
}

function git(args: string[]): string {
  try {
    return execFileSync('git', args, { cwd: desktopRoot, encoding: 'utf8' }).trim();
  } catch {
    return '';
  }
}

/**
 * The scanner the node said it proved at its start (event 4310, "Scanner proof attempt ...", in its compact JSON log):
 * the provider's name and version, or `null` when the node wrote no such line.
 */
function provenScanner(rig: Rig): { provider: unknown; version: unknown } | null {
  const folder = join(rig.runDir, 'logs');
  let found: { provider: unknown; version: unknown } | null = null;
  for (const name of readdirSync(folder)) {
    if (!name.endsWith('.log')) continue;
    for (const line of readFileSync(join(folder, name), 'utf8').split('\n')) {
      if (!/"Id":4310\b/.test(line)) continue;
      try {
        const entry = JSON.parse(line) as Record<string, unknown>;
        found = { provider: entry.Provider, version: entry.Version };
      } catch {
        // A line cut by a write in progress.
      }
    }
  }
  return found;
}

/** What a later run must know to be compared with this one, read from the run itself (see the top). */
async function conditionsOf(rig: Rig, leg: Leg, cutMs: number): Promise<Record<string, unknown>> {
  const session = await leg.page.context().newCDPSession(leg.page);
  const browserVersion = (await session.send('Browser.getVersion')) as {
    product: string;
    userAgent: string;
  };
  await session.detach().catch(() => undefined);
  const cargo = readFileSync(join(desktopRoot, 'src-tauri', 'Cargo.toml'), 'utf8');
  const checkoutVersion = /^version = "([^"]+)"/m.exec(cargo)?.[1];
  // `DESKTOP_SHELL_EXE` runs another test build (lib.ts): the checkout's commit and version are then not the build's,
  // and the block says so instead of naming them as if they had made it. The path is written relative to the desktop
  // folder, or as the bare file name when it lies outside: a report may be committed, and the repository is public.
  const overridden = process.env.DESKTOP_SHELL_EXE !== undefined;
  const fromDesktop = relative(desktopRoot, shellExe);
  const executable =
    fromDesktop.startsWith('..') || isAbsolute(fromDesktop)
      ? `${basename(shellExe)} (outside the checkout)`
      : fromDesktop.replaceAll('\\', '/');
  const silent = cutMode() === 'silent';
  return {
    startedAt: new Date().toISOString(),
    commit: git(['rev-parse', 'HEAD']),
    uncommittedChanges: git(['status', '--porcelain']) !== '',
    ...(leg.surface === 'desktop'
      ? {
          build: {
            kind: overridden
              ? 'test build named by DESKTOP_SHELL_EXE (cargo feature test-run); its commit and version are unknown to the harness'
              : 'test build (cargo feature test-run, release profile; target/test-run)',
            overridden,
            executable,
            ...(overridden
              ? { checkoutCommit: git(['rev-parse', 'HEAD']), checkoutVersion }
              : { version: checkoutVersion }),
            sha256: createHash('sha256').update(readFileSync(shellExe)).digest('hex'),
            builtAt: statSync(shellExe).mtime.toISOString(),
          },
          webview2: browserVersion.product,
        }
      : {
          browser: {
            name: 'the installed Microsoft Edge (Playwright channel msedge), headless',
            version: browserVersion.product,
          },
          webview2: 'not used on this surface',
        }),
    cut: {
      mode: cutMode(),
      seconds: cutMs / 1000,
      source: process.env.CUT_SECONDS === undefined ? 'default' : 'CUT_SECONDS',
      ...(silent ? { silentAcceptBoundMs: silentAcceptBoundMs(cutMs) } : {}),
    },
    node: {
      kind: rig.node,
      program: rig.nodeRuntime.program,
      scanner:
        rig.node === 'test'
          ? "the test node's fake marker scanner (yanki-testnode started without --testnode-scanner)"
          : "the product's AMSI scanner",
      scannerProven: provenScanner(rig),
      runtime: rig.nodeRuntime,
    },
  };
}

/** The people of the two legs: the uploader and the conversation's other member. */
export const CUT_PEOPLE = { desktop: [13, 14], web: [15, 14] } as const;

/** Writes `size` random bytes to `path` and returns their SHA-256 (the source the share's file is compared with). */
function makeFile(path: string, size: number): string {
  const hash = createHash('sha256');
  const fd = openSync(path, 'w');
  try {
    for (let done = 0; done < size;) {
      const chunk = randomBytes(Math.min(4 * 1024 * 1024, size - done));
      writeSync(fd, chunk);
      hash.update(chunk);
      done += chunk.length;
    }
  } finally {
    closeSync(fd);
  }
  return hash.digest('hex');
}

function fileSha256(path: string): Promise<string> {
  return new Promise((ok, fail) => {
    const hash = createHash('sha256');
    createReadStream(path)
      .on('data', (chunk) => hash.update(chunk))
      .on('error', fail)
      .on('end', () => {
        ok(hash.digest('hex'));
      });
  });
}

/** Files under `root` of exactly `size` bytes written since `since` (an earlier run's file stays on the share). */
function filesOfSize(root: string, size: number, since: number): string[] {
  const found: string[] = [];
  const walk = (folder: string) => {
    for (const entry of readdirSync(folder, { withFileTypes: true })) {
      const path = join(folder, entry.name);
      if (entry.isDirectory()) walk(path);
      else {
        const stat = statSync(path);
        if (stat.size === size && stat.mtimeMs >= since - 1000) found.push(path);
      }
    }
  };
  walk(root);
  return found;
}

/**
 * Chooses a file from disk through the writing field's attach button. The picker is intercepted over DevTools before
 * the button is pressed (the shell's native dialog never opens) and given the file's path, which the browser reads from
 * disk itself: Playwright's own `setFiles` would carry the bytes over the connection and refuses more than 50 MB for a
 * browser it did not start.
 */
export async function chooseFromDisk(page: Page, t: Texts, path: string): Promise<void> {
  const session = await page.context().newCDPSession(page);
  try {
    await session.send('Page.enable');
    await session.send('Page.setInterceptFileChooserDialog', { enabled: true });
    const opened = new Promise<number>((ok) => {
      session.once('Page.fileChooserOpened', (event) => {
        ok(event.backendNodeId ?? 0);
      });
    });
    await page
      .getByRole('button', { name: t.composer('attach') })
      .first()
      .click();
    const node = await Promise.race([opened, sleep(15_000).then(() => 0)]);
    if (node === 0) throw new Error('the file picker was not intercepted');
    await session.send('DOM.setFileInputFiles', { files: [path], backendNodeId: node });
  } finally {
    await session.detach().catch(() => undefined);
  }
}

interface Leg {
  readonly surface: 'desktop' | 'web';
  readonly page: Page;
  readonly conversationId: string;
}

/** The flow on one surface, once its page is open in the conversation and its traffic goes through `proxy`. */
async function upload(ctx: Context, proxy: CutProxy, leg: Leg, uploader: number) {
  const { rig } = ctx;
  const cutMs = Number(process.env.CUT_SECONDS ?? '30') * 1000;
  const source = join(ctx.out, FILE_NAME);
  const started = Date.now();
  const sourceSha = makeFile(source, FILE_BYTES);
  ctx.log(`source written (${String(FILE_BYTES)} bytes)`);
  const api = await serverAs(rig, uploader);
  const t = await textsOf(leg.page);
  const conditions = await conditionsOf(rig, leg, cutMs);
  try {
    const caption = `kesinti ${leg.surface} ${String(started)}`;
    const before = await newestMessage(api.view, leg.conversationId);
    proxy.plan = {
      midPart: 3,
      beforePart: 8,
      onComplete: true,
      ms: cutMs,
      partBytes: PART_BYTES,
      silent: cutMode() === 'silent',
    };
    const clientBytesBefore = proxy.clientBytes();
    const chosenAt = Date.now();
    await chooseFromDisk(leg.page, t, source);
    // The set goes when the person sends: the caption is typed and sent while the upload runs.
    const field = composer(leg.page, t);
    await field.fill(caption);
    await field.press('Enter');
    await waitUntil('the field emptied', async () => (await field.inputValue()) === '', 15_000);
    // Three cuts, the message, the scan.
    const progress = () =>
      JSON.stringify({
        cuts: proxy.cuts,
        parts: proxy.parts.map((p) => [p.part, p.bodyBytes, p.nodeStatus, p.status, p.cut]),
        completes: proxy.completes,
      });
    await waitUntil('the first part at the proxy', () => proxy.parts.length > 0, 60_000).catch(
      async (error: unknown) => {
        const tray = await leg.page
          .getByRole('region', { name: t.files('trayLabel') })
          .textContent()
          .catch(() => null);
        throw new Error(`${String(error)}; the uploads part says: ${String(tray)}`);
      },
    );
    await waitUntil('three cuts', () => proxy.cuts.length === 3, 6 * 60_000).catch(
      (error: unknown) => {
        throw new Error(`${String(error)}: ${progress()}`);
      },
    );
    let message = await newestMessage(api.view, leg.conversationId);
    await waitUntil(
      'the message with the file, scanned clean',
      async () => {
        message = await newestMessage(api.view, leg.conversationId);
        return (
          message?.body === caption &&
          message.attachments?.length === 1 &&
          message.attachments[0]?.state === 'ATTACHMENT_STATE_CLEAN'
        );
      },
      3 * 60_000,
    );
    const finishedAt = Date.now();
    const row = messageRows(leg.page, t, caption);
    await row.getByText(t.fileView('clean')).first().waitFor({ timeout: 30_000 });
    // Everything the client sent is in; the count is closed only now.
    await sleep(2000);
    const clientBytes = proxy.clientBytes() - clientBytesBefore;

    const uploadId = proxy.parts.find((p) => p.at >= chosenAt)?.uploadId ?? '';
    const parts = partSummary(proxy, uploadId);
    const partCount = Math.ceil(FILE_BYTES / PART_BYTES);
    const history = await api.view.get<{
      messages: { id: string; body?: string; attachments?: { name: string; size: string }[] }[];
    }>(`/api/v1/conversations/${leg.conversationId}/messages?limit=50`);
    const carrying = history.messages.filter((m) =>
      m.attachments?.some((a) => a.name === FILE_NAME && m.body === caption),
    );
    const onShare = filesOfSize(rig.share, FILE_BYTES, chosenAt);
    const shareSha =
      onShare.length === 1 && onShare[0] !== undefined ? await fileSha256(onShare[0]) : '';
    const completes = proxy.completes.filter((c) => c.uploadId === uploadId);
    const cuts = proxy.cuts.map((c) => ({
      place: c.place,
      silent: c.silent,
      nodeSocketsKept: c.nodeSocketsKept,
      seconds: c.endedAt === undefined ? null : (c.endedAt - c.at) / 1000,
      socketsDestroyed: c.socketsDestroyed,
      refusedWhileDown: c.refused,
      part: c.part,
      partBytesReceived: c.partBytesReceived,
      nodeStatus: c.nodeStatus,
    }));
    const silent = cutMode() === 'silent' ? silentSummary(rig, proxy, uploadId) : undefined;
    const result = {
      conditions,
      surface: leg.surface,
      cutMode: cutMode(),
      silent,
      fileBytes: FILE_BYTES,
      partBytes: PART_BYTES,
      parts: partCount,
      limitBytes: FILE_BYTES + 2 * PART_BYTES,
      partBodyBytesAtProxy: parts.bodyBytes,
      clientBytesAtProxy: clientBytes,
      partAttempts: parts.attempts,
      cutAttempts: parts.cutAttempts,
      acceptedPerPart: Object.fromEntries(parts.accepted),
      deliveredPerPart: Object.fromEntries(parts.delivered),
      completes: completes.map((c) => ({ nodeStatus: c.nodeStatus, delivered: c.delivered })),
      cuts,
      sourceSha256: sourceSha,
      shareSha256: shareSha,
      filesOfThatSizeOnShare: onShare.length,
      messagesCarryingTheFile: carrying.length,
      newMessage: message?.id !== before?.id,
      attachmentState: message?.attachments?.[0]?.state,
      attachmentSize: message?.attachments?.[0]?.size,
      secondsChosenToClean: (finishedAt - chosenAt) / 1000,
    };
    ctx.log(JSON.stringify(result));

    expect(uploadId !== '', 'no part reached the proxy');
    expect(
      cuts.map((c) => c.place).join(',') === 'mid-part,between-parts,complete',
      `cuts ${JSON.stringify(cuts)}`,
    );
    for (const c of cuts)
      expect(
        c.socketsDestroyed > 0 && c.seconds !== null && c.seconds >= cutMs / 1000 - 0.5,
        `a cut was not real: ${JSON.stringify(c)}`,
      );
    expect(
      cuts.some((c) => c.refusedWhileDown > 0),
      'the client never tried while the network was cut',
    );
    const mid = cuts[0];
    expect(
      mid?.partBytesReceived !== undefined &&
        mid.partBytesReceived >= PART_BYTES / 2 &&
        mid.partBytesReceived < PART_BYTES,
      `the mid-part cut did not fall inside a part: ${JSON.stringify(mid)}`,
    );
    expect(cuts[2]?.nodeStatus === 200, `the node did not complete before the third cut`);
    expect(
      parts.bodyBytes <= FILE_BYTES + 2 * PART_BYTES,
      `part bytes ${String(parts.bodyBytes)} over the file plus two parts`,
    );
    // Counted from the node's answers, not from what reached the client: a part the node took whose answer was lost
    // and that was then sent again counts twice here.
    const twice = [...parts.accepted].filter(([, n]) => n !== 1);
    expect(
      parts.accepted.size === partCount && twice.length === 0,
      `parts the node accepted: ${JSON.stringify(Object.fromEntries(parts.accepted))}`,
    );
    expect(
      completes.length >= 2 &&
        completes.at(-1)?.nodeStatus === 200 &&
        completes.at(-1)?.delivered === true,
      `completion requests ${JSON.stringify(result.completes)}`,
    );
    if (silent !== undefined) {
      // What the node's stall rule gives (docs/protocol.md "Durgun parça"): the request of the part cut half way is
      // ended by the node, so the client's resend of that part is let through its gate and accepted well before
      // anything else would have freed it.
      const bound = silentAcceptBoundMs(cutMs);
      expect(
        silent.stalledParts >= 1,
        `the node logged no stalled part (event 4012): ${JSON.stringify(silent)}`,
      );
      expect(
        silent.firstEndedMs !== null && silent.firstEndedMs <= STALL_MS + 15_000,
        `the node did not end the part cut half way after its stall limit: ${JSON.stringify(silent)}`,
      );
      expect(
        silent.resendAcceptedMs !== null && silent.resendAcceptedMs <= bound,
        `the cut part's resend was accepted ${String(silent.resendAcceptedMs)} ms after the cut (bound ${String(bound)} ms): ${JSON.stringify(silent)}`,
      );
    }
    expect(onShare.length === 1 && shareSha === sourceSha, 'the file on the share differs');
    expect(carrying.length === 1, `${String(carrying.length)} messages carry the file`);
    expect(message?.attachments?.[0]?.size === String(FILE_BYTES), 'the attachment size differs');
    return result;
  } finally {
    proxy.plan = null;
    await api.dispose();
    rmSync(source, { force: true });
  }
}

/** The desktop leg: the shell's test build, its traffic through the proxy. */
export async function cutDesktop(ctx: Context): Promise<Record<string, unknown>> {
  const { rig } = ctx;
  const [uploader, other] = CUT_PEOPLE.desktop;
  const proxy = await startCutProxy();
  const port = await freePort();
  try {
    const peer = await who(rig, other);
    return await withShell(
      {
        name: 'cut-desktop',
        data: join(ctx.out, 'shell'),
        args: shellArgs(rig, port, proxyArgs(proxy.port)),
      },
      async (shell) => {
        const person = await inShell(rig, shell, port, uploader);
        const conversationId = await startDirectChat(
          person.page,
          await textsOf(person.page),
          peer.displayName,
        );
        expect(proxy.clientBytes() > 0, 'the shell did not use the proxy');
        const result = await upload(
          ctx,
          proxy,
          { surface: 'desktop', page: person.page, conversationId },
          uploader,
        );
        person.guard.check();
        await person.browser.close();
        return result;
      },
    );
  } finally {
    await proxy.close();
    rmSync(join(ctx.out, 'shell'), { recursive: true, force: true });
  }
}

/** The web leg: the installed Edge, headless, its traffic through the same kind of proxy. */
export async function cutWeb(ctx: Context): Promise<Record<string, unknown>> {
  const { rig } = ctx;
  const [uploader, other] = CUT_PEOPLE.web;
  const proxy = await startCutProxy();
  const profile = join(ctx.out, 'edge');
  try {
    const peer = await who(rig, other);
    const person = await edgePerson(rig, uploader, profile, proxy.port);
    try {
      const conversationId = await startDirectChat(
        person.page,
        await textsOf(person.page),
        peer.displayName,
      );
      expect(proxy.clientBytes() > 0, 'the browser did not use the proxy');
      const result = await upload(
        ctx,
        proxy,
        { surface: 'web', page: person.page, conversationId },
        uploader,
      );
      person.guard.check();
      return result;
    } finally {
      await person.close();
    }
  } finally {
    await proxy.close();
    rmSync(profile, { recursive: true, force: true });
  }
}
