// The people of the measurements: a seeded user in the installed Edge (headless, fake devices, muted) or in the
// shell's test build (hidden, then shown off every screen without activation; fake devices, muted; camera and
// microphone granted by the shell's own handler). Both carry the probe (probe.ts) in every document. This file starts
// browsers and shells; it decides nothing about media.
import { mkdirSync, rmSync } from 'node:fs';
import { join } from 'node:path';
import { chromium } from 'playwright-core';
import type { Browser, BrowserContext, Page } from 'playwright-core';
import { MEDIA_BROWSER_ARGS } from '../../../web/e2e/flows/fixtures.ts';
import { texts } from '../../../web/e2e/flows/text.ts';
import type { Texts } from '../../../web/e2e/flows/text.ts';
import { SESSION_COOKIE } from '../../../web/e2e/rig/rig-info.ts';
import { freePort } from '../../../web/e2e/rig/server.ts';
import { CALL_SESSION_HOURS } from '../callrig.ts';
import type { CallRig } from '../callrig.ts';
import { attach, Failure, launchShell, outRoot } from '../lib.ts';
import type { Shell } from '../lib.ts';
import { FAKE_DEVICES } from '../media.ts';
import { guard } from '../people.ts';
import type { Guard } from '../people.ts';
import { PROBE_SCRIPT } from './probe.ts';

export interface Who {
  readonly ordinal: number;
  readonly userId: string;
  readonly displayName: string;
}

export interface Party {
  readonly label: string;
  readonly who: Who;
  readonly page: Page;
  readonly t: Texts;
  readonly guard: Guard;
  /** The shell, when this person is in the shell's test build. */
  readonly shell?: Shell;
  /** The shell's DevTools port (for a connection of our own). */
  readonly port?: number;
  /** The browser connection (the shell's: Playwright over CDP). */
  readonly browser?: Browser;
  readonly context: BrowserContext;
  close(): Promise<void>;
}

/** A fresh folder directly under the run's output folder, short name (a WebView2 profile's path limit). */
export function fresh(name: string): string {
  const path = join(outRoot(), name);
  rmSync(path, { recursive: true, force: true });
  mkdirSync(path, { recursive: true });
  return path;
}

export async function who(rig: CallRig, ordinal: number): Promise<Who> {
  const r = await rig.api(ordinal, '/api/v1/auth/session');
  const body = r.body as { userId?: string; displayName?: string };
  if (r.status !== 200 || body.userId === undefined || body.displayName === undefined)
    throw new Failure(`no session for user ${String(ordinal)}: ${String(r.status)}`);
  return { ordinal, userId: body.userId, displayName: body.displayName };
}

async function signIn(context: BrowserContext, rig: CallRig, ordinal: number): Promise<void> {
  await context.addCookies([
    {
      name: SESSION_COOKIE,
      value: rig.token(ordinal),
      domain: new URL(rig.nodeUrl).hostname,
      path: '/',
      httpOnly: true,
      secure: true,
      sameSite: 'Lax',
      expires: Math.floor(Date.now() / 1000) + (CALL_SESSION_HOURS - 1) * 3600,
    },
  ]);
}

export interface EdgeOptions {
  /** Extra browser switches (the share browser's). */
  readonly args?: readonly string[];
  readonly viewport?: { width: number; height: number };
}

/** A person in their own Edge process (a persistent context: one browser process per person). */
export async function edgeParty(
  rig: CallRig,
  ordinal: number,
  profile: string,
  options: EdgeOptions = {},
): Promise<Party> {
  const context = await chromium.launchPersistentContext(profile, {
    channel: 'msedge',
    headless: true,
    viewport: options.viewport ?? { width: 1280, height: 800 },
    locale: 'tr-TR',
    timezoneId: 'Europe/Istanbul',
    args: [...MEDIA_BROWSER_ARGS, ...(options.args ?? [])],
  });
  try {
    await context.grantPermissions(['camera', 'microphone'], { origin: rig.nodeUrl });
    const g = await guard(context);
    await context.addInitScript(PROBE_SCRIPT);
    await signIn(context, rig, ordinal);
    const page = context.pages()[0] ?? (await context.newPage());
    await page.goto(`${rig.nodeUrl}/`);
    return {
      label: `edge-${String(ordinal)}`,
      who: await who(rig, ordinal),
      page,
      t: texts('tr'),
      guard: g,
      context,
      close: () => context.close().catch(() => undefined),
    };
  } catch (error) {
    await context.close().catch(() => undefined);
    throw error;
  }
}

/**
 * A person in a context of a shared Edge browser (the meeting's publishers: one browser process, one context and
 * renderer per person, as the web flows' media people are).
 */
export async function contextParty(
  browser: Browser,
  rig: CallRig,
  ordinal: number,
  viewport: { width: number; height: number },
): Promise<Party> {
  const context = await browser.newContext({
    viewport,
    locale: 'tr-TR',
    timezoneId: 'Europe/Istanbul',
  });
  try {
    await context.grantPermissions(['camera', 'microphone'], { origin: rig.nodeUrl });
    const g = await guard(context);
    await context.addInitScript(PROBE_SCRIPT);
    await signIn(context, rig, ordinal);
    const page = await context.newPage();
    await page.goto(`${rig.nodeUrl}/`);
    return {
      label: `edge-${String(ordinal)}`,
      who: await who(rig, ordinal),
      page,
      t: texts('tr'),
      guard: g,
      context,
      close: () => context.close().catch(() => undefined),
    };
  } catch (error) {
    await context.close().catch(() => undefined);
    throw error;
  }
}

export interface ShellOptions {
  /** Software drawing (`--disable-gpu` for WebView2); hardware otherwise. */
  readonly software?: boolean;
  /** The window's place and size when shown (off every screen). */
  readonly bounds?: string;
}

/** Off every monitor (presence.ts and call.ts use the same place). */
export const OFF_SCREEN = '20000,20000,1200,800';

/** The person in the shell's test build, signed in, the window shown off-screen without activation. */
export async function shellParty(
  rig: CallRig,
  ordinal: number,
  name: string,
  data: string,
  options: ShellOptions = {},
): Promise<Party> {
  const port = await freePort();
  const shell = await launchShell({
    name,
    data,
    args: [
      '--test-installed-url',
      `${rig.nodeUrl}/`,
      '--test-debug-port',
      String(port),
      ...FAKE_DEVICES,
      '--test-browser-arg',
      '--allow-loopback-in-peer-connection',
      ...(options.software === true ? ['--test-browser-arg', '--disable-gpu'] : []),
    ],
  });
  try {
    await shell.waitFor('bridge.granted', () => true, 60_000);
    const { browser, context, page } = await attach(port, rig.nodeUrl);
    const g = await guard(context);
    await context.addInitScript(PROBE_SCRIPT);
    await signIn(context, rig, ordinal);
    const mark = Date.now();
    await page.goto(`${rig.nodeUrl}/`);
    await shell.waitFor('bridge.hello', (e) => e.t >= mark, 30_000);
    const shownAt = Date.now();
    await shell.second(['--test-bounds', options.bounds ?? OFF_SCREEN]);
    await shell.second(['--test-show']);
    await shell.waitFor('test.shown', (e) => e.t >= shownAt);
    return {
      label: 'shell',
      who: await who(rig, ordinal),
      page,
      t: texts('tr'),
      guard: g,
      shell,
      port,
      browser,
      context,
      close: async () => {
        await browser.close().catch(() => undefined);
        await shell.quit();
      },
    };
  } catch (error) {
    await shell.quit();
    throw error;
  }
}

/**
 * The browser's or WebView2's version and how it draws: GPU compositing on or off (DevTools' SystemInfo, where the
 * connection reaches the browser target) and the renderer WebGL reports in the page ("SwiftShader" is software).
 */
export async function drawing(
  context: BrowserContext,
  page: Page,
  browser?: Browser,
): Promise<{ product: string; gpuCompositing: string | undefined; webglRenderer: string }> {
  const cdp = await context.newCDPSession(page);
  let product = '';
  try {
    product = ((await cdp.send('Browser.getVersion')) as { product: string }).product;
  } finally {
    await cdp.detach().catch(() => undefined);
  }
  let gpuCompositing: string | undefined;
  const owner = browser ?? context.browser() ?? undefined;
  if (owner !== undefined) {
    const b = await owner.newBrowserCDPSession();
    try {
      const info = (await b.send('SystemInfo.getInfo')) as {
        gpu?: { featureStatus?: Record<string, string> };
      };
      gpuCompositing = info.gpu?.featureStatus?.gpu_compositing;
    } finally {
      await b.detach().catch(() => undefined);
    }
  }
  const webglRenderer = await page.evaluate(() => {
    const gl = document.createElement('canvas').getContext('webgl');
    if (gl === null) return 'no WebGL';
    const ext = gl.getExtension('WEBGL_debug_renderer_info');
    return String(gl.getParameter(ext === null ? gl.RENDERER : ext.UNMASKED_RENDERER_WEBGL));
  });
  return { product, gpuCompositing, webglRenderer };
}
