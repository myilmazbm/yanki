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
import type { ElementHandle, Locator } from 'playwright-core';
import { CATALOGS, Person, appNavigation } from './person.ts';
import {
  WAIT_MAX_S,
  activatesControl,
  clickMiss,
  describeMessage,
  distinctMessages,
  excerpt,
  expectedText,
  familyPattern,
  findTitles,
  fold,
  foldTitle,
  holdsText,
  labelWithout,
  looksLikeListTime,
  messagesContaining,
  namePatterns,
  namedAs,
  ownAddress,
  pickAsk,
  pickWord,
  QUOTE_THE_PICK,
  fullNamesAsk,
  isLonePick,
  lonePickAsk,
  singleWordNames,
  teamPick,
  pieces,
  rowTitle,
  sameControl,
  snapshotName,
  splitPick,
  waitSeconds,
  withoutHidden,
} from './match.ts';
import type { Piece, ShownMessage } from './match.ts';
import {
  THREAD_STEPS,
  notDrawnAnswer,
  sayCandidate,
  timeoutAnswer,
  timeoutKind,
  twoPlacesNote,
} from './answers.ts';
import { afterList, chatListNote, cutScreen, undrawnRows } from './screen.ts';
import type { ListFacts, Undrawn } from './screen.ts';
import { bareTitleNote, settledText } from './settle.ts';
import {
  PersonNotOffered,
  STEP_MS,
  addTeamMembersDialog,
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
/** How long the people search may take to offer a person named in add-people or new-group. */
const OFFER_MS = 8_000;
const COMMAND_MS = 90_000;
/** How long a mention list may take to offer a person. */
const MENTION_MS = 5_000;
/** A text whose pieces are longer than this together is pasted, the way a person enters one. */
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
  'Control+G',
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

const BOTH = [CATALOGS.tr, CATALOGS.en] as const;

/**
 * The one user action the pilot cannot take back, in every place the app offers it (settings, the
 * account menu, the app's error page) and in both languages: a seeded session that is signed out
 * is revoked, and the pilot has no sign-in page to come back through (P21 (b)).
 */
const SIGN_OUT = BOTH.flatMap((t) => [
  t.settingsPage('signOut'),
  t.shell('signOut'),
  // "Yine de oturumu kapat": signing out with sends still waiting, after the first ask.
  t.data('pendingSignOut'),
]);

/** The word a jump's target carries in its label (", aranan mesaj"), in either language. */
const JUMP_TARGET = BOTH.map((t) => t.timeline('jumpTarget'));

/** The names of the timeline's own button for the newest messages (and the jump banner's). */
const NEWEST = BOTH.flatMap((t) => [
  t.timeline('newMessagesButton', { count: 0 }),
  t.timeline('newMessagesButton', { count: 1 }),
  t.timeline('newMessagesButton', { count: 2 }),
  // "Yeni mesajlar var": the window does not reach the newest message, so the count is not known.
  t.timeline('newMessagesUnknown'),
  t.timeline('jumpToLatest'),
]);

/** A message's own buttons, which show only with the message (hovered or focused). */
const ROW_ACTIONS = BOTH.flatMap((t) => [
  t.actions('moreActions'),
  t.actions('replyInThread'),
  t.reactionPicker('addReaction'),
  t.actions('edit'),
  t.actions('delete'),
  t.actions('copyLink'),
]);

const COPY_LINK = BOTH.map((t) => t.actions('copyLink'));

/** The chat list's pane, in either language: the first part a long screen cuts. */
const CHAT_LIST = BOTH.map((t) => t.sidebar('listLabel'));

const LANGUAGE_NAMES = { tr: 'Turkish', en: 'English' } as const;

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
  'section <sohbet|takımlar|etkinlik|arama|ayarlar>   (or chat, teams, activity, search, settings)',
  'open <chat title or part of it> ["#n"]   (titles only; "#n", in quotes, picks one of several)',
  'write <text>   (@[Full Name] is a mention picked from the list; \\n or a line break is a new line)',
  'thread <part of a message>',
  'reply <part of a message> <text>',
  'react <part of a message> <emoji>',
  'edit <part of a message> <new text>',
  'delete <part of a message>',
  'retry <part of a message>   ("Yeniden gönder" on a send that failed)',
  'menu <part of a message> <menu item>   (the message\'s "Diğer işlemler" menu)',
  'search <words>',
  'result <n>   (opens the n-th result of the last search, from 1)',
  'new-chat <full name>',
  'new-group <group name> "<full name>" "<full name>" ...   (each full name in its own quotes)',
  'new-team <team name> [description]',
  'new-channel <"team name" | "team name #n" | teams/<id>> <channel name> [public|private]',
  'add-people <"team name" | "team name #n" | teams/<id>> "<full name>" "<full name>" ...',
  'scroll <up|down> [chats]   (the open conversation; with chats, the chat list)',
  'click <accessible name> [button|link|menuitem|tab|option|checkbox|radio|switch|...] ["#n"]',
  'fill <field label> <text>',
  'press <key>   (Enter, Escape, Tab, arrows, PageUp/PageDown, Control+K, Control+G, Control+E, Control+V, ...)',
  'offline | online   (the network goes or comes back)',
  'reload | close-tab | open-tab',
  'open-link <address on this server, e.g. chat/<id>, or the whole address a copied link printed>',
  `wait <seconds>   (does nothing for 1 to ${String(WAIT_MAX_S)} s, then shows the screen)`,
];

/**
 * What `click` tells an element by: its label or text, its address, the named box around it and
 * the landmarks it sits in (outermost first: `main`, `region "Kanallar"`), so that the same
 * control in two places reads apart (P20 (hc) (4)). Runs in the page.
 */
function elementFacts(element: Element): {
  name: string;
  href: string;
  context: string;
  landmarks: string[];
} {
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
  // A landmark's accessible name: its label, else the texts it is labelled by, shortened.
  const nameOf = (landmark: Element): string => {
    const own = landmark.getAttribute('aria-label')?.trim() ?? '';
    const by = (landmark.getAttribute('aria-labelledby') ?? '')
      .split(/\s+/)
      .map((id) => (id === '' ? '' : (document.getElementById(id)?.textContent ?? '')))
      .join(' ')
      .replace(/\s+/g, ' ')
      .trim();
    const name = own === '' ? by : own;
    return name.length <= 60 ? name : `${name.slice(0, 59)}…`;
  };
  const roles = new Set([
    'main',
    'navigation',
    'complementary',
    'region',
    'form',
    'search',
    'banner',
    'contentinfo',
    'dialog',
    'alertdialog',
  ]);
  const implicit: Record<string, string> = {
    MAIN: 'main',
    NAV: 'navigation',
    ASIDE: 'complementary',
    SECTION: 'region',
    FORM: 'form',
  };
  const landmarks: string[] = [];
  for (let up = element.parentElement; up !== null; up = up.parentElement) {
    const role = up.getAttribute('role') ?? implicit[up.tagName] ?? '';
    if (!roles.has(role)) continue;
    const name = nameOf(up);
    // A section or a form is a landmark only with a name.
    if ((role === 'region' || role === 'form') && name === '') continue;
    landmarks.unshift(name === '' ? role : `${role} "${name}"`);
  }
  return { name: label ?? text, href: element.getAttribute('href') ?? '', context, landmarks };
}

/** An answer meant for the agent: a sentence that says what was looked for and not found. */
class SeatError extends Error {}

/** A person the people search did not offer, said in a sentence. */
function notOffered(error: PersonNotOffered): string {
  const said =
    error.says === ''
      ? `it offered no one within ${String(OFFER_MS / 1000)} s`
      : `it says "${error.says}"`;
  return `nobody named "${error.person}" is offered by the people search (${said}); it finds a person by the start of the full name`;
}

function isTimeout(error: unknown): error is Error {
  return error instanceof Error && error.name === 'TimeoutError';
}

/**
 * A Playwright failure said in a sentence (no library text reaches an answer). A timeout says
 * what stood in the way and what to do (answers.ts); `newest` is the newest-messages button's name
 * when it is on the screen.
 */
function reason(error: unknown, newest: string | null = null): string {
  if (error instanceof SeatError) return error.message;
  const text = error instanceof Error ? error.message : String(error);
  if (isTimeout(error)) return timeoutAnswer(text, newest);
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

/** The chat list's scrolling box: its position, its end, its height and its middle on screen. */
interface ListBox {
  readonly top: number;
  readonly max: number;
  readonly height: number;
  readonly x: number;
  readonly y: number;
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
  /** The tab's last load (reload, open-link, a new tab) failed. */
  #loadFailed = false;
  /** The page's language the agent was last told of (the screen starts in Turkish). */
  #told: 'tr' | 'en' = 'tr';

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
          await this.#load(() => this.launch());
          notes.push('the browser had ended: the seat opened it again, on the start page');
        } else if (!this.hasPage) {
          const opened = await this.#load(() => this.reopenTab()).then(
            () => '',
            (error: unknown) => ` (the app did not load in it: ${reason(error)})`,
          );
          notes.push(`no tab was open: the seat opened one first, on the start page${opened}`);
        }
      }
      if (this.hasPage) this.page.setDefaultTimeout(STEP_MS);
      // The commands look for the app's names in the language the page is in now.
      await this.followLanguage();
      this.#deadline = Date.now() + COMMAND_MS;
      const said = await this.#withTimeout(this.#command(command, args));
      outcome = said === '' ? 'ok' : `ok: ${said}`;
      await new Promise((resolve) => setTimeout(resolve, 1_000));
      // A command may have switched the language: the retry button is looked for by its new name.
      await this.followLanguage().catch(() => this.language);
      await this.noteFailedSends().catch(() => undefined);
    } catch (error) {
      outcome = `ERROR: ${await this.#why(error)}`;
      await this.followLanguage().catch(() => this.language);
    }
    if (this.language !== this.#told) {
      this.#told = this.language;
      notes.push(
        `the page is in ${LANGUAGE_NAMES[this.language]} now: the commands follow it; name things as the screen shows them`,
      );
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
      // A person not offered is answered by the command, which leaves the dialog first.
      if (error instanceof SeatError || error instanceof PersonNotOffered) throw error;
      throw new SeatError(`could not ${what}: ${await this.#why(error)}`);
    }
  }

  /**
   * `reason` with what the screen adds: a click that something lay over is most often under the
   * timeline's floating button for the newest messages, so its name is read when it is shown.
   */
  async #why(error: unknown): Promise<string> {
    const covered =
      isTimeout(error) && timeoutKind(error.message) === 'covered' && this.hasPage
        ? await this.#newestShown().catch(() => null)
        : null;
    return reason(error, covered);
  }

  /** The name of the timeline's button for the newest messages, when it is shown; else null. */
  async #newestShown(): Promise<string | null> {
    const newest = this.page.getByRole('main').getByRole('button', { name: familyPattern(NEWEST) });
    if (!(await isShown(newest))) return null;
    const text = await newest
      .first()
      .innerText({ timeout: 2_000 })
      .then((shown) => shown.replace(/\s+/g, ' ').trim())
      .catch(() => '');
    return text === '' ? null : text;
  }

  /** What the screen shows, as the accessibility tree gives it. */
  async look(): Promise<string> {
    if (!this.hasPage) return `seat ${String(this.ordinal)} (${this.name}): no tab is open`;
    const page = this.page;
    const url = new URL(page.url());
    const head =
      `seat ${String(this.ordinal)} · ${this.name} · ${this.browser} · ` +
      `${(await this.#foreign()) ?? `${url.pathname}${url.search}`} · ${LANGUAGE_NAMES[this.language]} · network ${this.isCut ? 'OFF' : 'on'}`;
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
    // The chat list draws only the rows in view: a line after it says how many it holds besides
    // and how to reach them, so that the next row below is not taken for a missing one.
    const note = trees.length === 0 ? null : chatListNote(await this.#undrawn());
    // A long screen keeps what a person looks at (a dialog, the main pane, the section's list
    // pane, the side panel) and cuts the navigation and the chat list first (P20 (gy) 6).
    const cut =
      trees.length === 0
        ? '(the screen could not be read)'
        : cutScreen(
            trees.join('\n'),
            LOOK_LIMIT - (note === null ? 0 : note.length + 16),
            CHAT_LIST,
          ).text;
    const tree = note === null ? cut : afterList(cut, CHAT_LIST, note);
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

  /**
   * Runs a load of the tab (reload, open-link, a new tab) and remembers whether it failed: right
   * after a failed load the tab's address can still be the app's while it shows an error page.
   */
  async #load<T>(work: () => Promise<T>): Promise<T> {
    try {
      const done = await work();
      this.#loadFailed = false;
      return done;
    } catch (error) {
      this.#loadFailed = true;
      throw error;
    }
  }

  /** A tab that does not show the app: an error page, or an empty tab. */
  async #foreign(): Promise<string | null> {
    const url = new URL(this.page.url());
    if (url.origin === new URL(this.env.baseUrl).origin) {
      if (!this.#loadFailed) return null;
      // The last load failed: the app is there only if its navigation is.
      const app = await appNavigation(this.page)
        .count()
        .catch(() => 0);
      if (app > 0) {
        this.#loadFailed = false;
        return null;
      }
      return 'an error page (the last load failed and the app is not loaded in the tab)';
    }
    return /error/i.test(url.protocol)
      ? "the browser's own error page (the app is not loaded in the tab)"
      : 'an empty tab (the app is not loaded in it)';
  }

  /**
   * The open page as an answer names it: its heading and its address. After a load (`settle`)
   * the heading is read once it stops changing, a few seconds at most: a channel's heading shows
   * its bare name until the team list arrives (P20 (fz), (hc) (4)). A conversation's heading that
   * settled without a team says that a channel's team may still follow (the list can come late).
   */
  async #where(settle = false): Promise<string> {
    if (!this.hasPage) return 'no tab';
    const foreign = await this.#foreign();
    if (foreign !== null) return foreign;
    const read = (timeout: number) =>
      this.page
        .getByRole('main')
        .getByRole('heading')
        .first()
        .innerText({ timeout })
        .then((text) => text.trim())
        .catch(() => '');
    let heading: string;
    let still = '';
    if (settle) {
      const settled = await settledText(() => read(1_000));
      heading = settled.text;
      if (!settled.settled)
        still = ' (the heading was still changing when the seat read it: look again in a moment)';
    } else heading = await read(3_000);
    // Read after the wait: the app may redirect its start address meanwhile.
    const url = new URL(this.page.url());
    const address = `${url.pathname.replace(/^\//, '')}${url.search}`;
    if (settle && still === '') still = bareTitleNote(heading, address);
    return heading === ''
      ? `the page ${address || '/'}${still}`
      : `"${excerpt(heading)}" (${address})${still}`;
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

  /**
   * The chat list's scrolling box after the next frame (the list draws only the rows in view):
   * where it is, how far it goes, its height and its middle on the screen; null when the whole
   * list fits and nothing scrolls. A list that cannot be read is an error, never "it fits".
   */
  async #listBox(): Promise<ListBox | null> {
    return chatList(this.page, this.t)
      .first()
      .evaluate(
        async (list) => {
          await new Promise((resolve) =>
            requestAnimationFrame(() => requestAnimationFrame(resolve)),
          );
          for (let box: Element | null = list; box !== null; box = box.parentElement) {
            const overflow = getComputedStyle(box).overflowY;
            if (
              (overflow === 'auto' || overflow === 'scroll') &&
              box.scrollHeight > box.clientHeight
            ) {
              const rect = box.getBoundingClientRect();
              return {
                top: box.scrollTop,
                max: box.scrollHeight - box.clientHeight,
                height: box.clientHeight,
                x: rect.left + rect.width / 2,
                y: rect.top + rect.height / 2,
              };
            }
          }
          return null;
        },
        undefined,
        { timeout: 5_000 },
      );
  }

  /** Wheels over the chat list to its top, as a person does; the list's box after it. */
  async #listToTop(): Promise<ListBox | null> {
    let box = await this.#listBox();
    if (box !== null) await this.page.mouse.move(box.x, box.y);
    for (let tries = 0; tries < 100 && box !== null && box.top > 0; tries += 1) {
      await this.page.mouse.wheel(0, -4 * box.height);
      box = await this.#listBox();
    }
    return box;
  }

  /**
   * Every row of the chat list, not only those drawn: the list is wheeled from its top to its end
   * the way a person reads it, a little under a screen at a time, and the rows are gathered in
   * the list's order. The list is wheeled back to its top afterwards: a list left at its end
   * made the next `look` show only its last rows (P20 (hc) (4)).
   */
  async #allRows(): Promise<FoundRow[]> {
    let box = await this.#listToTop();
    const seen = new Map<string, FoundRow>();
    let moved = false;
    for (let tries = 0; tries < 150; tries += 1) {
      for (const row of await this.#listRows()) if (!seen.has(row.href)) seen.set(row.href, row);
      if (box === null || box.top >= box.max - 1) break;
      const from = box.top;
      await this.page.mouse.move(box.x, box.y);
      await this.page.mouse.wheel(0, Math.max(100, Math.floor(box.height * 0.7)));
      moved = true;
      box = await this.#listBox();
      if (box !== null && box.top <= from) break;
    }
    if (moved) await this.#listToTop();
    return [...seen.values()];
  }

  /**
   * The rows the chat list holds and does not draw, from the rows' own position in the whole
   * when the page gives it, else from the list's scroll box; null when the list is not on the
   * screen or cannot be read (no line is printed then).
   */
  async #undrawn(): Promise<Undrawn | null> {
    const list = chatList(this.page, this.t);
    if (!(await isShown(list))) return null;
    const facts = await list
      .first()
      .evaluate(
        async (element): Promise<ListFacts> => {
          await new Promise((resolve) =>
            requestAnimationFrame(() => requestAnimationFrame(resolve)),
          );
          const items = Array.from(element.children).filter(
            (child) => child.getAttribute('role') === 'listitem',
          );
          const positions = Array.from(
            element.querySelectorAll('[aria-posinset][aria-setsize]'),
          ).map((row) => ({
            pos: Number(row.getAttribute('aria-posinset')),
            size: Number(row.getAttribute('aria-setsize')),
          }));
          // The list's own scroll box: the nearest box that may scroll, whether or not it does.
          let scroller: Element | null = element;
          while (scroller !== null) {
            const overflow = getComputedStyle(scroller).overflowY;
            if (overflow === 'auto' || overflow === 'scroll') break;
            scroller = scroller.parentElement;
          }
          const first = items[0]?.getBoundingClientRect();
          const last = items.at(-1)?.getBoundingClientRect();
          if (
            scroller === null ||
            first === undefined ||
            last === undefined ||
            scroller.scrollHeight <= scroller.clientHeight
          )
            return {
              drawn: items.length,
              positions,
              scrolls: false,
              abovePx: 0,
              belowPx: 0,
              pitch: 0,
            };
          // The scroll content's top, on the screen.
          const origin =
            scroller.getBoundingClientRect().top + scroller.clientTop - scroller.scrollTop;
          return {
            drawn: items.length,
            positions,
            scrolls: true,
            abovePx: first.top - origin,
            belowPx: scroller.scrollHeight - (last.bottom - origin),
            pitch: items.length > 1 ? (last.top - first.top) / (items.length - 1) : first.height,
          };
        },
        undefined,
        { timeout: 5_000 },
      )
      .catch(() => null);
    return facts === null ? null : undrawnRows(facts);
  }

  /** Brings the row with `href` into the list's drawn part (it may be further down). */
  async #reveal(href: string): Promise<void> {
    const row = chatList(this.page, this.t).locator(`a[href="${href}"]`);
    if ((await row.count()) > 0) return;
    let box = await this.#listToTop();
    for (let tries = 0; tries < 150 && (await row.count()) === 0; tries += 1) {
      if (box === null || box.top >= box.max - 1) break;
      const from = box.top;
      await this.page.mouse.move(box.x, box.y);
      await this.page.mouse.wheel(0, Math.max(100, Math.floor(box.height * 0.7)));
      box = await this.#listBox();
      if (box !== null && box.top <= from) break;
    }
  }

  async #open(args: readonly string[]): Promise<string> {
    const page = this.page;
    const t = this.t;
    if (args.join(' ').trim() === '')
      throw new SeatError('open what? give the chat title or a part of it');
    if (!(await isShown(chatList(page, t)))) {
      await this.#step(`open the ${t.shell('navChat')} section`, () => rail(page, t, 'navChat'));
      await visible(chatList(page, t), 5_000).catch(() => undefined);
    }
    // The whole list, not only the rows drawn: the title named may be further down.
    const rows = await this.#step('read the chat list', () => this.#allRows());
    const { fragment, pick, tier, matches } = findTitles(args, rows);
    if (matches.length === 0)
      throw new SeatError(
        `no chat in the list is titled "${fragment}" or has it in its title (all ${plural(rows.length, 'chat', 'chats')} of the list were looked at; only titles count, never the last message; a channel's title carries its team once the app has the team list, so a title with the team can miss for a moment after the page loads; press Control+K searches people and chats)`,
      );
    let chosen = matches[0];
    if (matches.length > 1) {
      const listing = matches
        .map(
          (row, index) =>
            `  ${pickWord(index + 1)} "${row.title}" · ${row.href.replace(/^\//, '')}${row.time === '' ? '' : ` · ${row.time}`}${row.preview === '' ? '' : ` · last: "${excerpt(row.preview, 50)}"`}`,
        )
        .join('\n');
      // Channels of different teams that share a name ("Genel · Operasyon", "Genel · Satış"):
      // the title with the team names one of them for good, a number only for now.
      const titles = new Set(matches.map((row) => foldTitle(row.title)));
      const byTitle =
        titles.size === matches.length
          ? ` or by its whole title as the list shows it (open "${matches[0]?.title ?? ''}")`
          : '';
      // Rows that read exactly alike (two channels before the app has the team list, both shown
      // by their bare name) cannot be told apart on the screen: a number would pick one blind.
      const alike =
        titles.size === matches.length
          ? ''
          : ` Some of them read exactly alike, so a number cannot say which one you get: a channel's title gains its team once the app has the team list (look again in a moment), otherwise open-link the address listed.`;
      const byNumber =
        alike === ''
          ? `${pickAsk(`open "${fragment}"`)}; the numbers follow the list's order now, which moves when messages arrive${byTitle}, or open-link its address:`
          : alike.trim();
      if (pick === null || pick < 1 || pick > matches.length)
        throw new SeatError(
          `${String(matches.length)} chats of the list ${tier === 'exact' ? 'are titled' : 'have in their title'} "${fragment}"; none was opened. ${byNumber}\n${listing}`,
        );
      const picked = matches[pick - 1];
      if (
        picked !== undefined &&
        matches.some((row) => row !== picked && foldTitle(row.title) === foldTitle(picked.title))
      )
        throw new SeatError(
          `${pickWord(pick)} "${picked.title}" reads exactly like another chat of the list; none was opened.${alike}\n${listing}`,
        );
      chosen = picked;
    }
    if (chosen === undefined) throw new SeatError('no chat was picked');
    const target = chosen;
    await this.#step(`open the chat "${target.title}"`, async () => {
      await this.#reveal(target.href);
      await chatList(page, t).locator(`a[href="${target.href}"]`).first().click();
      await page.waitForURL((url) => url.pathname === target.href, { timeout: STEP_MS });
    });
    await visible(page.getByRole('main').getByRole('heading').first(), 5_000).catch(
      () => undefined,
    );
    const how =
      matches.length > 1
        ? ` (${pickWord(pick ?? 1)} of ${String(matches.length)} matching chats)`
        : tier === 'partial'
          ? ` (the one chat of ${String(rows.length)} in the list whose title contains "${fragment}")`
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
        // The words only a screen reader hears inside it (a mention's "bahsetme: ").
        const hidden =
          body === null
            ? []
            : Array.from(body.querySelectorAll('.sr-only'), (node) => node.textContent);
        return {
          key: labelId,
          label: label.replace(/\s+/g, ' ').trim(),
          spoken: body instanceof HTMLElement ? body.innerText : '',
          hidden,
          target: article.getAttribute('aria-current') === 'true',
        };
      });
    const shape = ({ key, label, spoken, hidden, target }: ReturnType<typeof read>[number]) => {
      const body = withoutHidden(spoken, hidden);
      return {
        key,
        label: labelWithout(label, JUMP_TARGET),
        body,
        ...(body === spoken ? {} : { spoken }),
        ...(target ? { jumpTarget: true } : {}),
      };
    };
    const main = await timeline(this.page, this.t)
      .getByRole('article')
      .evaluateAll(read)
      .catch(() => []);
    const pane = await threadPane(this.page, this.t)
      .getByRole('article')
      .evaluateAll(read)
      .catch(() => []);
    return [
      ...main.map((row) => ({ ...shape(row), pane: 'timeline' as const })),
      // The pane's first message is the thread's root.
      ...pane.map((row, index) => ({
        ...shape(row),
        pane: 'thread' as const,
        root: index === 0,
      })),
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
    if (matching.length === 0) throw new SeatError(await this.#notDrawn(fragment, all.length));
    const inTimeline = matching.filter((row) => row.pane === 'timeline');
    const pool = roots && inTimeline.length > 0 ? inTimeline : matching;
    const message = pool.at(-1);
    if (message === undefined) throw new SeatError('no message was picked');
    // A thread's root shows twice while its pane is open (once in each place) and counts once.
    const others = distinctMessages(matching, all) - 1;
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

  /**
   * Why no message matched: the commands see only the rows the timeline draws now (it draws those
   * near the view), so the message may be above or below; the timeline's button for the newest
   * messages, when shown, says the conversation is scrolled away from them.
   */
  async #notDrawn(fragment: string, drawn: number): Promise<string> {
    if (drawn === 0 && !(await isShown(timeline(this.page, this.t))))
      throw new SeatError('no conversation is open here (use open first)');
    return notDrawnAnswer(fragment, await this.#newestShown());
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

  /** What the page's clipboard holds (null when the browser does not let it be read). */
  async #clipboard(): Promise<string | null> {
    return this.page.evaluate(() => navigator.clipboard.readText()).catch(() => null);
  }

  /**
   * An address of the pilot's own server as the product copied it, whole (a person pastes the
   * whole address, and only that is drawn as a link); anything else stays unread.
   */
  #address(text: string): string | null {
    return ownAddress(text, new URL(this.env.baseUrl).origin);
  }

  /**
   * After "Mesaj bağlantısını kopyala": the address the click put on the clipboard. `before` is
   * what the clipboard held before the click: only a value that changed is printed as copied, since
   * an announcement ("Bağlantı kopyalandı") stays from an earlier copy and proves nothing.
   */
  async #copied(before: string | null): Promise<string> {
    const announcer = this.page.locator('[data-announcer]');
    const failed = announcer
      .filter({ hasText: CATALOGS.tr.actions('linkCopyFailed') })
      .or(announcer.filter({ hasText: CATALOGS.en.actions('linkCopyFailed') }));
    let now: string | null = null;
    const until = Date.now() + 3_000;
    while (Date.now() < until) {
      now = await this.#clipboard();
      if (now !== null && now !== before) break;
      await new Promise((resolve) => setTimeout(resolve, 150));
    }
    if (now === null) return 'the copied address could not be read back in this browser';
    if (now === before) {
      if ((await failed.count().catch(() => 0)) > 0)
        return `the clipboard did not change and the last announcement is "${this.t.actions('linkCopyFailed')}": the link was not copied`;
      const held = this.#address(now);
      return held === null
        ? 'the clipboard did not change: the link was not copied'
        : `the clipboard still holds what it held before the click (${held}): either this is the same link copied again, or nothing was copied`;
    }
    const address = this.#address(now);
    // Only an address of the pilot's own server is printed; anything else stays unread.
    if (address === null) return 'the clipboard holds no address of this server';
    return `copied ${address} (open-link takes it as it is; write it, or press Control+V in a field, to put it in a message)`;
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
    // A long text goes in the way a person enters one: pasted, whatever its lines. Judged on the
    // whole text, so that many short lines are not typed key by key past the command's time.
    const paste =
      list.reduce((sum, piece) => sum + (piece.kind === 'text' ? piece.text.length : 0), 0) >
      PASTE_FROM;
    for (const piece of list) {
      if (piece.kind === 'break') {
        await this.#step('start a new line (Shift+Enter)', () => field.press('Shift+Enter'));
      } else if (piece.kind === 'mention') {
        await this.#mention(field, piece.name);
      } else if (paste) {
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
    const list = page.getByRole('listbox', { name: t.composerParts('mentionListLabel') });
    const escaped = name.replace(/[.*+?^${}()|[\]\\]/g, '\\$&').replace(/\s+/g, '\\s+');
    const option = list.getByRole('option', { name: new RegExp(`^\\s*@?${escaped}(\\s|$)`, 'i') });
    const quiet = [
      t.composerParts('mentionNone'),
      t.composerParts('mentionFailed'),
      t.composerParts('mentionTypeName'),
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
    // The conversation as the screen names it, read before the send: the answer says where it went.
    const where = await this.#where();
    try {
      await this.#compose(field, list);
      const value = await field.inputValue();
      if (!holdsText(value, expected))
        throw new SeatError(
          `after typing, ${what} held ${String(value.length)} characters where ${String(expected.length)} were meant`,
        );
      // A list the text opened by itself (an "@" in plain text) would take the Enter.
      const lists = this.page.getByRole('listbox', {
        name: this.t.composerParts('mentionListLabel'),
      });
      if (await isShown(lists)) await field.press('Escape');
      this.#inTime();
      await field.press('Enter');
    } catch (error) {
      await this.#empty(field);
      throw new SeatError(`${await this.#why(error)}; nothing was sent and ${what} is empty again`);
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
    return `sent one message${lines > 1 ? ` of ${String(lines)} lines` : ''} in ${where} (${plural(expected.length, 'character', 'characters')}): "${excerpt(expected)}"`;
  }

  // ---- teams ------------------------------------------------------------------------------

  /** Opens one of the user's teams by its name (`#n` picks one of several) or `teams/<id>`. */
  async #team(given: string): Promise<{ name: string; where: string }> {
    const page = this.page;
    const t = this.t;
    await this.#step(`open the ${t.shell('navTeams')} section`, () => openTeamsSection(page, t));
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
      // A trailing "#n" may be part of a team's name ("Operasyon #2"): the whole name first.
      const asName = teams.filter((team) => fold(team.name) === fold(given));
      const split = splitPick([given]);
      const whole = asName.length > 0;
      const name = whole ? given : split.words.join(' ');
      const pick = whole ? null : split.pick;
      const named = whole ? asName : teams.filter((team) => fold(team.name) === fold(name));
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
            `  ${teamPick(name, index + 1)} ${team.href.replace(/^\//, '')}${shown.length === 0 ? '' : ` · channels you are in: ${shown.join(', ')}`}`,
          );
        }
        throw new SeatError(
          `${String(named.length)} of your teams are named "${name}"; nothing was done. Name one as "${name} #n", the number inside the name's quotes (${QUOTE_THE_PICK}), or by its address (teams/<id>); the team page (open-link) shows its description, owner and members:\n${lines.join('\n')}`,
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
    const split = splitPick(args);
    const [given = ''] = split.words.slice(1);
    const role = given as Clickable | '';
    if ((split.words[0] ?? '').trim() === '')
      throw new SeatError('click what? give its accessible name');
    if (role !== '' && !CLICKABLE.includes(role))
      throw new SeatError(`click works on ${CLICKABLE.join(', ')}`);
    const roles: readonly Clickable[] = role === '' ? CLICKABLE : [role];
    // Each candidate is pinned to its element when found: the list may reorder (a message
    // arrives) before the click, and the click must land on the element the answer names.
    const found: { locator: Locator; handle: ElementHandle; role: Clickable }[] = [];
    const collect = async (patterns: readonly RegExp[]): Promise<number> => {
      for (const pattern of patterns) {
        for (const each of roles) {
          const all = page.getByRole(each, { name: pattern });
          const count = await all.count();
          for (let index = 0; index < count; index += 1) {
            const one = all.nth(index);
            if (!(await one.isVisible().catch(() => false))) continue;
            const handle = await one.elementHandle({ timeout: 2_000 }).catch(() => null);
            if (handle !== null) found.push({ locator: one, handle, role: each });
          }
        }
        if (found.length > 0) return found.length;
      }
      return found.length;
    };
    let name = split.words[0] ?? '';
    let pick = split.pick;
    // A trailing "#n" may be part of the name ("Sprint #2"): the whole name, exactly, first.
    const whole = args.join(' ').trim();
    if (pick !== null && split.words.length === 1) {
      const [exact] = namePatterns(whole);
      if (exact !== undefined) await collect([exact]);
      if (found.length > 0) {
        name = whole;
        pick = null;
      }
    }
    if (found.length === 0) await collect(namePatterns(name));
    // The timeline's button for the newest messages changes its words, not only its count, when
    // new messages arrive: any of its names finds it.
    const newest = sameControl(name, NEWEST);
    let alias = '';
    if (found.length === 0 && newest && (await collect([familyPattern(NEWEST)])) > 0)
      alias =
        " (the timeline's button for the newest messages: its name changes when new messages arrive)";
    if (found.length === 0) {
      const t = this.t;
      const folded = fold(name);
      // Things with the name that are on the page but not shown or hidden from the screen
      // reader (a closed panel, the page under a dialog): counted for the answer only.
      const broad = namePatterns(name).at(-1) ?? new RegExp('(?!)');
      const counts = await Promise.all(
        roles.map((each) =>
          page
            .getByRole(each, { name: broad, includeHidden: true })
            .count()
            .catch(() => 0),
        ),
      );
      const hidden = counts.reduce((sum, count) => sum + count, 0);
      throw new SeatError(
        clickMiss({
          name,
          hidden,
          rowAction:
            folded.length >= 3 && ROW_ACTIONS.some((action) => fold(action).includes(folded)),
          newest: newest
            ? [
                t.timeline('newMessagesButton', { count: 0 }),
                t.timeline('newMessagesButton', { count: 3 }),
              ]
            : null,
        }),
      );
    }
    try {
      return (await this.#clickFound(name, role, pick, found)) + alias;
    } finally {
      await Promise.all(found.map(({ handle }) => handle.dispose().catch(() => undefined)));
    }
  }

  async #clickFound(
    name: string,
    role: Clickable | '',
    pick: number | null,
    found: readonly { locator: Locator; handle: ElementHandle; role: Clickable }[],
  ): Promise<string> {
    const page = this.page;
    const described = await Promise.all(
      found.map(async ({ locator, handle, role: kind }) => {
        const facts = await handle
          .evaluate(elementFacts)
          .catch(() => ({ name: '', href: '', context: '', landmarks: [] as string[] }));
        // The accessible name, as a screen reader gets it (not the drawn badge's digits), when
        // the locator still finds the pinned element; else the element's own label or text.
        const snapshot = await locator.ariaSnapshot({ timeout: 2_000 }).catch(() => '');
        const same = await locator
          .evaluate((element, pinned) => element === pinned, handle)
          .catch(() => false);
        const spoken = same ? snapshotName(snapshot) : null;
        return {
          role: kind,
          name: excerpt(spoken ?? facts.name, 70),
          raw: facts,
          href: facts.href.replace(/^\//, ''),
          context: facts.context,
          landmarks: facts.landmarks,
        };
      }),
    );
    // Where each one sits is said only when the name matched several things.
    const say = (index: number): string => {
      const one = described[index];
      return one === undefined ? '' : sayCandidate(one, found.length > 1);
    };
    let index = 0;
    if (found.length > 1) {
      if (pick === null || pick < 1 || pick > found.length)
        throw new SeatError(
          `${String(found.length)} things on the screen are named "${name}"; nothing was clicked. ${pickAsk(`click "${name}"${role === '' ? '' : ` ${role}`}`)}; it counts every match on the screen, in the screen's order (the list on the left before the main pane).${twoPlacesNote(described)}\n${described.map((_, each) => `  ${pickWord(each + 1)} ${say(each)}`).join('\n')}`,
        );
      index = pick - 1;
    }
    const target = found[index];
    const shown = described[index];
    if (target === undefined || shown === undefined) throw new SeatError('nothing was picked');
    // The pinned element must still be what the answer names (a row reused for another item).
    const now = await target.handle.evaluate(elementFacts).catch(() => null);
    if (
      now?.name !== shown.raw.name ||
      now.href !== shown.raw.href ||
      now.context !== shown.raw.context ||
      now.landmarks.join(' › ') !== shown.raw.landmarks.join(' › ')
    )
      throw new SeatError(
        `${say(index)} changed or left the screen while the command looked; nothing was clicked (run it again)`,
      );
    // The one user action the pilot cannot take back (SIGN_OUT), in either language.
    const label = [
      (await target.handle.getAttribute('aria-label')) ?? '',
      await target.handle.innerText().catch(() => ''),
      shown.name,
    ];
    if (namedAs(label, SIGN_OUT))
      throw new SeatError(
        'signing out is not possible in the pilot: the seat could not sign in again',
      );
    const copying = namedAs([shown.name], COPY_LINK);
    const held = copying ? await this.#clipboard() : null;
    const before = page.url();
    await this.#step(`click ${say(index)}`, () => target.handle.click({ timeout: STEP_MS }));
    await new Promise((resolve) => setTimeout(resolve, 500));
    const parts = [`clicked ${say(index)}`];
    if (found.length > 1) parts.push(`(${pickWord(index + 1)} of ${String(found.length)})`);
    if (copying) parts.push(`; ${await this.#copied(held)}`);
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
          throw new SeatError(
            'section is one of sohbet, takımlar, etkinlik, arama, ayarlar (or chat, teams, activity, search, settings)',
          );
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
        // Found only in the thread pane (its row in the main timeline is not drawn): that thread
        // is the one open, and the pane's copy has no button that opens it.
        if (message.pane === 'thread')
          return message.root === true
            ? `the thread of ${describeMessage(message)} is already open in the side pane; nothing was clicked${others}`
            : `${describeMessage(message)} is a reply in the open thread, not its first message (a reply has no thread of its own); nothing was clicked${others}`;
        // Two steps, each named in an answer: the click, then the pane it opens.
        const summary = row.getByRole('button', { name: /yanıt|reply/i });
        if ((await summary.count()) > 0)
          await this.#step(THREAD_STEPS.click, () => summary.first().click());
        else
          await this.#step(THREAD_STEPS.hover, async () =>
            (await rowActions(row, t))
              .getByRole('button', { name: t.actions('replyInThread') })
              .click(),
          );
        await this.#step(THREAD_STEPS.pane, () => visible(threadPane(this.page, t)));
        return `opened the thread of ${describeMessage(message)}${others}`;
      }
      case 'reply': {
        const { row, message, others } = await this.#target(first, true);
        const pane = threadPane(this.page, t);
        let opened = false;
        if (message.pane === 'timeline') {
          const open =
            (await isShown(pane)) &&
            (await this.#shownMessages()).some(
              (shown) => shown.pane === 'thread' && fold(shown.body) === fold(message.body),
            );
          if (!open) {
            await this.#step('open the thread', async () =>
              (await rowActions(row, t))
                .getByRole('button', { name: t.actions('replyInThread') })
                .click(),
            );
            opened = true;
          }
        }
        const field = pane.getByRole('textbox', { name: t.composer('replyLabel') });
        let sent: string;
        try {
          await this.#step("reach the thread's reply field", () => visible(field));
          sent = await this.#send(
            field,
            rest(1),
            "the thread's reply field",
            t.composer('replyLabel'),
          );
        } catch (error) {
          // The screen is not as it was: say so.
          if (!opened) throw error;
          throw new SeatError(
            `${reason(error)} (before writing, this command opened the thread of ${describeMessage(message)} in the side pane, in place of whatever the pane showed; it stays open)`,
          );
        }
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
        const editor = this.page.getByRole('textbox', { name: t.composerParts('editLabel') });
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
              ? `${await this.#why(error)}; the edit field is still open (press Escape leaves it)`
              : `${await this.#why(error)}; the edit was left and the message is unchanged`,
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
        const held = await this.#clipboard();
        const picked = await this.#menu(row, item);
        const copied = namedAs([picked], COPY_LINK) ? `; ${await this.#copied(held)}` : '';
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
        return `searched for "${words}": ${plural(count, 'result', 'results')} on the screen${count > 0 ? '; result <n> opens one' : ''}`;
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
        // A hit in a reply opens its thread beside the conversation, the reply marked there.
        const reply = new URL(this.page.url()).searchParams.has('thread');
        const pane =
          reply &&
          (await visible(threadPane(this.page, t), 5_000).then(
            () => true,
            () => false,
          ));
        const thread = !reply
          ? ''
          : pane
            ? '; the hit is a reply: its thread is open in the side pane, the reply marked there'
            : '; the hit is a reply, but its thread pane did not open within 5 s';
        return `opened result ${String(index + 1)}: ${await this.#where()}${thread}`;
      }
      case 'new-chat': {
        const name = rest(0);
        if (name.trim() === '') throw new SeatError('new-chat <full name>');
        await this.#step(`start a chat with ${name}`, () => startChat(this.page, t, [name]));
        return `opened the chat with ${name}: ${await this.#where()}`;
      }
      case 'new-group': {
        if (args.length < 3)
          throw new SeatError('new-group <group name> "<full name>" "<full name>" ...');
        const people = args.slice(1);
        const single = singleWordNames(people);
        if (single.length > 0)
          throw new SeatError(
            fullNamesAsk('new-group "<group name>" "Ad Soyad" "Ad Soyad"', single),
          );
        try {
          await this.#step(`create the group "${first ?? ''}"`, () =>
            startChat(this.page, t, people, first, OFFER_MS),
          );
        } catch (error) {
          if (!(error instanceof PersonNotOffered)) throw error;
          // As a person leaves it: Escape empties the search, the back button leaves the page,
          // and the people picked so far are not kept for a group nobody created.
          const page = this.page;
          await page.keyboard.press('Escape').catch(() => undefined);
          await page
            .getByRole('button', { name: t.people('back') })
            .first()
            .click({ timeout: 5_000 })
            .catch(() => undefined);
          const left = !(await isShown(
            page.getByRole('combobox', { name: t.people('searchLabel') }),
          ));
          throw new SeatError(
            `${notOffered(error)}; no group was created and ${left ? `the New chat page was left with "${t.people('back')}"` : 'the New chat page is still open with the people picked so far'}`,
          );
        }
        return `created the group: ${await this.#where()}`;
      }
      case 'new-team':
        if (first === undefined) throw new SeatError('new-team <team name> [description]');
        await this.#step(`create the team "${first}"`, () =>
          createTeam(this.page, t, first, rest(1)),
        );
        return `created the team: ${await this.#where()}`;
      case 'new-channel': {
        if (first === undefined || second === undefined)
          throw new SeatError('new-channel <team name> <channel name> [public|private]');
        if (isLonePick(second)) throw new SeatError(lonePickAsk('new-channel', first, second));
        const team = await this.#team(first);
        try {
          await this.#step(`create the channel "${second}"`, () =>
            createChannel(this.page, t, {
              name: second,
              topic: '',
              visibility: args[2] === 'private' ? 'private' : 'public',
            }),
          );
        } catch (error) {
          // The app creates no second channel of the same name in a team: its dialog says so and
          // offers the one there is. Said plainly, the dialog left open for the agent to choose.
          const [lead = ''] = t.teams('channelExists', { name: '\u0000' }).split('\u0000');
          const dialog = this.page.getByRole('dialog', { name: t.teams('createChannelTitle') });
          if (lead.trim() !== '' && (await isShown(dialog.getByText(lead.trim()))))
            throw new SeatError(
              `"${team.name}" already has a channel named "${second}": the dialog says so and creates no second one; nothing was created. The dialog is still open: its button opens or joins the channel there is (click "${t.teams('goToChannel')}"), or press Escape`,
            );
          throw error;
        }
        return `created the channel in "${team.name}" (${team.where}): ${await this.#where()}`;
      }
      case 'add-people': {
        if (first === undefined || args.length < 2)
          throw new SeatError('add-people <"team name"> "<full name>" "<full name>" ...');
        const people = args.slice(1);
        if (isLonePick(people[0]))
          throw new SeatError(lonePickAsk('add-people', first, people[0] ?? ''));
        const single = singleWordNames(people);
        if (single.length > 0)
          throw new SeatError(
            fullNamesAsk('add-people "<team name>" "Ad Soyad" "Ad Soyad"', single),
          );
        const team = await this.#team(first);
        try {
          await this.#step(`add ${people.join(', ')}`, () =>
            addToTeam(this.page, t, team.name, people, OFFER_MS),
          );
        } catch (error) {
          if (!(error instanceof PersonNotOffered)) throw error;
          // As a person leaves it: Escape empties the search, a second one closes the dialog.
          const dialog = addTeamMembersDialog(this.page, t, team.name);
          for (let tries = 0; tries < 3 && (await isShown(dialog)); tries += 1)
            await this.page.keyboard.press('Escape');
          const open = await isShown(dialog);
          throw new SeatError(
            `${notOffered(error)}; nobody was added to "${team.name}" (${t.teams('add')} was not pressed) and ${open ? 'the dialog is still open (press Escape closes it)' : 'the dialog was closed with Escape'}`,
          );
        }
        return `added ${people.join(', ')} to "${team.name}" (${team.where})`;
      }
      case 'scroll': {
        const down = first === 'down';
        if (second === 'chats') {
          // The chat list, as a person wheels over it.
          if (!(await isShown(chatList(this.page, t))))
            throw new SeatError('the chat list is not on the screen (section sohbet shows it)');
          const box = await this.#listBox();
          if (box === null) return 'the whole chat list is on the screen; nothing to scroll';
          await this.page.mouse.move(box.x, box.y);
          await this.page.mouse.wheel(0, (down ? 0.7 : -0.7) * box.height);
          return `scrolled the chat list ${down ? 'down' : 'up'}`;
        }
        await timeline(this.page, t)
          .or(this.page.getByRole('main'))
          .first()
          .hover()
          .catch(() => undefined);
        await this.page.mouse.wheel(0, down ? 700 : -700);
        return `scrolled ${down ? 'down' : 'up'}`;
      }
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
          throw new SeatError(`${await this.#why(error)}; the field holds what it held before`);
        }
        return list.length === 0
          ? `emptied the field "${label}"`
          : `the field "${label}" now holds "${excerpt(expectedText(list))}" (not sent)`;
      }
      case 'press': {
        const key = first ?? '';
        if (!KEYS.has(key)) throw new SeatError(`press takes one of ${[...KEYS].join(', ')}`);
        // A key that activates the focused control (Enter with or without a modifier, Space) on a
        // sign-out button or menu item is the same refused action as clicking it.
        if (activatesControl(key)) {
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
                ];
          if (namedAs(label, SIGN_OUT))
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
        await this.#step('reload the page', () =>
          this.#load(() => this.page.reload({ timeout: 60_000 })),
        );
        // The app redirects its start address itself: the answer names where it landed.
        await appNavigation(this.page)
          .waitFor({ timeout: 10_000 })
          .catch(() => undefined);
        await this.page
          .waitForURL((url) => url.pathname !== '/', { timeout: 3_000 })
          .catch(() => undefined);
        return `reloaded: ${await this.#where(true)}`;
      case 'close-tab':
        if (!this.browserRunning || !this.hasPage) return 'no tab was open; nothing was closed';
        await this.closeTab();
        return 'closed the tab; open-tab opens a new one on the start page (so does any other command)';
      case 'open-tab':
        if (!this.browserRunning) {
          await this.close();
          await this.#step('start the browser', () => this.#load(() => this.launch()));
          return `the browser had ended; started it with one tab: ${await this.#where(true)}`;
        }
        if (this.hasPage)
          return `a tab is already open: ${await this.#where()}; nothing was opened`;
        try {
          await this.#load(() => this.reopenTab());
        } catch (error) {
          // The tab is there and the app did not load in it (the network is off, say).
          if (!this.#tabOpen()) throw new SeatError(`could not open a tab: ${reason(error)}`);
          return `opened a tab, but the app did not load in it (${reason(error)}): ${await this.#where()}`;
        }
        this.page.setDefaultTimeout(STEP_MS);
        return `opened a tab on the start page: ${await this.#where(true)}`;
      case 'open-link': {
        const target = new URL(first ?? '', this.env.baseUrl);
        if (
          target.origin !== new URL(this.env.baseUrl).origin ||
          target.username !== '' ||
          target.password !== ''
        )
          throw new SeatError('only addresses of this server open here');
        // The app's own pages only: the API answers a browser too, but that is not using the app.
        if (/^\/(api|ws|readyz|healthz|metrics)(\/|$)/i.test(target.pathname))
          throw new SeatError('only pages of the app open here, not its API');
        await this.#step(`open ${target.pathname}`, () =>
          this.#load(() => this.page.goto(target.href, { timeout: 60_000 })),
        );
        return `opened ${await this.#where(true)}`;
      }
      case 'wait': {
        const seconds = waitSeconds(first);
        if (seconds === null || args.length > 1)
          throw new SeatError(
            `wait takes a whole number of seconds from 1 to ${String(WAIT_MAX_S)} (wait 30)`,
          );
        // Nothing reaches the page; a browser that ends (a stop, a pause) ends the wait.
        const until = Date.now() + seconds * 1_000;
        while (Date.now() < until && this.browserRunning)
          await new Promise((resolve) => setTimeout(resolve, Math.min(500, until - Date.now())));
        if (Date.now() < until)
          throw new SeatError(
            'the browser closed while the seat waited (the pilot stopped or paused)',
          );
        return `waited ${plural(seconds, 'second', 'seconds')}`;
      }
      default:
        throw new SeatError(
          `unknown command "${command}"; the commands are:\n  ${SEAT_COMMANDS.join('\n  ')}`,
        );
    }
  }
}
