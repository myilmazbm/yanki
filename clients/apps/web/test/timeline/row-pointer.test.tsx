// A row's actions follow the pointer that moves over it, not only the one that entered it: in a
// real browser a row drawn under a resting pointer can miss React's enter (docs/m3-pilot.md §5,
// #14: an own mention picked with the pointer, then a move inside the new row, showed no actions
// until the pointer left the row and came back).
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeAll, beforeEach, expect, test, vi } from 'vitest';
import { ConversationTimeline } from '../../src/features/timeline/index.ts';
import { CONVERSATION, FakeChat, message, providers, SELF, loadParts } from './chat.tsx';

beforeAll(loadParts);

beforeEach(() => {
  HTMLElement.prototype.scrollBy = () => undefined;
  HTMLElement.prototype.scrollTo = () => undefined;
  HTMLElement.prototype.scrollIntoView = () => undefined;
});
afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

const ACTIONS = /^(Mesaj işlemleri|Message actions)$/;

function rowOf(text: string): HTMLElement {
  const row = screen.getByText(text).closest('article');
  if (row === null) throw new Error(`no row for ${text}`);
  return row;
}

test('a pointer moving over a row that was never entered shows its actions; leaving hides them', async () => {
  const chat = new FakeChat();
  chat.add(message(1), message(2, { senderId: SELF, body: 'kendi bahsetmem' }));
  render(<ConversationTimeline conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  await screen.findByText('kendi bahsetmem');
  const row = rowOf('kendi bahsetmem');
  expect(within(row).queryByRole('group', { name: ACTIONS })).toBeNull();

  // Only a move inside the row (no enter, as after the row was drawn under the pointer).
  fireEvent.pointerMove(row);
  expect(await within(row).findByRole('group', { name: ACTIONS })).toBeDefined();

  fireEvent.pointerLeave(row);
  await waitFor(() => {
    expect(within(row).queryByRole('group', { name: ACTIONS })).toBeNull();
  });
  // The other row was never touched.
  expect(within(rowOf('message 1')).queryByRole('group', { name: ACTIONS })).toBeNull();
});
