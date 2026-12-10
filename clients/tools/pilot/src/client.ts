// A scripted client (P21 (a)): a person who uses the app all day at a human pace, with pauses.
// Everything goes through the interface: the rig never calls the API on the person's behalf and
// never touches the app's store. When something fails the person does what a person would (sends
// again, dismisses the note and does it again, reloads, opens the browser again) and the journal
// says so; what counts is what the application did, which the product's own loss audit judges.
import type { Locator, Page } from 'playwright-core';
import { product } from '../../../apps/web/e2e/flows/text.ts';
import type { PilotPerson } from './layout.ts';
import { callLogTail, namedStep, shortError as short, writeState } from './match.ts';
import type { StateWords, WriteState } from './match.ts';
import { Person, failedKey } from './person.ts';
import type { PersonEnvironment } from './person.ts';
import {
  STEP_MS,
  addToTeam,
  chatList,
  composer,
  createChannel,
  createTeam,
  gone,
  isShown,
  listNames,
  messageRows,
  openConversationId,
  openListEntry,
  openTeam,
  rail,
  rowActions,
  rowMenu,
  search,
  send,
  startChat,
  stateWords,
  threadPane,
  timeline,
  typeInto,
  visible,
} from './ui.ts';

const WORDS = (
  'toplantı rapor proje sunucu müşteri bütçe takvim plan öneri sürüm güncelleme hata düzeltme ' +
  'görüşme yarın bugün hafta belge onay inceleme yayın ölçüm sonuç değerlendirme ekip öğle ' +
  'şimdi ağ güvenlik yedek kurulum lisans dosya bağlantı performans çalışma taslak sunum ' +
  'kahve mola akşam sabah müsait uygun tamam teşekkürler bakarım hallettim bekliyorum ' +
  'ilerleme durum öncelik risk karar not özet ek gönderdim aldım konuşalım kontrol'
).split(' ');

const EMOJI_PICK = 6;
const ACTION_TIMEOUT_MS = 150_000;
/**
 * A scripted network break: up to 20 s before the offline write, the write itself, up to 90 s
 * after it, the wait for the connection (up to 120 s) and the settle that follows.
 */
const DROP_TIMEOUT_MS = 360_000;
/** What is kept back from an action's budget for the steps after its settle. */
const MARGIN_MS = 10_000;
/** How long a write may stay on its way, the connection open, before the person calls it stuck. */
const SETTLE_MS = 45_000;
/** A write the app holds for the connection is looked at again for this long, then given up. */
const UNSETTLED_MS = 30 * 60_000;
/** The name of a row action no row offers, for the tour's failure on purpose (`absentRow`). */
const ABSENT_ACTION = 'absent action (tour)';

/**
 * How an action ended. A write (send, reply, mention, edit, delete) is `done` only when its row
 * says nothing waits any more (sent, saved, deleted): a send that reads "Bağlantı gelince
 * gönderilecek" (the list: "Sırada: …") or a delete that reads "Bağlantı gelince silinecek" is
 * `queued`, neither done nor failed, and is looked at again later (`settled` in the journal). A
 * send the server did not take ("Gönderilemedi") is `refused`: the person's step worked, the
 * product said no; the person sends it again (`#tend`) and the day's row counts it. A delete whose
 * stub is not on the screen to be read is `unseen`, never done: it is looked at again later like a
 * queued one. A write still waiting when the client is told to stop (`stop`, `upgrade`, a pause
 * for a reserved machine) is `unjudged`: the person went home before it could be judged; the
 * product's audit judges it.
 */
type Outcome = 'done' | 'skipped' | 'queued' | 'refused' | 'unseen' | 'unjudged';

/**
 * The order of a tour (`--tour`): every action kind once, the ones that need others after them;
 * last a failure on purpose (`absentRow`), so an evidence run's journal shows what a failed
 * action keeps.
 */
export const TOUR: readonly string[] = [
  'newDirect',
  'send',
  'edit',
  'send',
  'delete',
  'mention',
  'react',
  'reply',
  'read',
  'search',
  'activity',
  'newGroup',
  'newTeam',
  'newChannel',
  'drop',
  'retab',
  'secondTab',
  'reload',
  'checkList',
  'absentRow',
];

/** A write the app still held for the connection when its action ended. */
interface Unsettled {
  readonly action: string;
  readonly conversation: string;
  /** The row: by its body (a send, an edit), or by its row key (a delete's stub, `data-row`). */
  readonly body?: string;
  readonly key?: string;
  readonly thread: boolean;
  readonly since: number;
}

interface Sent {
  readonly body: string;
  readonly at: number;
}

/**
 * The message row an action chose, as the journal names it when the action fails: its row key
 * (`data-row`: an id, never text) and what kind of row it is. Whose it is and whom it mentions are
 * kinds, never names: `own` (the person's own), `mention` (`person` or `everyone`, from the row's
 * mention mark), `threadRoot` (it has replies), `newest` (the last row drawn in its list).
 */
interface Target {
  readonly key: string;
  readonly own: boolean;
  readonly mention: 'person' | 'everyone' | null;
  readonly threadRoot: boolean;
  readonly newest: boolean;
}

/** A pattern for a catalog text with a count in it, whatever the count (`7 yanıt`, `3 yeni mesaj`). */
function countPattern(samples: readonly string[]): RegExp {
  const alternatives = [...new Set(samples)].map((sample) =>
    sample.replace(/[.*+?^${}()|[\]\\]/g, '\\$&').replace(/\d+/g, '\\d+'),
  );
  return new RegExp(`^(?:${alternatives.join('|')})$`);
}

export interface ClientStatus {
  readonly ordinal: number;
  readonly name: string;
  readonly browser: string;
  readonly phase: string;
  readonly action: string | null;
  readonly lastActionAt: string | null;
  readonly actions: number;
  readonly failures: number;
  readonly recoveries: number;
  /** Writes the app still holds for the connection (`queued`), not judged yet. */
  readonly unsettled: number;
}

function pick<T>(items: readonly T[]): T {
  const item = items[Math.floor(Math.random() * items.length)];
  if (item === undefined) throw new Error('nothing to pick from');
  return item;
}

function between(low: number, high: number): number {
  return low + Math.random() * (high - low);
}

function withTimeout<T>(work: Promise<T>, ms: number, what: string): Promise<T> {
  let timer: NodeJS.Timeout | undefined;
  return Promise.race([
    work.finally(() => {
      clearTimeout(timer);
    }),
    new Promise<T>((_, reject) => {
      timer = setTimeout(() => {
        reject(new Error(`${what} did not finish in ${String(ms / 1000)} s`));
      }, ms);
    }),
  ]);
}

export class ScriptedClient extends Person {
  readonly #peers: readonly string[];
  readonly #sent = new Map<string, Sent[]>();
  readonly #teams: string[] = [];
  #counter = 0;
  #stopping = false;
  #wake: (() => void) | null = null;
  #loop: Promise<void> | null = null;
  #phase = 'new';
  #action: string | null = null;
  #lastActionAt: string | null = null;
  #actions = 0;
  #failures = 0;
  #recoveries = 0;
  #inARow = 0;
  /** Why the last action was skipped (journal only). */
  #skipWhy: string | null = null;
  /** Conversations in the list when it was last seen (-1: not seen yet). */
  #known = -1;
  /** The tour's actions still to do (`--tour`), in order. */
  readonly #tour: string[];
  readonly #unsettled: Unsettled[] = [];
  /** When the current action's time is up (ms). */
  #deadline = 0;
  /** The row the current action chose (journaled when it fails). */
  #target: Target | null = null;

  constructor(person: PilotPerson, env: PersonEnvironment, peers: readonly string[], tour = false) {
    super(person, env);
    this.#peers = peers;
    this.#tour = tour ? [...TOUR] : [];
  }

  status(): ClientStatus {
    return {
      ordinal: this.ordinal,
      name: this.name,
      browser: this.browser,
      phase: this.#phase,
      action: this.#action,
      lastActionAt: this.#lastActionAt,
      actions: this.#actions,
      failures: this.#failures,
      recoveries: this.#recoveries,
      unsettled: this.#unsettled.length,
    };
  }

  /** Starts the day; `delayMs` staggers the clients' first steps. */
  start(delayMs: number): void {
    this.#loop = this.#run(delayMs);
  }

  /** Lets the current action finish (at most a minute), then closes the browser. */
  async stop(): Promise<void> {
    this.#stopping = true;
    this.#wake?.();
    if (this.#loop !== null)
      await Promise.race([this.#loop, new Promise((resolve) => setTimeout(resolve, 60_000))]);
    if (this.isCut) await this.restore().catch(() => undefined);
    await this.close();
    this.#phase = 'stopped';
  }

  /** Read through a method: set while an await is pending. */
  #whySkipped(): string {
    return this.#skipWhy ?? 'nothing to act on';
  }

  /** Read through a method: the flag changes while an await is pending. */
  #halted(): boolean {
    return this.#stopping;
  }

  async #pause(ms: number): Promise<void> {
    if (this.#stopping) return;
    await new Promise<void>((resolve) => {
      const timer = setTimeout(resolve, ms);
      this.#wake = () => {
        clearTimeout(timer);
        resolve();
      };
    });
    this.#wake = null;
  }

  async #run(delayMs: number): Promise<void> {
    this.#phase = 'starting';
    await this.#pause(delayMs);
    while (!this.#stopping) {
      try {
        if (!this.browserRunning) {
          await this.launch();
          this.#phase = 'running';
        }
        break;
      } catch (error) {
        this.note('action', { action: 'launch', ok: false, error: short(error) });
        this.#failures += 1;
        await this.close();
        await this.#pause(30_000);
      }
    }
    let sinceBreak = 0;
    while (!this.#stopping) {
      // A human pace: a few seconds to a few minutes between things, now and then a break.
      sinceBreak += 1;
      if (sinceBreak > between(25, 60)) {
        sinceBreak = 0;
        this.#phase = 'break';
        await this.#pause(between(3, 20) * 60_000);
        this.#phase = 'running';
      } else {
        await this.#pause(6_000 + -Math.log(1 - Math.random()) * 45_000);
      }
      if (this.#halted()) break;
      await this.#perform(await this.#choose());
    }
  }

  async #choose(): Promise<string> {
    if (!this.hasPage) return 'reopen';
    const toured = this.#tour.shift();
    if (toured !== undefined) return toured;
    if (this.#known < 0) {
      await rail(this.page, this.t, 'navChat').catch(() => undefined);
      await this.#pause(2_000);
      this.#known = (await listNames(this.page, this.t).catch(() => [])).length;
    }
    if (this.#known < 3 && Math.random() < 0.8) return 'newDirect';
    const weights: [string, number][] = [
      ['send', 30],
      ['read', 14],
      ['reply', 8],
      ['react', 10],
      ['edit', 4],
      ['delete', 1.5],
      ['mention', 5],
      ['search', 3],
      ['activity', 2],
      ['newDirect', 1.2],
      ['newGroup', 0.5],
      ['newTeam', 0.1],
      ['newChannel', this.#teams.length > 0 ? 0.3 : 0],
      ['drop', 1.2],
      ['retab', 0.8],
      ['secondTab', 0.8],
      ['reload', 0.4],
      ['checkList', 2],
    ];
    const total = weights.reduce((sum, [, weight]) => sum + weight, 0);
    let roll = Math.random() * total;
    for (const [name, weight] of weights) {
      roll -= weight;
      if (roll <= 0) return name;
    }
    return 'send';
  }

  async #perform(action: string): Promise<void> {
    this.#action = action;
    const started = Date.now();
    this.#skipWhy = null;
    this.#target = null;
    const budget = action === 'drop' ? DROP_TIMEOUT_MS : ACTION_TIMEOUT_MS;
    this.#deadline = started + budget;
    try {
      const outcome = await withTimeout(this.#do(action), budget, action);
      this.#actions += 1;
      this.#inARow = 0;
      this.note('action', {
        action,
        ok: true,
        outcome,
        ms: Date.now() - started,
        ...(outcome === 'skipped' ? { why: this.#whySkipped() } : {}),
        ...(outcome === 'unjudged' ? { why: 'stopping' } : {}),
      });
    } catch (error) {
      if (this.#halted()) {
        // The client is being brought down (`stop`, `upgrade`, a pause for a reserved machine)
        // and its browser closes under the action: the rig's own act, not a failure the person
        // met. Journaled as such, not counted, and not done again.
        this.note('action', {
          action,
          ok: false,
          stopping: true,
          ms: Date.now() - started,
          error: short(error),
        });
        return;
      }
      this.#failures += 1;
      this.#inARow += 1;
      const ms = Date.now() - started;
      // What was on the screen is read before the person does anything about it (Escape).
      const scene = await this.#scene();
      this.note('action', {
        action,
        ok: false,
        ms,
        error: short(error),
        callLog: callLogTail(error),
        where: this.#where(),
        ...scene,
      });
      await this.#recover(action);
    } finally {
      this.#action = null;
      this.#lastActionAt = new Date().toISOString();
    }
    if (this.#halted()) return;
    await this.#tend().catch((error: unknown) => {
      this.note('recovery', { how: 'tend', ok: false, error: short(error) });
    });
  }

  #where(): string {
    if (!this.hasPage) return '(no tab)';
    const url = new URL(this.page.url());
    return url.pathname.replace(/[0-9a-f-]{36}/g, ':id');
  }

  /**
   * What the screen showed when an action failed, for the journal: the open conversation's kind
   * (`direct`, `group`, `channel`; `none` without a writing field), the rows drawn in the timeline
   * (and in the thread pane when it is open), what was open over the timeline (`dialog`, `menu`,
   * `thread`, `tooltip`, `picker`, `new-messages`: the floating "N yeni mesaj" / "En yeni
   * mesajlara git" button) and the action's chosen row ({@link Target}). Kinds and counts only:
   * no text, no name. At most five seconds; a page that cannot be read says so.
   */
  async #scene(): Promise<Record<string, unknown>> {
    const target = this.#target === null ? {} : { target: this.#target };
    if (!this.hasPage) return { conversation: 'no tab', ...target };
    const page = this.page;
    const t = this.t;
    const read = async () => {
      const button = (name: string | RegExp) =>
        page.getByRole('button', { name, exact: typeof name === 'string' });
      const conversation = !(await isShown(composer(page, t)))
        ? 'none'
        : (await isShown(button(t.timeline('groupDetails'))))
          ? 'group'
          : (await isShown(button(t.timeline('channelDetails'))))
            ? 'channel'
            : 'direct';
      const rows = await timeline(page, t).getByRole('article').count();
      const open: string[] = [];
      const newMessages = countPattern([
        t.timeline('newMessagesButton', { count: 0 }),
        t.timeline('newMessagesButton', { count: 1 }),
        t.timeline('newMessagesButton', { count: 7 }),
        t.timeline('newMessagesUnknown'),
      ]);
      const layers: [string, Locator][] = [
        ['dialog', page.getByRole('dialog')],
        ['menu', page.getByRole('menu')],
        ['thread', threadPane(page, t)],
        ['tooltip', page.getByRole('tooltip')],
        ['picker', page.getByRole('listbox')],
        ['new-messages', button(newMessages)],
      ];
      for (const [name, layer] of layers) if (await isShown(layer)) open.push(name);
      const threadRows = open.includes('thread')
        ? { threadRows: await threadPane(page, t).getByRole('article').count() }
        : {};
      // Whether the browser has the pointer over the chosen row (its `:hover`): over it with no
      // actions shown is the page's doing; not over it, the pointer's (m3-pilot §5, #14).
      const key = this.#target?.key ?? '';
      const pointerOnTarget =
        key === ''
          ? {}
          : {
              pointerOnTarget: await page
                .locator(`[data-row="${key.replace(/["\\]/g, '\\$&')}"] > article`)
                .first()
                .evaluate((element) => element.matches(':hover'), undefined, { timeout: 1_000 })
                .catch(() => null),
            };
      return { conversation, rows, ...threadRows, open, ...pointerOnTarget };
    };
    const scene = await withTimeout(read(), 5_000, 'reading the screen').catch(
      (error: unknown) => ({ scene: short(error) }),
    );
    return { ...scene, ...target };
  }

  /**
   * Takes `row` as the action's target (journaled if the action fails) and gives its row key, ''
   * when the row has none to read. Reads the row only: nothing moves, nothing is pressed.
   */
  async #aim(row: Locator): Promise<string> {
    const key = await this.#rowKey(row);
    const t = this.t;
    const text = await row
      .first()
      .innerText({ timeout: 2_000 })
      .catch(() => '');
    const replies = countPattern([
      t.threads('replies', { count: 1 }),
      t.threads('replies', { count: 7 }),
    ]);
    const threadRoot =
      (await row
        .first()
        .getByRole('button', { name: replies })
        .count()
        .catch(() => 0)) > 0;
    // The last row drawn in the feed the row is in (the timeline's or the thread's replies).
    const last = await row
      .first()
      .locator('xpath=ancestor::*[@role="feed"][1]')
      .locator('[data-row]')
      .last()
      .getAttribute('data-row', { timeout: 2_000 })
      .catch(() => null);
    this.#target = {
      key,
      own: text.includes(t.timeline('sent')),
      mention: text.includes(t.text('everyone'))
        ? 'everyone'
        : text.includes(t.timeline('mentionLabel'))
          ? 'person'
          : null,
      threadRoot,
      newest: key !== '' && last === key,
    };
    return key;
  }

  #recovered(how: string, fields: Record<string, unknown> = {}): void {
    this.#recoveries += 1;
    this.note('recovery', { how, ...fields });
  }

  /** What a person does after something did not work. */
  async #recover(action: string): Promise<void> {
    if (this.#halted()) return;
    // The failed attempt's row; the retry chooses its own (and says whether it is the same).
    const first = this.#target;
    this.#target = null;
    try {
      if (this.isCut) {
        await this.restore();
        this.#recovered('network back');
      }
      if (!this.browserRunning) {
        await this.close();
        await this.launch();
        this.#recovered('browser opened again');
        return;
      }
      if (!this.hasPage) {
        await this.reopenTab();
        this.#recovered('tab opened again');
        return;
      }
      if (this.#inARow >= 6) {
        await this.close();
        await this.launch();
        this.#recovered('browser opened again', { after: this.#inARow });
        return;
      }
      if (this.#inARow >= 3) {
        await this.page.reload({ timeout: 60_000 });
        await visible(
          this.page.getByRole('navigation', { name: this.t.shell('navLabel') }),
          60_000,
        );
        this.#recovered('page reloaded', { after: this.#inARow });
        return;
      }
      await this.page.keyboard.press('Escape');
      await this.page.keyboard.press('Escape');
      // A write that did not go through is done again, once, the way it was done the first time;
      // never while the client is being brought down.
      if (
        !this.#halted() &&
        ['send', 'reply', 'react', 'edit', 'delete', 'mention'].includes(action)
      ) {
        this.#deadline = Date.now() + ACTION_TIMEOUT_MS;
        const outcome = await withTimeout(this.#do(action), ACTION_TIMEOUT_MS, action);
        this.#recovered('did it again', { action, outcome, ...this.#again(first) });
        this.#inARow = 0;
      }
    } catch (error) {
      const scene = await this.#scene();
      this.note('recovery', {
        how: 'failed',
        action,
        ok: false,
        error: short(error),
        callLog: callLogTail(error),
        ...scene,
        ...this.#again(first),
      });
    }
  }

  /**
   * Which row the retry went to, against the failed attempt's (`first`): `same` or `another`
   * row key, `none` when the retry chose none (it failed before choosing, or found nothing). An
   * edit or a delete goes again to the same message: the person still means that message, and a
   * failure that belongs to the message shows only if the retry meets it again. A reply or a
   * reaction picks a row afresh, as the first attempt did, and says which.
   */
  #again(first: Target | null): Record<string, unknown> {
    if (first === null) return {};
    const now = this.#target;
    return {
      againTarget: now === null ? 'none' : now.key === first.key ? 'same' : 'another',
      ...(now === null || now.key === first.key ? {} : { target: now }),
    };
  }

  /**
   * After every step, what a person on this screen would see to: the "open in another tab"
   * screen, a reload offer, a send that failed (sent again, at most three times; never deleted),
   * a refused edit, delete or reaction (dismissed), a route error.
   */
  async #tend(): Promise<void> {
    if (!this.hasPage) return;
    const page = this.page;
    const t = this.t;
    const useHere = page.getByRole('button', { name: t.shell('useHere') });
    if (await isShown(useHere)) {
      await useHere.click();
      this.#recovered('use here');
    }
    const reload = page.getByRole('button', { name: t.shell('reload') });
    if (await isShown(reload)) {
      await reload.click();
      await visible(page.getByRole('navigation', { name: t.shell('navLabel') }), 60_000);
      this.#recovered('reload offered by the app');
    }
    const routeRetry = page.getByRole('main').getByRole('button', { name: t.shell('retry') });
    if (await isShown(routeRetry)) {
      await routeRetry.click();
      this.#recovered('try again offered by the app');
    }
    // A send that failed is sent again (up to three times per message, a step apart); after that
    // the person leaves it failed. The rig never deletes a failed send: that would clear the
    // product's count of unresolved failures by the rig's hand, and the day must show it. The
    // count is kept per message (its body) across stops and resumes.
    await this.noteFailedSends();
    // The open thread's replies are rows like the timeline's: a reply that failed shows there.
    const rows = timeline(page, t)
      .getByRole('article')
      .or(threadPane(page, t).getByRole('article'));
    const again = rows.getByRole('button', { name: t.timeline('retry'), exact: true });
    const failedRows = rows.filter({ has: again });
    const shown = await failedRows.count().catch(() => 0);
    for (let index = 0; index < shown; index += 1) {
      const row = failedRows.nth(index);
      const key = await failedKey(row);
      const memory = this.memory();
      const tries = (memory.retried[key] ?? 0) + 1;
      memory.retried[key] = tries;
      this.remember();
      // The thread pane is the page's one complementary region (an `aside`).
      const inThread =
        (await row
          .locator('xpath=ancestor::*[local-name()="aside" or @role="complementary"]')
          .count()
          .catch(() => 0)) > 0;
      if (tries > 3) {
        if (tries === 4) this.note('failed-send-left', { tries: 3, thread: inThread });
        continue;
      }
      await row.getByRole('button', { name: t.timeline('retry'), exact: true }).click();
      this.#recovered('send again', { tries, thread: inThread });
      break;
    }
    const dismiss = rows.getByRole('button', { name: t.actions('dismiss'), exact: true });
    for (let index = 0; index < 3 && (await isShown(dismiss)); index += 1) {
      await dismiss.first().click();
      this.#recovered('failure note dismissed');
    }
    await this.#followUnsettled();
  }

  // ---- what a write's row says -----------------------------------------------------------------

  #words(): StateWords {
    return stateWords(this.t);
  }

  /** The row's state, its body taken out of its text; null when the row is not on the screen. */
  async #rowState(row: Locator, body?: string): Promise<WriteState | null> {
    if ((await row.count().catch(() => 0)) === 0) return null;
    const text = await row
      .first()
      .innerText({ timeout: 2_000 })
      .catch(() => null);
    if (text === null) return null;
    return writeState(body === undefined ? text : text.replace(body, ' '), this.#words());
  }

  /**
   * A row by its key (`data-row`): the stub of a delete (an own message keeps the key of its send
   * for the row's whole life, across remounts and reopening the conversation; the body is gone
   * from the stub), and the row a reply or a reaction chose.
   */
  #stub(key: string, thread: boolean): Locator {
    const area = thread ? threadPane(this.page, this.t) : timeline(this.page, this.t);
    return area.locator(`[data-row="${key.replace(/["\\]/g, '\\$&')}"] > article`);
  }

  /** The key of a message row (`data-row` on the article's wrapper), '' when it is not shown. */
  async #rowKey(row: Locator): Promise<string> {
    return (
      (await row
        .first()
        .locator('xpath=..')
        .getAttribute('data-row', { timeout: 5_000 })
        .catch(() => null)) ?? ''
    );
  }

  /**
   * Waits until the write's row says nothing waits any more, the way a person glances at the
   * clock mark under a message. `done` when settled, `refused` when the server did not take a
   * send, `queued` when the app holds it for the connection after {@link SETTLE_MS} (remembered and
   * looked at again later); a delete's stub that is not on the screen is `unseen` (remembered the
   * same way, never done). A row still on its way with the connection open after that time, or a
   * send's row that left the screen, is a failure. Once the client is told to stop, nothing is
   * judged any more: a write still waiting then is `unjudged`.
   */
  async #settle(
    action: string,
    find: { body: string; thread?: boolean } | { key: string; thread?: boolean },
    within = SETTLE_MS,
  ): Promise<Outcome> {
    const thread = find.thread === true;
    const row =
      'body' in find
        ? thread
          ? threadPane(this.page, this.t).getByRole('article', { description: find.body })
          : messageRows(this.page, this.t, find.body)
        : this.#stub(find.key, thread);
    // Never past the action's own time: what is left of it, less a margin for the steps after.
    const began = Date.now();
    const until = Math.min(began + within, this.#deadline - MARGIN_MS);
    let state: WriteState | null = null;
    for (;;) {
      state = await this.#rowState(row, 'body' in find ? find.body : undefined);
      if (state === 'settled') return 'done';
      if (state === 'failed') return 'refused';
      if (Date.now() >= until || this.#halted()) break;
      await new Promise((resolve) => setTimeout(resolve, 300));
    }
    if (this.#halted()) return 'unjudged';
    if (state === 'queued' || (state === null && 'key' in find)) {
      this.#unsettled.push({
        action,
        conversation: openConversationId(this.page) ?? this.page.url(),
        ...('body' in find ? { body: find.body } : { key: find.key }),
        thread,
        since: Date.now(),
      });
      return state === null ? 'unseen' : 'queued';
    }
    if (state === null) throw new Error(`the ${action}'s row left the screen before it was sent`);
    throw new Error(
      `the ${action} was still on its way after ${String(Math.round((Date.now() - began) / 1000))} s with the connection open`,
    );
  }

  /**
   * The writes the app held for the connection, looked at again while their conversation is open:
   * the journal says when one settled (or was refused), and gives up on one after
   * {@link UNSETTLED_MS} without saying it was lost (the product's audit judges that).
   */
  async #followUnsettled(): Promise<void> {
    if (this.#unsettled.length === 0 || !this.hasPage) return;
    const here = openConversationId(this.page) ?? this.page.url();
    for (const item of [...this.#unsettled]) {
      const age = Date.now() - item.since;
      let state: WriteState | null = null;
      if (item.conversation === here) {
        const row =
          item.body !== undefined
            ? item.thread
              ? threadPane(this.page, this.t).getByRole('article', { description: item.body })
              : messageRows(this.page, this.t, item.body)
            : this.#stub(item.key ?? '', item.thread);
        // A delete's stub that is not on the screen is not seen: never taken as settled.
        state = await this.#rowState(row, item.body);
      }
      const ended = state === 'settled' || state === 'failed';
      if (!ended && age < UNSETTLED_MS) continue;
      this.#unsettled.splice(this.#unsettled.indexOf(item), 1);
      this.note('settled', {
        action: item.action,
        outcome: state === 'settled' ? 'done' : state === 'failed' ? 'refused' : 'not seen settled',
        afterS: Math.round(age / 1000),
      });
    }
  }

  // ---- the actions ---------------------------------------------------------------------------

  async #do(action: string): Promise<Outcome> {
    switch (action) {
      case 'send':
        return this.#send();
      case 'read':
        return this.#read();
      case 'reply':
        return this.#reply();
      case 'react':
        return this.#react();
      case 'edit':
        return this.#edit();
      case 'delete':
        return this.#delete();
      case 'mention':
        return this.#mention();
      case 'search':
        return this.#search();
      case 'activity':
        return this.#activity();
      case 'newDirect':
        return this.#newDirect();
      case 'newGroup':
        return this.#newGroup();
      case 'newTeam':
        return this.#newTeam();
      case 'newChannel':
        return this.#newChannel();
      case 'drop':
        return this.#drop();
      case 'retab':
        return this.#retab();
      case 'reopen':
        await this.reopenTab();
        return 'done';
      case 'secondTab':
        return this.#secondTab();
      case 'reload':
        await this.page.reload({ timeout: 60_000 });
        await visible(
          this.page.getByRole('navigation', { name: this.t.shell('navLabel') }),
          60_000,
        );
        return 'done';
      case 'checkList':
        return this.#checkList();
      case 'absentRow':
        return this.#absentRow();
      default:
        throw new Error(`unknown action ${action}`);
    }
  }

  #body(): string {
    this.#counter += 1;
    const words = Array.from({ length: Math.round(between(3, 18)) }, () => pick(WORDS));
    const first = words[0] ?? 'tamam';
    words[0] = first.charAt(0).toLocaleUpperCase('tr-TR') + first.slice(1);
    return `${words.join(' ')} #${String(this.ordinal)}-${String(this.#counter)}`;
  }

  async #inConversation(): Promise<boolean> {
    return isShown(composer(this.page, this.t));
  }

  /** Opens a conversation from the list: often one of the first (the newest, unread), else any. */
  async #openSome(preferTop: boolean): Promise<boolean> {
    const page = this.page;
    await rail(page, this.t, 'navChat');
    await visible(page.getByRole('heading', { name: this.t.sidebar('listTitle') }).first()).catch(
      () => undefined,
    );
    const names = await listNames(page, this.t);
    this.#known = names.length;
    if (names.length === 0) return false;
    const index =
      preferTop && Math.random() < 0.7
        ? Math.floor(Math.random() * Math.min(3, names.length))
        : Math.floor(Math.random() * names.length);
    await openListEntry(page, this.t, index);
    return true;
  }

  async #ensureConversation(): Promise<boolean> {
    if ((await this.#inConversation()) && Math.random() < 0.6) return true;
    const opened = await this.#openSome(true);
    if (!opened) this.#skipWhy = 'the chat list is empty';
    return opened;
  }

  #remember(body: string): void {
    const id = openConversationId(this.page) ?? this.page.url();
    const list = this.#sent.get(id) ?? [];
    list.push({ body, at: Date.now() });
    this.#sent.set(id, list.slice(-20));
  }

  async #send(): Promise<Outcome> {
    if (!(await this.#ensureConversation())) return 'skipped';
    const body = this.#body();
    const sent = await this.#write(body);
    // Now and then the writer notices a slip at once (once the message is there to edit).
    const roll = Math.random();
    if (sent === 'done' && roll < 0.06) {
      await this.#pause(between(2, 10) * 1000);
      return this.#editBody(body);
    }
    return sent;
  }

  /** Writes `body` in the open conversation, sends it, and judges it by its row. */
  async #write(body: string): Promise<Outcome> {
    await send(this.page, this.t, body);
    this.#remember(body);
    return this.#settle('send', { body });
  }

  async #read(): Promise<Outcome> {
    if (!(await this.#openSome(true))) return 'skipped';
    const feed = timeline(this.page, this.t);
    await this.#pause(between(2, 12) * 1000);
    if (Math.random() < 0.4) {
      await feed.hover();
      for (let index = 0; index < Math.round(between(1, 4)); index += 1) {
        await this.page.mouse.wheel(0, -600);
        await this.#pause(between(1, 4) * 1000);
      }
    }
    return 'done';
  }

  /**
   * A row of the open conversation a person could act on (sent, not deleted, its actions show),
   * held by its row key from then on (`data-row`), not by its place in the list: a row that
   * arrives or is drawn again meanwhile does not move the person's choice to its neighbour. The
   * row's actions are shown once, by the pointer over it, and given back with it: the action goes
   * on from them without a second hover.
   */
  async #someRow(): Promise<{ row: Locator; actions: Locator } | null> {
    const area = timeline(this.page, this.t);
    const rows = area.getByRole('article');
    // A conversation just opened shows its composer before its rows: a person waits a moment.
    await rows
      .first()
      .waitFor({ state: 'visible', timeout: 5_000 })
      .catch(() => undefined);
    const total = await rows.count();
    if (total === 0) {
      this.#skipWhy = 'no message rows';
      return null;
    }
    const candidates = Array.from({ length: Math.min(8, total) }, (_, index) => total - 1 - index);
    for (let attempt = 0; attempt < 3 && candidates.length > 0; attempt += 1) {
      const at = candidates.splice(Math.floor(Math.random() * candidates.length), 1)[0] ?? 0;
      const key = await this.#rowKey(rows.nth(at));
      if (key === '') {
        this.#skipWhy = 'rows tried had no key to hold them by';
        continue;
      }
      // The same handle a delete's stub is found by (an own row keeps its key for its life).
      const row = this.#stub(key, false);
      const text = await row.innerText().catch(() => '');
      if (
        text.includes(this.t.timeline('deleted')) ||
        text.includes(this.t.timeline('deletedByModerator')) ||
        writeState(text, this.#words()) !== 'settled'
      ) {
        this.#skipWhy = 'rows tried were deleted, waiting (sending, saving, queued) or failed';
        continue;
      }
      await this.#aim(row);
      try {
        return { row, actions: await rowActions(row, this.t) };
      } catch {
        // No actions on this one (a pending row, a system line): try another.
        this.#target = null;
        this.#skipWhy = 'no actions showed on hover';
      }
    }
    return null;
  }

  async #reply(): Promise<Outcome> {
    if (!(await this.#ensureConversation())) return 'skipped';
    const chosen = await this.#someRow();
    if (chosen === null) return 'skipped';
    await chosen.actions.getByRole('button', { name: this.t.actions('replyInThread') }).click();
    // Three waits, each named in its error: which one stopped is the finding (m3-pilot §5, #16).
    const pane = threadPane(this.page, this.t);
    await visible(pane).catch((error: unknown) => {
      throw namedStep('the thread pane did not open', error);
    });
    const field = pane.getByRole('textbox', { name: this.t.composer('replyLabel') });
    await visible(field).catch((error: unknown) => {
      throw namedStep("the thread's reply field did not show", error);
    });
    const body = this.#body();
    await field.click();
    await typeInto(field, body);
    await field.press('Enter');
    await pane
      .getByRole('feed', { name: this.t.threadPanel('repliesLabel') })
      .getByRole('article', { description: body })
      .first()
      .waitFor({ state: 'attached', timeout: STEP_MS })
      .catch((error: unknown) => {
        throw namedStep('the reply, sent with Enter, did not show in the thread', error);
      });
    const outcome = await this.#settle('reply', { body, thread: true });
    await this.#pause(between(1, 6) * 1000);
    await pane.getByRole('button', { name: this.t.threadPanel('close') }).click();
    await gone(pane);
    return outcome;
  }

  async #react(): Promise<Outcome> {
    if (!(await this.#ensureConversation())) return 'skipped';
    const chosen = await this.#someRow();
    if (chosen === null) return 'skipped';
    const chips = chosen.row
      .getByRole('group', { name: this.t.reactions('summaryLabel') })
      .getByRole('button');
    if ((await chips.count()) > 0 && Math.random() < 0.4) {
      await chips.nth(Math.floor(Math.random() * (await chips.count()))).click();
      return 'done';
    }
    await chosen.actions
      .getByRole('button', { name: this.t.reactionPicker('addReaction') })
      .click();
    const options = this.page
      .getByRole('listbox', { name: this.t.reactionPicker('pickerLabel') })
      .getByRole('option');
    await visible(options.first());
    await options.nth(Math.floor(Math.random() * EMOJI_PICK)).click();
    return 'done';
  }

  /** An own message of the open conversation from the last ten minutes that is still shown. */
  async #ownRecent(): Promise<string | null> {
    const id = openConversationId(this.page) ?? this.page.url();
    const recent = (this.#sent.get(id) ?? []).filter((sent) => Date.now() - sent.at < 600_000);
    for (const sent of recent.reverse())
      if ((await messageRows(this.page, this.t, sent.body).count()) === 1) return sent.body;
    this.#skipWhy = 'no own message of the last ten minutes is shown in this conversation';
    return null;
  }

  async #editBody(body: string): Promise<Outcome> {
    const row = messageRows(this.page, this.t, body);
    await this.#aim(row);
    await rowMenu(this.page, row, this.t, this.t.actions('edit'));
    const editor = this.page.getByRole('textbox', { name: this.t.composerParts('editLabel') });
    await visible(editor);
    const next = `${body.replace(/ #\d+-\d+$/, '')} (düzeltme) #${String(this.ordinal)}-${String((this.#counter += 1))}`;
    await editor.fill(next);
    await editor.press('Enter');
    await visible(messageRows(this.page, this.t, next).first());
    const id = openConversationId(this.page) ?? this.page.url();
    const list = this.#sent.get(id) ?? [];
    this.#sent.set(
      id,
      list.map((sent) => (sent.body === body ? { body: next, at: sent.at } : sent)),
    );
    return this.#settle('edit', { body: next });
  }

  async #edit(): Promise<Outcome> {
    if (!(await this.#inConversation())) return 'skipped';
    const body = await this.#ownRecent();
    if (body === null) return 'skipped';
    return this.#editBody(body);
  }

  async #delete(): Promise<Outcome> {
    if (!(await this.#inConversation())) return 'skipped';
    const body = await this.#ownRecent();
    if (body === null) return 'skipped';
    return this.#deleteOwn(body);
  }

  /**
   * Deletes an own message of the open conversation. The row turns into its stub at once ("Bu
   * mesaj silindi.", with "Siliniyor" or "Bağlantı gelince silinecek" while the delete waits);
   * the delete is judged by that stub, found again by the row's key.
   */
  async #deleteOwn(body: string): Promise<Outcome> {
    const row = messageRows(this.page, this.t, body);
    const key = await this.#aim(row);
    await rowMenu(this.page, row, this.t, this.t.actions('delete'));
    const dialog = this.page.getByRole('dialog', { name: this.t.actions('deleteTitle') });
    await dialog.getByRole('button', { name: this.t.actions('confirmDelete') }).click();
    await gone(dialog);
    await messageRows(this.page, this.t, body).waitFor({ state: 'detached', timeout: STEP_MS });
    // A row without its key (not seen in time) leaves nothing to judge the stub by: not seen.
    return key === '' ? 'unseen' : this.#settle('delete', { key });
  }

  async #mention(): Promise<Outcome> {
    if (!(await this.#ensureConversation())) return 'skipped';
    const field = composer(this.page, this.t);
    await field.click();
    await field.pressSequentially('@', { delay: 50 });
    const picker = this.page.getByRole('listbox', {
      name: this.t.composerParts('mentionListLabel'),
    });
    const options = picker.getByRole('option');
    await visible(options.first());
    const everyone = picker.getByRole('option', { name: this.t.composerParts('everyoneDetail') });
    const people = (await options.count()) - (await everyone.count());
    if (people <= 0 || Math.random() < 0.03) {
      if ((await everyone.count()) === 0) {
        await field.fill('');
        return 'skipped';
      }
      await everyone.first().click();
    } else {
      const offset = (await everyone.count()) > 0 ? 1 : 0;
      await options.nth(offset + Math.floor(Math.random() * people)).click();
    }
    const body = this.#body();
    await typeInto(field, body);
    await field.press('Enter');
    await messageRows(this.page, this.t, body)
      .first()
      .waitFor({ state: 'attached', timeout: STEP_MS });
    this.#remember(body);
    return this.#settle('mention', { body });
  }

  async #search(): Promise<Outcome> {
    const results = await search(this.page, this.t, pick(WORDS));
    const settled = results
      .getByRole('link')
      .or(results.getByText(this.t.search('noResultsTitle')))
      .or(results.getByText(this.t.search('notReadyTitle')))
      .or(results.getByText(this.t.search('failed')))
      .or(results.getByText(this.t.search('rateLimited')));
    await visible(settled.first());
    if (await isShown(results.getByText(this.t.search('notReadyTitle'))))
      throw new Error('search said it is not ready');
    if (await isShown(results.getByText(this.t.search('failed'))))
      throw new Error('search said it failed');
    const links = results.getByRole('link');
    const found = await links.count();
    if (found > 0 && Math.random() < 0.7) {
      await links.nth(Math.floor(Math.random() * Math.min(5, found))).click();
      await this.page.waitForURL(/\/chat\/[0-9a-f-]{36}/, { timeout: STEP_MS });
      await visible(composer(this.page, this.t));
    }
    return 'done';
  }

  async #activity(): Promise<Outcome> {
    await rail(this.page, this.t, 'navActivity');
    const items = this.page
      .getByRole('list', { name: this.t.activity('listLabel') })
      .getByRole('link');
    await this.#pause(between(1, 3) * 1000);
    if ((await items.count()) === 0) return 'skipped';
    await items.first().click();
    await visible(composer(this.page, this.t));
    return 'done';
  }

  #somePeers(count: number): string[] {
    const pool = [...this.#peers];
    const chosen: string[] = [];
    while (chosen.length < count && pool.length > 0)
      chosen.push(pool.splice(Math.floor(Math.random() * pool.length), 1)[0] ?? '');
    return chosen.filter((name) => name !== '');
  }

  async #newDirect(): Promise<Outcome> {
    await startChat(this.page, this.t, this.#somePeers(1));
    this.#known = -1;
    return this.#write(`Merhaba! ${this.#body()}`);
  }

  async #newGroup(): Promise<Outcome> {
    const name = `${pick(WORDS)} grubu ${String(this.ordinal)}-${String((this.#counter += 1))}`;
    await startChat(this.page, this.t, this.#somePeers(Math.round(between(2, 4))), name);
    return this.#write(this.#body());
  }

  async #newTeam(): Promise<Outcome> {
    const word = pick(WORDS);
    const name = `${word.charAt(0).toLocaleUpperCase('tr-TR')}${word.slice(1)} ekibi ${String(this.ordinal)}-${String((this.#counter += 1))}`;
    await createTeam(this.page, this.t, name, 'Pilot için kurulan ekip');
    this.#teams.push(name);
    await addToTeam(this.page, this.t, name, this.#somePeers(Math.round(between(2, 6))));
    await createChannel(this.page, this.t, {
      name: `${pick(WORDS)}-${String(this.#counter)}`,
      topic: 'Günlük konular',
      visibility: Math.random() < 0.7 ? 'public' : 'private',
    });
    return this.#write(this.#body());
  }

  async #newChannel(): Promise<Outcome> {
    if (this.#teams.length === 0) return 'skipped';
    await openTeam(this.page, this.t, pick(this.#teams));
    await createChannel(this.page, this.t, {
      name: `${pick(WORDS)}-${String((this.#counter += 1))}`,
      topic: 'Yeni konu',
      visibility: Math.random() < 0.7 ? 'public' : 'private',
    });
    return this.#write(this.#body());
  }

  /**
   * The network goes for a while and comes back; meanwhile the person sometimes writes a message
   * or deletes one of their own. What was done offline is queued by the app ("Bağlantı gelince
   * gönderilecek", the list "Sırada: …"; "Bağlantı gelince silinecek"): it is judged once the
   * connection is back, by its row, never while it waits.
   */
  async #drop(): Promise<Outcome> {
    let offline: { action: string; find: { body: string } | { key: string } } | null = null;
    await this.cut();
    try {
      await this.#pause(between(5, 20) * 1000);
      const roll = Math.random();
      if (roll < 0.75 && (await this.#inConversation())) {
        const own = roll >= 0.5 ? await this.#ownRecent() : null;
        if (own !== null) {
          const row = messageRows(this.page, this.t, own);
          const key = await this.#rowKey(row);
          const dialog = this.page.getByRole('dialog', { name: this.t.actions('deleteTitle') });
          // The message's menu and the delete dialog are parts loaded on first use: one never
          // loaded in this tab cannot load offline (the app says so in its place). A person then
          // leaves the delete for later.
          const asked = await rowMenu(this.page, row, this.t, this.t.actions('delete')).then(
            () => true,
            () => false,
          );
          const confirmed =
            asked &&
            (await dialog
              .getByRole('button', { name: this.t.actions('confirmDelete') })
              .click({ timeout: STEP_MS })
              .then(
                () => true,
                () => false,
              ));
          if (confirmed) {
            await gone(dialog);
            if (key !== '') offline = { action: 'delete', find: { key } };
          } else {
            await this.page.keyboard.press('Escape');
            this.note('recovery', {
              how: asked
                ? 'the delete dialog did not open offline; delete left'
                : 'the message menu did not open offline; delete left',
            });
          }
        } else {
          const body = this.#body();
          await send(this.page, this.t, body);
          this.#remember(body);
          offline = { action: 'send', find: { body } };
        }
      }
      await this.#pause(between(10, 90) * 1000);
    } finally {
      await this.restore();
    }
    // Back online: the status line empties again (the app reconnects by itself).
    const statusLine = this.page.getByRole('status');
    const notConnected = statusLine
      .filter({ hasText: this.t.shell('offline') })
      .or(statusLine.filter({ hasText: this.t.shell('connecting') }));
    if (this.#halted()) {
      // Brought down meanwhile (the pause woke at once): the offline write is not judged now.
      if (offline !== null)
        this.note('offline-write', { action: offline.action, outcome: 'unjudged' });
      return offline === null ? 'done' : 'unjudged';
    }
    await gone(notConnected.first(), 120_000);
    if (offline === null) return 'done';
    const outcome = await this.#settle(offline.action, offline.find, 60_000);
    this.note('offline-write', { action: offline.action, outcome });
    return outcome;
  }

  async #retab(): Promise<Outcome> {
    await this.closeTab();
    await this.#pause(between(3, 40) * 1000);
    await this.reopenTab();
    return 'done';
  }

  /** A second tab of the same profile waits; sometimes the person moves to it. */
  async #secondTab(): Promise<Outcome> {
    const first = this.page;
    const second = await this.newTab('/');
    const waiting = (page: Page) =>
      page.getByRole('heading', { name: this.t.shell('otherTabTitle', product) });
    await visible(waiting(second), 60_000);
    await this.#pause(between(2, 10) * 1000);
    if (Math.random() < 0.5) {
      await second.getByRole('button', { name: this.t.shell('useHere') }).click();
      await visible(second.getByRole('navigation', { name: this.t.shell('navLabel') }), 60_000);
      await visible(waiting(first), 60_000);
      this.adopt(second);
      await first.close({ runBeforeUnload: true });
    } else {
      await second.close({ runBeforeUnload: true });
    }
    return 'done';
  }

  /**
   * The tour's last step, never chosen at random: a failure on purpose, on a real row, so an
   * evidence run's journal shows every field a failed action keeps, the pointer's among them. The
   * newest row drawn in a conversation (the open one, else up to two from the list) is taken as
   * the target and hovered, its actions are waited for as an edit waits for them, and then an
   * action no row offers is waited for: the action fails there, with the pointer on its row (the
   * journal's `pointerOnTarget: true`) and the row's kinds read. Not a write, so not done again.
   */
  async #absentRow(): Promise<Outcome> {
    const drawn = () => timeline(this.page, this.t).locator('[data-row] > article');
    let rows = 0;
    for (let attempt = 0; attempt < 3 && rows === 0; attempt += 1) {
      if ((attempt > 0 || !(await this.#inConversation())) && !(await this.#openSome(false))) break;
      await drawn()
        .first()
        .waitFor({ state: 'visible', timeout: 5_000 })
        .catch(() => undefined);
      rows = await drawn()
        .count()
        .catch(() => 0);
    }
    if (rows === 0) {
      this.#skipWhy = 'no conversation tried had a row drawn';
      return 'skipped';
    }
    const key = await this.#aim(drawn().last());
    if (key === '') {
      this.#skipWhy = 'the newest row had no key to hold it by';
      return 'skipped';
    }
    const actions = await rowActions(this.#stub(key, false), this.t);
    await visible(actions.getByRole('button', { name: ABSENT_ACTION, exact: true }), 2_000).catch(
      (error: unknown) => {
        throw namedStep('the tour asked on purpose for an action no row offers', error);
      },
    );
    return 'done';
  }

  /** The list shows a send that did not go: the person opens that chat and sees to it. */
  async #checkList(): Promise<Outcome> {
    await rail(this.page, this.t, 'navChat');
    const failedPrefix = this.t.sidebar('previewFailed', { text: '' }).trim();
    const failed = chatList(this.page, this.t).getByRole('link').filter({ hasText: failedPrefix });
    if ((await failed.count()) === 0) return 'skipped';
    await failed.first().click();
    await visible(composer(this.page, this.t));
    this.note('recovery', { how: 'opened a chat whose last send failed' });
    return 'done';
  }
}
