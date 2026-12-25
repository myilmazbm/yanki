// The people of the product flows (flows.ts, cut.ts): a seeded user in the shell, or in the installed Microsoft Edge
// (the other end of a conversation, and the cut flow's web leg). Both are signed in the way the web end-to-end flows
// sign in (the seeded session as a cookie; no sign-in form: rig.ts), and both pages carry the web flows' guard: a
// content security policy violation, an uncaught page error or an ICE server beyond loopback fails the flow.
import { mkdirSync } from 'node:fs';
import { chromium, request } from 'playwright-core';
import type { Browser, BrowserContext, Page } from 'playwright-core';
import { serverView } from '../../web/e2e/flows/fixtures.ts';
import type { ServerView } from '../../web/e2e/flows/fixtures.ts';
import { texts } from '../../web/e2e/flows/text.ts';
import type { Texts } from '../../web/e2e/flows/text.ts';
import { outsideIceServers, watchIceServers } from '../../web/e2e/rig/ice-guard.ts';
import { SESSION_COOKIE, SESSION_HOURS } from './rig.ts';
import type { Rig } from './rig.ts';
import { attach, Failure } from './lib.ts';
import type { Shell } from './lib.ts';

/** Who a seeded user is, from the node (`/api/v1/auth/session`). */
export interface Who {
  readonly ordinal: number;
  readonly userId: string;
  readonly displayName: string;
}

export async function who(rig: Rig, ordinal: number): Promise<Who> {
  const r = await rig.api(ordinal, '/api/v1/auth/session');
  const body = r.body as { userId?: string; displayName?: string };
  if (r.status !== 200 || body.userId === undefined || body.displayName === undefined)
    throw new Failure(`no session for user ${String(ordinal)}: ${String(r.status)}`);
  return { ordinal, userId: body.userId, displayName: body.displayName };
}

/** The web flows' server view of a seeded user (the HTTP API with the user's token), straight at the node. */
export async function serverAs(
  rig: Rig,
  ordinal: number,
): Promise<{ view: ServerView; dispose: () => Promise<void> }> {
  const context = await request.newContext({
    baseURL: rig.nodeUrl,
    extraHTTPHeaders: { Authorization: `Bearer ${rig.token(ordinal)}` },
  });
  return { view: serverView(context), dispose: () => context.dispose() };
}

/**
 * The texts the flows find elements by: the application's own catalogs in the page's language (the shell's WebView2
 * follows the machine's language; the flows' Edge is Turkish).
 */
export async function textsOf(page: Page): Promise<Texts> {
  const lang = await page.evaluate(() => document.documentElement.lang);
  return texts(lang.startsWith('en') ? 'en' : 'tr');
}

/** The seeded session as the browser cookie (host-only, Secure; loopback is a secure context). */
export async function signIn(context: BrowserContext, rig: Rig, ordinal: number): Promise<void> {
  await context.addCookies([
    {
      name: SESSION_COOKIE,
      value: rig.token(ordinal),
      domain: new URL(rig.front.origin).hostname,
      path: '/',
      httpOnly: true,
      secure: true,
      sameSite: 'Lax',
      expires: Math.floor(Date.now() / 1000) + (SESSION_HOURS - 1) * 3600,
    },
  ]);
}

/** What the guard saw: policy violations and uncaught errors of every page of the context. */
export interface Guard {
  readonly violations: string[];
  readonly pageErrors: string[];
  check(): void;
}

/**
 * The web flows' guard (e2e/flows/fixtures.ts), for a context the harness did not create: documents loaded from now
 * on report their violations through a binding, and every page's uncaught errors are kept.
 */
export async function guard(context: BrowserContext): Promise<Guard> {
  const state = { violations: [] as string[], pageErrors: [] as string[] };
  await context.exposeBinding('__yankiE2eViolation', (_source, text: string) => {
    state.violations.push(text);
  });
  await context.addInitScript(() => {
    document.addEventListener('securitypolicyviolation', (event) => {
      void (
        window as unknown as { __yankiE2eViolation: (text: string) => Promise<void> }
      ).__yankiE2eViolation(`${event.effectiveDirective} ${event.blockedURI}`);
    });
  });
  const iceServers: string[] = [];
  await watchIceServers(context, iceServers);
  const watch = (page: Page) => {
    page.on('pageerror', (error) => state.pageErrors.push(error.message));
  };
  for (const page of context.pages()) watch(page);
  context.on('page', watch);
  return {
    ...state,
    check() {
      if (state.violations.length > 0)
        throw new Failure(`content security policy violations: ${state.violations.join('; ')}`);
      if (state.pageErrors.length > 0)
        throw new Failure(`uncaught page errors: ${state.pageErrors.join('; ')}`);
      const outside = outsideIceServers(iceServers);
      if (outside.length > 0)
        throw new Failure(`ICE servers beyond loopback: ${outside.join(', ')}`);
    },
  };
}

export interface ShellPerson {
  readonly who: Who;
  readonly shell: Shell;
  readonly browser: Browser;
  readonly context: BrowserContext;
  readonly page: Page;
  readonly guard: Guard;
}

/** The shell's arguments for a run of the product flows: the node's front as the installed address, a DevTools port. */
export function shellArgs(rig: Rig, port: number, extra: readonly string[] = []): string[] {
  return [
    '--test-installed-url',
    `${rig.front.origin}/`,
    '--test-debug-port',
    String(port),
    ...extra,
  ];
}

/** The shell's arguments that send its whole traffic through `proxy`, loopback included (README, proxy resolver). */
export function proxyArgs(proxy: number): string[] {
  return [
    '--test-own-proxy-resolver',
    '--test-proxy-server',
    `127.0.0.1:${String(proxy)}`,
    '--test-proxy-bypass',
    '<-loopback>',
  ];
}

/**
 * Attaches to a running shell whose origin is pinned, puts the guard on and (`ordinal`) signs the seeded user in;
 * then loads `path` so the guard sees the document from its start. `signedIn`: the profile already holds the cookie.
 */
export async function inShell(
  rig: Rig,
  shell: Shell,
  port: number,
  ordinal: number,
  options: { path?: string; signedIn?: boolean } = {},
): Promise<ShellPerson> {
  await shell.waitFor('bridge.granted', () => true, 60_000);
  const { browser, context, page } = await attach(port, rig.front.origin);
  const g = await guard(context);
  if (options.signedIn !== true) await signIn(context, rig, ordinal);
  const mark = Date.now();
  await page.goto(`${rig.front.origin}${options.path ?? '/'}`);
  await shell.waitFor('bridge.hello', (e) => e.t >= mark, 30_000);
  return { who: await who(rig, ordinal), shell, browser, context, page, guard: g };
}

export interface EdgePerson {
  readonly who: Who;
  readonly context: BrowserContext;
  readonly page: Page;
  readonly guard: Guard;
  close(): Promise<void>;
}

/**
 * A seeded user in the installed Edge (headless, its profile under `profile`; no browser is downloaded). `proxy`: every
 * request goes through that forward proxy, loopback included (the cut flow's web leg).
 */
export async function edgePerson(
  rig: Rig,
  ordinal: number,
  profile: string,
  proxy?: number,
): Promise<EdgePerson> {
  mkdirSync(profile, { recursive: true });
  const context = await chromium.launchPersistentContext(profile, {
    channel: 'msedge',
    headless: true,
    viewport: { width: 1280, height: 800 },
    locale: 'tr-TR',
    timezoneId: 'Europe/Istanbul',
    ...(proxy === undefined
      ? {}
      : {
          proxy: { server: `http://127.0.0.1:${String(proxy)}` },
          // Loopback through the proxy too: Chromium bypasses it for loopback unless told otherwise.
          args: ['--proxy-bypass-list=<-loopback>'],
        }),
  });
  try {
    const g = await guard(context);
    await signIn(context, rig, ordinal);
    const page = context.pages()[0] ?? (await context.newPage());
    await page.goto(`${rig.front.origin}/`);
    return {
      who: await who(rig, ordinal),
      context,
      page,
      guard: g,
      close: () => context.close(),
    };
  } catch (error) {
    await context.close();
    throw error;
  }
}
