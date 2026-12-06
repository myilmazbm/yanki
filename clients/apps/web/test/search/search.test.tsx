// The search screen against the protocol ("Arama (M3, T10)"): one request per typing pause, the
// next page by the cursor, a query the server would refuse is told without a request, and the
// index that is not ready has its own calm screen.
import { cleanup, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { YankiApiError } from '@yanki/core';
import type { ChatClient, ConversationView, SearchPage, SearchQuery } from '@yanki/core';
import { createTranslator } from '@yanki/i18n';
import { afterEach, beforeEach, expect, test } from 'vitest';
import { searchMessages } from '../../src/features/search/messages.ts';
import { textMessages } from '../../src/text/messages.ts';
import { validateSearchParams } from '../../src/features/search/routes.ts';
import { SearchPage as SearchScreen } from '../../src/features/search/SearchPage.tsx';
import { FakeChat, OTHER, SELF, view } from '../nav/fake-chat.ts';
import { renderAt } from '../teams/render.tsx';

const t = createTranslator(searchMessages, 'tr');
const CONVERSATION = '0193a2b4-0000-7000-8000-0000000000e1';

beforeEach(() => {
  window.scrollTo = () => undefined;
});
afterEach(cleanup);

function result(seq: number) {
  return {
    messageId: `0193a2b4-0000-7000-8000-${String(seq).padStart(12, '0')}`,
    conversationId: CONVERSATION,
    seq: BigInt(seq),
    senderId: OTHER,
    createdAt: Date.UTC(2026, 10, 30, 9, seq),
    snippet: `proje planı ${String(seq)}`,
    highlights: [{ start: 0, end: 5 }],
  };
}

function searchClient(
  answers: ((query: SearchQuery) => Promise<SearchPage>)[],
  conversation: Partial<ConversationView> = { type: 'group', title: 'Satış' },
) {
  const chat = new FakeChat();
  chat.put(view(CONVERSATION, conversation));
  chat.directory.remember([{ id: OTHER, displayName: 'Kerem Yılmaz', active: true }]);
  const queries: SearchQuery[] = [];
  Object.assign(chat.client, {
    searchApi: {
      search: (query: SearchQuery) => {
        queries.push(query);
        const answer = answers.length > 1 ? answers.shift() : answers.at(0);
        return answer === undefined ? Promise.resolve({ results: [] }) : answer(query);
      },
    },
  } satisfies Partial<ChatClient>);
  const router = renderAt(chat, 'search', '/search', SearchScreen, validateSearchParams);
  return { queries, router };
}

test('typing sends one request per pause; the next page follows by the cursor', async () => {
  const user = userEvent.setup();
  const { queries, router } = searchClient([
    () => Promise.resolve({ results: [result(2)], nextCursor: 'next-page' }),
    () => Promise.resolve({ results: [result(1)] }),
  ]);
  await user.type(await screen.findByRole('searchbox', { name: t('fieldLabel') }), 'proje planı');
  await screen.findByText(t('resultCountMore', { count: 1 }));
  expect(queries).toEqual([{ q: 'proje planı', limit: 20 }]);
  await user.click(screen.getByRole('button', { name: t('loadMore') }));
  await screen.findByText(t('resultCount', { count: 2 }));
  expect(queries.at(1)).toEqual({ q: 'proje planı', limit: 20, cursor: 'next-page' });
  expect(screen.getByText(t('endOfResults'))).toBeTruthy();

  // A result opens its message in its conversation (the one jump entry point).
  await user.click(screen.getByRole('link', { name: /proje planı 2/ }));
  await screen.findByText('conversation opened');
  expect(router.state.location.pathname).toBe(`/chat/${CONVERSATION}`);
  expect(router.state.location.search).toEqual({ seq: '2' });
});

test('a query the server would refuse is told without a request; a node without a ready index has its own screen', async () => {
  const user = userEvent.setup();
  const { queries } = searchClient([
    () =>
      Promise.reject(new YankiApiError({ reason: 'http', message: 'unavailable', status: 503 })),
  ]);
  const field = await screen.findByRole('searchbox', { name: t('fieldLabel') });
  await user.type(field, 'a b c d e f g h i j k l m n o p q');
  await screen.findByText(t('refusedTooManyTerms', { max: 16 }));
  expect(queries).toEqual([]);

  await user.clear(field);
  await user.type(field, 'toplantı{Enter}');
  await screen.findByRole('heading', { name: t('notReadyTitle') });
  await waitFor(() => {
    expect(queries).toEqual([{ q: 'toplantı', limit: 20 }]);
  });
});

test('a hit in a thread reply opens its thread beside the conversation (P20 (gb))', async () => {
  const user = userEvent.setup();
  const root = '0193a2b4-0000-7000-8000-0000000000aa';
  const { router } = searchClient([
    () => Promise.resolve({ results: [{ ...result(3), parentId: root }] }),
  ]);
  await user.type(await screen.findByRole('searchbox', { name: t('fieldLabel') }), 'proje');
  await user.click(await screen.findByRole('link', { name: /proje planı 3/ }));
  await screen.findByText('conversation opened');
  expect(router.state.location.search).toEqual({ seq: '3', thread: root });
});

test("a direct chat's result does not name the person twice (P20 (gy) 5)", async () => {
  const user = userEvent.setup();
  searchClient(
    [
      () =>
        Promise.resolve({
          results: [result(4), { ...result(5), senderId: SELF, snippet: 'proje benden' }],
        }),
    ],
    { type: 'dm', dmPeerId: OTHER },
  );
  await user.type(await screen.findByRole('searchbox', { name: t('fieldLabel') }), 'proje');
  // Kerem's message: the sender is the chat's name.
  const his = await screen.findByRole('link', { name: /proje planı 4/ });
  expect(his.textContent).toContain(t('inDirect'));
  expect(his.textContent.match(/Kerem Yılmaz/g)).toHaveLength(1);
  // The user's own message: with whom.
  const mine = screen.getByRole('link', { name: /proje benden/ });
  expect(mine.textContent).toContain(t('inDirectWith', { name: 'Kerem Yılmaz' }));
});

test('a file hit says its files as the file line does, the matched part marked; the control and has:file filter (M4)', async () => {
  const user = userEvent.setup();
  const words = createTranslator(textMessages, 'tr');
  const file = (name: string, highlights: { start: number; end: number }[]) => ({
    name,
    mediaType: 'application/pdf',
    size: 5n,
    highlights,
  });
  const { queries, router } = searchClient([
    () =>
      Promise.resolve({
        results: [
          {
            ...result(6),
            snippet: '',
            highlights: [],
            attachments: [file('rapor_2024.final.pdf', [{ start: 11, end: 16 }])],
          },
          {
            ...result(7),
            snippet: 'ekler',
            highlights: [],
            attachments: [file('a.pdf', []), file('final.xlsx', [{ start: 0, end: 5 }])],
          },
        ],
      }),
  ]);
  await user.type(
    await screen.findByRole('searchbox', { name: t('fieldLabel') }),
    'final has:file',
  );
  const one = await screen.findByRole('link', {
    name: new RegExp(words('fileOne', { name: 'rapor_2024.final.pdf' })),
  });
  expect(one.querySelector('mark')?.textContent).toBe('final');
  expect(one.textContent).not.toContain(t('noText'));
  const two = screen.getByRole('link', { name: /a\.pdf, final\.xlsx · ekler/ });
  expect(two.textContent).toContain(words('fileMany', { count: 2 }));
  expect(two.querySelector('mark')?.textContent).toBe('final');
  expect(queries.at(-1)).toEqual({ q: 'final', has: 'file', limit: 20 });

  // The control: the same filter, kept in the address.
  await user.clear(screen.getByRole('searchbox', { name: t('fieldLabel') }));
  await user.click(screen.getByText(t('filters')));
  await user.click(screen.getByRole('checkbox', { name: t('hasFileLabel') }));
  await waitFor(() => {
    expect(queries.at(-1)).toEqual({ has: 'file', limit: 20 });
  });
  await waitFor(() => {
    expect(router.state.location.search).toEqual({ has: 'file' });
  });
});
