// A scripted client (P21 (a)): a person who uses the app all day at a human pace, with pauses.
// Everything goes through the interface: the rig never calls the API on the person's behalf and
// never touches the app's store. When something fails the person does what a person would (sends
// again, dismisses the note and does it again, reloads, opens the browser again) and the journal
// says so; what counts is what the application did, which the product's own loss audit judges.
import type { Locator, Page } from 'playwright-core';
import { product } from '../../../apps/web/e2e/flows/text.ts';
import type { PilotPerson } from './layout.ts';
import { shortError as short, writeState } from './match.ts';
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

/** The order of a tour (`--tour`): every action kind once, the ones that need others after them. */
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
      this.note('action', {
        action,
        ok: false,
        ms: Date.now() - started,
        error: short(error),
        where: this.#where(),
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

  #recovered(how: string, fields: Record<string, unknown> = {}): void {
    this.#recoveries += 1;
    this.note('recovery', { how, ...fields });
  }

  /** What a person does after something did not work. */
  async #recover(action: string): Promise<void> {
    if (this.#halted()) return;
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
        this.#recovered('did it again', { action, outcome });
        this.#inARow = 0;
      }
    } catch (error) {
      this.note('recovery', { how: 'failed', action, ok: false, error: short(error) });
    }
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
    const rows = timeline(page, t).getByRole('article');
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
      if (tries > 3) {
        if (tries === 4) this.note('failed-send-left', { tries: 3 });
        continue;
      }
      await row.getByRole('button', { name: t.timeline('retry'), exact: true }).click();
      this.#recovered('send again', { tries });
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
   * The stub of a delete, by the row's key (`data-row`: an own message keeps the key of its send
   * for the row's whole life, across remounts and reopening the conversation; the body is gone
   * from the stub).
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

  /** A row of the open conversation a person could act on: sent, not deleted, actions show. */
  async #someRow(): Promise<Locator | null> {
    const rows = timeline(this.page, this.t).getByRole('article');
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
      const row = rows.nth(at);
      const text = await row.innerText().catch(() => '');
      if (
        text.includes(this.t.timeline('deleted')) ||
        text.includes(this.t.timeline('deletedByModerator')) ||
        writeState(text, this.#words()) !== 'settled'
      ) {
        this.#skipWhy = 'rows tried were deleted, waiting (sending, saving, queued) or failed';
        continue;
      }
      try {
        await rowActions(row, this.t);
        return row;
      } catch {
        // No actions on this one (a pending row, a system line): try another.
        this.#skipWhy = 'no actions showed on hover';
      }
    }
    return null;
  }

  async #reply(): Promise<Outcome> {
    if (!(await this.#ensureConversation())) return 'skipped';
    const row = await this.#someRow();
    if (row === null) return 'skipped';
    const actions = await rowActions(row, this.t);
    await actions.getByRole('button', { name: this.t.actions('replyInThread') }).click();
    const pane = threadPane(this.page, this.t);
    await visible(pane);
    const field = pane.getByRole('textbox', { name: this.t.composer('replyLabel') });
    await visible(field);
    const body = this.#body();
    await field.click();
    await typeInto(field, body);
    await field.press('Enter');
    await pane
      .getByRole('feed', { name: this.t.threadPanel('repliesLabel') })
      .getByRole('article', { description: body })
      .first()
      .waitFor({ state: 'attached', timeout: STEP_MS });
    const outcome = await this.#settle('reply', { body, thread: true });
    await this.#pause(between(1, 6) * 1000);
    await pane.getByRole('button', { name: this.t.threadPanel('close') }).click();
    await gone(pane);
    return outcome;
  }

  async #react(): Promise<Outcome> {
    if (!(await this.#ensureConversation())) return 'skipped';
    const row = await this.#someRow();
    if (row === null) return 'skipped';
    const chips = row
      .getByRole('group', { name: this.t.reactions('summaryLabel') })
      .getByRole('button');
    if ((await chips.count()) > 0 && Math.random() < 0.4) {
      await chips.nth(Math.floor(Math.random() * (await chips.count()))).click();
      return 'done';
    }
    const actions = await rowActions(row, this.t);
    await actions.getByRole('button', { name: this.t.reactionPicker('addReaction') }).click();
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
    const key = await this.#rowKey(row);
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
