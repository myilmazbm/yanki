// The empty team tree tells the truth (P20 ct): the teams are not held on the device, so after a
// reload at a remembered level "not in a team" waits for a read of this session; offline the
// section says the teams come with the connection.
import { act, cleanup, screen } from '@testing-library/react';
import type { ChatClient } from '@yanki/core';
import { createTranslator } from '@yanki/i18n';
import { afterEach, beforeEach, expect, test } from 'vitest';
import { teamsMessages } from '../../src/features/teams/messages.ts';
import { TeamsSection } from '../../src/features/teams/TeamsSection.tsx';
import { registerConnectionSource } from '../../src/platform/connection.ts';
import type { ConnectionState } from '../../src/platform/connection.ts';
import { FakeChat } from '../nav/fake-chat.ts';
import { renderAt } from './render.tsx';

const t = createTranslator(teamsMessages, 'tr');
const cleanups: (() => void)[] = [];

beforeEach(() => {
  window.scrollTo = () => undefined;
});
afterEach(() => {
  cleanup();
  for (const run of cleanups.splice(0)) run();
});

test('an empty tree says "not in a team" only after a read of this session answered', async () => {
  let state: ConnectionState = 'offline';
  const listeners = new Set<() => void>();
  cleanups.push(
    registerConnectionSource({
      getState: () => state,
      subscribe: (listener) => {
        listeners.add(listener);
        return () => listeners.delete(listener);
      },
    }),
  );
  const chat = new FakeChat();
  let reads = 0;
  let answer: () => void = () => undefined;
  Object.assign(chat.client, {
    refreshTeams: () => {
      reads += 1;
      return new Promise<void>((resolve) => {
        answer = resolve;
      });
    },
  } as Partial<ChatClient>);
  renderAt(chat, 'teams', '/teams', TeamsSection);

  // Offline at a remembered level: no read, and no claim about the user's teams.
  expect(await screen.findByText(t('teamsOffline'))).toBeTruthy();
  expect(screen.queryByText(t('noTeams'))).toBeNull();
  expect(reads).toBe(0);

  // The connection comes up: the teams are read before anything is said about them.
  act(() => {
    state = 'online';
    for (const listener of listeners) listener();
  });
  expect(reads).toBe(1);
  expect(screen.queryByText(t('noTeams'))).toBeNull();
  await act(async () => {
    answer();
    await Promise.resolve();
  });
  expect(screen.getByText(t('noTeams'))).toBeTruthy();
});
