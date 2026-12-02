// Outside its team's tree a channel is named "channel · team" (P20 (fz)): the one rule, its
// fallback before the team list arrives, the tree's bare name, and the search `in:` filter that
// takes both forms.
import { act, cleanup, render, screen } from '@testing-library/react';
import type { ConversationView, Team } from '@yanki/core';
import { ChatClientProvider, DirectoryProvider } from '@yanki/hooks';
import { afterEach, expect, test } from 'vitest';
import { useConversation, useConversationName } from '../../src/data/index.ts';
import { matchConversation } from '../../src/features/search/useMessageSearch.ts';
import { RowBody } from '../../src/features/sidebar/ConversationRow.tsx';
import { UiProvider } from '../../src/ui/index.ts';
import { FakeChat, OTHER, view } from './fake-chat.ts';

afterEach(cleanup);

const TEAM: Team = { id: 't1', name: 'Operasyon', role: 'member', generalChannelId: 'g1' };

/** A General channel and a direct chat have no title on the wire. */
function untitled(conversation: ConversationView): ConversationView {
  const { title: _title, ...rest } = conversation;
  return rest;
}

function TreeName({ id }: { readonly id: string }) {
  return <>{useConversationName(useConversation(id), { inTeam: true })}</>;
}

test('a channel carries its team once the team list holds it; a group and a direct chat do not', async () => {
  const chat = new FakeChat();
  chat.directory.remember([{ id: OTHER, displayName: 'Ayşe Yılmaz', active: true }]);
  chat.put(untitled(view('g1', { type: 'channel', general: true, teamId: 't1' })));
  chat.put(view('c1', { type: 'channel', title: 'sevkiyat', teamId: 't1' }));
  chat.put(view('gr', { type: 'group', title: 'Proje' }));
  chat.put(untitled(view('dm', { type: 'dm', dmPeerId: OTHER })));
  render(
    <UiProvider>
      <ChatClientProvider client={chat.client}>
        <DirectoryProvider cache={chat.directory}>
          {['g1', 'c1', 'gr', 'dm'].map((id) => (
            <p key={id} data-testid={id}>
              <RowBody id={id} />
            </p>
          ))}
          <p data-testid="tree">
            <TreeName id="g1" />
          </p>
        </DirectoryProvider>
      </ChatClientProvider>
    </UiProvider>,
  );
  const name = (id: string) => screen.getByTestId(id).querySelector('.truncate')?.textContent;
  // Before the team list: the bare name.
  expect(name('g1')).toBe('Genel');
  expect(name('c1')).toBe('sevkiyat');
  act(() => {
    chat.publish({ teams: [{ team: TEAM, channelIds: ['g1', 'c1'] }] });
  });
  expect(name('g1')).toBe('Genel · Operasyon');
  expect(name('c1')).toBe('sevkiyat · Operasyon');
  expect(name('gr')).toBe('Proje');
  expect(await screen.findByText('Ayşe Yılmaz')).toBeTruthy();
  // Inside the team's tree the bare name stays.
  expect(screen.getByTestId('tree').textContent).toBe('Genel');
  // A renamed team follows.
  act(() => {
    chat.publish({ teams: [{ team: { ...TEAM, name: 'Depo' }, channelIds: ['g1', 'c1'] }] });
  });
  expect(name('g1')).toBe('Genel · Depo');
});

test('in: names a conversation by its bare or its qualified name; two Generals need the team', () => {
  const list = [
    { id: 'a', name: 'Genel', full: 'Genel · Operasyon' },
    { id: 'b', name: 'Genel', full: 'Genel · Depo' },
    { id: 'c', name: 'Proje', full: 'Proje' },
  ];
  expect(matchConversation('Genel · Operasyon', list)).toBe('a');
  expect(matchConversation('genel depo', list)).toBe('b');
  expect(matchConversation('GENEL  ·  DEPO', list)).toBe('b');
  expect(matchConversation('Genel', list)).toBeUndefined();
  expect(matchConversation('proje', list)).toBe('c');
  // A single team's General keeps answering to its bare name.
  expect(matchConversation('genel', list.slice(0, 1))).toBe('a');
});
