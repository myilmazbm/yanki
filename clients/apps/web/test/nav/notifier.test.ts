// Which new messages deserve a browser notification (settings/notifier.ts): not one's own, not in
// a muted conversation, by the notify level, not for the conversation being read, nothing for
// what the device catches up on at sign-in.
import type { ConversationView, StoredMessage } from '@yanki/core';
import { expect, test } from 'vitest';
import { MessageNotifier } from '../../src/features/settings/notifier.ts';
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
