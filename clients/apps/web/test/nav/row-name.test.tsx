// A name the directory has not answered yet is a placeholder in the list, not a word that reads
// like a name and then changes; a user the directory does not know keeps a word.
import { act, cleanup, render, screen } from '@testing-library/react';
import type { DirectoryUser } from '@yanki/core';
import { ChatClientProvider, DirectoryCache, DirectoryProvider } from '@yanki/hooks';
import { createTranslator } from '@yanki/i18n';
import { afterEach, expect, test } from 'vitest';
import { dataMessages } from '../../src/data/messages.ts';
import { RowBody } from '../../src/features/sidebar/ConversationRow.tsx';
import { UiProvider } from '../../src/ui/index.ts';
import { FakeChat, view } from './fake-chat.ts';

afterEach(cleanup);

const t = createTranslator(dataMessages, 'tr');
const PEER = '0193a2b4-0000-7000-8000-0000000000d1';
const GONE = '0193a2b4-0000-7000-8000-0000000000d2';

test('a direct conversation shows a placeholder until the name arrives, in one request', async () => {
  const chat = new FakeChat();
  const requests: (readonly string[])[] = [];
  let answer: (users: DirectoryUser[]) => void = () => undefined;
  const directory = new DirectoryCache({
    resolve: (ids) => {
      requests.push(ids);
      return new Promise((resolve) => {
        answer = resolve;
      });
    },
  });
  directory.setEnabled(true);
  chat.put(view('a', { type: 'dm', dmPeerId: PEER }));
  chat.put(view('b', { type: 'dm', dmPeerId: GONE }));
  render(
    <UiProvider>
      <ChatClientProvider client={chat.client}>
        <DirectoryProvider cache={directory}>
          <ul>
            <li data-testid="a">
              <RowBody id="a" />
            </li>
            <li data-testid="b">
              <RowBody id="b" />
            </li>
          </ul>
        </DirectoryProvider>
      </ChatClientProvider>
    </UiProvider>,
  );
  const row = screen.getByTestId('a');
  expect(row.textContent).toContain(t('userPending'));
  expect(row.textContent).not.toContain('Kullanıcı');
  await act(async () => {
    await new Promise((resolve) => setTimeout(resolve, 40));
  });
  expect(requests).toEqual([[PEER, GONE]]);
  await act(async () => {
    answer([{ id: PEER, displayName: 'Ayşe Yılmaz', active: true }]);
    await Promise.resolve();
  });
  expect(row.textContent).toContain('Ayşe Yılmaz');
  expect(row.textContent).not.toContain(t('userPending'));
  // Not answered: a user that does not exist keeps a word.
  expect(screen.getByTestId('b').textContent).toContain(t('userUnknown'));
});
