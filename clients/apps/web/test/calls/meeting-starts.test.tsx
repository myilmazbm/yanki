// A meeting that starts in a conversation rings nobody: its members get one ordinary notification
// by the conversation's level (features/calls/ring/starts, docs/protocol.md "Toplantılar", T11),
// raised through the calls' notification path. Nothing is raised here: `show` is the test's.
import { act, cleanup, render } from '@testing-library/react';
import type { ConversationView } from '@yanki/core';
import type { CallView } from '@yanki/core/calls';
import { createFakeCallsClient } from '@yanki/core/testing/calls';
import type { FakeCallsClient } from '@yanki/core/testing/calls';
import { setLocalePreference } from '@yanki/i18n/web';
import { brand } from '@yanki/tokens';
import { afterEach, beforeAll, beforeEach, describe, expect, test, vi } from 'vitest';
import type { Notice } from '../../src/features/calls/ring/notices.ts';
import type { RingEnvironment } from '../../src/features/calls/ring/RingLayer.tsx';
import { CallsRoot } from '../../src/features/calls/root.tsx';
import { startCalls, stopCalls } from '../../src/features/calls/session.ts';
import { registerCallWindow } from '../../src/features/calls/window.tsx';
import type { AppServices } from '../../src/platform/services.tsx';
import { CONVERSATION, FakeChat, OTHER_CONVERSATION, providers } from '../timeline/chat.tsx';

const STARTER = '0193a2b4-0000-7000-8000-0000000000a1';
const CALL = '0193a2b4-0000-7000-8000-0000000000e1';
const SECOND = '0193a2b4-0000-7000-8000-0000000000e2';
/** When the page's connection opened, by the server's clock. */
const OPENED = Date.UTC(2026, 11, 1, 9, 0, 0);
const at = (minutes: number): string => new Date(OPENED + minutes * 60_000).toISOString();

let calls: FakeCallsClient;
let chat: FakeChat;
let shown: (Notice & { closed: boolean })[];
let seen: boolean;
let content: 'full' | 'sender' | 'hidden';
let navigated: unknown[];
const seenListeners = new Set<() => void>();
const routeListeners = new Set<() => void>();

/** The person opens a conversation inside the page, which keeps the focus. */
function opens(conversationId: string): void {
  window.history.replaceState(null, '', `/chat/${conversationId}`);
  act(() => {
    for (const listener of routeListeners) listener();
  });
}

const environment: RingEnvironment = {
  shell: {
    ring: () => Promise.resolve({ owner: 'page', reason: 'no-shell' }),
    end: () => undefined,
    events: () => () => undefined,
  },
  tone: { start: () => undefined, stop: () => undefined },
  show: (_policy, _userId, notice) => {
    const entry = { ...notice, closed: false };
    shown.push(entry);
    return {
      close: () => {
        entry.closed = true;
      },
    };
  },
  policy: () => Promise.resolve({ allowed: () => true, content: () => content }),
  seen: () => seen,
  onSeenChange: (listener) => {
    seenListeners.add(listener);
    return () => seenListeners.delete(listener);
  },
};

function draw() {
  return render(<CallsRoot environment={environment} />, { wrapper: providers(chat) });
}

/** A meeting `STARTER` starts in the channel, as its hint tells it (no times). */
function starts(call: Partial<CallView> & { id: string } = { id: CALL }): void {
  act(() => {
    calls.live({ kind: 'meeting', conversationId: CONVERSATION, startedBy: STARTER, ...call });
  });
}

/**
 * Everything a start waits for has come: the part's code (the import itself is awaited), then the
 * name and the choice, which are at hand here. A notice that comes, and one that must not, is looked
 * for after the same wait; no length of time is in it.
 */
async function settle(): Promise<void> {
  await act(() => vi.dynamicImportSettled());
  await act(() => new Promise((resolve) => setTimeout(resolve, 0)));
}

// The lazy parts the layer loads: their first transform on a busy machine takes seconds.
beforeAll(async () => {
  await import('../../src/features/calls/ring/starts/MeetingStarts.tsx');
  await import('../../src/features/calls/meeting/link/link.tsx');
}, 30_000);

beforeEach(() => {
  setLocalePreference('en');
  registerCallWindow(() => null);
  window.history.replaceState(null, '', '/chat');
  shown = [];
  seen = false;
  content = 'full';
  navigated = [];
  chat = new FakeChat();
  (chat.client.ws as unknown as { welcome: unknown }).welcome = {
    serverTime: { seconds: BigInt(OPENED / 1000), nanos: 0 },
  };
  chat.directory.remember([{ id: STARTER, displayName: 'Ayşe Yılmaz', active: true }]);
  chat.patch({ type: 'channel', title: 'general' });
  calls = createFakeCallsClient();
  startCalls(
    {
      chat: chat.client,
      services: {} as AppServices,
      router: {
        navigate: (to) => {
          navigated.push(to);
          return Promise.resolve();
        },
        subscribe: (event, listener) => {
          if (event !== 'onResolved') return () => undefined;
          const run = listener as () => void;
          routeListeners.add(run);
          return () => routeListeners.delete(run);
        },
      },
      registerCallSlot: () => () => undefined,
    },
    () => calls,
  );
});

afterEach(async () => {
  cleanup();
  await stopCalls(false, false);
  window.history.replaceState(null, '', '/');
});

describe('a meeting that starts in a channel', () => {
  test('is told once, with a sound; a click opens the conversation; it goes with the meeting', async () => {
    draw();
    starts();
    await settle();
    expect(shown).toHaveLength(1);
    expect(shown[0]).toMatchObject({
      title: 'general',
      body: 'Ayşe Yılmaz started a meeting',
      tag: CALL,
      silent: false,
      ring: false,
      conversationId: CONVERSATION,
    });
    // The same call again: a repeated hint, a read after a reconnect (now with its times).
    starts({ id: CALL, startedAt: at(5) });
    await settle();
    expect(shown).toHaveLength(1);
    shown[0]?.onClick();
    expect(navigated).toEqual([
      { to: '/chat/$conversationId', params: { conversationId: CONVERSATION } },
    ]);
    act(() => {
      calls.close(CALL);
    });
    expect(shown[0]?.closed).toBe(true);
  });

  test('once across a layer drawn again (calls went away and came back)', async () => {
    const { unmount } = draw();
    starts();
    await settle();
    expect(shown).toHaveLength(1);
    unmount();
    draw();
    await settle();
    expect(shown).toHaveLength(1);
  });

  test('one that ran before this page connected is not announced; one that began since is', async () => {
    draw();
    // The list read after the Welcome: a reload, or a tab that took the application over.
    starts({ id: CALL, startedAt: at(-5) });
    // Read after a cut that hid its hint.
    starts({ id: SECOND, conversationId: OTHER_CONVERSATION, startedAt: at(5) });
    act(() => {
      chat.patch({ type: 'channel', title: 'other' }, OTHER_CONVERSATION);
    });
    await settle();
    expect(shown.map((notice) => notice.tag)).toEqual([SECOND]);
  });

  const quiet: [string, Partial<ConversationView>, Partial<CallView>][] = [
    ['muted', { muted: true }, {}],
    ['level mentions', { notifyLevel: 'mentions' }, {}],
    ['level none', { notifyLevel: 'none' }, {}],
    ['started by the person (another device)', {}, { startedByMe: true }],
    ['the person is in it on another device', {}, { me: 'joined', elsewhere: true }],
    ['a call that rings its people', {}, { kind: 'group' }],
  ];
  test.each(quiet)('nothing: %s', async (_what, view, call) => {
    chat.patch(view);
    draw();
    starts({ id: CALL, ...call });
    await settle();
    expect(shown).toEqual([]);
  });

  test('nothing to someone reading that conversation; to someone in another window, yes', async () => {
    window.history.replaceState(null, '', `/chat/${CONVERSATION}`);
    seen = true;
    draw();
    starts();
    await settle();
    // Turning away later does not bring it back.
    seen = false;
    act(() => {
      for (const listener of seenListeners) listener();
    });
    await settle();
    expect(shown).toEqual([]);
    // Open, but behind another window: told; coming back to it puts the notification away.
    starts({ id: SECOND });
    await settle();
    expect(shown.map((notice) => notice.tag)).toEqual([SECOND]);
    seen = true;
    act(() => {
      for (const listener of seenListeners) listener();
    });
    expect(shown[0]?.closed).toBe(true);
  });

  test('it goes when the person opens that conversation in the focused page, not another', async () => {
    draw();
    starts();
    await settle();
    expect(shown).toHaveLength(1);
    // Back at the page, on another conversation: still unread.
    seen = true;
    opens(OTHER_CONVERSATION);
    expect(shown[0]?.closed).toBe(false);
    opens(CONVERSATION);
    expect(shown[0]?.closed).toBe(true);
  });

  test("a conversation just learnt of waits for its row: the level is the person's word", async () => {
    chat.patch({ synced: false });
    draw();
    starts();
    await settle();
    expect(shown).toEqual([]);
    act(() => {
      chat.patch({ synced: true, muted: true });
    });
    await settle();
    expect(shown).toEqual([]);
    starts({ id: SECOND });
    act(() => {
      chat.patch({ muted: false });
    });
    await settle();
    expect(shown.map((notice) => notice.tag)).toEqual([SECOND]);
  });

  test.each([
    ['sender', 'general', 'A meeting started'],
    ['hidden', brand.name, 'A meeting started.'],
  ] as const)('names no more than the choice allows: %s', async (choice, title, body) => {
    content = choice;
    draw();
    starts();
    await settle();
    expect(shown).toHaveLength(1);
    expect(shown[0]).toMatchObject({ title, body });
    expect(JSON.stringify(shown[0])).not.toContain('Ayşe');
  });
});
