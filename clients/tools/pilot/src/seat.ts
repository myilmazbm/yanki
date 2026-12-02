// A seat for an agent user (P21 (a), upper layer): a browser the rig keeps open on the app and a
// small set of commands, each of which is an input a person makes (a click, typed text, a key)
// through Playwright's user-level input. There is no command that runs script in the page, reads
// the app's store or calls the API: what an agent can make the app do is what a user could. The
// rig itself reads what the screen shows (titles, message texts, names) to find what a command
// names; it reads nothing a person could not see. Every command answers first with what it did
// (what it opened, which message it touched, what it found ambiguous), then with what the screen
// shows afterwards: the page's accessibility tree (the text a screen reader gets, message states
// included: "Gönderiliyor", "Gönderildi", "Gönderilemedi", "düzenlendi"), never the app's
// internal state.
import type { Locator } from 'playwright-core';
import { Person } from './person.ts';
import {
  describeMessage,
  excerpt,
  expectedText,
  fold,
  holdsText,
  looksLikeListTime,
  matchTitles,
  messagesContaining,
  namePatterns,
  pieces,
  rowTitle,
  snapshotName,
  splitPick,
} from './match.ts';
import type { Piece, ShownMessage } from './match.ts';
import {
  STEP_MS,
  addToTeam,
  chatList,
  composer,
  createChannel,
  createTeam,
  gone,
  isShown,
  openTeamsSection,
  rail,
  rowActions,
  search,
  startChat,
  threadPane,
  timeline,
  typeInto,
  visible,
} from './ui.ts';

const LOOK_LIMIT = 16_000;
const COMMAND_MS = 90_000;
/** How long a mention list may take to offer a person. */
const MENTION_MS = 5_000;
/** Texts longer than this go in as one paste, the way a person enters a long text. */
const PASTE_FROM = 400;
/** How long a command that ran over its time may still take before the seat stops it. */
const LINGER_MS = 30_000;

/** Keys a person presses; nothing else is sent. */
const KEYS = new Set([
  'Enter',
  'Shift+Enter',
  'Escape',
  'Tab',
  'Shift+Tab',
  'ArrowUp',
  'ArrowDown',
  'ArrowLeft',
  'ArrowRight',
  'PageUp',
  'PageDown',
  'Home',
  'End',
  'Space',
  'Backspace',
  'Delete',
  'Control+K',
  'Control+E',
  'Control+Shift+F',
  'Control+V',
]);

const CLICKABLE = [
  'button',
  'link',
  'menuitem',
  'menuitemradio',
  'menuitemcheckbox',
  'tab',
  'option',
  'checkbox',
  'radio',
  'switch',
  'treeitem',
] as const;

type Clickable = (typeof CLICKABLE)[number];

const SECTIONS = {
  sohbet: 'navChat',
  chat: 'navChat',
  takimlar: 'navTeams',
  takımlar: 'navTeams',
  teams: 'navTeams',
  etkinlik: 'navActivity',
  activity: 'navActivity',
  arama: 'navSearch',
  search: 'navSearch',
  ayarlar: 'navSettings',
  settings: 'navSettings',
} as const;

export const SEAT_COMMANDS = [
  'look',
  'section <sohbet|takımlar|etkinlik|arama|ayarlar>',
  'open <chat title or part of it> [#n]   (titles only; #n picks one of several)',
  'write <text>   (@[Full Name] is a mention picked from the list; \\n or a line break is a new line)',
  'thread <part of a message>',
  'reply <part of a message> <text>',
  'react <part of a message> <emoji>',
  'edit <part of a message> <new text>',
  'delete <part of a message>',
  'retry <part of a message>   ("Yeniden gönder" on a send that failed)',
  'menu <part of a message> <menu item>   (the message\'s "Diğer işlemler" menu)',
  'search <words>',
  'result <n>   (opens the n-th search result, from 1)',
  'new-chat <full name>',
  'new-group <group name> <full name> <full name> ...',
  'new-team <team name> [description]',
  'new-channel <team name [#n] | teams/<id>> <channel name> [public|private]',
  'add-people <team name [#n] | teams/<id>> <full name> ...',
  'scroll <up|down>',
  'click <accessible name> [button|link|menuitem|tab|option|checkbox|radio|switch|...] [#n]',
  'fill <field label> <text>',
  'press <key>   (Enter, Escape, Tab, arrows, PageUp/PageDown, Control+K, Control+E, Control+V, ...)',
  'offline | online   (the network goes or comes back)',
  'reload | close-tab | open-tab',
  'open-link <address on this server, e.g. chat/<id>>',
];

/** An answer meant for the agent: a sentence that says what was looked for and not found. */
class SeatError extends Error {}

/** A Playwright failure said in a sentence (no library text reaches an answer). */
function reason(error: unknown): string {
  if (error instanceof SeatError) return error.message;
  const text = error instanceof Error ? error.message : String(error);
  if (error instanceof Error && error.name === 'TimeoutError')
    return 'what it waited for did not appear in time';
  if (/strict mode violation/i.test(text)) return 'several things on the screen matched';
  if (/closed|Target page|has been closed|crashed/i.test(text))
    return 'the tab or the browser closed meanwhile';
  if (/net::ERR_|navigation|Navigation/.test(text))
    return 'the page could not be loaded (is the network off?)';
  if (/not visible|not attached|detached|outside of the viewport/i.test(text))
    return 'it disappeared or moved from the screen meanwhile';
  return 'an unexpected step failed';
}

function plural(count: number, one: string, many: string): string {
  return `${String(count)} ${count === 1 ? one : many}`;
}

interface FoundRow {
  readonly title: string;
  readonly name: string;
  readonly href: string;
  readonly time: string;
  readonly preview: string;
}

interface FoundMessage extends ShownMessage {
  /** The row's label id: finds the same row again however the list moved. */
  readonly key: string;
}

interface Target {
  readonly row: Locator;
  readonly message: FoundMessage;
  /** What the answer adds about the other matches. */
  readonly others: string;
}

export class Seat extends Person {
  #busy: Promise<unknown> = Promise.resolve();
  /** A command that ran over its time and may still be acting. */
  #lingering: Promise<unknown> | null = null;
  #deadline = 0;

  /** The seat may read back what the page itself copied ("Mesaj bağlantısını kopyala"). */
  override async launch(): Promise<void> {
    await super.launch();
    await this.context
      ?.grantPermissions(['clipboard-read', 'clipboard-write'], {
        origin: new URL(this.env.baseUrl).origin,
      })
      .catch(() => undefined);
  }

  /** One command at a time per seat, in the order they came. */
  run(command: string, args: readonly string[]): Promise<string> {
    const next = this.#busy.then(() => this.#run(command, args));
    this.#busy = next.catch(() => undefined);
    return next;
  }

  async #run(command: string, args: readonly string[]): Promise<string> {
    let outcome: string;
    const notes: string[] = [];
    try {
      await this.#settle(notes);
      if (command !== 'open-tab' && command !== 'close-tab') {
        if (!this.browserRunning) {
          await this.close();
          await this.launch();
          notes.push('the browser had ended: the seat opened it again, on the start page');
        } else if (!this.hasPage) {
          const opened = await this.reopenTab().then(
            () => '',
            (error: unknown) => ` (the app did not load in it: ${reason(error)})`,
          );
          notes.push(`no tab was open: the seat opened one first, on the start page${opened}`);
        }
      }
      if (this.hasPage) this.page.setDefaultTimeout(STEP_MS);
      this.#deadline = Date.now() + COMMAND_MS;
      const said = await this.#withTimeout(this.#command(command, args));
      outcome = said === '' ? 'ok' : `ok: ${said}`;
      await new Promise((resolve) => setTimeout(resolve, 1_000));
      await this.noteFailedSends().catch(() => undefined);
    } catch (error) {
      outcome = `ERROR: ${reason(error)}`;
    }
    this.note('seat', { command, ok: outcome.startsWith('ok') });
    const lines = [outcome, ...notes.map((note) => `(${note})`)];
    return `${lines.join('\n')}\n${await this.look()}`;
  }

  async #withTimeout<T>(work: Promise<T>): Promise<T> {
    let timer: NodeJS.Timeout | undefined;
    const state = { late: false };
    try {
      return await Promise.race([
        work,
        new Promise<never>((_, reject) => {
          timer = setTimeout(() => {
            state.late = true;
            reject(
              new SeatError(
                `the command did not finish in ${String(COMMAND_MS / 1000)} s; look before acting on what it was doing`,
              ),
            );
          }, COMMAND_MS);
        }),
      ]);
    } finally {
      clearTimeout(timer);
      if (state.late) this.#lingering = work.catch(() => undefined);
    }
  }

  /** A command that ran over its time ends before the next one starts, or its tab is closed. */
  async #settle(notes: string[]): Promise<void> {
    const lingering = this.#lingering;
    if (lingering === null) return;
    this.#lingering = null;
    let timer: NodeJS.Timeout | undefined;
    const ended = await Promise.race([
      lingering.then(() => true),
      new Promise<boolean>((resolve) => {
        timer = setTimeout(() => {
          resolve(false);
        }, LINGER_MS);
      }),
    ]);
    clearTimeout(timer);
    if (!ended && this.hasPage) {
      await this.closeTab().catch(() => undefined);
      notes.push(
        'the previous command was still running: the seat closed its tab to stop it and opens a new one',
      );
    }
  }

  /** The command must not act (press Enter, confirm) after its time is up. */
  #inTime(): void {
    if (Date.now() > this.#deadline - 2_000)
      throw new SeatError('the command ran out of time before its last step');
  }

  /** Runs a step; a failure says what the step was. */
  async #step<T>(what: string, work: () => Promise<T>): Promise<T> {
    try {
      return await work();
    } catch (error) {
      if (error instanceof SeatError) throw error;
      throw new SeatError(`could not ${what}: ${reason(error)}`);
    }
  }

  /** What the screen shows, as the accessibility tree gives it. */
  async look(): Promise<string> {
    if (!this.hasPage) return `seat ${String(this.ordinal)} (${this.name}): no tab is open`;
    const page = this.page;
    const url = new URL(page.url());
    const head =
      `seat ${String(this.ordinal)} · ${this.name} · ${this.browser} · ` +
      `${this.#foreign() ?? `${url.pathname}${url.search}`} · network ${this.isCut ? 'OFF' : 'on'}`;
    // The app's live regions are visually hidden and keep their last text until the next
    // announcement: printed apart, as what was announced last, never as part of the screen.
    const announcer = page.locator('[data-announcer]');
    const announced = (await announcer.allTextContents().catch(() => [] as string[]))
      .map((text) => text.replace(/\s+/g, ' ').trim())
      .filter((text) => text !== '');
    const parts = page.locator('body > *:not([data-announcer])');
    const count = await parts.count().catch(() => 0);
    const trees: string[] = [];
    for (let index = 0; index < count; index += 1) {
      const tree = await parts
        .nth(index)
        .ariaSnapshot({ timeout: 15_000 })
        .catch(() => '');
      if (tree.trim() !== '') trees.push(tree);
    }
    let tree = trees.length === 0 ? '(the screen could not be read)' : trees.join('\n');
    if (tree.length > LOOK_LIMIT) {
      // The main area and anything over it first; the rest is cut.
      const kept = [
        await page
          .getByRole('dialog')
          .first()
          .ariaSnapshot({ timeout: 2_000 })
          .catch(() => ''),
        await page
          .getByRole('main')
          .first()
          .ariaSnapshot({ timeout: 5_000 })
          .catch(() => ''),
      ].filter((part) => part !== '');
      tree = `${kept.join('\n')}\n`.slice(0, LOOK_LIMIT) + '\n(... the rest of the screen cut)';
    }
    const said =
      announced.length === 0
        ? ''
        : `last announcement (screen reader only; it stays until the next one, so it may be old): ${announced.map((text) => `"${text}"`).join(' ')}\n`;
    return `${head}\n${said}${tree}`;
  }

  /** Read anew each time (a failed step may have left a tab open). */
  #tabOpen(): boolean {
    return this.hasPage;
  }

  /** A tab that does not show the app: the browser's own error page, or an empty tab. */
  #foreign(): string | null {
    const url = new URL(this.page.url());
    if (url.origin === new URL(this.env.baseUrl).origin) return null;
    return /error/i.test(url.protocol)
      ? "the browser's own error page (the app is not loaded in the tab)"
      : 'an empty tab (the app is not loaded in it)';
  }

  /** The open page as an answer names it: its heading and its address. */
  async #where(): Promise<string> {
    if (!this.hasPage) return 'no tab';
    const foreign = this.#foreign();
    if (foreign !== null) return foreign;
    const url = new URL(this.page.url());
    const address = `${url.pathname.replace(/^\//, '')}${url.search}`;
    const heading = await this.page
      .getByRole('main')
      .getByRole('heading')
      .first()
      .innerText({ timeout: 3_000 })
      .catch(() => '');
    return heading.trim() === ''
      ? `the page ${address || '/'}`
      : `"${excerpt(heading)}" (${address})`;
  }

  // ---- the chat list ----------------------------------------------------------------------

  /** The rows of the chat list as the screen shows them. */
  async #listRows(): Promise<FoundRow[]> {
    const rows = await chatList(this.page, this.t)
      .getByRole('link')
      .evaluateAll((links) => {
        const texts = (element: Element | null | undefined): string => {
          if (element === null || element === undefined) return '';
          const walker = document.createTreeWalker(element, NodeFilter.SHOW_TEXT);
          const out: string[] = [];
          for (let node = walker.nextNode(); node !== null; node = walker.nextNode()) {
            const text = (node.textContent ?? '').trim();
            if (text !== '') out.push(text);
          }
          return out.join(' ');
        };
        return links.map((link) => {
          // The row: the avatar, then a column whose first line is the title and the time and
          // whose second line is the last message's short form.
          const column = link.lastElementChild;
          const first = column?.firstElementChild;
          const second = column?.children.item(1);
          const line =
            first === null || first === undefined
              ? []
              : first.children.length === 0
                ? [texts(first)]
                : Array.from(first.children).map((child) => texts(child));
          return {
            href: link.getAttribute('href') ?? '',
            line,
            preview: texts(second?.firstElementChild),
          };
        });
      });
    return rows.map((row) => {
      const last = row.line.at(-1) ?? '';
      return {
        ...rowTitle(row.line),
        href: row.href,
        time: row.line.length >= 2 && looksLikeListTime(last) ? last : '',
        preview: row.preview,
      };
    });
  }

  async #open(args: readonly string[]): Promise<string> {
    const page = this.page;
    const t = this.t;
    const { words, pick } = splitPick(args);
    const fragment = words.join(' ').trim();
    if (fragment === '') throw new SeatError('open what? give the chat title or a part of it');
    if (!(await isShown(chatList(page, t)))) {
      await this.#step('open the Sohbet section', () => rail(page, t, 'navChat'));
      await visible(chatList(page, t), 5_000).catch(() => undefined);
    }
    const rows = await this.#listRows();
    const { tier, matches } = matchTitles(fragment, rows);
    if (matches.length === 0)
      throw new SeatError(
        `no chat in the list is titled "${fragment}" or has it in its title (${plural(rows.length, 'chat is', 'chats are')} on the screen; only titles count, never the last message; a chat further down shows when the list is scrolled, or use press Control+K)`,
      );
    let chosen = matches[0];
    if (matches.length > 1) {
      const listing = matches
        .map(
          (row, index) =>
            `  #${String(index + 1)} "${row.title}" · ${row.href.replace(/^\//, '')}${row.time === '' ? '' : ` · ${row.time}`}${row.preview === '' ? '' : ` · last: "${excerpt(row.preview, 50)}"`}`,
        )
        .join('\n');
      if (pick === null || pick < 1 || pick > matches.length)
        throw new SeatError(
          `${String(matches.length)} chats ${tier === 'exact' ? 'are titled' : 'have in their title'} "${fragment}"; none was opened. Pick one with open "${fragment}" #n (the numbers follow the list's order now; it moves when messages arrive), or open-link its address:\n${listing}`,
        );
      chosen = matches[pick - 1];
    }
    if (chosen === undefined) throw new SeatError('no chat was picked');
    const target = chosen;
    await this.#step(`open the chat "${target.title}"`, async () => {
      await chatList(page, t).locator(`a[href="${target.href}"]`).first().click();
      await page.waitForURL((url) => url.pathname === target.href, { timeout: STEP_MS });
    });
    await visible(page.getByRole('main').getByRole('heading').first(), 5_000).catch(
      () => undefined,
    );
    const how =
      matches.length > 1
        ? ` (#${String(pick)} of ${String(matches.length)} matching chats)`
        : tier === 'partial'
          ? ` (the one chat whose title contains "${fragment}")`
          : '';
    return `opened ${await this.#where()}${how}`;
  }

  // ---- messages ---------------------------------------------------------------------------

  async #shownMessages(): Promise<FoundMessage[]> {
    const read = (articles: Element[]) =>
      articles.map((article) => {
        const labelId = article.getAttribute('aria-labelledby') ?? '';
        const describedBy = article.getAttribute('aria-describedby') ?? '';
        const label = labelId === '' ? '' : (document.getElementById(labelId)?.textContent ?? '');
        const description = describedBy === '' ? null : document.getElementById(describedBy);
        // The body as drawn (`Body`), without the state line under it.
        const body = description?.querySelector('.break-words') ?? description;
        return {
          key: labelId,
          label: label.replace(/\s+/g, ' ').trim(),
          body: body instanceof HTMLElement ? body.innerText : '',
        };
      });
    const main = await timeline(this.page, this.t)
      .getByRole('article')
      .evaluateAll(read)
      .catch(() => []);
    const pane = await threadPane(this.page, this.t)
      .getByRole('article')
      .evaluateAll(read)
      .catch(() => []);
    return [
      ...main.map((row) => ({ ...row, pane: 'timeline' as const })),
      ...pane.map((row) => ({ ...row, pane: 'thread' as const })),
    ].filter((row) => row.key !== '');
  }

  /**
   * The message a command acts on. The rule: of the messages on the screen whose text contains
   * the fragment, the newest, and the thread pane's when it holds one (it is the lower one on
   * the screen); for `thread` and `reply` (`roots`), the main timeline's newest first, since a
   * thread starts there.
   */
  async #target(fragment: string | undefined, roots = false): Promise<Target> {
    if (fragment === undefined || fragment.trim() === '')
      throw new SeatError('which message? give a part of its text');
    const all = await this.#shownMessages();
    const matching = messagesContaining(fragment, all);
    if (matching.length === 0)
      throw new SeatError(
        `no message on the screen has "${fragment}" in its text (the sender's name and the time are not part of the text; older messages show after scroll up)`,
      );
    const inTimeline = matching.filter((row) => row.pane === 'timeline');
    const pool = roots && inTimeline.length > 0 ? inTimeline : matching;
    const message = pool.at(-1);
    if (message === undefined) throw new SeatError('no message was picked');
    // A thread's first message shows twice while its pane is open: once in each place.
    const others = new Set(matching.map((row) => `${row.label}\n${row.body}`)).size - 1;
    const rule = roots
      ? "the main timeline's newest"
      : "the newest (the thread pane's when it is open)";
    return {
      row: this.page.locator(`article[aria-labelledby="${message.key}"]`).first(),
      message,
      others:
        others === 0
          ? ''
          : `; ${plural(others, 'other message on the screen also contains', 'other messages on the screen also contain')} "${fragment}" and the rule takes ${rule}: give a longer part to pick another`,
    };
  }

  /** A message's "more actions" menu item; says so plainly when the menu does not offer it. */
  async #menu(row: Locator, item: string): Promise<string> {
    const page = this.page;
    const t = this.t;
    await this.#step("open the message's menu", async () => {
      const actions = await rowActions(row, t);
      await actions.getByRole('button', { name: t.actions('moreActions') }).click();
      await visible(page.getByRole('menuitem').first(), 5_000);
    });
    const offered = (await page.getByRole('menuitem').allInnerTexts())
      .map((text) => text.trim())
      .filter((text) => text !== '');
    const wanted = fold(item);
    const exact = offered.filter((text) => fold(text) === wanted);
    const partial = offered.filter((text) => fold(text).includes(wanted));
    const chosen = exact.length > 0 ? exact : partial;
    const name = chosen[0];
    if (chosen.length !== 1 || name === undefined) {
      await page.keyboard.press('Escape');
      throw new SeatError(
        chosen.length === 0
          ? `this message's menu has no "${item}" (it offers: ${offered.join(', ') || 'nothing'}); only your own messages can be edited or deleted`
          : `several items of this message's menu match "${item}": ${chosen.join(', ')}; give the whole name`,
      );
    }
    await this.#step(`pick "${name}" in the menu`, () =>
      page.getByRole('menuitem', { name, exact: true }).first().click(),
    );
    return name;
  }

  /** After "Mesaj bağlantısını kopyala": the address the page copied, read back as it is. */
  async #copied(): Promise<string> {
    const page = this.page;
    await page
      .locator('[data-announcer]')
      .filter({ hasText: this.t.actions('linkCopied') })
      .first()
      .waitFor({ state: 'attached', timeout: 3_000 })
      .catch(() => undefined);
    const text = await page.evaluate(() => navigator.clipboard.readText()).catch(() => null);
    if (text === null) return 'the copied address could not be read back in this browser';
    const origin = new URL(this.env.baseUrl).origin;
    let url: URL | null = null;
    try {
      url = new URL(text.trim());
    } catch {
      url = null;
    }
    // Only an address of the pilot's own server is printed; anything else stays unread.
    if (url?.origin !== origin) return 'the clipboard holds no address of this server';
    return `copied ${url.pathname.replace(/^\//, '')}${url.search}${url.hash} (open-link takes it as it is; Control+V pastes it into a field)`;
  }

  // ---- writing ----------------------------------------------------------------------------

  /** A person's way to empty a field: select all, delete. */
  async #empty(field: Locator): Promise<void> {
    await field.focus({ timeout: 5_000 }).catch(() => undefined);
    await field.press('Control+A', { timeout: 5_000 }).catch(() => undefined);
    await field.press('Delete', { timeout: 5_000 }).catch(() => undefined);
    if ((await field.inputValue({ timeout: 2_000 }).catch(() => '')) !== '')
      await field.fill('', { timeout: 5_000 }).catch(() => undefined);
  }

  /** Types the pieces into `field`: text, Shift+Enter for a new line, a picked mention. */
  async #compose(field: Locator, list: readonly Piece[]): Promise<void> {
    await this.#step('reach the writing field', () => field.click());
    for (const piece of list) {
      if (piece.kind === 'break') {
        await this.#step('start a new line (Shift+Enter)', () => field.press('Shift+Enter'));
      } else if (piece.kind === 'mention') {
        await this.#mention(field, piece.name);
      } else if (piece.text.length > PASTE_FROM) {
        // A long text goes in the way a person enters one: pasted, as one input.
        await this.#step('put the text in', () => this.page.keyboard.insertText(piece.text));
      } else {
        await this.#step('type the text', () => typeInto(field, piece.text));
      }
    }
  }

  /** `@Full Name`, then the person picked from the mention list, or a plain refusal. */
  async #mention(field: Locator, name: string): Promise<void> {
    const page = this.page;
    const t = this.t;
    await this.#step(`type @${name}`, () => typeInto(field, `@${name}`));
    const list = page.getByRole('listbox', { name: t.composer('mentionListLabel') });
    const escaped = name.replace(/[.*+?^${}()|[\]\\]/g, '\\$&').replace(/\s+/g, '\\s+');
    const option = list.getByRole('option', { name: new RegExp(`^\\s*@?${escaped}(\\s|$)`, 'i') });
    const quiet = [
      t.composer('mentionNone'),
      t.composer('mentionFailed'),
      t.composer('mentionTypeName'),
    ];
    const status = page.getByRole('status').filter({
      hasText: new RegExp(
        quiet.map((text) => text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')).join('|'),
      ),
    });
    const until = Date.now() + MENTION_MS;
    while (Date.now() < until) {
      if ((await option.count()) > 0) {
        await this.#step(`pick ${name} in the mention list`, () => option.first().click());
        return;
      }
      if ((await status.count()) > 0) break;
      await new Promise((resolve) => setTimeout(resolve, 150));
    }
    const says = (await status.allInnerTexts().catch(() => [] as string[])).join(' ').trim();
    const offered = (
      await list
        .getByRole('option')
        .allInnerTexts()
        .catch(() => [] as string[])
    )
      .map((text) => excerpt(text, 40))
      .join(', ');
    throw new SeatError(
      `${name} is not offered in this conversation's mention list (${says !== '' ? `it says "${says}"` : offered !== '' ? `it offers ${offered}` : 'it offered no one within 5 s'}); only members of the conversation can be mentioned`,
    );
  }

  /** The field's own hints (counter, error) as the screen gives them. */
  async #fieldSays(field: Locator): Promise<string> {
    const ids = ((await field.getAttribute('aria-describedby').catch(() => null)) ?? '')
      .split(/\s+/)
      .filter((id) => id !== '');
    const texts: string[] = [];
    for (const id of ids) {
      const text = await this.page
        .locator(`[id="${id}"]`)
        .first()
        .innerText({ timeout: 1_000 })
        .catch(() => '');
      if (text.trim() !== '') texts.push(text.replace(/\s+/g, ' ').trim());
    }
    return texts.join(' · ');
  }

  /**
   * Writes `text` into an empty field and sends it with Enter: one message, all or nothing.
   * Whatever fails, nothing is sent and the field is empty again, as it was before.
   */
  async #send(field: Locator, text: string, what: string, label: string): Promise<string> {
    if (text.trim() === '') throw new SeatError('write what? give the text');
    const before = await this.#step(`read ${what}`, () => field.inputValue());
    if (before.trim() !== '')
      throw new SeatError(
        `${what} already holds a draft ("${excerpt(before)}"); nothing was typed. Send it with press Enter, or empty it with fill "${label}" ""`,
      );
    const list = pieces(text);
    const expected = expectedText(list);
    try {
      await this.#compose(field, list);
      const value = await field.inputValue();
      if (!holdsText(value, expected))
        throw new SeatError(
          `after typing, ${what} held ${String(value.length)} characters where ${String(expected.length)} were meant`,
        );
      // A list the text opened by itself (an "@" in plain text) would take the Enter.
      const lists = this.page.getByRole('listbox', { name: this.t.composer('mentionListLabel') });
      if (await isShown(lists)) await field.press('Escape');
      this.#inTime();
      await field.press('Enter');
    } catch (error) {
      await this.#empty(field);
      throw new SeatError(`${reason(error)}; nothing was sent and ${what} is empty again`);
    }
    const until = Date.now() + 5_000;
    while (Date.now() < until && (await field.inputValue().catch(() => '')) !== '')
      await new Promise((resolve) => setTimeout(resolve, 150));
    if ((await field.inputValue().catch(() => '')) !== '') {
      const says = await this.#fieldSays(field);
      await this.#empty(field);
      throw new SeatError(
        `Enter did not send it${says === '' ? '' : `; the field said: ${says}`}; nothing was sent and ${what} is empty again`,
      );
    }
    const lines = list.filter((piece) => piece.kind === 'break').length + 1;
    return `sent one message${lines > 1 ? ` of ${String(lines)} lines` : ''} (${plural(expected.length, 'character', 'characters')}): "${excerpt(expected)}"`;
  }

  // ---- teams ------------------------------------------------------------------------------

  /** Opens one of the user's teams by its name (`#n` picks one of several) or `teams/<id>`. */
  async #team(given: string): Promise<{ name: string; where: string }> {
    const page = this.page;
    const t = this.t;
    await this.#step('open the Takımlar section', () => openTeamsSection(page, t));
    const list = page.getByRole('list', { name: t.teams('teamsList') });
    const teams = (
      await list.getByRole('link').evaluateAll((links) =>
        links.map((link) => ({
          name: link.textContent.replace(/\s+/g, ' ').trim(),
          href: link.getAttribute('href') ?? '',
        })),
      )
    ).filter(
      (team) =>
        /^\/teams\/[0-9a-f-]{36}$/i.test(team.href) && team.name !== t.teams('browseChannels'),
    );
    const id = /teams\/([0-9a-f-]{36})/i.exec(given)?.[1];
    let chosen: { name: string; href: string } | undefined;
    if (id !== undefined) {
      chosen = teams.find((team) => team.href.toLowerCase() === `/teams/${id.toLowerCase()}`);
      if (chosen === undefined)
        throw new SeatError(`none of your teams has the address teams/${id}`);
    } else {
      const { words, pick } = splitPick([given]);
      const name = words.join(' ');
      const named = teams.filter((team) => fold(team.name) === fold(name));
      if (named.length === 0)
        throw new SeatError(
          `you are in no team named "${name}" (your teams: ${[...new Set(teams.map((team) => `"${team.name}"`))].join(', ') || 'none'})`,
        );
      if (named.length > 1 && (pick === null || pick < 1 || pick > named.length)) {
        const lines: string[] = [];
        for (const [index, team] of named.entries()) {
          const channels = await page
            .locator(`[id="team-${team.href.split('/').at(-1) ?? ''}"]`)
            .getByRole('link')
            .allInnerTexts()
            .catch(() => [] as string[]);
          const shown = channels
            .map((text) => text.replace(/\s+/g, ' ').trim())
            .filter((text) => text !== '' && text !== t.teams('browseChannels'));
          lines.push(
            `  #${String(index + 1)} ${team.href.replace(/^\//, '')}${shown.length === 0 ? '' : ` · channels you are in: ${shown.join(', ')}`}`,
          );
        }
        throw new SeatError(
          `${String(named.length)} of your teams are named "${name}"; nothing was done. Name one as "${name} #n" or by its address (teams/<id>); the team page (open-link) shows its description, owner and members:\n${lines.join('\n')}`,
        );
      }
      chosen = named.length > 1 ? named[(pick ?? 1) - 1] : named[0];
    }
    if (chosen === undefined) throw new SeatError('no team was picked');
    const team = chosen;
    await this.#step(`open the team "${team.name}"`, async () => {
      await list.locator(`a[href="${team.href}"]`).first().click();
      await page.waitForURL((url) => url.pathname === team.href, { timeout: STEP_MS });
      await visible(page.getByRole('heading', { level: 1 }).first());
    });
    return { name: team.name, where: team.href.replace(/^\//, '') };
  }

  // ---- click ------------------------------------------------------------------------------

  async #click(args: readonly string[]): Promise<string> {
    const page = this.page;
    const { words, pick } = splitPick(args);
    const [name = '', given = ''] = words;
    const role = given as Clickable | '';
    if (name.trim() === '') throw new SeatError('click what? give its accessible name');
    if (role !== '' && !CLICKABLE.includes(role))
      throw new SeatError(`click works on ${CLICKABLE.join(', ')}`);
    const roles: readonly Clickable[] = role === '' ? CLICKABLE : [role];
    const found: { locator: Locator; role: Clickable }[] = [];
    for (const pattern of namePatterns(name)) {
      for (const each of roles) {
        const all = page.getByRole(each, { name: pattern });
        const count = await all.count();
        for (let index = 0; index < count; index += 1) {
          const one = all.nth(index);
          if (await one.isVisible().catch(() => false)) found.push({ locator: one, role: each });
        }
      }
      if (found.length > 0) break;
    }
    if (found.length === 0)
      throw new SeatError(
        `nothing clickable named "${name}" is on the screen (a message's own buttons show only with the message: use react, thread, menu, edit or delete)`,
      );
    const described = await Promise.all(
      found.map(async ({ locator, role: kind }) => {
        const facts = await locator
          .evaluate((element) => {
            const label = element.getAttribute('aria-label');
            const text = element instanceof HTMLElement ? element.innerText : '';
            let box = element.parentElement;
            let context = '';
            while (box !== null) {
              const named = box.getAttribute('aria-label');
              if (named !== null && named.trim() !== '') {
                context = named;
                break;
              }
              box = box.parentElement;
            }
            return { name: label ?? text, href: element.getAttribute('href') ?? '', context };
          })
          .catch(() => ({ name: '', href: '', context: '' }));
        // The accessible name, as a screen reader gets it (not the drawn badge's digits).
        const spoken = snapshotName(await locator.ariaSnapshot({ timeout: 2_000 }).catch(() => ''));
        return {
          role: kind,
          name: excerpt(spoken ?? facts.name, 70),
          href: facts.href.replace(/^\//, ''),
          context: facts.context,
        };
      }),
    );
    const say = (index: number): string => {
      const one = described[index];
      if (one === undefined) return '';
      return `${one.role} "${one.name}"${one.context === '' ? '' : ` in "${one.context}"`}${one.href === '' ? '' : ` (${one.href})`}`;
    };
    let index = 0;
    if (found.length > 1) {
      if (pick === null || pick < 1 || pick > found.length)
        throw new SeatError(
          `${String(found.length)} things on the screen are named "${name}"; nothing was clicked. Pick one with click "${name}"${role === '' ? '' : ` ${role}`} #n:\n${described.map((_, each) => `  #${String(each + 1)} ${say(each)}`).join('\n')}`,
        );
      index = pick - 1;
    }
    const target = found[index];
    if (target === undefined) throw new SeatError('nothing was picked');
    // The one user action the pilot cannot take back: a seeded session that is signed out is
    // revoked, and the pilot has no sign-in page to come back through (P21 (b)).
    const signOut = this.t.settings('signOut').toLocaleLowerCase('tr-TR');
    const label = [
      (await target.locator.getAttribute('aria-label')) ?? '',
      await target.locator.innerText().catch(() => ''),
    ].map((text) => text.trim().toLocaleLowerCase('tr-TR'));
    if (label.includes(signOut))
      throw new SeatError(
        'signing out is not possible in the pilot: the seat could not sign in again',
      );
    const before = page.url();
    await this.#step(`click ${say(index)}`, () => target.locator.click({ timeout: STEP_MS }));
    await new Promise((resolve) => setTimeout(resolve, 500));
    const parts = [`clicked ${say(index)}`];
    if (found.length > 1) parts.push(`(#${String(index + 1)} of ${String(found.length)})`);
    if (fold(described[index]?.name ?? '') === fold(this.t.actions('copyLink')))
      parts.push(`; ${await this.#copied()}`);
    if (page.url() !== before) parts.push(`; now on ${await this.#where()}`);
    return parts.join(' ').replace(' ;', ';');
  }

  // ---- the commands -----------------------------------------------------------------------

  /** Runs one command; resolves to what it did, in a sentence ('' for look). */
  async #command(command: string, args: readonly string[]): Promise<string> {
    const t = this.t;
    const [first, second] = args;
    const rest = (from: number) => args.slice(from).join(' ');
    switch (command) {
      case 'look':
        return '';
      case 'section': {
        const key = (first ?? '').toLocaleLowerCase('tr-TR') as keyof typeof SECTIONS;
        const entry = SECTIONS[key] as (typeof SECTIONS)[keyof typeof SECTIONS] | undefined;
        if (entry === undefined)
          throw new SeatError('section is one of sohbet, takımlar, etkinlik, arama, ayarlar');
        await this.#step(`open the section ${first ?? ''}`, () => rail(this.page, t, entry));
        return `opened the section ${t.shell(entry)}`;
      }
      case 'open':
        return this.#open(args);
      case 'write': {
        const field = composer(this.page, t);
        if (!(await isShown(field)))
          throw new SeatError('no conversation is open here (use open first)');
        return this.#send(field, rest(0), 'the writing field', t.composer('fieldLabel'));
      }
      case 'thread': {
        const { row, message, others } = await this.#target(first, true);
        await this.#step('open the thread', async () => {
          const summary = row.getByRole('button', { name: /yanıt|reply/i });
          if ((await summary.count()) > 0) await summary.first().click();
          else
            await (
              await rowActions(row, t)
            )
              .getByRole('button', { name: t.actions('replyInThread') })
              .click();
          await visible(threadPane(this.page, t));
        });
        return `opened the thread of ${describeMessage(message)}${others}`;
      }
      case 'reply': {
        const { row, message, others } = await this.#target(first, true);
        const pane = threadPane(this.page, t);
        if (message.pane === 'timeline') {
          const open =
            (await isShown(pane)) &&
            (await this.#shownMessages()).some(
              (shown) => shown.pane === 'thread' && fold(shown.body) === fold(message.body),
            );
          if (!open)
            await this.#step('open the thread', async () =>
              (await rowActions(row, t))
                .getByRole('button', { name: t.actions('replyInThread') })
                .click(),
            );
        }
        const field = pane.getByRole('textbox', { name: t.composer('replyLabel') });
        await this.#step("reach the thread's reply field", () => visible(field));
        const sent = await this.#send(
          field,
          rest(1),
          "the thread's reply field",
          t.composer('replyLabel'),
        );
        return `in the thread of ${describeMessage(message)}: ${sent}${others}`;
      }
      case 'react': {
        const { row, message, others } = await this.#target(first);
        if (second === undefined) throw new SeatError('which emoji?');
        const page = this.page;
        const chip = row
          .getByRole('group', { name: t.reactions('summaryLabel') })
          .getByRole('button')
          .filter({ hasText: second });
        if ((await chip.count()) > 0) {
          await this.#step(`press the ${second} under the message`, () => chip.first().click());
          return `pressed the ${second} already under ${describeMessage(message)} (it adds yours, or takes yours back if it was there)${others}`;
        }
        await this.#step('open the reaction list', async () => {
          await (
            await rowActions(row, t)
          )
            .getByRole('button', { name: t.reactionPicker('addReaction') })
            .click();
        });
        const list = page.getByRole('listbox', { name: t.reactionPicker('pickerLabel') });
        // The picker loads when first opened: wait for its options before looking for one.
        await this.#step('load the reaction list', () => visible(list.getByRole('option').first()));
        const option = list.getByRole('option', { name: second, exact: true });
        if ((await option.count()) === 0) {
          const quick = (await list.getByRole('option').allInnerTexts()).slice(0, 8).join(' ');
          await page.keyboard.press('Escape');
          throw new SeatError(`the reaction list has no ${second}; its first row: ${quick}`);
        }
        await this.#step(`pick ${second}`, () => option.first().click());
        return `reacted ${second} to ${describeMessage(message)}${others}`;
      }
      case 'edit': {
        const { row, message, others } = await this.#target(first);
        const text = rest(1);
        if (text.trim() === '') throw new SeatError('edit to what? give the new text');
        await this.#menu(row, t.actions('edit'));
        const editor = this.page.getByRole('textbox', { name: t.composer('editLabel') });
        await this.#step('reach the edit field', () => visible(editor));
        const list = pieces(text);
        try {
          await this.#empty(editor);
          await this.#compose(editor, list);
          if (!holdsText(await editor.inputValue(), expectedText(list)))
            throw new SeatError('the edit field did not hold the whole new text');
          this.#inTime();
          await editor.press('Enter');
          await gone(editor, 5_000);
        } catch (error) {
          // Escape leaves the edit and the message stays as it was; an open mention list takes
          // the first Escape.
          for (let tries = 0; tries < 3 && (await isShown(editor)); tries += 1)
            await editor.press('Escape', { timeout: 2_000 }).catch(() => undefined);
          throw new SeatError(
            (await isShown(editor))
              ? `${reason(error)}; the edit field is still open (press Escape leaves it)`
              : `${reason(error)}; the edit was left and the message is unchanged`,
          );
        }
        return `edited ${describeMessage(message)}; new text: "${excerpt(expectedText(list))}"${others}`;
      }
      case 'delete': {
        const { row, message, others } = await this.#target(first);
        await this.#menu(row, t.actions('delete'));
        const dialog = this.page.getByRole('dialog', { name: t.actions('deleteTitle') });
        this.#inTime();
        await this.#step('confirm the delete', async () => {
          await dialog.getByRole('button', { name: t.actions('confirmDelete') }).click();
          await gone(dialog);
        });
        return `deleted ${describeMessage(message)}${others}`;
      }
      case 'retry': {
        const { row, message, others } = await this.#target(first);
        const button = row.getByRole('button', { name: t.timeline('retry'), exact: true });
        if ((await button.count()) === 0)
          throw new SeatError(
            `${describeMessage(message)} has no "${t.timeline('retry')}" (only a send that failed has it)${others}`,
          );
        await this.#step(`press ${t.timeline('retry')}`, () => button.click());
        return `pressed "${t.timeline('retry')}" on ${describeMessage(message)}${others}`;
      }
      case 'menu': {
        const { row, message, others } = await this.#target(first);
        const item = rest(1);
        if (item.trim() === '') throw new SeatError('which menu item? give its name');
        const picked = await this.#menu(row, item);
        const copied =
          fold(picked) === fold(t.actions('copyLink')) ? `; ${await this.#copied()}` : '';
        return `picked "${picked}" in the menu of ${describeMessage(message)}${copied}${others}`;
      }
      case 'search': {
        const words = rest(0);
        if (words.trim() === '') throw new SeatError('search for what? give the words');
        const results = await this.#step('search', () => search(this.page, t, words));
        // The region shows before its answer: wait for results or for "nothing found".
        await results
          .getByRole('link')
          .first()
          .or(results.getByText(t.search('noResultsTitle')))
          .first()
          .waitFor({ timeout: 10_000 })
          .catch(() => undefined);
        const count = await results.getByRole('link').count();
        return `searched for "${words}": ${plural(count, 'result', 'results')} on the screen`;
      }
      case 'result': {
        const index = Number(first ?? '1') - 1;
        const links = this.page
          .getByRole('region', { name: t.search('resultsLabel') })
          .getByRole('link');
        if (!(index >= 0) || index >= (await links.count()))
          throw new SeatError('there is no such search result on the screen');
        await this.#step('open the result', async () => {
          await links.nth(index).click();
          await this.page.waitForURL(/\/(chat|teams)\//, { timeout: STEP_MS });
        });
        return `opened result ${String(index + 1)}: ${await this.#where()}`;
      }
      case 'new-chat': {
        const name = rest(0);
        if (name.trim() === '') throw new SeatError('new-chat <full name>');
        await this.#step(`start a chat with ${name}`, () => startChat(this.page, t, [name]));
        return `opened the chat with ${name}: ${await this.#where()}`;
      }
      case 'new-group':
        if (args.length < 3)
          throw new SeatError('new-group <group name> <full name> <full name> ...');
        await this.#step(`create the group "${first ?? ''}"`, () =>
          startChat(this.page, t, args.slice(1), first),
        );
        return `created the group: ${await this.#where()}`;
      case 'new-team':
        if (first === undefined) throw new SeatError('new-team <team name> [description]');
        await this.#step(`create the team "${first}"`, () =>
          createTeam(this.page, t, first, rest(1)),
        );
        return `created the team: ${await this.#where()}`;
      case 'new-channel': {
        if (first === undefined || second === undefined)
          throw new SeatError('new-channel <team name> <channel name> [public|private]');
        const team = await this.#team(first);
        await this.#step(`create the channel "${second}"`, () =>
          createChannel(this.page, t, {
            name: second,
            topic: '',
            visibility: args[2] === 'private' ? 'private' : 'public',
          }),
        );
        return `created the channel in "${team.name}" (${team.where}): ${await this.#where()}`;
      }
      case 'add-people': {
        if (first === undefined || args.length < 2)
          throw new SeatError('add-people <team name> <full name> ...');
        const team = await this.#team(first);
        await this.#step(`add ${args.slice(1).join(', ')}`, () =>
          addToTeam(this.page, t, team.name, args.slice(1)),
        );
        return `added ${args.slice(1).join(', ')} to "${team.name}" (${team.where})`;
      }
      case 'scroll':
        await timeline(this.page, t)
          .or(this.page.getByRole('main'))
          .first()
          .hover()
          .catch(() => undefined);
        await this.page.mouse.wheel(0, first === 'down' ? 700 : -700);
        return `scrolled ${first === 'down' ? 'down' : 'up'}`;
      case 'click':
        return this.#click(args);
      case 'fill': {
        const label = first ?? '';
        const field = this.page
          .getByRole('textbox', { name: label })
          .or(this.page.getByRole('searchbox', { name: label }))
          .or(this.page.getByRole('combobox', { name: label }))
          .filter({ visible: true })
          .first();
        if ((await field.count()) === 0)
          throw new SeatError(`no field named "${label}" is on the screen`);
        const before = await field.inputValue().catch(() => '');
        const list = pieces(rest(1));
        try {
          await this.#empty(field);
          if (list.length > 0) await this.#compose(field, list);
        } catch (error) {
          await this.#empty(field);
          if (before !== '') await field.fill(before).catch(() => undefined);
          throw new SeatError(`${reason(error)}; the field holds what it held before`);
        }
        return list.length === 0
          ? `emptied the field "${label}"`
          : `the field "${label}" now holds "${excerpt(expectedText(list))}" (not sent)`;
      }
      case 'press': {
        const key = first ?? '';
        if (!KEYS.has(key)) throw new SeatError(`press takes one of ${[...KEYS].join(', ')}`);
        // Enter or Space on a focused sign-out button is the same refused action as clicking it.
        if (key === 'Enter' || key === 'Space') {
          const focused = this.page.locator(':focus');
          const label =
            (await focused.count()) === 0
              ? []
              : [
                  (await focused.first().getAttribute('aria-label')) ?? '',
                  await focused
                    .first()
                    .innerText()
                    .catch(() => ''),
                ].map((text) => text.trim().toLocaleLowerCase('tr-TR'));
          if (label.includes(t.settings('signOut').toLocaleLowerCase('tr-TR')))
            throw new SeatError(
              'signing out is not possible in the pilot: the seat could not sign in again',
            );
        }
        await this.page.keyboard.press(key === 'Space' ? ' ' : key);
        return `pressed ${key}`;
      }
      case 'offline':
        await this.cut();
        return 'the network is off';
      case 'online':
        await this.restore();
        return 'the network is back';
      case 'reload':
        await this.#step('reload the page', () => this.page.reload({ timeout: 60_000 }));
        // The app redirects its start address itself: the answer names where it landed.
        await this.page
          .getByRole('navigation', { name: t.shell('navLabel') })
          .waitFor({ timeout: 10_000 })
          .catch(() => undefined);
        await this.page
          .waitForURL((url) => url.pathname !== '/', { timeout: 3_000 })
          .catch(() => undefined);
        return `reloaded: ${await this.#where()}`;
      case 'close-tab':
        if (!this.browserRunning || !this.hasPage) return 'no tab was open; nothing was closed';
        await this.closeTab();
        return 'closed the tab; open-tab opens a new one on the start page (so does any other command)';
      case 'open-tab':
        if (!this.browserRunning) {
          await this.close();
          await this.#step('start the browser', () => this.launch());
          return `the browser had ended; started it with one tab: ${await this.#where()}`;
        }
        if (this.hasPage)
          return `a tab is already open: ${await this.#where()}; nothing was opened`;
        try {
          await this.reopenTab();
        } catch (error) {
          // The tab is there and the app did not load in it (the network is off, say).
          if (!this.#tabOpen()) throw new SeatError(`could not open a tab: ${reason(error)}`);
          return `opened a tab, but the app did not load in it (${reason(error)}): ${await this.#where()}`;
        }
        this.page.setDefaultTimeout(STEP_MS);
        return `opened a tab on the start page: ${await this.#where()}`;
      case 'open-link': {
        const target = new URL(first ?? '', this.env.baseUrl);
        if (target.origin !== new URL(this.env.baseUrl).origin)
          throw new SeatError('only addresses of this server open here');
        // The app's own pages only: the API answers a browser too, but that is not using the app.
        if (/^\/(api|ws|readyz|healthz|metrics)(\/|$)/i.test(target.pathname))
          throw new SeatError('only pages of the app open here, not its API');
        await this.#step(`open ${target.pathname}`, () =>
          this.page.goto(target.href, { timeout: 60_000 }),
        );
        return `opened ${await this.#where()}`;
      }
      default:
        throw new SeatError(
          `unknown command "${command}"; the commands are:\n  ${SEAT_COMMANDS.join('\n  ')}`,
        );
    }
  }
}
