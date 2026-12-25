// Enter in the two people pickers (the shared UserPicker and the new chat page's) acts only on the
// answer to the text as it stands: while it is on its way, or after it failed, nothing is picked,
// nobody chosen before is taken out, and no row of the older answer is the active one.
import { act, cleanup, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import type { ChatClient, DirectoryUser } from '@yanki/core';
import { useState } from 'react';
import { afterEach, beforeEach, expect, test } from 'vitest';
import { UserPicker } from '../../src/data/people/UserPicker.tsx';
import { NewChatPage } from '../../src/features/people/NewChatPage.tsx';
import { renderAt } from '../teams/render.tsx';
import { FakeChat } from './fake-chat.ts';

const AYBARS = { id: '0193a2b4-0000-7000-8000-0000000000c1', displayName: 'Aybars', active: true };
const AYSE = { id: '0193a2b4-0000-7000-8000-0000000000c2', displayName: 'Ayşe', active: true };
const AYLA = { id: '0193a2b4-0000-7000-8000-0000000000c3', displayName: 'Ayla', active: true };

beforeEach(() => {
  window.scrollTo = () => undefined;
});
afterEach(cleanup);

function Shared() {
  const [selected, setSelected] = useState<readonly DirectoryUser[]>([]);
  return <UserPicker label="people" selected={selected} onSelectedChange={setSelected} />;
}

/** The page with a directory whose answers the test gives, by query. */
function open(component: () => React.ReactNode) {
  const chat = new FakeChat();
  const asked = new Map<
    string,
    { resolve: (users: readonly DirectoryUser[]) => void; reject: (error: Error) => void }
  >();
  Object.assign(chat.client, {
    directoryApi: {
      ...chat.client.directoryApi,
      search: (query: string) =>
        new Promise<readonly DirectoryUser[]>((resolve, reject) => {
          asked.set(query, { resolve, reject });
        }),
    },
  } as unknown as Partial<ChatClient>);
  renderAt(chat, 'people', '/people', component);
  return async (query: string, users: readonly DirectoryUser[] | Error) => {
    await waitFor(() => {
      expect(asked.has(query)).toBe(true);
    });
    await act(async () => {
      if (users instanceof Error) asked.get(query)?.reject(users);
      else asked.get(query)?.resolve(users);
      await Promise.resolve();
    });
  };
}

const chosen = () =>
  screen.queryAllByRole('option', { selected: true }).map((option) => option.textContent);
const activeRow = () => {
  const id = screen.getByRole('combobox').getAttribute('aria-activedescendant');
  return id === null ? null : (document.getElementById(id)?.textContent ?? 'missing');
};

test.each([
  ['the shared picker', Shared],
  ['the new chat page', NewChatPage],
])('%s: Enter waits for the answer to the text as it stands', async (_name, component) => {
  const user = userEvent.setup();
  const answer = open(component);
  const field = await screen.findByRole('combobox');
  await user.type(field, 'ay');
  await answer('ay', [AYBARS, AYSE]);
  await user.keyboard('{Enter}');
  expect(chosen()).toEqual([expect.stringContaining('Aybars')]);

  // The next name is on its way: the old rows stay drawn, none is active, no key acts on them.
  // The list goes back to its top, where the next answer's active row will be.
  const list = screen.getByRole('listbox');
  list.scrollTop = 80;
  await user.type(field, 'l');
  expect(list.scrollTop).toBe(0);
  expect(screen.getAllByRole('option')).toHaveLength(2);
  expect(activeRow()).toBeNull();
  await user.keyboard('{ArrowDown}{Enter}');
  expect(chosen()).toEqual([expect.stringContaining('Aybars')]);

  await answer('ayl', [AYLA, AYBARS]);
  expect(activeRow()).toContain('Ayla');

  // A failed search leaves older rows: still nothing for Enter.
  await user.type(field, 'x');
  await answer('aylx', new Error('offline'));
  expect(activeRow()).toBeNull();
  await user.keyboard('{Enter}');
  expect(chosen()).toEqual([expect.stringContaining('Aybars')]);
});

test.each([
  ['the shared picker', Shared],
  ['the new chat page', NewChatPage],
])('%s: a late answer to an older text does not replace a newer one', async (_name, component) => {
  const user = userEvent.setup();
  const answer = open(component);
  const field = await screen.findByRole('combobox');
  await user.type(field, 'ay');
  // Its request is out (answered last) when the text goes on.
  await new Promise((resolve) => setTimeout(resolve, 300));
  await user.type(field, 'l');
  await answer('ayl', [AYLA]);
  await answer('ay', [AYBARS, AYSE]);
  await user.keyboard('{Enter}');
  expect(screen.getAllByRole('option')).toHaveLength(1);
  expect(chosen()).toEqual([expect.stringContaining('Ayla')]);
});

test('Enter submits the form around an empty picker, not while an answer is on its way', async () => {
  const user = userEvent.setup();
  let submitted = 0;
  const answer = open(() => (
    <form
      onSubmit={(event) => {
        event.preventDefault();
        submitted += 1;
      }}
    >
      <Shared />
      <button type="submit">go</button>
    </form>
  ));
  const field = await screen.findByRole('combobox');
  await user.type(field, '{Enter}');
  expect(submitted).toBe(1);
  await user.type(field, 'ay{Enter}');
  expect(submitted).toBe(1);
  await answer('ay', [AYBARS]);
  await user.keyboard('{Enter}');
  expect(submitted).toBe(1);
  expect(chosen()).toEqual([expect.stringContaining('Aybars')]);
});
