// One person of the pilot: the installed Edge or Chrome, headless, with a browser profile of its
// own that persists across stops, resumes and upgrades (the app's local store, its outbox and its
// settings live there), signed in the way the end-to-end rig signs its people in: the seeded
// session as the session cookie (clients/apps/web/e2e/flows/fixtures.ts). The app's WebSocket
// goes through a route that forwards it unchanged, so the connection can be cut like a lost
// network and given back (the rig's `cuttable` people).
import { createHash } from 'node:crypto';
import { chromium } from 'playwright-core';
import type { BrowserContext, Locator, Page } from 'playwright-core';
import { SESSION_COOKIE, sessionToken } from '../../../apps/web/e2e/rig/rig-info.ts';
import { texts } from '../../../apps/web/e2e/flows/text.ts';
import type { Texts } from '../../../apps/web/e2e/flows/text.ts';
import type { Journal } from './journal.ts';
import { exactly, pageLocale } from './match.ts';
import { readJson, writeJson } from './layout.ts';
import type { BrowserName, PilotPerson } from './layout.ts';

export interface PersonEnvironment {
  readonly baseUrl: string;
  readonly secret: string;
  readonly profileDir: string;
  readonly journal: Journal;
  /** What the person remembers across stops and resumes (failed sends seen and retried). */
  readonly memoryFile: string;
}

/** Keyed by a hash of the message body: no body is written to disk by the rig. */
interface Memory {
  readonly retried: Record<string, number>;
  readonly seen: string[];
}

const HEARTBEAT_MS = 10 * 60_000;

/** A message row's own text (its body paragraph), not its hidden "name, HH:MM" label. */
export async function failedKey(row: Locator): Promise<string> {
  const body = await row
    .getByRole('paragraph')
    .first()
    .innerText({ timeout: 2_000 })
    .catch(() => '');
  const text = body.trim();
  return text === '' ? '' : createHash('sha256').update(text).digest('base64url').slice(0, 22);
}
/** Shorter than the seeded sessions' lifetime (cli.ts, 60 days). */
const COOKIE_DAYS = 30;

export type Language = 'tr' | 'en';

type Lookup = (key: string, ...args: unknown[]) => string;

/**
 * The app's texts in one language, where a key the catalog does not have throws. A catalog
 * answers a missing key with the key itself; the types forbid such a lookup, but the rig runs
 * without them, and a text that moved to another catalog would have the rig look for a control
 * named "editLabel" and find nothing. A key is missing when the source (Turkish) catalog also
 * answers with the key: an English text may equal its key ("edited"), a Turkish one never does.
 */
export function checkedTexts(language: Language): Texts {
  const own = texts(language) as unknown as Record<string, Lookup>;
  const source = texts('tr') as unknown as Record<string, Lookup>;
  const groups = Object.entries(own).map(([group, lookup]): [string, Lookup] => [
    group,
    (key, ...args) => {
      const text = lookup(key, ...args);
      if (text === key && source[group]?.(key, ...args) === key)
        throw new Error(`the app's text catalog '${group}' has no key '${key}'`);
      return text;
    },
  ]);
  return Object.fromEntries(groups) as unknown as Texts;
}

/** The app's texts in both its languages, built once. */
export const CATALOGS: Readonly<Record<Language, Texts>> = {
  tr: checkedTexts('tr'),
  en: checkedTexts('en'),
};

/** The app's navigation rail, named in either language: the app is up and signed in. */
export function appNavigation(page: Page): Locator {
  return page.getByRole('navigation', {
    name: exactly([CATALOGS.tr.shell('navLabel'), CATALOGS.en.shell('navLabel')]),
  });
}

export class Person {
  readonly ordinal: number;
  readonly name: string;
  readonly role: string;
  readonly browser: BrowserName;
  /** The page's language as last read; the scripted clients never change theirs. */
  #language: Language = 'tr';
  protected readonly env: PersonEnvironment;
  protected context: BrowserContext | null = null;
  #page: Page | null = null;
  #cut = false;
  #cutAt: number | null = null;
  #memory: Memory | null = null;
  readonly #routed = new Set<{ close: () => Promise<void> }>();
  #heartbeat: NodeJS.Timeout | null = null;

  constructor(person: PilotPerson, env: PersonEnvironment) {
    this.ordinal = person.ordinal;
    this.name = person.name;
    this.role = person.role;
    this.browser = person.browser ?? 'msedge';
    this.env = env;
  }

  /** The app's texts in the language the page was last seen in (Turkish until one is read). */
  get t(): Texts {
    return CATALOGS[this.#language];
  }

  get language(): Language {
    return this.#language;
  }

  /**
   * Reads the language the page states (`<html lang>`, which the app sets on every change, as a
   * screen reader is told) and follows it. A tab that is not on the app (an error page of the
   * browser, an empty tab) or a page that states no known language leaves the last one.
   */
  protected async followLanguage(): Promise<Language> {
    if (!this.hasPage) return this.#language;
    const page = this.page;
    if (new URL(page.url()).origin !== new URL(this.env.baseUrl).origin) return this.#language;
    const lang = await page
      .locator('html')
      .getAttribute('lang', { timeout: 2_000 })
      .catch(() => null);
    this.#language = pageLocale(lang) ?? this.#language;
    return this.#language;
  }

  get page(): Page {
    if (this.#page === null || this.#page.isClosed()) throw new Error('no open tab');
    return this.#page;
  }

  get hasPage(): boolean {
    return this.#page !== null && !this.#page.isClosed();
  }

  get isCut(): boolean {
    return this.#cut;
  }

  /** When the network was cut (ms), or null. */
  get cutSince(): number | null {
    return this.#cutAt;
  }

  /**
   * Notes each send shown failed ("Gönderilemedi", with its "Yeniden gönder") the first time this
   * person sees it, resolved later or not: the row's "permanent failures met" column.
   */
  protected async noteFailedSends(): Promise<void> {
    if (!this.hasPage) return;
    const rows = this.page.getByRole('article').filter({
      has: this.page.getByRole('button', { name: this.t.timeline('retry'), exact: true }),
    });
    const count = await rows.count().catch(() => 0);
    for (let index = 0; index < count; index += 1) {
      const key = await failedKey(rows.nth(index));
      const memory = this.memory();
      if (key === '' || memory.seen.includes(key)) continue;
      memory.seen.push(key);
      if (memory.seen.length > 500) memory.seen.splice(0, memory.seen.length - 500);
      this.remember();
      this.note('failed-send-seen');
    }
  }

  protected memory(): Memory {
    this.#memory ??= readJson<Memory>(this.env.memoryFile) ?? { retried: {}, seen: [] };
    return this.#memory;
  }

  protected remember(): void {
    if (this.#memory !== null) writeJson(this.env.memoryFile, this.#memory);
  }

  protected note(kind: Parameters<Journal['write']>[0], fields: Record<string, unknown> = {}) {
    this.env.journal.write(kind, { ordinal: this.ordinal, role: this.role, ...fields });
  }

  /** Starts the browser on the person's profile and opens the app in one tab. */
  async launch(): Promise<void> {
    const context = await chromium.launchPersistentContext(this.env.profileDir, {
      channel: this.browser,
      headless: true,
      baseURL: this.env.baseUrl,
      viewport: { width: 1280, height: 800 },
      locale: 'tr-TR',
      timezoneId: 'Europe/Istanbul',
      colorScheme: 'light',
    });
    this.context = context;
    context.on('close', () => {
      if (this.context === context) {
        this.context = null;
        this.#page = null;
        this.note('browser-exit', { browser: this.browser });
      }
    });
    const watch = (page: Page) => {
      // A "leave this page?" question when a tab closes is answered the way a person leaving
      // answers it; no other dialog is expected.
      page.on('dialog', (dialog) => {
        void (dialog.type() === 'beforeunload' ? dialog.accept() : dialog.dismiss());
      });
      page.on('pageerror', (error) => {
        this.note('page-error', { message: error.message.slice(0, 300) });
      });
    };
    context.on('page', watch);
    // The tab a persistent profile opens with exists before any listener.
    for (const page of context.pages()) watch(page);
    await context.routeWebSocket(
      (url) => url.pathname === '/ws',
      async (route) => {
        if (this.#cut) {
          await route.close({ code: 1006, reason: '' });
          return;
        }
        const server = route.connectToServer();
        route.onMessage((message) => {
          server.send(message);
        });
        server.onMessage((message) => {
          route.send(message);
        });
        const link = {
          close: async () => {
            await server.close().catch(() => undefined);
            await route.close({ code: 1006, reason: '' }).catch(() => undefined);
          },
        };
        this.#routed.add(link);
        route.onClose(() => {
          this.#routed.delete(link);
        });
      },
    );
    // The session cookie as the product's sign-in sets it: persistent (it carries the session's
    // absolute expiry), so closing the last tab does not end it. A cookie without an expiry is
    // dropped when the browser ends its session: the pilot's first run saw a reopened tab land on
    // the sign-in page. Set at every launch; the server's own expiry still decides.
    await context.addCookies([
      {
        name: SESSION_COOKIE,
        value: sessionToken(this.ordinal, this.env.secret),
        domain: new URL(this.env.baseUrl).hostname,
        path: '/',
        expires: Math.floor(Date.now() / 1000) + COOKIE_DAYS * 24 * 3600,
        httpOnly: true,
        secure: true,
        sameSite: 'Lax',
      },
    ]);
    const first = context.pages()[0] ?? (await context.newPage());
    for (const extra of context.pages().slice(1)) await extra.close();
    this.#page = first;
    await this.openApp(first);
    this.#heartbeat = setInterval(() => {
      this.beat();
    }, HEARTBEAT_MS);
  }

  /** Loads the app in `page` and waits for its navigation rail (the app is up, signed in). */
  protected async openApp(page: Page, path = '/'): Promise<void> {
    await page.goto(path, { timeout: 60_000 });
    // In either language: a seat's profile keeps the language it was left in.
    await appNavigation(page).waitFor({ state: 'visible', timeout: 60_000 });
    this.note('open', { browser: this.browser });
  }

  /** "alive" when the person's tab is on the app's origin (whether the app works or not). */
  beat(): void {
    const on = this.hasPage && this.page.url().startsWith(this.env.baseUrl);
    if (on) this.note('alive', { browser: this.browser });
  }

  /** A new tab of the same profile on the app. */
  async newTab(path = '/'): Promise<Page> {
    if (this.context === null) throw new Error('the browser is not running');
    const page = await this.context.newPage();
    await page.goto(path, { timeout: 60_000 });
    return page;
  }

  /** Makes `page` the person's tab (after a takeover or a reopened tab). */
  protected adopt(page: Page): void {
    this.#page = page;
  }

  /** The tab is closed the way a person closes it. */
  async closeTab(): Promise<void> {
    if (this.hasPage) await this.page.close({ runBeforeUnload: true });
    this.#page = null;
  }

  async reopenTab(): Promise<void> {
    if (this.context === null) throw new Error('the browser is not running');
    const page = await this.context.newPage();
    this.#page = page;
    await this.openApp(page);
  }

  /** The network goes: the open WebSockets close abnormally, new ones fail, HTTP fails. */
  async cut(): Promise<void> {
    if (this.context === null) return;
    this.#cut = true;
    this.#cutAt ??= Date.now();
    await this.context.setOffline(true);
    for (const link of [...this.#routed]) await link.close();
  }

  async restore(): Promise<void> {
    this.#cut = false;
    this.#cutAt = null;
    if (this.context !== null) await this.context.setOffline(false);
  }

  get browserRunning(): boolean {
    return this.context !== null;
  }

  /** Closes the browser (the profile stays). */
  async close(): Promise<void> {
    if (this.#heartbeat !== null) clearInterval(this.#heartbeat);
    this.#heartbeat = null;
    const context = this.context;
    this.context = null;
    this.#page = null;
    if (context !== null) {
      await context.close().catch(() => undefined);
      this.note('closed', { browser: this.browser });
    }
  }
}
