// The calls in a conversation's screens (features/calls/surfaces, m5-web-surfaces), against the
// calls entry's fake: the header's buttons by the kind of conversation and the announced ring
// limit, "ring not allowed" turning into the offer of a meeting, one request at a time, a sentence
// for each refusal, "join" / "move here" / "return to call" for a live call, the band above the
// timeline (and the timeline kept still when it comes and goes), "call back" on a call card, the
// question before a press takes the person out of the call they are in, and
// nothing at all while calls are not available or the chunk has not drawn its slots.
import { act, cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import type { ConversationMember, ConversationView, StoredMessage } from '@yanki/core';
import type { CallProblem, CallResult, CallView } from '@yanki/core/calls';
import { createFakeCallsClient } from '@yanki/core/testing/calls';
import type { FakeCallsClient } from '@yanki/core/testing/calls';
import { setLocalePreference } from '@yanki/i18n/web';
import { useState } from 'react';
import { afterEach, beforeAll, beforeEach, describe, expect, test, vi } from 'vitest';
import linkEn from '../../src/features/calls/meeting/link/i18n.en.ts';
import linkTr from '../../src/features/calls/meeting/link/i18n.tr.ts';
import { CallsRoot } from '../../src/features/calls/root.tsx';
import type { RingEnvironment } from '../../src/features/calls/ring/RingLayer.tsx';
import { startCalls, stopCalls } from '../../src/features/calls/session.ts';
import { registerCallWindow } from '../../src/features/calls/window.tsx';
import { TestCallWindow } from './testWindow.tsx';
import { CallSlot, registerCallSlot } from '../../src/features/calls/slots.tsx';
import {
  MEMBERS_RETRY_MS,
  readMembers,
  ringVerdict,
} from '../../src/features/calls/surfaces/actions.ts';
import questionEn from '../../src/features/calls/surfaces/question/i18n.en.ts';
import questionTr from '../../src/features/calls/surfaces/question/i18n.tr.ts';
import { ConversationTimeline, MessageSlotsContext } from '../../src/features/timeline/index.ts';
import type { CallBackProps, MessageSlots } from '../../src/features/timeline/index.ts';
import type { AppServices } from '../../src/platform/services.tsx';
import * as timeline from '../timeline/chat.tsx';
import { CONVERSATION, FakeChat, providers } from '../timeline/chat.tsx';

const CALL = '0193a2b4-0000-7000-8000-0000000000e1';

const environment: RingEnvironment = {
  shell: {
    ring: () => Promise.resolve({ owner: 'page', reason: 'no-shell' }),
    end: () => undefined,
    events: () => () => undefined,
  },
  tone: { start: () => undefined, stop: () => undefined },
  show: () => null,
  policy: () => new Promise(() => undefined),
  seen: () => true,
  onSeenChange: () => () => undefined,
};

let calls: FakeCallsClient;
let chat: FakeChat;

/** The element at `index` of a found list (`-1`: the last). */
function nth(list: readonly HTMLElement[], index: number): HTMLElement {
  const found = list.at(index);
  if (found === undefined) throw new Error(`no element at ${String(index)}`);
  return found;
}

function members(count: number): ConversationMember[] {
  return Array.from({ length: count }, (_, index) => ({
    userId: `0193a2b4-0000-7000-8000-${index.toString().padStart(12, '0')}`,
    role: 'member',
  }));
}

/** The calls chunk has loaded: the entry is created and the surfaces are registered. */
function loadChunk(): void {
  calls = createFakeCallsClient();
  startCalls(
    {
      chat: chat.client,
      services: {} as AppServices,
      router: { navigate: () => Promise.resolve(), subscribe: () => () => undefined },
      registerCallSlot,
    },
    () => calls,
  );
}

/** The conversation's column as the shell lays it out: header slot, band slot, the timeline. */
function Column({ scroller }: { readonly scroller?: (element: HTMLElement | null) => void }) {
  return (
    <>
      <header>
        <CallSlot name="conversation-header" conversationId={CONVERSATION} />
      </header>
      <CallSlot name="conversation-banner" conversationId={CONVERSATION} />
      <div>
        <div data-virtuoso-scroller="" ref={scroller} />
      </div>
      <CallsRoot environment={environment} />
    </>
  );
}

function renderColumn(
  view: Partial<ConversationView> = {},
  scroller?: (e: HTMLElement | null) => void,
) {
  chat.patch(view);
  render(<Column {...(scroller === undefined ? {} : { scroller })} />, {
    wrapper: providers(chat),
  });
}

beforeEach(() => {
  setLocalePreference('en');
  registerCallWindow(TestCallWindow);
  chat = new FakeChat();
});

afterEach(async () => {
  cleanup();
  await stopCalls(false, false);
});

test('nothing is drawn before the calls chunk has registered its surfaces', () => {
  renderColumn();
  expect(screen.queryByRole('button')).toBeNull();
  expect(document.querySelector('[data-call-band]')).toBeNull();
});

describe('the header offers what the server accepts', () => {
  test('a direct conversation: call, no meeting', async () => {
    loadChunk();
    renderColumn({ type: 'dm' });
    expect(await screen.findByRole('button', { name: 'Call' })).toBeDefined();
    expect(screen.queryByRole('button', { name: 'Start a meeting' })).toBeNull();
  });

  test('a group within the ring limit: call and meeting (its members read once)', async () => {
    loadChunk();
    chat.members = members(8);
    const read = vi.spyOn(chat.client, 'members');
    renderColumn({ type: 'group', title: 'Team' });
    expect(await screen.findByRole('button', { name: 'Call' })).toBeDefined();
    expect(screen.getByRole('button', { name: 'Start a meeting' })).toBeDefined();
    expect(read).toHaveBeenCalledTimes(1);
  });

  test('a group above the ring limit: a meeting only', async () => {
    loadChunk();
    chat.members = members(9);
    renderColumn({ type: 'group', title: 'Team' });
    expect(await screen.findByRole('button', { name: 'Start a meeting' })).toBeDefined();
    await act(() => Promise.resolve());
    expect(screen.queryByRole('button', { name: 'Call' })).toBeNull();
  });

  test('a channel: a meeting only; an archived conversation: nothing', async () => {
    loadChunk();
    renderColumn({ type: 'channel', title: 'general' });
    expect(await screen.findByRole('button', { name: 'Start a meeting' })).toBeDefined();
    expect(screen.queryByRole('button', { name: 'Call' })).toBeNull();
    act(() => {
      chat.patch({ archived: true });
    });
    expect(screen.queryByRole('button', { name: 'Start a meeting' })).toBeNull();
  });

  test('calls not announced by the node (or below level 5): no button, no band', async () => {
    loadChunk();
    calls.setAvailable(false);
    calls.live({ id: CALL, conversationId: CONVERSATION });
    renderColumn({ type: 'dm' });
    await act(() => Promise.resolve());
    expect(screen.queryByRole('button')).toBeNull();
    expect(document.querySelector('[data-call-band]')?.childElementCount).toBe(0);
  });
});

describe('starting', () => {
  test('a press starts the call once, however often it is pressed; the call window takes it', async () => {
    loadChunk();
    let release = (): void => undefined;
    const held = new Promise<void>((resolve) => {
      release = resolve;
    });
    const start = calls.start.bind(calls);
    const starts = vi.fn((...args: Parameters<typeof calls.start>): Promise<CallResult> =>
      held.then(() => start(...args)),
    );
    calls.start = starts;
    renderColumn({ type: 'dm' });
    const button = await screen.findByRole('button', { name: 'Call' });
    await userEvent.click(button);
    await userEvent.click(button);
    expect(starts).toHaveBeenCalledTimes(1);
    expect(starts).toHaveBeenCalledWith(CONVERSATION, 'ring');
    expect(button.getAttribute('aria-disabled')).toBe('true');
    release();
    // The call window is opened: its control takes the focus.
    const leave = await screen.findByRole('button', { name: 'Leave' });
    await waitFor(() => {
      expect(document.activeElement).toBe(leave);
    });
  });

  test('"ring not allowed" offers a meeting instead: no error, and no call button any more', async () => {
    loadChunk();
    chat.members = members(3);
    renderColumn({ type: 'group', title: 'Team' });
    calls.refuseNext('start', 'ring-not-allowed');
    await userEvent.click(await screen.findByRole('button', { name: 'Call' }));
    expect(
      await screen.findByText(
        'Nobody can be rung in this conversation. You can start a meeting: the members see it above the conversation and join.',
      ),
    ).toBeDefined();
    expect(screen.queryByRole('alert')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Call' })).toBeNull();
    const offers = screen.getAllByRole('button', { name: 'Start a meeting' });
    // The note's own offer starts the meeting.
    await userEvent.click(nth(offers, -1));
    expect(calls.requests.map((r) => [r.method, r.args[1]])).toEqual([
      ['start', 'ring'],
      ['start', 'meeting'],
    ]);
  });

  const sentences: [CallProblem, string][] = [
    ['media-unavailable', 'Calls are not available right now. Messaging keeps working.'],
    ['rate-limited', 'Too many attempts. Wait a moment and try again.'],
    ['network', 'The server could not be reached. Check your connection and try again.'],
    ['forbidden', 'A call cannot be started in this conversation.'],
    ['not-found', 'This conversation was not found, or you are no longer a member.'],
    ['removed', 'You were removed from this call.'],
    ['full', 'The call is full; you cannot join right now. You can try again a little later.'],
    ['unavailable', 'Calls are not available on this server.'],
    ['failed', 'The call could not be started. Try again.'],
  ];
  test.each(sentences)('a refused start (%s) is said in a sentence', async (problem, sentence) => {
    loadChunk();
    renderColumn({ type: 'dm' });
    calls.refuseNext('start', problem);
    await userEvent.click(await screen.findByRole('button', { name: 'Call' }));
    expect(await screen.findByText(sentence)).toBeDefined();
    await userEvent.click(screen.getByRole('button', { name: 'Dismiss notification' }));
    expect(screen.queryByText(sentence)).toBeNull();
  });

  // The refusals whose sentence for a join differs from the start's (the rest are shared).
  const joinSentences: [CallProblem, string][] = [
    ['ended', 'The call has ended.'],
    ['not-found', 'The call has ended.'],
    ['forbidden', 'You cannot join this call.'],
    ['answered-elsewhere', 'The call continues on another of your devices.'],
    ['failed', 'The call could not be joined. Try again.'],
  ];
  test.each(joinSentences)(
    'a refused join (%s) is said in a sentence',
    async (problem, sentence) => {
      loadChunk();
      calls.live({ id: CALL, conversationId: CONVERSATION });
      renderColumn({ type: 'group', title: 'Team' });
      calls.refuseNext('join', problem);
      await userEvent.click(nth(await screen.findAllByRole('button', { name: 'Join' }), 0));
      expect(await screen.findByText(sentence)).toBeDefined();
    },
  );
});

describe('a live call in the conversation', () => {
  test('not in it: the band says what runs and since when; join from the band or the header', async () => {
    loadChunk();
    const started = new Date(timeline.T0);
    calls.live({
      id: CALL,
      conversationId: CONVERSATION,
      kind: 'meeting',
      startedAt: started.toISOString(),
    });
    renderColumn({ type: 'channel', title: 'general' });
    expect(await screen.findByText('A meeting is running in this conversation.')).toBeDefined();
    expect(screen.getByText(/^Started /)).toBeDefined();
    // No start is offered while one runs.
    expect(screen.queryByRole('button', { name: 'Start a meeting' })).toBeNull();
    const joins = screen.getAllByRole('button', { name: 'Join' });
    expect(joins).toHaveLength(2);
    await userEvent.click(nth(joins, 1));
    expect(calls.requests.map((r) => r.method)).toEqual(['join']);
    // In it now, on this device.
    expect(await screen.findByText('You are in this call (on this device).')).toBeDefined();
  });

  test('in it on another device: "move here" is said before it is pressed', async () => {
    loadChunk();
    calls.live({
      id: CALL,
      conversationId: CONVERSATION,
      kind: 'direct',
      me: 'joined',
      elsewhere: true,
    });
    renderColumn({ type: 'dm' });
    expect(
      await screen.findByText(
        'You are in this call on another of your devices. Joining here moves the call to this device.',
      ),
    ).toBeDefined();
    expect(screen.getAllByRole('button', { name: 'Move here' })).toHaveLength(2);
    expect(screen.queryByRole('button', { name: 'Call' })).toBeNull();
  });

  test('in it here: "return to call" opens the call window, no request; it goes when the call ends', async () => {
    loadChunk();
    renderColumn({ type: 'dm' });
    act(() => {
      calls.enter(CALL, { conversationId: CONVERSATION });
    });
    expect(await screen.findByText('You are in this call (on this device).')).toBeDefined();
    const back = screen.getAllByRole('button', { name: 'Return to call' });
    await userEvent.click(nth(back, 0));
    expect(calls.requests).toEqual([]);
    act(() => {
      calls.close(CALL);
    });
    expect(screen.queryByText('You are in this call (on this device).')).toBeNull();
    expect(screen.getByRole('button', { name: 'Call' })).toBeDefined();
  });

  // jsdom has no layout. The model: the band's box is 56 px tall while it holds something; the
  // column leaves the list 600 px less the band, the list's content is 1000 px tall, and the
  // browser keeps scrollTop within [0, scrollHeight - clientHeight] (it clamps during layout,
  // before the band's layout effect reads anything).
  test.each([
    ['in the middle of the list', 300, 356, 300],
    ['at the end of the list', 400, 456, 400],
  ])(
    'the band comes and goes without moving the timeline (%s)',
    async (_where, initial, withBand, after) => {
      loadChunk();
      const band = (): number => {
        const element = document.querySelector('[data-call-band]');
        return element !== null && element.childElementCount > 0 ? 56 : 0;
      };
      vi.spyOn(HTMLElement.prototype, 'offsetHeight', 'get').mockImplementation(function (
        this: HTMLElement,
      ) {
        return this.hasAttribute('data-call-band') ? band() : 0;
      });
      let top = initial;
      const clamp = (value: number): number => Math.max(0, Math.min(value, 1000 - (600 - band())));
      const scroller = (element: HTMLElement | null): void => {
        if (element === null) return;
        Object.defineProperties(element, {
          scrollHeight: { configurable: true, get: () => 1000 },
          clientHeight: { configurable: true, get: () => 600 - band() },
          scrollTop: {
            configurable: true,
            get: () => (top = clamp(top)),
            set: (value: number) => {
              top = clamp(value);
            },
          },
        });
      };
      renderColumn({ type: 'dm' }, scroller);
      await screen.findByRole('button', { name: 'Call' });
      expect(top).toBe(initial);
      act(() => {
        calls.live({ id: CALL, conversationId: CONVERSATION, kind: 'direct' });
      });
      await screen.findByText('A call is running in this conversation.');
      expect(top).toBe(withBand);
      act(() => {
        calls.close(CALL);
      });
      expect(screen.queryByText('A call is running in this conversation.')).toBeNull();
      // At the end the list stays at its end: the newest rows remain on the screen.
      expect(top).toBe(after);
    },
  );
});

describe('"call back" on a call card', () => {
  const card = (kind: number): Partial<StoredMessage> => ({
    kind: 3,
    body: '',
    call: { callId: CALL, kind, outcome: 2, startedAt: timeline.T0 },
  });

  beforeAll(timeline.loadParts);

  function Screen() {
    const [slots] = useState<MessageSlots>(() => ({
      CallBack: (props: CallBackProps) => <CallSlot name="call-back" {...props} />,
    }));
    return (
      <MessageSlotsContext value={slots}>
        <ConversationTimeline conversationId={CONVERSATION} />
        <CallsRoot environment={environment} />
      </MessageSlotsContext>
    );
  }

  beforeEach(() => {
    window.scrollTo = () => undefined;
    HTMLElement.prototype.scrollBy = () => undefined;
    HTMLElement.prototype.scrollTo = () => undefined;
    HTMLElement.prototype.scrollIntoView = () => undefined;
  });

  test('on a call of a direct conversation; not on a meeting, an unreadable card or while a call is live', async () => {
    loadChunk();
    chat.add(
      timeline.message(1, card(1)),
      timeline.message(2, card(3)),
      timeline.message(3, { kind: 3, body: '' }),
      timeline.message(4, {
        ...card(1),
        call: { callId: CALL, kind: 1, outcome: 9, startedAt: 0 },
      }),
    );
    render(<Screen />, { wrapper: providers(chat) });
    const back = await screen.findAllByRole('button', { name: 'Call back' });
    expect(back).toHaveLength(1);
    expect(back[0]?.closest('[data-call-card]')).not.toBeNull();
    await userEvent.click(nth(back, 0));
    expect(calls.requests.map((r) => [r.method, r.args[0], r.args[1]])).toEqual([
      ['start', CONVERSATION, 'ring'],
    ]);
    // A call is live in the conversation now: no "call back", but its place is kept (the card's row
    // keeps its height).
    await waitFor(() => {
      expect(screen.queryByRole('button', { name: 'Call back' })).toBeNull();
    });
    const kept = document.querySelector('[data-call-card] button');
    expect(kept?.className).toContain('invisible');
    expect(kept?.getAttribute('tabindex')).toBe('-1');
  });

  test('not in a channel, nor in a group above the ring limit', async () => {
    loadChunk();
    chat.patch({ type: 'channel', title: 'general' });
    chat.add(timeline.message(1, card(2)), timeline.message(2));
    render(<Screen />, { wrapper: providers(chat) });
    await screen.findByText('message 2');
    expect(screen.queryByRole('button', { name: 'Call back' })).toBeNull();
  });
});

describe('in another call: leaving it is asked first', () => {
  const OTHER_CALL = '0193a2b4-0000-7000-8000-0000000000e9';

  beforeAll(timeline.loadParts);

  beforeEach(() => {
    HTMLElement.prototype.scrollBy = () => undefined;
    HTMLElement.prototype.scrollTo = () => undefined;
    HTMLElement.prototype.scrollIntoView = () => undefined;
  });

  function renderAll() {
    const slots: MessageSlots = {
      CallBack: (props: CallBackProps) => <CallSlot name="call-back" {...props} />,
    };
    render(
      <MessageSlotsContext value={slots}>
        <Column />
        <ConversationTimeline conversationId={CONVERSATION} />
      </MessageSlotsContext>,
      { wrapper: providers(chat) },
    );
  }

  const live = (patch: Partial<CallView>) => () => {
    calls.live({ id: CALL, conversationId: CONVERSATION, ...patch });
  };
  const cases: {
    what: string;
    type: 'dm' | 'channel';
    stage?: () => void;
    button: string;
    index: number;
    question: string;
    leave: string;
    request: unknown[];
  }[] = [
    {
      what: "the header's call",
      type: 'dm',
      button: 'Call',
      index: 0,
      question: 'You are in a call. Leave it and start this call?',
      leave: 'Leave and start',
      request: ['start', CONVERSATION, 'ring', undefined],
    },
    {
      what: "a call card's call back",
      type: 'dm',
      stage: () => {
        chat.add(
          timeline.message(1, {
            kind: 3,
            body: '',
            call: { callId: CALL, kind: 1, outcome: 2, startedAt: timeline.T0 },
          }),
        );
      },
      button: 'Call back',
      index: 0,
      question: 'You are in a call. Leave it and start this call?',
      leave: 'Leave and start',
      request: ['start', CONVERSATION, 'ring', undefined],
    },
    {
      what: "the header's meeting",
      type: 'channel',
      button: 'Start a meeting',
      index: 0,
      question: 'You are in a call. Leave it and start this meeting?',
      leave: 'Leave and start',
      request: ['start', CONVERSATION, 'meeting', undefined],
    },
    {
      what: "the header's join",
      type: 'channel',
      stage: live({ kind: 'meeting' }),
      button: 'Join',
      index: 0,
      question: 'You are in a call. Leave it and join this meeting?',
      leave: 'Leave and join',
      request: ['join', CALL, undefined],
    },
    {
      what: "the band's join",
      type: 'dm',
      stage: live({ kind: 'direct' }),
      button: 'Join',
      index: 1,
      question: 'You are in a call. Leave it and join this call?',
      leave: 'Leave and join',
      request: ['join', CALL, undefined],
    },
    {
      what: "the band's answer",
      type: 'dm',
      stage: live({ kind: 'direct', state: 'ringing', me: 'ringing', ringing: true, silent: true }),
      button: 'Answer',
      index: 1,
      question: 'You are in a call. Leave it and answer this call?',
      leave: 'Leave and answer',
      request: ['accept', CALL],
    },
  ];
  test.each(cases)('$what', async ({ type, stage, button, index, question, leave, request }) => {
    loadChunk();
    calls.enter(OTHER_CALL);
    chat.patch({ type, title: 'general' });
    stage?.();
    renderAll();
    const press = async () => {
      await userEvent.click(nth(await screen.findAllByRole('button', { name: button }), index));
    };
    await press();
    expect(await screen.findByText(question)).toBeDefined();
    expect(calls.requests).toEqual([]);
    // "Stay": the call goes on, nothing was asked of the server, and the button is there again.
    await userEvent.click(screen.getByRole('button', { name: 'Cancel' }));
    await waitFor(() => {
      expect(screen.queryByText(question)).toBeNull();
    });
    expect(calls.requests).toEqual([]);
    expect(calls.getState().current).toMatchObject({ call: { id: OTHER_CALL } });
    // Asked again; "leave" does what the button says, once.
    await press();
    await userEvent.click(await screen.findByRole('button', { name: leave }));
    await waitFor(() => {
      expect(calls.requests.map((r) => [r.method, ...r.args])).toEqual([request]);
    });
    expect(screen.queryByText(question)).toBeNull();
  });

  test('left, and then refused: the refusal is said, the call goes on', async () => {
    loadChunk();
    calls.enter(OTHER_CALL);
    renderColumn({ type: 'dm' });
    calls.refuseNext('start', 'media-unavailable');
    await userEvent.click(await screen.findByRole('button', { name: 'Call' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Leave and start' }));
    await act(() => new Promise((resolve) => setTimeout(resolve, 20)));
    expect(
      screen.getByText('Calls are not available right now. Messaging keeps working.'),
    ).toBeDefined();
    expect(calls.getState().current).toMatchObject({ call: { id: OTHER_CALL } });
  });

  test('a call this device is already out of is not asked about', async () => {
    loadChunk();
    calls.enter(OTHER_CALL);
    calls.out('ended');
    renderColumn({ type: 'dm' });
    await userEvent.click(await screen.findByRole('button', { name: 'Call' }));
    expect(calls.requests.map((r) => r.method)).toEqual(['start']);
  });

  test('a question left behind (the browser went back) does not wait for the person', async () => {
    loadChunk();
    calls.enter(OTHER_CALL);
    chat.patch({ type: 'dm' });
    const Providers = providers(chat);
    const { rerender } = render(<Column />, { wrapper: Providers });
    await userEvent.click(await screen.findByRole('button', { name: 'Call' }));
    await screen.findByRole('button', { name: 'Leave and start' });
    rerender(<div />);
    expect(screen.queryByRole('dialog')).toBeNull();
    await act(() => new Promise((resolve) => setTimeout(resolve, 5)));
    rerender(<Column />);
    await screen.findByRole('button', { name: 'Call' });
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(calls.requests).toEqual([]);
  });

  test('the words are those of the meeting link and of creating a meeting', () => {
    for (const [question, link] of [
      [questionTr, linkTr],
      [questionEn, linkEn],
    ] as const) {
      expect(question.joinMeeting).toBe(link.linkInCall);
      expect(question.startMeeting).toBe(link.createInCall);
      expect(question.leaveJoin).toBe(link.linkJoin);
      expect(question.leaveStart).toBe(link.createLeaveStart);
      expect(question.stay).toBe(link.linkCancel);
    }
  });
});

describe("a group's member count (whether it may be rung)", () => {
  afterEach(() => {
    vi.useRealTimers();
  });

  test('a failed first read is tried once more; a failed re-read keeps the count', async () => {
    vi.useFakeTimers();
    const entry = createFakeCallsClient();
    const read = vi
      .fn<() => Promise<{ membersRev: bigint; members: ConversationMember[] }>>()
      .mockRejectedValueOnce(new Error('network'))
      .mockResolvedValueOnce({ membersRev: 1n, members: members(3) })
      .mockRejectedValueOnce(new Error('network'));
    const reader = { members: read };
    readMembers(entry, reader, CONVERSATION, false);
    await vi.advanceTimersByTimeAsync(0);
    expect(ringVerdict(entry, CONVERSATION, 8)).toBe('unknown');
    await vi.advanceTimersByTimeAsync(MEMBERS_RETRY_MS);
    expect(read).toHaveBeenCalledTimes(2);
    expect(ringVerdict(entry, CONVERSATION, 8)).toBe('yes');
    // The members changed and the re-read fails: the count last read still stands.
    readMembers(entry, reader, CONVERSATION, true);
    await vi.advanceTimersByTimeAsync(MEMBERS_RETRY_MS);
    expect(read).toHaveBeenCalledTimes(3);
    expect(ringVerdict(entry, CONVERSATION, 8)).toBe('yes');
  });
});
