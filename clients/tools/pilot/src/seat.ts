// A seat for an agent user (P21 (a), upper layer): a browser the rig keeps open on the app and a
// small set of commands, each of which is an input a person makes (a click, typed text, a key)
// through Playwright's user-level input. There is no command that runs script in the page, reads
// the app's store or calls the API: what an agent can make the app do is what a user could. Every
// command answers with what the screen shows afterwards: the page's accessibility tree (the text a
// screen reader gets, message states included: "Gönderiliyor", "Gönderildi", "Gönderilemedi",
// "düzenlendi"), never the app's internal state.
import type { Locator } from 'playwright-core';
import { Person } from './person.ts';
import {
  STEP_MS,
  addToTeam,
  chatList,
  composer,
  createChannel,
  createTeam,
  gone,
  isShown,
  openTeam,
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
  'open <part of a chat name in the list>',
  'write <text>   (@[Full Name] becomes a mention picked from the list)',
  'thread <part of a message>',
  'reply <part of a message> <text>',
  'react <part of a message> <emoji>',
  'edit <part of a message> <new text>',
  'delete <part of a message>',
  'retry <part of a message>   ("Yeniden gönder" on a send that failed)',
  'search <words>',
  'result <n>   (opens the n-th search result, from 1)',
  'new-chat <full name>',
  'new-group <group name> <full name> <full name> ...',
  'new-team <team name> [description]',
  'new-channel <team name> <channel name> [public|private]',
  'add-people <team name> <full name> ...',
  'scroll <up|down>',
  'click <accessible name> [button|link|menuitem|tab|option|checkbox|radio|switch|...]',
  'fill <field label> <text>',
  'press <key>   (Enter, Escape, Tab, arrows, PageUp/PageDown, Control+K, Control+E, ...)',
  'offline | online   (the network goes or comes back)',
  'reload | close-tab | open-tab',
  'open-link <address on this server>',
];

export class Seat extends Person {
  #busy: Promise<unknown> = Promise.resolve();

  /** One command at a time per seat, in the order they came. */
  run(command: string, args: readonly string[]): Promise<string> {
    const next = this.#busy.then(() => this.#run(command, args));
    this.#busy = next.catch(() => undefined);
    return next;
  }

  async #run(command: string, args: readonly string[]): Promise<string> {
    let outcome = 'ok';
    try {
      if (!this.browserRunning) {
        await this.close();
        await this.launch();
      } else if (!this.hasPage) {
        await this.reopenTab();
      }
      await this.#withTimeout(this.#command(command, args));
      await new Promise((resolve) => setTimeout(resolve, 1_000));
      await this.noteFailedSends().catch(() => undefined);
    } catch (error) {
      const text = error instanceof Error ? error.message : String(error);
      outcome = `ERROR: ${(text.split('\n')[0] ?? '').slice(0, 400)}`;
    }
    this.note('seat', { command, ok: outcome === 'ok' });
    return `${outcome}\n${await this.look()}`;
  }

  async #withTimeout(work: Promise<void>): Promise<void> {
    let timer: NodeJS.Timeout | undefined;
    await Promise.race([
      work.finally(() => {
        clearTimeout(timer);
      }),
      new Promise<void>((_, reject) => {
        timer = setTimeout(() => {
          reject(new Error(`the command did not finish in ${String(COMMAND_MS / 1000)} s`));
        }, COMMAND_MS);
      }),
    ]);
  }

  /** What the screen shows, as the accessibility tree gives it. */
  async look(): Promise<string> {
    if (!this.hasPage) return `seat ${String(this.ordinal)} (${this.name}): no tab is open`;
    const page = this.page;
    const url = new URL(page.url());
    const head =
      `seat ${String(this.ordinal)} · ${this.name} · ${this.browser} · ` +
      `${url.pathname}${url.search} · network ${this.isCut ? 'OFF' : 'on'}`;
    let tree = await page
      .locator('body')
      .ariaSnapshot({ timeout: 15_000 })
      .catch((error: unknown) => `(the screen could not be read: ${String(error)})`);
    if (tree.length > LOOK_LIMIT) {
      // The main area and anything over it first; the rest is cut.
      const parts = [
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
      tree = `${parts.join('\n')}\n`.slice(0, LOOK_LIMIT) + '\n(... the rest of the screen cut)';
    }
    return `${head}\n${tree}`;
  }

  #message(fragment: string | undefined): Locator {
    if (fragment === undefined || fragment === '')
      throw new Error('which message? give a part of its text');
    const pane = threadPane(this.page, this.t);
    return timeline(this.page, this.t)
      .getByRole('article')
      .filter({ hasText: fragment })
      .or(pane.getByRole('article').filter({ hasText: fragment }))
      .last();
  }

  async #shownMessage(fragment: string | undefined): Promise<Locator> {
    const row = this.#message(fragment);
    if ((await row.count()) === 0)
      throw new Error(`no message on the screen contains "${fragment ?? ''}"`);
    return row;
  }

  /** Writes `text` into `field`; `@[Full Name]` is typed as @ and picked from the mention list. */
  async #compose(field: Locator, text: string): Promise<void> {
    await field.click();
    const parts = text.split(/(@\[[^\]]+\])/);
    for (const part of parts) {
      const mention = /^@\[([^\]]+)\]$/.exec(part);
      if (mention?.[1] !== undefined) {
        const name = mention[1];
        await field.pressSequentially(`@${name.split(' ')[0] ?? name}`, { delay: 40 });
        await this.page
          .getByRole('listbox', { name: this.t.composer('mentionListLabel') })
          .getByRole('option', { name })
          .first()
          .click();
      } else if (part !== '') {
        await typeInto(field, part);
      }
    }
  }

  /** A message's "more actions" menu item; says so plainly when the menu does not offer it. */
  async #menu(row: Locator, item: string): Promise<void> {
    const actions = await rowActions(row, this.t);
    await actions.getByRole('button', { name: this.t.actions('moreActions') }).click();
    const entry = this.page.getByRole('menuitem', { name: item });
    try {
      await visible(entry, 5_000);
    } catch {
      const offered = await this.page.getByRole('menuitem').allInnerTexts();
      await this.page.keyboard.press('Escape');
      throw new Error(
        `this message's menu has no "${item}" (it offers: ${offered.join(', ') || 'nothing'}); only your own messages can be edited or deleted`,
      );
    }
    await entry.click();
  }

  async #command(command: string, args: readonly string[]): Promise<void> {
    const page = this.page;
    const t = this.t;
    const [first, second] = args;
    const rest = (from: number) => args.slice(from).join(' ');
    switch (command) {
      case 'look':
        return;
      case 'section': {
        const key = (first ?? '').toLocaleLowerCase('tr-TR') as keyof typeof SECTIONS;
        const entry = SECTIONS[key] as (typeof SECTIONS)[keyof typeof SECTIONS] | undefined;
        if (entry === undefined)
          throw new Error('section is one of sohbet, takımlar, etkinlik, arama, ayarlar');
        await rail(page, t, entry);
        return;
      }
      case 'open': {
        const name = rest(0);
        if (!(await isShown(chatList(page, t)))) await rail(page, t, 'navChat');
        const link = chatList(page, t).getByRole('link').filter({ hasText: name });
        if ((await link.count()) === 0)
          throw new Error(`no chat in the list has "${name}" in its name`);
        await link.first().click();
        await visible(composer(page, t));
        return;
      }
      case 'write': {
        const field = composer(page, t);
        if (!(await isShown(field))) throw new Error('no conversation is open (use open first)');
        await this.#compose(field, rest(0));
        await field.press('Enter');
        return;
      }
      case 'thread': {
        const row = await this.#shownMessage(first);
        const summary = row.getByRole('button', { name: /yanıt|reply/i });
        if ((await summary.count()) > 0) await summary.first().click();
        else
          await (
            await rowActions(row, t)
          )
            .getByRole('button', { name: t.actions('replyInThread') })
            .click();
        await visible(threadPane(page, t));
        return;
      }
      case 'reply': {
        const row = await this.#shownMessage(first);
        const pane = threadPane(page, t);
        if (
          !(await isShown(pane)) ||
          (await pane
            .getByRole('article')
            .filter({ hasText: first ?? '' })
            .count()) === 0
        )
          await (
            await rowActions(row, t)
          )
            .getByRole('button', { name: t.actions('replyInThread') })
            .click();
        const field = pane.getByRole('textbox', { name: t.composer('replyLabel') });
        await visible(field);
        await this.#compose(field, rest(1));
        await field.press('Enter');
        return;
      }
      case 'react': {
        const row = await this.#shownMessage(first);
        if (second === undefined) throw new Error('which emoji?');
        const chip = row
          .getByRole('group', { name: t.reactions('summaryLabel') })
          .getByRole('button')
          .filter({ hasText: second });
        if ((await chip.count()) > 0) {
          await chip.first().click();
          return;
        }
        await (
          await rowActions(row, t)
        )
          .getByRole('button', { name: t.reactionPicker('addReaction') })
          .click();
        const list = page.getByRole('listbox', { name: t.reactionPicker('pickerLabel') });
        // The picker loads when first opened: wait for its options before looking for one.
        await visible(list.getByRole('option').first());
        const option = list.getByRole('option', { name: second, exact: true });
        if ((await option.count()) === 0) {
          const quick = (await list.getByRole('option').allInnerTexts()).slice(0, 8).join(' ');
          await page.keyboard.press('Escape');
          throw new Error(`the reaction list has no ${second}; its first row: ${quick}`);
        }
        await option.first().click();
        return;
      }
      case 'edit': {
        const row = await this.#shownMessage(first);
        await this.#menu(row, t.actions('edit'));
        const editor = page.getByRole('textbox', { name: t.composer('editLabel') });
        await visible(editor);
        await editor.fill('');
        await this.#compose(editor, rest(1));
        await editor.press('Enter');
        return;
      }
      case 'delete': {
        const row = await this.#shownMessage(first);
        await this.#menu(row, t.actions('delete'));
        const dialog = page.getByRole('dialog', { name: t.actions('deleteTitle') });
        await dialog.getByRole('button', { name: t.actions('confirmDelete') }).click();
        await gone(dialog);
        return;
      }
      case 'retry': {
        const row = await this.#shownMessage(first);
        await row.getByRole('button', { name: t.timeline('retry'), exact: true }).click();
        return;
      }
      case 'search':
        await search(page, t, rest(0));
        return;
      case 'result': {
        const index = Number(first ?? '1') - 1;
        const links = page
          .getByRole('region', { name: t.search('resultsLabel') })
          .getByRole('link');
        if (!(index >= 0) || index >= (await links.count()))
          throw new Error('there is no such search result on the screen');
        await links.nth(index).click();
        return;
      }
      case 'new-chat':
        await startChat(page, t, [rest(0)]);
        return;
      case 'new-group':
        if (args.length < 3) throw new Error('new-group <group name> <full name> <full name> ...');
        await startChat(page, t, args.slice(1), first);
        return;
      case 'new-team':
        if (first === undefined) throw new Error('new-team <team name> [description]');
        await createTeam(page, t, first, rest(1));
        return;
      case 'new-channel':
        if (first === undefined || second === undefined)
          throw new Error('new-channel <team name> <channel name> [public|private]');
        await openTeam(page, t, first);
        await createChannel(page, t, {
          name: second,
          topic: '',
          visibility: args[2] === 'private' ? 'private' : 'public',
        });
        return;
      case 'add-people':
        if (first === undefined || args.length < 2)
          throw new Error('add-people <team name> <full name> ...');
        await openTeam(page, t, first);
        await addToTeam(page, t, first, args.slice(1));
        return;
      case 'scroll':
        await timeline(page, t)
          .or(page.getByRole('main'))
          .first()
          .hover()
          .catch(() => undefined);
        await page.mouse.wheel(0, first === 'down' ? 700 : -700);
        return;
      case 'click': {
        const name = first ?? '';
        const role = (second ?? '') as Clickable | '';
        const roles: readonly Clickable[] = role === '' ? CLICKABLE : [role];
        if (role !== '' && !CLICKABLE.includes(role))
          throw new Error(`click works on ${CLICKABLE.join(', ')}`);
        for (const each of roles) {
          const target = page
            .getByRole(each, { name, exact: true })
            .or(page.getByRole(each, { name }));
          const shown = target.filter({ visible: true });
          if ((await shown.count()) > 0) {
            // The one user action the pilot cannot take back: a seeded session that is signed
            // out is revoked, and the pilot has no sign-in page to come back through (P21 (b)).
            const label = [
              (await shown.first().getAttribute('aria-label')) ?? '',
              await shown.first().innerText(),
            ].map((text) => text.trim().toLocaleLowerCase('tr-TR'));
            if (label.includes(t.settings('signOut').toLocaleLowerCase('tr-TR')))
              throw new Error(
                'signing out is not possible in the pilot: the seat could not sign in again',
              );
            await shown.first().click({ timeout: STEP_MS });
            return;
          }
        }
        throw new Error(`nothing clickable named "${name}" is on the screen`);
      }
      case 'fill': {
        const label = first ?? '';
        const field = page
          .getByRole('textbox', { name: label })
          .or(page.getByRole('searchbox', { name: label }))
          .or(page.getByRole('combobox', { name: label }))
          .filter({ visible: true })
          .first();
        if ((await field.count()) === 0)
          throw new Error(`no field named "${label}" is on the screen`);
        await field.fill('');
        await this.#compose(field, rest(1));
        return;
      }
      case 'press': {
        const key = first ?? '';
        if (!KEYS.has(key)) throw new Error(`press takes one of ${[...KEYS].join(', ')}`);
        // Enter or Space on a focused sign-out button is the same refused action as clicking it.
        if (key === 'Enter' || key === 'Space') {
          const focused = page.locator(':focus');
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
            throw new Error(
              'signing out is not possible in the pilot: the seat could not sign in again',
            );
        }
        await page.keyboard.press(key === 'Space' ? ' ' : key);
        return;
      }
      case 'offline':
        await this.cut();
        return;
      case 'online':
        await this.restore();
        return;
      case 'reload':
        await page.reload({ timeout: 60_000 });
        return;
      case 'close-tab':
        await this.closeTab();
        return;
      case 'open-tab':
        if (this.hasPage) throw new Error('a tab is already open');
        await this.reopenTab();
        return;
      case 'open-link': {
        const target = new URL(first ?? '', this.env.baseUrl);
        if (target.origin !== new URL(this.env.baseUrl).origin)
          throw new Error('only addresses of this server open here');
        // The app's own pages only: the API answers a browser too, but that is not using the app.
        if (/^\/(api|ws|readyz|healthz|metrics)(\/|$)/i.test(target.pathname))
          throw new Error('only pages of the app open here, not its API');
        await page.goto(target.href, { timeout: 60_000 });
        return;
      }
      default:
        throw new Error(
          `unknown command "${command}"; the commands are:\n  ${SEAT_COMMANDS.join('\n  ')}`,
        );
    }
  }
}
