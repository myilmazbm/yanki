// Which new messages deserve a browser notification (settings/notifier.ts): not one's own, not in
// a muted conversation, by the notify level, not for the conversation being read, nothing for
// what the device catches up on at sign-in.
import type { ConversationView, StoredMessage } from '@yanki/core';
import { expect, test } from 'vitest';
import { MessageNotifier } from '../../src/features/settings/notifier.ts';
import { getNotifyPrefs, setNotifyPrefs } from '../../src/features/settings/notifyPrefs.ts';
import { describe } from '../../src/features/settings/notifications.tsx';
import { plainText } from '../../src/text/plainText.ts';
import { watchSessionEnd } from '../../src/features/settings/TabNotifier.tsx';
import { settingsMessages } from '../../src/features/settings/messages.ts';
import type { DirectoryLookup } from '../../src/data/index.ts';
import { createTranslator } from '@yanki/i18n';
import { brand } from '@yanki/tokens';
import type { SessionState } from '../../src/platform/lifecycle.ts';
import { message, OTHER, SELF, view } from './fake-chat.ts';

function setUp(stored: Map<string, StoredMessage[]>, viewing: string | null = null) {
  const shown: [string, bigint][] = [];
  const notifier = new MessageNotifier({
    listMessages: (id, query) => {
      let all = stored.get(id) ?? [];
      const before = query.beforeSeq;
      if (before !== undefined) all = all.filter((m) => m.seq < before);
      return Promise.resolve(all.slice(Math.max(0, all.length - query.limit)));
    },
    selfId: () => SELF,
    allowed: () => true,
    viewing: (id) => id === viewing,
    show: (shownView, shownMessage) => {
      shown.push([shownView.id, shownMessage.seq]);
    },
  });
  return { notifier, shown };
}

const flush = () => new Promise((resolve) => setTimeout(resolve, 0));

test('the rule of notifications', async () => {
  const stored = new Map<string, StoredMessage[]>([
    ['plain', [message('plain', 1), message('plain', 2)]],
    ['own', [message('own', 1), message('own', 2, { senderId: SELF })]],
    ['muted', [message('muted', 1), message('muted', 2)]],
    ['none', [message('none', 1), message('none', 2)]],
    ['mentions', [message('mentions', 1), message('mentions', 2)]],
    [
      'mentioned',
      [
        message('mentioned', 1),
        message('mentioned', 2, { mentions: { userIds: [SELF], everyone: false } }),
      ],
    ],
    ['open', [message('open', 1), message('open', 2)]],
  ]);
  const { notifier, shown } = setUp(stored, 'open');
  const start: ConversationView[] = [
    view('plain', { lastSeq: 1n }),
    view('own', { lastSeq: 1n }),
    view('muted', { lastSeq: 1n, muted: true }),
    view('none', { lastSeq: 1n, notifyLevel: 'none' }),
    view('mentions', { lastSeq: 1n, notifyLevel: 'mentions' }),
    view('mentioned', { lastSeq: 1n, notifyLevel: 'mentions' }),
    view('open', { lastSeq: 1n }),
  ];
  // The first state is the baseline: nothing is announced.
  notifier.update(start);
  await flush();
  expect(shown).toEqual([]);

  notifier.update(start.map((v) => ({ ...v, lastSeq: 2n })));
  await flush();
  expect(shown).toEqual([
    ['plain', 2n],
    ['mentioned', 2n],
  ]);

  // A conversation someone starts with the user appears and is announced; a message already
  // read (cursor at it) is not.
  stored.set('new', [message('new', 1, { senderId: OTHER })]);
  stored.set('read', [message('read', 1)]);
  notifier.update([
    ...start.map((v) => ({ ...v, lastSeq: 2n })),
    view('new', { lastSeq: 1n }),
    view('read', { lastSeq: 1n, lastReadSeq: 1n }),
  ]);
  await flush();
  expect(shown.at(-1)).toEqual(['new', 1n]);
  expect(shown).toHaveLength(3);
});

test('a reply is announced by the push table: as a message in a direct chat and a group, as a mention in a channel', async () => {
  const mentions = (userIds: string[], everyone: boolean) => ({ mentions: { userIds, everyone } });
  const plain = {};
  const me = mentions([SELF], false);
  const all = mentions([], true);
  const cases: [string, Partial<ConversationView>, Partial<StoredMessage>, boolean][] = [
    ['dm', { type: 'dm', dmPeerId: OTHER }, plain, true],
    ['group', { type: 'group' }, plain, true],
    ['group, muted', { type: 'group', muted: true }, plain, false],
    ['group, none', { type: 'group', notifyLevel: 'none' }, me, false],
    ['group, mentions', { type: 'group', notifyLevel: 'mentions' }, plain, false],
    ['group, mentions, everyone', { type: 'group', notifyLevel: 'mentions' }, all, true],
    ['channel', { type: 'channel' }, plain, false],
    ['channel, me', { type: 'channel' }, me, true],
    ['channel, everyone', { type: 'channel' }, all, true],
    ['channel, mentions, me', { type: 'channel', notifyLevel: 'mentions' }, me, true],
    ['channel, mentions, everyone', { type: 'channel', notifyLevel: 'mentions' }, all, false],
  ];
  const stored = new Map(
    cases.map(([id, , patch]) => [id, [message(id, 2, { ...patch, parentId: 'root' })]]),
  );
  const { notifier, shown } = setUp(stored);
  const start = cases.map(([id, patch]) => view(id, { ...patch, lastSeq: 1n }));
  notifier.update(start);
  notifier.update(start.map((v) => ({ ...v, lastSeq: 2n })));
  await flush();
  expect(shown.map(([id]) => id)).toEqual(
    cases.filter(([, , , announced]) => announced).map(([id]) => id),
  );
});

test("a channel's root message: every message at level all; a call to everyone reaches no other level (the push table)", async () => {
  const mentions = (userIds: string[], everyone: boolean) => ({ mentions: { userIds, everyone } });
  const cases: [string, Partial<ConversationView>, Partial<StoredMessage>, boolean][] = [
    ['all', {}, {}, true],
    ['all, everyone', {}, mentions([], true), true],
    ['mentions', { notifyLevel: 'mentions' }, {}, false],
    ['mentions, everyone', { notifyLevel: 'mentions' }, mentions([], true), false],
    ['mentions, me', { notifyLevel: 'mentions' }, mentions([SELF], false), true],
    ['mentions, me and everyone', { notifyLevel: 'mentions' }, mentions([SELF], true), true],
    ['none, everyone', { notifyLevel: 'none' }, mentions([], true), false],
  ];
  const stored = new Map(cases.map(([id, , patch]) => [id, [message(id, 2, patch)]]));
  const { notifier, shown } = setUp(stored);
  const start = cases.map(([id, patch]) => view(id, { type: 'channel', ...patch, lastSeq: 1n }));
  notifier.update(start);
  notifier.update(start.map((v) => ({ ...v, lastSeq: 2n })));
  await flush();
  expect(shown.map(([id]) => id)).toEqual(
    cases.filter(([, , , announced]) => announced).map(([id]) => id),
  );
});

test('a conversation known only from a live message waits for its row; without it in time, no kind is guessed', async () => {
  const stored = new Map<string, StoredMessage[]>([
    ['fresh', [message('fresh', 1, { senderId: OTHER, body: 'hello' })]],
    ['late', [message('late', 1, { senderId: OTHER, body: 'hello' })]],
  ]);
  const shown: ConversationView[] = [];
  const timers: (() => void)[] = [];
  const notifier = new MessageNotifier({
    listMessages: (id) => Promise.resolve(stored.get(id) ?? []),
    selfId: () => SELF,
    allowed: () => true,
    viewing: () => false,
    show: (shownView) => {
      shown.push(shownView);
    },
    setTimer: (run) => {
      timers.push(run);
      return () => {
        timers.splice(timers.indexOf(run), 1);
      };
    },
  });
  notifier.update([]);
  // Stubs: a message applied, no `/sync` row (no kind, no title).
  const stub = (id: string): ConversationView => {
    const bare = view(id, { synced: false, lastSeq: 1n });
    delete bare.type;
    delete bare.title;
    return bare;
  };
  notifier.update([stub('fresh'), stub('late')]);
  await flush();
  expect(shown).toEqual([]);
  // The direct conversation's row arrives: shown as what it is.
  notifier.update([{ ...stub('fresh'), synced: true, type: 'dm', dmPeerId: OTHER }, stub('late')]);
  await flush();
  expect(shown.map((v) => [v.id, v.type])).toEqual([['fresh', 'dm']]);
  // The other one's row does not come in time: shown without it, worded for either kind.
  expect(timers).toHaveLength(1);
  timers[0]?.();
  await flush();
  const late = shown.at(-1);
  if (late === undefined) throw new Error('not shown');
  const t = createTranslator(settingsMessages, 'en');
  const said = describe(
    late,
    message('late', 1, { senderId: OTHER, body: 'hello' }),
    () => ({ displayName: 'Can' }) as DirectoryLookup,
    t,
    '@channel',
    'full',
    plainText,
  );
  expect(said).toEqual({ title: brand.name, body: 'Can: hello' });
});

test("the sender's name is waited for within the row's bound; without it the title is the product's", async () => {
  const stored = new Map([['dm', [message('dm', 1, { senderId: OTHER, body: 'hello' })]]]);
  const shown: string[] = [];
  const waits: [string, number][] = [];
  let release = (): void => undefined;
  let clock = 1_000;
  const notifier = new MessageNotifier({
    listMessages: (id) => Promise.resolve(stored.get(id) ?? []),
    selfId: () => SELF,
    allowed: () => true,
    viewing: () => false,
    show: (shownView) => {
      shown.push(shownView.id);
    },
    setTimer: () => () => undefined,
    now: () => clock,
    nameReady: (userId, timeoutMs) => {
      waits.push([userId, timeoutMs]);
      return new Promise((resolve) => {
        release = resolve;
      });
    },
  });
  notifier.update([]);
  const stub = view('dm', { synced: false, lastSeq: 1n });
  delete stub.type;
  notifier.update([stub]);
  // The row comes 2 s into the 5 s wait: the name gets what is left of it.
  clock += 2_000;
  notifier.update([{ ...stub, synced: true, type: 'dm', dmPeerId: OTHER }]);
  await flush();
  expect(waits).toEqual([[OTHER, 3_000]]);
  expect(shown).toEqual([]);
  release();
  await flush();
  expect(shown).toEqual(['dm']);

  const t = createTranslator(settingsMessages, 'tr');
  const dm = view('dm', { type: 'dm', dmPeerId: OTHER });
  const first = message('dm', 1, { senderId: OTHER, body: 'hello' });
  expect(describe(dm, first, () => undefined, t, '@kanal', 'full', plainText).title).toBe(
    brand.name,
  );
  expect(
    describe(
      dm,
      first,
      () => ({ displayName: 'Can' }) as DirectoryLookup,
      t,
      '@kanal',
      'full',
      plainText,
    ).title,
  ).toBe('Can');
});

test("the notification choice is each user's, off until that user turns it on", () => {
  setNotifyPrefs(SELF, { enabled: true, content: 'sender' });
  expect(getNotifyPrefs(SELF)).toEqual({ enabled: true, content: 'sender' });
  // The next user of this browser starts with notifications off.
  expect(getNotifyPrefs(OTHER).enabled).toBe(false);
  expect(getNotifyPrefs(null).enabled).toBe(false);
});

test('shown notifications close when the session ends by sign-out or revocation, not by expiry', () => {
  let state: SessionState = { status: 'unknown' };
  const listeners = new Set<() => void>();
  let closed = 0;
  watchSessionEnd(
    {
      subscribe: (listener) => {
        listeners.add(listener);
        return () => listeners.delete(listener);
      },
      get: () => state,
    },
    () => {
      closed += 1;
    },
  );
  const move = (next: SessionState) => {
    state = next;
    for (const listener of listeners) listener();
  };
  const signedIn: SessionState = {
    status: 'signed-in',
    session: {
      sessionId: SELF,
      userId: SELF,
      homeDomain: 'corp.example',
      displayName: 'Test User',
      isOrgAdmin: false,
    },
  };
  move(signedIn);
  move({ status: 'signed-out', ended: 'expired' });
  expect(closed).toBe(0);
  move(signedIn);
  move({ status: 'signed-out', ended: 'revoked' });
  expect(closed).toBe(1);
  move(signedIn);
  move({ status: 'signed-out' });
  expect(closed).toBe(2);
});
