// The ways to a meeting (P43, m5-web-meeting-entry): the waiting link's key is one in every copy;
// the other-tab screen says that a link waits; where meetings do not exist the waiting link is
// removed (its secret with it) and the person is told once, and where they exist it is left to the
// calls chunk; nothing is decided while the connection is not open.
import { act, cleanup, render, screen } from '@testing-library/react';
import { ChatClientProvider } from '@yanki/hooks';
import type { ChatClient } from '@yanki/core';
import { setLocalePreference } from '@yanki/i18n/web';
import { afterEach, beforeEach, describe, expect, test } from 'vitest';
import { CALLS_LEVEL } from '../../src/features/calls/loader.tsx';
import { MEETING_LINK_KEY as LINK_CHUNK_KEY } from '../../src/features/calls/meeting/link/link.tsx';
import { LINK_KEY as ROOT_KEY } from '../../src/features/calls/root.tsx';
import {
  callsAnnounced,
  MEETINGS_LEVEL as UNAVAILABLE_LEVEL,
  MEETING_LINK_KEY as UNAVAILABLE_KEY,
  MeetingsUnavailable,
} from '../../src/features/calls/meeting/unavailable/unavailable.tsx';
import { leaveMeetingLink, MEETINGS_LEVEL } from '../../src/features/people/NewChatPage.tsx';
import { MEETING_LINK_KEY } from '../../src/platform/meetingLink.ts';
import { OtherTabScreen } from '../../src/shell/OtherTabScreen.tsx';
import { UiProvider } from '../../src/ui/index.ts';

const CALL = '0193a2b4-0000-7000-8000-0000000000f1';
const SECRET = 'q2V0LXNlY3JldC1vZi1hLXRlc3QtbWVldGluZy1saW5rLTA';
const SENTENCE = 'Meetings are not available on this server.';

type Welcome = NonNullable<ChatClient['ws']['welcome']>;

/** The parts of a chat client the notice reads: the store's level and the connection's Welcome. */
class Connection {
  level = 4;
  private readonly welcomed = new Set<() => void>();
  readonly client = {
    store: { getState: () => ({ featureLevel: this.level }) },
    ws: {
      welcome: null as Welcome | null,
      on: (_event: 'welcome', listener: () => void) => {
        this.welcomed.add(listener);
        return () => {
          this.welcomed.delete(listener);
        };
      },
    },
  };

  /** A `Welcome` arrives: the store has taken its level first, as the core's store does. */
  open(level: number, callsEnabled: boolean): void {
    this.level = level;
    this.client.ws.welcome = { featureLevel: level, limits: { callsEnabled } } as Welcome;
    for (const listener of [...this.welcomed]) listener();
  }

  get chat(): ChatClient {
    return this.client as unknown as ChatClient;
  }
}

function renderNotice(connection: Connection): void {
  render(
    <UiProvider>
      <ChatClientProvider client={connection.chat}>
        <MeetingsUnavailable />
      </ChatClientProvider>
    </UiProvider>,
  );
}

beforeEach(() => {
  setLocalePreference('en');
});

afterEach(() => {
  cleanup();
  window.sessionStorage.clear();
});

test('every copy of the key and of the level is the same', () => {
  expect(LINK_CHUNK_KEY).toBe(MEETING_LINK_KEY);
  expect(UNAVAILABLE_KEY).toBe(MEETING_LINK_KEY);
  expect(ROOT_KEY).toBe(MEETING_LINK_KEY);
  expect(MEETINGS_LEVEL).toBe(CALLS_LEVEL);
  expect(UNAVAILABLE_LEVEL).toBe(CALLS_LEVEL);
  let told = 0;
  const count = (): void => {
    told += 1;
  };
  addEventListener(MEETING_LINK_KEY, count);
  try {
    leaveMeetingLink('/meet');
  } finally {
    removeEventListener(MEETING_LINK_KEY, count);
  }
  expect(window.sessionStorage.getItem(MEETING_LINK_KEY)).toBe('/meet');
  expect(told).toBe(1);
});

test('the other-tab screen says that a link waits, and only then', () => {
  const { unmount } = render(
    <UiProvider>
      <OtherTabScreen onUseHere={() => undefined} />
    </UiProvider>,
  );
  expect(screen.queryByText('A meeting link is waiting to open.')).toBeNull();
  unmount();
  window.sessionStorage.setItem(MEETING_LINK_KEY, `/meet/${CALL}#${SECRET}`);
  render(
    <UiProvider>
      <OtherTabScreen onUseHere={() => undefined} />
    </UiProvider>,
  );
  expect(screen.getByText('A meeting link is waiting to open.')).toBeTruthy();
  // The button stays what it is, and nothing was taken.
  expect(screen.getByRole('button', { name: 'Use here' })).toBeTruthy();
  expect(window.sessionStorage.getItem(MEETING_LINK_KEY)).toBe(`/meet/${CALL}#${SECRET}`);
});

describe('a link where meetings do not exist', () => {
  test('below level 5: removed once the connection opened, and said once', async () => {
    const connection = new Connection();
    window.sessionStorage.setItem(MEETING_LINK_KEY, `/meet/${CALL}#${SECRET}`);
    renderNotice(connection);
    // Not open: nothing is known, nothing is removed.
    expect(window.sessionStorage.getItem(MEETING_LINK_KEY)).not.toBeNull();
    expect(screen.queryByText(SENTENCE)).toBeNull();
    act(() => {
      connection.open(4, false);
    });
    expect(window.sessionStorage.getItem(MEETING_LINK_KEY)).toBeNull();
    expect((await screen.findByText(SENTENCE)).closest('[role="status"]')).not.toBeNull();
    // Another Welcome finds no link: nothing more is said or done.
    act(() => {
      connection.open(4, false);
    });
    expect(screen.getAllByText(SENTENCE)).toHaveLength(1);
  });

  test('level 5 without a media node: a link left later is removed at once', async () => {
    const connection = new Connection();
    connection.open(5, false);
    renderNotice(connection);
    expect(screen.queryByText(SENTENCE)).toBeNull();
    act(() => {
      leaveMeetingLink('/meet');
    });
    expect(window.sessionStorage.getItem(MEETING_LINK_KEY)).toBeNull();
    expect(await screen.findByText(SENTENCE)).toBeTruthy();
  });

  test('where calls are announced the link is left to the calls chunk', () => {
    const connection = new Connection();
    connection.open(5, true);
    expect(callsAnnounced(connection.chat)).toBe(true);
    window.sessionStorage.setItem(MEETING_LINK_KEY, `/meet/${CALL}#${SECRET}`);
    renderNotice(connection);
    act(() => {
      leaveMeetingLink('/meet');
    });
    expect(window.sessionStorage.getItem(MEETING_LINK_KEY)).toBe('/meet');
    expect(screen.queryByText(SENTENCE)).toBeNull();
  });
});
