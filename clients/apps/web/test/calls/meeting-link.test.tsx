// A meeting's link (features/calls/meeting/route.ts, link/link.tsx): the route keeps the secret out
// of every request (it leaves the link in the tab and goes on before the sign-in guard); a link
// that cannot be joined is said in a sentence (a wrong secret and no meeting read the same); a
// link joined opens the call window; a person in another call is asked first; /meet creates; a
// link left later (a message's link, the new-chat page) is opened at once.
import { act, cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { createFakeCallsClient } from '@yanki/core/testing/calls';
import type { FakeCallsClient } from '@yanki/core/testing/calls';
import type { CallProblem } from '@yanki/core/calls';
import { setLocalePreference } from '@yanki/i18n/web';
import { afterEach, beforeEach, describe, expect, test } from 'vitest';
import {
  createProblem,
  linkProblem,
  MeetingLinks,
  parseMeetingLink,
} from '../../src/features/calls/meeting/link/link.tsx';
import type { MeetingTranslate } from '../../src/features/calls/meeting/link/link.tsx';
import type en from '../../src/features/calls/meeting/link/i18n.en.ts';
import { MEETING_LINK_KEY, meetingLinkRoute } from '../../src/features/calls/meeting/route.ts';
import { leaveMeetingLink } from '../../src/platform/meetingLink.ts';
import { registerCallWindow } from '../../src/features/calls/window.tsx';
import { FakeChat, providers } from '../timeline/chat.tsx';

const CALL = '0193a2b4-0000-7000-8000-0000000000f1';
const SECRET = 'q2V0LXNlY3JldC1vZi1hLXRlc3QtbWVldGluZy1saW5rLTA';

let calls: FakeCallsClient;
let chat: FakeChat;

function open(href: string): void {
  window.sessionStorage.setItem(MEETING_LINK_KEY, href);
  const Providers = providers(chat);
  render(
    <Providers>
      <MeetingLinks calls={calls} />
    </Providers>,
  );
}

beforeEach(() => {
  setLocalePreference('en');
  chat = new FakeChat();
  calls = createFakeCallsClient();
  registerCallWindow(() => null);
});

afterEach(() => {
  cleanup();
  window.sessionStorage.clear();
});

test('the route leaves the link (secret included) in the tab and goes on to /chat', () => {
  const beforeLoad = meetingLinkRoute.options.beforeLoad as unknown as (match: {
    location: { href: string };
  }) => void;
  let thrown: unknown;
  try {
    beforeLoad({ location: { href: `/meet/${CALL}#${SECRET}` } });
  } catch (error) {
    thrown = error;
  }
  expect(window.sessionStorage.getItem(MEETING_LINK_KEY)).toBe(`/meet/${CALL}#${SECRET}`);
  // The router's redirect: to the app, with no trace of the link in the address it goes to.
  expect((thrown as { options?: unknown }).options).toMatchObject({ to: '/chat', replace: true });
});

describe('reading a link', () => {
  test.each([
    [`/meet/${CALL}#${SECRET}`, { kind: 'join', callId: CALL, secret: SECRET }],
    [`/meet/${CALL}`, { kind: 'join', callId: CALL, secret: undefined }],
    ['/meet', { kind: 'create' }],
    ['/meet/', { kind: 'create' }],
    ['/meet/not-a-meeting#x', { kind: 'invalid' }],
  ])('%s', (href, request) => {
    expect(parseMeetingLink(href)).toEqual(request);
  });
});

describe('each refusal in a sentence', () => {
  // Every problem the core can give (a new one fails the `Record`'s type), with its key.
  const join: Record<CallProblem, keyof typeof en> = {
    'not-found': 'linkNotFound',
    forbidden: 'linkNotFound',
    ended: 'linkEnded',
    removed: 'linkRemoved',
    full: 'linkFull',
    'media-unavailable': 'linkMedia',
    unavailable: 'linkUnavailable',
    'rate-limited': 'linkBusy',
    network: 'linkNetwork',
    'answered-elsewhere': 'linkFailed',
    'ring-not-allowed': 'linkFailed',
    failed: 'linkFailed',
  };
  const t = ((key: keyof typeof en) => key) as unknown as MeetingTranslate;
  test.each(Object.entries(join))('joining, %s', (problem, key) => {
    expect(linkProblem(t, problem as CallProblem)).toBe(key);
  });
  test('creating: a refused title is said as such, never as "could not be joined"', () => {
    expect(createProblem(t, 'failed', true)).toBe('createTitleRefused');
    expect(createProblem(t, 'failed', false)).toBe('createFailed');
    expect(createProblem(t, 'not-found', true)).toBe('createFailed');
    expect(createProblem(t, 'media-unavailable', false)).toBe('linkMedia');
  });
});

describe('opening a link', () => {
  test('joined with its secret: the window takes the call; the link is taken once', async () => {
    open(`/meet/${CALL}#${SECRET}`);
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).toBeNull();
    });
    expect(calls.requests.filter((r) => r.method === 'join').map((r) => r.args)).toEqual([
      [CALL, { secret: SECRET }],
    ]);
    expect(window.sessionStorage.getItem(MEETING_LINK_KEY)).toBeNull();
  });

  test.each<[CallProblem, string]>([
    ['not-found', 'This meeting link is not valid, or the meeting no longer exists.'],
    ['ended', 'This meeting has ended.'],
    ['removed', 'The host removed you from this meeting; you cannot join it again.'],
    ['full', 'The meeting is full. You can try again a little later.'],
    ['media-unavailable', 'Meetings are not available right now. Messaging keeps working.'],
    ['rate-limited', 'Too many attempts. Wait a moment and try again.'],
  ])('refused (%s): said in a sentence', async (problem, sentence) => {
    calls.refuseNext('join', problem);
    open(`/meet/${CALL}#wrong`);
    expect((await screen.findByRole('alert')).textContent).toBe(sentence);
    expect(screen.queryByRole('dialog')).not.toBeNull();
  });

  test('a link that is not a meeting reads as a wrong one, and nothing is asked', async () => {
    open('/meet/whatever');
    expect((await screen.findByRole('alert')).textContent).toBe(
      'This meeting link is not valid, or the meeting no longer exists.',
    );
    expect(calls.requests).toEqual([]);
  });

  test('in another call: asked first, then joined', async () => {
    calls.enter('0193a2b4-0000-7000-8000-0000000000e1');
    open(`/meet/${CALL}#${SECRET}`);
    expect(
      await screen.findByText('You are in a call. Leave it and join this meeting?'),
    ).toBeTruthy();
    expect(calls.requests.some((r) => r.method === 'join')).toBe(false);
    await userEvent.click(screen.getByRole('button', { name: 'Leave and join' }));
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).toBeNull();
    });
  });

  test('/meet creates a meeting with a title, as a webinar', async () => {
    open('/meet');
    await userEvent.type(await screen.findByLabelText('Title (optional)'), 'All hands');
    await userEvent.click(screen.getByRole('switch'));
    await act(async () => {
      await userEvent.click(screen.getByRole('button', { name: 'Start the meeting' }));
    });
    expect(calls.requests.filter((r) => r.method === 'createMeeting').map((r) => r.args)).toEqual([
      [{ title: 'All hands', webinar: true }],
    ]);
    expect(screen.queryByRole('dialog')).toBeNull();
  });

  test('/meet in another call: asked before the meeting is started', async () => {
    calls.enter('0193a2b4-0000-7000-8000-0000000000e1');
    open('/meet');
    await userEvent.click(await screen.findByRole('button', { name: 'Start the meeting' }));
    expect(
      await screen.findByText('You are in a call. Leave it and start this meeting?'),
    ).toBeTruthy();
    expect(calls.requests.some((r) => r.method === 'createMeeting')).toBe(false);
    await act(async () => {
      await userEvent.click(screen.getByRole('button', { name: 'Leave and start' }));
    });
    expect(calls.requests.filter((r) => r.method === 'createMeeting')).toHaveLength(1);
    expect(screen.queryByRole('dialog')).toBeNull();
  });

  test('a link left later (a message, the new-chat page) is opened at once, each once', async () => {
    const Providers = providers(chat);
    render(
      <Providers>
        <MeetingLinks calls={calls} />
      </Providers>,
    );
    expect(screen.queryByRole('dialog')).toBeNull();
    act(() => {
      leaveMeetingLink(`/meet/${CALL}#${SECRET}`);
    });
    await waitFor(() => {
      expect(calls.requests.filter((r) => r.method === 'join').map((r) => r.args)).toEqual([
        [CALL, { secret: SECRET }],
      ]);
    });
    expect(window.sessionStorage.getItem(MEETING_LINK_KEY)).toBeNull();
    act(() => {
      leaveMeetingLink('/meet');
    });
    expect(await screen.findByRole('dialog', { name: 'New meeting' })).toBeTruthy();
    expect(calls.requests.filter((r) => r.method === 'join')).toHaveLength(1);
  });
});
