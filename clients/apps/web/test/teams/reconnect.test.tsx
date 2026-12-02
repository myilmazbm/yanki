// A member list that failed while the connection was gone reads again by itself when it returns,
// and says so meanwhile (P20 (ha) 5, the group dialog's waiting text); one the server refused keeps
// its "Try again" (the group dialog still retries that too: open for the lead). A list read page by
// page repeats only the page that failed.
import { act, cleanup, renderHook, screen, waitFor } from '@testing-library/react';
import { YankiApiError } from '@yanki/core';
import type { ChatClient, Page, PageQuery, Team, TeamMember } from '@yanki/core';
import { createTranslator } from '@yanki/i18n';
import { afterEach, beforeEach, expect, test } from 'vitest';
import { usePaged } from '../../src/data/paged.ts';
import { teamsMessages } from '../../src/features/teams/messages.ts';
import { validateTeamSearch } from '../../src/features/teams/routes.ts';
import { TeamPage } from '../../src/features/teams/TeamPage.tsx';
import { registerConnectionSource } from '../../src/platform/connection.ts';
import type { ConnectionState } from '../../src/platform/connection.ts';
import { FakeChat, OTHER } from '../nav/fake-chat.ts';
import { renderAt } from './render.tsx';

const t = createTranslator(teamsMessages, 'tr');
const TEAM = '0193a2b4-0000-7000-8000-0000000000f1';
const GENERAL = '0193a2b4-0000-7000-8000-0000000000f2';

const transport = () => new YankiApiError({ reason: 'transport', message: 'no network' });
const refused = () => new YankiApiError({ reason: 'http', message: 'failed', status: 500 });

let state: ConnectionState = 'offline';
const listeners = new Set<() => void>();
let undo = (): void => undefined;

beforeEach(() => {
  window.scrollTo = () => undefined;
  state = 'offline';
  undo = registerConnectionSource({
    getState: () => state,
    subscribe: (listener) => {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
  });
});
afterEach(() => {
  undo();
  listeners.clear();
  cleanup();
});

function goOnline(): void {
  state = 'online';
  act(() => {
    for (const listener of listeners) listener();
  });
}

/** The team page's members tab over a member read that fails once with `failure`. */
function membersTab(failure: () => Error) {
  const chat = new FakeChat();
  const team: Team = { id: TEAM, name: 'Operasyon', role: 'member', generalChannelId: GENERAL };
  chat.publish({ teams: [{ team, channelIds: [GENERAL] }] });
  chat.directory.remember([{ id: OTHER, displayName: 'Ayşe Yılmaz', active: true }]);
  let reads = 0;
  Object.assign(chat.client, {
    refreshTeams: () => Promise.resolve(),
    teamsApi: {
      channels: () => Promise.resolve({ items: [] }),
      members: (): Promise<Page<TeamMember>> => {
        reads += 1;
        return reads === 1
          ? Promise.reject(failure())
          : Promise.resolve({ items: [{ userId: OTHER, role: 'member' }] });
      },
    },
  } as unknown as Partial<ChatClient>);
  renderAt(chat, 'teams/$teamId', `/teams/${TEAM}?tab=members`, TeamPage, validateTeamSearch);
  return { reads: () => reads };
}

test('a members tab that failed offline waits, says so, and reads again when the connection returns', async () => {
  const tab = membersTab(transport);
  expect(await screen.findByText(t('membersLoadOffline'))).toBeTruthy();
  expect(screen.getByRole('button', { name: t('retry') })).toBeTruthy();
  goOnline();
  expect(await screen.findByText('Ayşe Yılmaz')).toBeTruthy();
  expect(tab.reads()).toBe(2);
});

test('a members tab the server refused keeps its "Try again" and is not read again by itself', async () => {
  const tab = membersTab(refused);
  expect(await screen.findByText(t('failed'))).toBeTruthy();
  goOnline();
  // Give a re-read the time it would take; none comes.
  await new Promise((resolve) => setTimeout(resolve, 50));
  expect(tab.reads()).toBe(1);
  expect(screen.getByRole('button', { name: t('retry') })).toBeTruthy();
});

test('a next page that failed offline is the only page read again; the pages shown are not', async () => {
  state = 'online';
  const asked: (string | undefined)[] = [];
  let fail = false;
  const read = (query: PageQuery): Promise<Page<string>> => {
    asked.push(query.cursor);
    if (fail) return Promise.reject(transport());
    const from = query.cursor === undefined ? 0 : Number(query.cursor);
    return Promise.resolve({ items: [`c${String(from)}`], nextCursor: String(from + 1) });
  };
  const { result } = renderHook(() => usePaged('k', read, 1));
  await waitFor(() => {
    expect(result.current.status).toBe('ready');
  });
  act(() => {
    result.current.loadMore();
  });
  await waitFor(() => {
    expect(result.current.items).toEqual(['c0', 'c1']);
  });
  state = 'offline';
  act(() => {
    for (const listener of listeners) listener();
  });
  fail = true;
  act(() => {
    result.current.loadMore();
  });
  await waitFor(() => {
    expect(result.current.status).toBe('failed');
  });
  fail = false;
  asked.length = 0;
  goOnline();
  await waitFor(() => {
    expect(result.current.items).toEqual(['c0', 'c1', 'c2']);
  });
  expect(asked).toEqual(['2']);
});
