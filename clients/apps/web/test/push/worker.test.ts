// The service worker's two events (src/sw/handlers.ts): every push shows exactly one notification,
// never more than the person's choice allows, tagged as the page tags its own; a click brings an
// open tab forward or opens one, and never answers a call.
import { brand } from '@yanki/tokens';
import { expect, test } from 'vitest';
import { handleClick, handlePush, parsePayload } from '../../src/sw/handlers.ts';
import type { WindowClientLike, WorkerDeps } from '../../src/sw/handlers.ts';
import type { WorkerPrefs } from '../../src/sw/prefs.ts';
import { messageOptions, OPEN_MESSAGE } from '../../src/sw/shared.ts';

const CONVERSATION = '0193a6f0-0000-7000-8000-000000000001';
const MESSAGE = '0193a6f0-0000-7000-8000-000000000002';
const CALL = '0193a6f0-0000-7000-8000-000000000003';
const MENTIONED = '0193a6f0-0000-7000-8000-000000000004';

const message = { kind: 'message', conversationId: CONVERSATION, messageId: MESSAGE };
const missed = { kind: 'missed_call', conversationId: CONVERSATION, callId: CALL };
const incoming = { kind: 'incoming_call', conversationId: CONVERSATION, callId: CALL };

interface Shown {
  title: string;
  options: NotificationOptions;
  closed: boolean;
}

/** `answer`: the content request's outcome (`'hang'` never settles, `'reject'` a network error). */
function setUp(
  prefs: WorkerPrefs | null,
  answer: { status: number; body?: unknown } | 'hang' | 'reject',
) {
  const shown: Shown[] = [];
  const posted: { path: string; body: string }[] = [];
  const deps: WorkerDeps = {
    readPrefs: () => Promise.resolve(prefs),
    post: (path, body) => {
      posted.push({ path, body });
      if (answer === 'hang') return new Promise(() => undefined);
      if (answer === 'reject') return Promise.reject(new TypeError('Failed to fetch'));
      return Promise.resolve({ status: answer.status, json: () => Promise.resolve(answer.body) });
    },
    show: (title, options) => {
      shown.push({ title, options, closed: false });
      return Promise.resolve();
    },
    notifications: (tag) =>
      Promise.resolve(
        shown
          .filter((entry) => !entry.closed && (tag === '' || entry.options.tag === tag))
          .map((entry) => ({
            tag: entry.options.tag ?? '',
            data: entry.options.data,
            close: () => {
              entry.closed = true;
            },
          })),
      ),
    windows: () => Promise.resolve([]),
    openWindow: () => Promise.resolve(undefined),
    languages: ['en-US'],
    // The ring passes at once; the content's bound only when the request hangs.
    sleep: (ms) =>
      ms === 4_000 && answer !== 'hang' ? new Promise(() => undefined) : Promise.resolve(),
    contentTimeoutMs: 4_000,
  };
  return { deps, shown, posted };
}

const full: WorkerPrefs = { content: 'full', locale: 'en', ringSeconds: 30 };
const group = {
  conversationType: 'group',
  conversationTitle: 'Design',
  senderName: 'Ayşe',
  text: `**Hi** <@${MENTIONED}>, see <@everyone>`,
};
const UNNAMED = '0193a6f0-0000-7000-8000-000000000005';
const OTHER = '0193a6f0-0000-7000-8000-000000000006';
/**
 * A message whose stored list holds MENTIONED (with a name) and UNNAMED (no directory row), not
 * OTHER, and not everyone (P38 b, P44).
 */
const named = {
  ...group,
  text: `**Hi** <@${MENTIONED}> and <@${UNNAMED}> and <@${OTHER}>, see <@everyone>`,
  mentionNames: [{ id: MENTIONED, displayName: 'Mehmet‮' }, { id: UNNAMED }],
};

test('drawn by K12: only what the answer lists is a mention, every other token is source text', async () => {
  for (const [body, text] of [
    [named, `Ayşe: Hi @Mehmet_ and @User and <@${OTHER}>, see <@everyone>`],
    [
      { ...named, mentionsEveryone: true },
      `Ayşe: Hi @Mehmet_ and @User and <@${OTHER}>, see @channel`,
    ],
  ] as const) {
    const { deps, shown } = setUp(full, { status: 200, body });
    await handlePush(message, deps);
    expect(shown.map((entry) => [entry.title, entry.options.body])).toEqual([['Design', text]]);
  }
});

test('each kind with its content, worded by the choice "full"', async () => {
  const cases = [
    // An answer without the mention fields: no token is a mention.
    [message, group, 'Design', `Ayşe: Hi <@${MENTIONED}>, see <@everyone>`],
    [missed, { conversationType: 'dm', senderName: 'Ayşe' }, 'Ayşe', 'Missed call'],
    [incoming, { conversationType: 'group', senderName: 'Ayşe' }, 'Group', 'Ayşe is calling'],
    [
      message,
      { conversationType: 'channel', senderName: 'Ali', attachmentCount: 2 },
      'General',
      'Ali: 2 files',
    ],
  ] as const;
  for (const [payload, body, title, text] of cases) {
    const { deps, shown, posted } = setUp(full, { status: 200, body });
    await handlePush(payload, deps);
    expect(posted).toEqual([{ path: '/api/v1/push/notification', body: JSON.stringify(payload) }]);
    expect(shown.map((entry) => [entry.title, entry.options.body])).toEqual([[title, text]]);
  }
});

test('the content failing, too slow or not visible: the general sentence, once', async () => {
  for (const answer of [{ status: 401 }, { status: 404 }, 'reject', 'hang'] as const) {
    for (const [payload, text] of [
      [message, 'New message'],
      [missed, 'Missed call'],
      [incoming, 'Incoming call'],
    ] as const) {
      const { deps, shown } = setUp(full, answer);
      await handlePush(payload, deps);
      expect(shown.map((entry) => [entry.title, entry.options.body])).toEqual([[brand.name, text]]);
    }
  }
});

test('never more than the choice allows', async () => {
  // "hidden", or no record at all (signed out): nothing is asked of the server.
  for (const prefs of [{ ...full, content: 'hidden' } as const, null]) {
    const { deps, shown, posted } = setUp(prefs, { status: 200, body: named });
    await handlePush(message, deps);
    expect(posted).toEqual([]);
    expect(shown.map((entry) => [entry.title, entry.options.body])).toEqual([
      [brand.name, 'You have a new message.'],
    ]);
  }
  // "sender": the conversation's name, no text and no sender.
  const { deps, shown } = setUp(
    { ...full, content: 'sender', locale: 'tr' },
    {
      status: 200,
      body: named,
    },
  );
  await handlePush(message, deps);
  expect(shown.map((entry) => [entry.title, entry.options.body])).toEqual([
    ['Design', 'Yeni mesaj'],
  ]);
});

test('a malformed push still shows one notification, untagged', async () => {
  const { deps, shown, posted } = setUp(full, { status: 200, body: group });
  await handlePush({ kind: 'message', conversationId: 'x' }, deps);
  await handlePush(undefined, deps);
  expect(posted).toEqual([]);
  expect(shown).toHaveLength(2);
  expect(shown.every((entry) => entry.options.tag === undefined)).toBe(true);
  expect(parsePayload({ kind: 'missed_call', conversationId: CONVERSATION })).toBeNull();
});

test("a conversation's later message replaces the earlier notification aloud", async () => {
  const { deps, shown } = setUp(full, { status: 401 });
  await handlePush(message, deps);
  await handlePush({ ...message, messageId: CALL }, deps);
  const announced = { tag: CONVERSATION, renotify: true };
  expect(shown).toMatchObject([{ options: announced }, { options: announced }]);
});

test('the same message a second time replaces its notification in silence', async () => {
  const { deps, shown } = setUp(full, { status: 401 });
  // The page's, through the registration; then the push of the same message; then a new one.
  await deps.show('page', messageOptions(CONVERSATION, message.messageId, 'text'));
  await handlePush(message, deps);
  await handlePush({ ...message, messageId: CALL }, deps);
  expect(shown.map((entry) => 'renotify' in entry.options)).toEqual([true, false, true]);
  expect(shown.map((entry) => entry.options.tag)).toEqual(Array(3).fill(CONVERSATION));
});

test("tags: the conversation's id for a message, the call's for a call; a ring closes", async () => {
  const { deps, shown } = setUp(full, { status: 401 });
  await handlePush(message, deps);
  expect(shown[0]?.options.tag).toBe(CONVERSATION);
  await handlePush(incoming, deps);
  // The ring is over (the test's sleep passes at once): its notification is closed.
  expect(shown[1]?.options.tag).toBe(CALL);
  expect(shown[1]?.closed).toBe(true);
  await handlePush(missed, deps);
  expect(shown[2]?.options).toMatchObject({ tag: CALL, data: { kind: 'missed_call' } });
  expect(shown[2]?.closed).toBe(false);
});

test('a push closes the rings pages showed that are over; the live one and the rest stay', async () => {
  const { deps, shown } = setUp(full, { status: 401 });
  const page = (tag: string, ringEndsAt: number) =>
    deps.show('ring', {
      tag,
      data: { kind: 'incoming_call', callId: tag, ringEndsAt, shownAt: 0 },
    });
  // A tab showed two rings and went away; one of them could still ring.
  await page('ended', 1_000);
  await page('live', 3_000);
  const later = { ...deps, now: () => 2_000 };
  await handlePush(missed, later);
  expect(shown.map((entry) => [entry.options.tag, entry.closed])).toEqual([
    ['ended', true],
    ['live', false],
    [CALL, false],
  ]);
});

function windowClient(focused: boolean, visible: boolean) {
  const calls: unknown[] = [];
  const client: WindowClientLike = {
    focused,
    visibilityState: visible ? 'visible' : 'hidden',
    focus: () => {
      calls.push('focus');
      return Promise.resolve(client);
    },
    postMessage: (data) => {
      calls.push(data);
    },
  };
  return { client, calls };
}

test('a click focuses an open tab and opens the conversation there; with none, opens one', async () => {
  const hidden = windowClient(false, false);
  const visible = windowClient(false, true);
  const opened: string[] = [];
  let closed = 0;
  const notification = {
    data: { kind: 'incoming_call', conversationId: CONVERSATION, callId: CALL },
    close: () => {
      closed += 1;
    },
  };
  await handleClick(notification, {
    windows: () => Promise.resolve([hidden.client, visible.client]),
    openWindow: (url) => {
      opened.push(url);
      return Promise.resolve(undefined);
    },
  });
  expect(visible.calls).toEqual(['focus', { type: OPEN_MESSAGE, conversationId: CONVERSATION }]);
  expect(hidden.calls).toEqual([]);
  expect(opened).toEqual([]);
  await handleClick(notification, {
    windows: () => Promise.resolve([]),
    openWindow: (url) => {
      opened.push(url);
      return Promise.resolve(undefined);
    },
  });
  // Opens the conversation; nothing answers the call.
  expect(opened).toEqual([`/chat/${CONVERSATION}`]);
  expect(closed).toBe(2);
});
