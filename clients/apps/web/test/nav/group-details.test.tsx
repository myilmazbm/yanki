// A group's details (P20 (ge)): the members with their presence, adding people through the picker,
// removing someone (the owner's) and leaving with a confirmation; a refusal in words.
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { YankiApiError } from '@yanki/core';
import type { ChatClient, ConversationMember } from '@yanki/core';
import { createTranslator } from '@yanki/i18n';
import { act } from 'react';
import { afterEach, expect, test } from 'vitest';
import { registerConnectionSource } from '../../src/platform/connection.ts';
import type { ConnectionState } from '../../src/platform/connection.ts';
import { GroupDetailsDialog } from '../../src/features/people/GroupDetailsDialog.tsx';
import { peopleMessages } from '../../src/features/people/messages.ts';
import { renderAt } from '../teams/render.tsx';
import { FakeChat, OTHER, SELF, view } from './fake-chat.ts';

afterEach(cleanup);

const t = createTranslator(peopleMessages, 'tr');
const GROUP = '0193a2b4-0000-7000-8000-0000000000e7';
const NEW = '0193a2b4-0000-7000-8000-0000000000e8';

function groupClient(selfRole: 'owner' | 'member', offlineReads = 0, refusedReads = 0) {
  const chat = new FakeChat();
  chat.put(view(GROUP, { type: 'group', title: 'Proje' }));
  chat.directory.remember([
    { id: OTHER, displayName: 'Ayşe Yılmaz', active: true },
    { id: SELF, displayName: 'Ben', active: true },
  ]);
  chat.searchResult = [{ id: NEW, displayName: 'Can Demir', active: true }];
  let members: ConversationMember[] = [
    { userId: SELF, role: selfRole },
    { userId: OTHER, role: selfRole === 'owner' ? 'member' : 'owner' },
  ];
  const calls: string[] = [];
  let refuse = false;
  let unreachable = offlineReads;
  let refused = refusedReads;
  let reads = 0;
  Object.assign(chat.client, {
    members: () => {
      reads++;
      if (unreachable-- > 0)
        return Promise.reject(new YankiApiError({ reason: 'transport', message: 'offline' }));
      if (refused-- > 0)
        return Promise.reject(new YankiApiError({ reason: 'http', status: 500, message: 'no' }));
      return Promise.resolve({ membersRev: 1n, members });
    },
    addMembers: (_id: string, userIds: readonly string[]) => {
      calls.push(`add ${userIds.join(',')}`);
      members = [...members, ...userIds.map((userId) => ({ userId, role: 'member' as const }))];
      return Promise.resolve({ membersRev: 2n, added: [...userIds] });
    },
    removeMember: (_id: string, userId: string) => {
      calls.push(`remove ${userId}`);
      if (refuse)
        return Promise.reject(new YankiApiError({ reason: 'http', status: 403, message: 'no' }));
      members = members.filter((member) => member.userId !== userId);
      return Promise.resolve({ membersRev: 3n });
    },
  } satisfies Partial<ChatClient>);
  let closed = false;
  renderAt(chat, 'group', '/group', () => (
    <GroupDetailsDialog
      conversationId={GROUP}
      onClose={() => {
        closed = true;
      }}
    />
  ));
  return {
    calls,
    reads: () => reads,
    closed: () => closed,
    refuseNext: () => {
      refuse = true;
    },
  };
}

test('a member sees the members, adds a person and leaves the group after confirming', async () => {
  const user = userEvent.setup();
  const group = groupClient('member');
  const dialog = await screen.findByRole('dialog', { name: t('groupTitle', { name: 'Proje' }) });
  const list = await within(dialog).findByRole('list', {
    name: t('groupMembersOf', { name: 'Proje' }),
  });
  expect(within(list).getByText('Ayşe Yılmaz')).toBeTruthy();
  expect(within(list).getByText(t('groupOwner'))).toBeTruthy();
  // Not the owner: nobody else can be removed here.
  expect(within(list).queryByRole('button', { name: /Ayşe/ })).toBeNull();

  await user.click(within(dialog).getByRole('button', { name: t('groupAdd') }));
  const adding = await screen.findByRole('dialog', { name: t('groupAddTitle') });
  await user.type(within(adding).getByRole('combobox'), 'Can');
  await user.click(await within(adding).findByRole('option', { name: /Can Demir/ }));
  await user.click(within(adding).getByRole('button', { name: t('groupAddConfirm') }));
  await waitFor(() => {
    expect(group.calls).toEqual([`add ${NEW}`]);
  });
  await within(dialog).findByText(t('groupMemberCount', { count: 3 }));

  await user.click(within(dialog).getByRole('button', { name: t('groupLeave') }));
  const confirm = await screen.findByRole('dialog', {
    name: t('groupLeaveTitle', { name: 'Proje' }),
  });
  expect(within(confirm).getByText(t('groupLeaveBody'))).toBeTruthy();
  await user.click(within(confirm).getByRole('button', { name: t('groupLeave') }));
  await waitFor(() => {
    expect(group.closed()).toBe(true);
  });
  expect(group.calls.at(-1)).toBe(`remove ${SELF}`);
});

test('the owner removes a member; a refusal stays in the confirmation, in words', async () => {
  const user = userEvent.setup();
  const group = groupClient('owner');
  const dialog = await screen.findByRole('dialog', { name: t('groupTitle', { name: 'Proje' }) });
  group.refuseNext();
  await user.click(
    await within(dialog).findByRole('button', {
      name: t('groupMemberActions', { name: 'Ayşe Yılmaz' }),
    }),
  );
  await user.click(await screen.findByRole('menuitem', { name: t('groupRemove') }));
  const confirm = await screen.findByRole('dialog', {
    name: t('groupRemoveTitle', { name: 'Ayşe Yılmaz' }),
  });
  await user.click(within(confirm).getByRole('button', { name: t('groupRemove') }));
  expect(await within(confirm).findByText(t('groupForbiddenRemove'))).toBeTruthy();
  expect(group.calls).toEqual([`remove ${OTHER}`]);
  expect(group.closed()).toBe(false);
});

/** A connection state the test moves; `undo` gives the app its own source back. */
function connection(initial: ConnectionState) {
  let state = initial;
  const listeners = new Set<() => void>();
  const undo = registerConnectionSource({
    getState: () => state,
    subscribe: (listener) => {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
  });
  return {
    undo,
    set: (next: ConnectionState) => {
      state = next;
      act(() => {
        for (const listener of listeners) listener();
      });
    },
  };
}

test('opened offline, the dialog says it waits and reads the members when the connection is back', async () => {
  const link = connection('offline');
  try {
    groupClient('member', 1);
    const dialog = await screen.findByRole('dialog', {
      name: t('groupTitle', { name: 'Proje' }),
    });
    expect(await within(dialog).findByText(t('groupLoadOffline'))).toBeTruthy();
    link.set('online');
    const list = await within(dialog).findByRole('list', {
      name: t('groupMembersOf', { name: 'Proje' }),
    });
    expect(within(list).getByText('Ayşe Yılmaz')).toBeTruthy();
  } finally {
    link.undo();
  }
});

test('a read the server refused is not tried again when the connection comes back; "Try again" stays', async () => {
  const link = connection('online');
  try {
    const group = groupClient('member', 0, 1);
    const dialog = await screen.findByRole('dialog', {
      name: t('groupTitle', { name: 'Proje' }),
    });
    await within(dialog).findByRole('button', { name: t('groupRetry') });
    link.set('offline');
    link.set('online');
    await act(async () => {
      await Promise.resolve();
    });
    expect(group.reads()).toBe(1);
    expect(within(dialog).getByRole('button', { name: t('groupRetry') })).toBeTruthy();
  } finally {
    link.undo();
  }
});
