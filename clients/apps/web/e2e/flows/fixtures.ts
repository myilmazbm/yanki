// The flows' fixtures: people (a browser context each, signed in with a seeded session cookie),
// the server's view (the HTTP API with the same user's token), and the guard every page carries:
// the production content security policy is on every document, and a violation or an uncaught
// page error fails the flow.
import { rmSync, writeFileSync } from 'node:fs';
import { expect, test as base } from '@playwright/test';
import type {
  APIRequestContext,
  APIResponse,
  Browser,
  BrowserContext,
  Page,
  TestInfo,
  WebSocket,
} from '@playwright/test';
import type { Locale } from '@yanki/i18n';
import { deviceLines, recordDevices } from '../rig/device-record.ts';
import type { DeviceEvent } from '../rig/device-record.ts';
import { outsideIceServers, watchIceServers } from '../rig/ice-guard.ts';
import { mediaRig } from '../rig/media.ts';
import type { MediaRigInfo } from '../rig/media.ts';
import type { RigInfo } from '../rig/rig-info.ts';
import { markFailed, readState } from '../rig/run-state.ts';
import { readRigInfo, SESSION_COOKIE, sessionToken } from '../rig/rig-info.ts';
import { reportTabLocks } from './tab-lock-report.ts';

export { expect };

export interface PersonOptions {
  readonly locale?: Locale;
  readonly colorScheme?: 'light' | 'dark';
  /**
   * The person's connection can be cut (`cut`, `restore`): the app's WebSocket goes through a
   * Playwright route that forwards it to the node unchanged until it is cut. The person's context
   * is then in a browser process of its own: a cut never reaches another person's page.
   */
  readonly cuttable?: boolean;
  /**
   * Which node the person uses: the product's (`yanki.exe`, default), the test node, whose fake
   * scanner gives files a verdict (`rig/global-setup.ts`; its own database, the same seeded users),
   * or the node with real media (`rig/media.ts`: LiveKit behind it, started on first use; its own
   * database, the same seeded users). A `media` person's context is in the browser with fake
   * devices (`MEDIA_BROWSER_ARGS`) and has the camera and the microphone allowed for the page.
   */
  readonly node?: NodeChoice;
}

export type NodeChoice = 'product' | 'test' | 'media';

/**
 * The browser of the `media` people: the rig's installed Edge, headless as the others, with
 * Chromium's fake camera and microphone, muted, and loopback allowed in WebRTC (LiveKit announces
 * only 127.0.0.1, docs/spike-media.md section 1). Not `--use-fake-ui-for-media-stream`: the
 * camera and the microphone are allowed per context instead, so a screen capture would get no
 * automatic yes (no screen of this machine is ever shared). Notifications are not allowed.
 */
export const MEDIA_BROWSER_ARGS = [
  '--use-fake-device-for-media-stream',
  '--mute-audio',
  '--allow-loopback-in-peer-connection',
] as const;

/**
 * How a run's browsers draw. The flows' draw in software (`--disable-gpu`), as on the CI runners, which have no
 * graphics processor: while the Windows session is locked, the browser's capture process dies in the display
 * driver about a second after a camera opens, unless the graphics processor is off (../README.md). A
 * measurement keeps the graphics path it was recorded with: the long forms (rig/long.config.ts) ask for `hardware`,
 * and the desktop harness's measurements take `MEDIA_BROWSER_ARGS` alone. Not a `--disable-features` switch:
 * Chromium honours only the last one, and Playwright passes its own.
 */
export type Drawing = 'software' | 'hardware';

export const drawingArgs = (drawing: Drawing): readonly string[] =>
  drawing === 'software' ? ['--disable-gpu'] : [];

export interface Person {
  readonly ordinal: number;
  readonly userId: string;
  readonly displayName: string;
  readonly sessionId: string;
  readonly locale: Locale;
  readonly context: BrowserContext;
  /** The first tab, already on the app. */
  readonly page: Page;
  /** Another tab of the same browser profile, opened at `path`. */
  newTab(path?: string): Promise<Page>;
  /** The server's view with this person's session (`Authorization: Bearer`). */
  readonly api: ServerView;
  /** WebSockets of this person's tabs that are open now (of `tab` only, when given). */
  openSockets(tab?: Page): number;
  /**
   * Cuts the connection like a lost network (`cuttable` people only): the open WebSockets close
   * abnormally, new ones fail, the browser reports itself offline and HTTP fails.
   */
  cut(): Promise<void>;
  /**
   * From now on nothing the node sends reaches the page (`cuttable` people only): a frame the
   * page sends still arrives, its answer is lost, as when the network fails mid-request. HTTP too:
   * a request reaches the node and its answer is lost (otherwise the app's own reconciliation over
   * HTTP, the loss audit's fill, learns what the lost frames said). Ends with `cut`.
   */
  deafen(): void;
  /**
   * From now on the person's sockets pass nothing either way (`cuttable` people only): frames wait
   * in the rig, as on a connection that stalled; `restore` lets them go in order. A frame the page
   * sent on a socket that closed meanwhile never reaches the node.
   */
  hold(): void;
  /** Ends the cut, the deafness or the hold: the app reconnects by itself. */
  restore(): Promise<void>;
}

export interface ServerView {
  get<T>(path: string): Promise<T>;
  /** A JSON write; fails unless the answer is 2xx. */
  post<T>(path: string, body: unknown): Promise<T>;
  /** Status only (a request that must fail, or a write). */
  status(method: 'GET' | 'POST' | 'PUT' | 'DELETE', path: string, body?: unknown): Promise<number>;
  /** The whole answer (a file's bytes and headers, a refusal's body). */
  fetch(
    method: 'GET' | 'POST' | 'PUT' | 'DELETE',
    path: string,
    body?: unknown,
  ): Promise<APIResponse>;
}

interface Guard {
  readonly violations: string[];
  readonly pageErrors: string[];
  readonly policyProblems: string[];
  /** The ICE servers of the pages' peer connections: all on loopback (rig/ice-guard.ts). */
  readonly iceServers: string[];
  /** Uncaught page errors matching these are expected by the flow (a missing lazy part). */
  readonly allowed: RegExp[];
  /** What the pages did with their devices, told only when the flow fails (rig/device-record.ts). */
  readonly devices: DeviceEvent[];
}

/** The production policy's script rule (server/src/Yanki.Server/Hosting/SecurityHeaders.cs). */
const SCRIPT_RULE = "script-src 'self';";

/** The server's view over a request context that carries a session (also the desktop harness's, harness/people.ts). */
export function serverView(request: APIRequestContext): ServerView {
  return {
    async get<T>(path: string): Promise<T> {
      const response = await request.get(path);
      if (!response.ok()) throw new Error(`GET ${path}: ${String(response.status())}`);
      return (await response.json()) as T;
    },
    async post<T>(path: string, body: unknown): Promise<T> {
      const response = await request.post(path, { data: body });
      if (!response.ok()) throw new Error(`POST ${path}: ${String(response.status())}`);
      return (await response.json()) as T;
    },
    async status(method, path, body) {
      const response = await request.fetch(path, {
        method,
        ...(body === undefined ? {} : { data: body }),
      });
      return response.status();
    },
    fetch: (method, path, body) =>
      request.fetch(path, { method, ...(body === undefined ? {} : { data: body }) }),
  };
}

async function guard(context: BrowserContext, state: Guard, who: string): Promise<void> {
  // A binding survives navigations and is not subject to the page's policy.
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
  await watchIceServers(context, state.iceServers);
  await recordDevices(context, who, state.devices);
  const watch = (page: Page) => {
    page.on('pageerror', (error) => {
      if (!state.allowed.some((pattern) => pattern.test(error.message)))
        state.pageErrors.push(error.message);
    });
    page.on('response', (response) => {
      const request = response.request();
      if (!request.isNavigationRequest() || request.frame() !== page.mainFrame()) return;
      if (response.headers()['content-type']?.startsWith('text/html') !== true) return;
      const policy = response.headers()['content-security-policy'] ?? '';
      if (!policy.includes(SCRIPT_RULE) || policy.includes('unsafe-eval'))
        state.policyProblems.push(`${new URL(response.url()).pathname}: ${policy || 'no policy'}`);
    });
  };
  context.on('page', watch);
  // The sign-in page tries Windows sign-in silently (POST /api/v1/auth/negotiate) and the node
  // answers with a `WWW-Authenticate: Negotiate` challenge. A browser that cannot answer it by
  // itself (a machine outside a domain, an address outside the intranet zone) asks the person at
  // the screen, and Edge does so with the operating system's credential window even when it runs
  // headless. No flow signs in through Negotiate (there is no directory here: lab-signin.md), so
  // the flows' browsers get the refusal without the challenge and nothing can open on the desktop
  // of whoever runs the suite.
  await context.route('**/api/v1/auth/negotiate', (route) => route.fulfill({ status: 401 }));
}

/**
 * After a failed flow: what its pages did with their devices, as `[e2e]` lines and as an attachment
 * (nothing when no page used one), and a mark for the run's teardown to keep the media server's log.
 */
async function reportFailure(testInfo: TestInfo, state: Guard): Promise<void> {
  markFailed(readRigInfo().runDir);
  const lines = deviceLines(state.devices);
  if (lines.length === 0) return;
  for (const line of lines) console.info(`[e2e] devices before the failure: ${line}`);
  await testInfo.attach('devices', { body: lines.join('\n'), contentType: 'text/plain' });
}

/**
 * The test node's verdict hold (`server/tools/Yanki.TestNode`): while held, its fake scanner gives
 * no verdict, so a file stays "scanning" until `release`. Released after every flow whatever its
 * end (and the test node lets a forgotten hold go by itself after a minute).
 */
export interface Verdicts {
  hold(): void;
  release(): void;
}

interface Fixtures {
  rig: RigInfo;
  verdicts: Verdicts;
  /** The policy and error guard of every context the flow opens; checked when the flow ends. */
  pageGuard: Guard;
  /** Signs a seeded user in, in a context of their own. */
  person: (ordinal: number, options?: PersonOptions) => Promise<Person>;
  /** Two people at once, each in a context of their own. */
  pair: (ordinals: readonly [number, number], options?: PersonOptions) => Promise<[Person, Person]>;
  /** Uncaught page errors a flow expects (call before they happen). */
  allowPageErrors: (pattern: RegExp) => void;
  /** A browser context with no session (the sign-in page). */
  stranger: () => Promise<Page>;
  /** The server's view of a seeded user without a browser (the administrator's calls). */
  serverAs: (ordinal: number, node?: NodeChoice) => Promise<ServerView>;
}

/** The run's media part and its browser, each started on first use (rig/media.ts). */
export interface MediaAccess {
  /** The node with real media; fails the flow with the reason when the media part cannot start. */
  node(): Promise<Exclude<MediaRigInfo, { error: string }>>;
  /** The browser with fake devices (`MEDIA_BROWSER_ARGS`). */
  browser(): Promise<Browser>;
}

/** The option a configuration may set (rig/long.config.ts); every browser of a run follows it. */
export interface DrawingOption {
  drawing: Drawing;
}

interface WorkerFixtures extends DrawingOption {
  media: MediaAccess;
}

/** The origin of the node a person or a server view uses. */
async function nodeUrl(
  rig: RigInfo,
  media: MediaAccess,
  node: NodeChoice = 'product',
): Promise<string> {
  if (node === 'test') return rig.testNodeUrl;
  if (node === 'media') return (await media.node()).nodeUrl;
  return rig.baseUrl;
}

// A fixture hands its value on through its second argument; it is named `provide` here, not
// Playwright's usual `use`, which the React hooks lint rules would take for React's `use`.
export const test = base.extend<Fixtures, WorkerFixtures>({
  drawing: ['software', { scope: 'worker', option: true }],
  // The rig's first browser (people of the other nodes, strangers).
  launchOptions: [
    async ({ drawing, launchOptions }, provide) => {
      await provide({
        ...launchOptions,
        args: [...(launchOptions.args ?? []), ...drawingArgs(drawing)],
      });
    },
    { scope: 'worker' },
  ],
  // eslint-disable-next-line no-empty-pattern -- Playwright's fixture signature
  rig: async ({}, provide) => {
    await provide(readRigInfo());
  },
  media: [
    async ({ playwright, drawing }, provide) => {
      let node: Promise<Exclude<MediaRigInfo, { error: string }>> | undefined;
      let browser: Promise<Browser> | undefined;
      await provide({
        node: () =>
          (node ??= mediaRig(readRigInfo(), (line) => {
            console.info(`[e2e] ${line}`);
          }).then((info) => {
            if ('error' in info) throw new Error(`the media part could not start: ${info.error}`);
            return info;
          })).then((info) => ({
            ...info,
            // A flow may restart the run's LiveKit (flows/calls-restart.flow.ts): its process now.
            liveKitPid: readState(readRigInfo().runDir)?.liveKitPid ?? info.liveKitPid,
          })),
        browser: () =>
          (browser ??= playwright.chromium.launch({
            channel: 'msedge',
            headless: true,
            args: [...MEDIA_BROWSER_ARGS, ...drawingArgs(drawing)],
          })),
      });
      // LiveKit and the media node stay for the run (a later worker uses them); the browser is
      // this worker's.
      if (browser !== undefined) await (await browser).close();
    },
    { scope: 'worker' },
  ],
  verdicts: [
    async ({ rig }, provide) => {
      const release = () => {
        rmSync(rig.scanHoldFile, { force: true });
      };
      try {
        await provide({
          hold: () => {
            writeFileSync(rig.scanHoldFile, 'held by a flow');
          },
          release,
        });
      } finally {
        release();
      }
    },
    // Every flow: a hold one flow left can never hold the verdicts of the next.
    { auto: true },
  ],
  // eslint-disable-next-line no-empty-pattern -- Playwright's fixture signature
  pageGuard: async ({}, provide, testInfo) => {
    const state: Guard = {
      violations: [],
      pageErrors: [],
      policyProblems: [],
      iceServers: [],
      allowed: [],
      devices: [],
    };
    await provide(state);
    let clean = false;
    try {
      expect(state.policyProblems, 'every document carries the production policy').toEqual([]);
      expect(state.violations, 'no content security policy violation').toEqual([]);
      expect(state.pageErrors, 'no uncaught page error').toEqual([]);
      expect(outsideIceServers(state.iceServers), 'no ICE server beyond loopback').toEqual([]);
      clean = true;
    } finally {
      if (!clean || testInfo.status !== testInfo.expectedStatus)
        await reportFailure(testInfo, state);
    }
  },
  allowPageErrors: async ({ pageGuard }, provide) => {
    await provide((pattern) => {
      pageGuard.allowed.push(pattern);
    });
  },
  person: async ({ browser, rig, playwright, pageGuard, media, drawing }, provide, testInfo) => {
    const opened: (() => Promise<void>)[] = [];
    const contexts: BrowserContext[] = [];
    await provide(async (ordinal, options = {}) => {
      const token = sessionToken(ordinal);
      const withMedia = options.node === 'media';
      const baseUrl = await nodeUrl(rig, media, options.node);
      // A cuttable person has a browser process of their own (m5-calls-peer-cut): the cut's
      // offline switch acts on one context, but in a browser process shared with other people's
      // pages it stalled their connections too, for up to tens of seconds.
      const own =
        options.cuttable === true
          ? await playwright.chromium.launch({
              channel: 'msedge',
              headless: true,
              args: [...(withMedia ? MEDIA_BROWSER_ARGS : []), ...drawingArgs(drawing)],
            })
          : undefined;
      if (own !== undefined) opened.push(() => own.close());
      const request = await playwright.request.newContext({
        baseURL: baseUrl,
        extraHTTPHeaders: { Authorization: `Bearer ${token}` },
      });
      opened.push(() => request.dispose());
      const locale = options.locale ?? 'tr';
      const context = await (own ?? (withMedia ? await media.browser() : browser)).newContext({
        baseURL: baseUrl,
        locale: locale === 'tr' ? 'tr-TR' : 'en-US',
        colorScheme: options.colorScheme ?? 'light',
        ...(withMedia ? { permissions: ['camera', 'microphone'] } : {}),
      });
      opened.push(() => context.close());
      contexts.push(context);
      await guard(context, pageGuard, `person ${String(ordinal)}`);
      let cutOff = false;
      let deaf = false;
      let held = false;
      // Frames a hold keeps, in the order they came (both directions, every socket).
      const waiting: (() => void)[] = [];
      const pass = (go: () => void) => {
        if (held) waiting.push(go);
        else go();
      };
      const routed: { close: () => Promise<void> }[] = [];
      if (options.cuttable === true) {
        // While deaf, the node's HTTP answers are lost as its frames are (`deafen`).
        await context.route(
          (url) => url.pathname.startsWith('/api/'),
          async (route) => {
            if (!deaf) {
              await route.fallback();
              return;
            }
            await route.fetch().catch(() => undefined);
            await route.abort('failed');
          },
        );
        await context.routeWebSocket(
          (url) => url.pathname === '/ws',
          async (route) => {
            if (cutOff) {
              await route.close({ code: 1006, reason: '' });
              return;
            }
            const server = route.connectToServer();
            // Forwarded by hand so the node's frames can be held back (`deafen`).
            route.onMessage((message) => {
              pass(() => {
                server.send(message);
              });
            });
            server.onMessage((message) => {
              if (!deaf)
                pass(() => {
                  route.send(message);
                });
            });
            routed.push({
              close: async () => {
                await server.close();
                await route.close({ code: 1006, reason: '' });
              },
            });
          },
        );
      }
      // Each open socket with the tab it belongs to.
      const sockets = new Map<WebSocket, Page>();
      context.on('page', (tab) =>
        tab.on('websocket', (socket) => {
          sockets.set(socket, tab);
          socket.on('close', () => sockets.delete(socket));
        }),
      );
      await context.addCookies([
        {
          name: SESSION_COOKIE,
          value: token,
          // Host-only on the node's host (a `url` with a Secure cookie over http is refused by
          // the protocol; the browser still sends it to 127.0.0.1, a secure context).
          domain: new URL(baseUrl).hostname,
          path: '/',
          httpOnly: true,
          secure: true,
          sameSite: 'Lax',
        },
      ]);
      const api = serverView(request);
      const session = await api.get<{ userId: string; displayName: string; sessionId: string }>(
        '/api/v1/auth/session',
      );
      const page = await context.newPage();
      await page.goto('/');
      return {
        ordinal,
        userId: session.userId,
        displayName: session.displayName,
        sessionId: session.sessionId,
        locale,
        context,
        page,
        api,
        openSockets: (tab?: Page) =>
          tab === undefined
            ? sockets.size
            : [...sockets.values()].filter((owner) => owner === tab).length,
        async cut() {
          if (options.cuttable !== true) throw new Error('person was not made cuttable');
          cutOff = true;
          await context.setOffline(true);
          for (const socket of routed.splice(0)) await socket.close();
        },
        deafen() {
          if (options.cuttable !== true) throw new Error('person was not made cuttable');
          deaf = true;
        },
        hold() {
          if (options.cuttable !== true) throw new Error('person was not made cuttable');
          held = true;
        },
        async restore() {
          cutOff = false;
          deaf = false;
          held = false;
          for (const go of waiting.splice(0)) {
            try {
              go();
            } catch {
              // The socket closed meanwhile: its frames are gone, as on a real connection.
            }
          }
          await context.setOffline(false);
        },
        async newTab(path = '/') {
          const tab = await context.newPage();
          await tab.goto(path);
          return tab;
        },
      };
    });
    await reportTabLocks(testInfo, contexts);
    // Last opened first: a context closes before its browser.
    for (const close of opened.reverse()) await close();
  },
  pair: async ({ person }, provide) => {
    await provide(async ([first, second], options) =>
      Promise.all([person(first, options), person(second, options)]),
    );
  },
  serverAs: async ({ playwright, rig, media }, provide) => {
    const requests: APIRequestContext[] = [];
    await provide(async (ordinal, node = 'product') => {
      const request = await playwright.request.newContext({
        baseURL: await nodeUrl(rig, media, node),
        extraHTTPHeaders: { Authorization: `Bearer ${sessionToken(ordinal)}` },
      });
      requests.push(request);
      return serverView(request);
    });
    for (const request of requests) await request.dispose();
  },
  stranger: async ({ browser, rig, pageGuard }, provide, testInfo) => {
    const contexts: BrowserContext[] = [];
    await provide(async () => {
      const context = await browser.newContext({ baseURL: rig.baseUrl, locale: 'tr-TR' });
      contexts.push(context);
      await guard(context, pageGuard, 'stranger');
      return context.newPage();
    });
    await reportTabLocks(testInfo, contexts);
    for (const context of contexts) await context.close();
  },
});
