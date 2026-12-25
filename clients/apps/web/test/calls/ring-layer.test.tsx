// The calls chunk on the screen (features/calls): the ring's box from the entry, Answer through the
// entry into the call window, each refusal said in a sentence, the key that reaches the
// box past an open modal dialog, and the entry's end (a leave first on a sign-out or a hand-over).
import { act, cleanup, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { createFakeCallsClient } from '@yanki/core/testing/calls';
import type { FakeCallsClient } from '@yanki/core/testing/calls';
import type { CallProblem } from '@yanki/core/calls';
import { setLocalePreference } from '@yanki/i18n/web';
import { brand } from '@yanki/tokens';
import { useState } from 'react';
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { CallsRoot } from '../../src/features/calls/root.tsx';
import { showNotice } from '../../src/features/calls/ring/notices.ts';
import type { RingEnvironment } from '../../src/features/calls/ring/RingLayer.tsx';
import { startCalls, stopCalls } from '../../src/features/calls/session.ts';
import { registerCallWindow } from '../../src/features/calls/window.tsx';
import { TestCallWindow } from './testWindow.tsx';
import type { DesktopRingRequest } from '../../src/platform/desktopCall.ts';
import type { AppServices } from '../../src/platform/services.tsx';
import { Button, Dialog } from '../../src/ui/index.ts';
import { waitPatiently } from '../patience.ts';
import { CONVERSATION, FakeChat, providers } from '../timeline/chat.tsx';

waitPatiently();

const CALLER = '0193a2b4-0000-7000-8000-0000000000a1';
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

beforeEach(() => {
  setLocalePreference('en');
  registerCallWindow(TestCallWindow);
  chat = new FakeChat();
  chat.directory.remember([{ id: CALLER, displayName: 'Ayşe Yılmaz', active: true }]);
  calls = createFakeCallsClient();
  startCalls(
    {
      chat: chat.client,
      services: {} as AppServices,
      router: { navigate: () => Promise.resolve(), subscribe: () => () => undefined },
      registerCallSlot: () => () => undefined,
    },
    () => calls,
  );
});

afterEach(async () => {
  cleanup();
  await stopCalls(false, false);
});

function renderCalls(extra?: React.ReactNode, ring: RingEnvironment = environment) {
  const Providers = providers(chat);
  render(
    <Providers>
      {extra}
      <CallsRoot environment={ring} />
    </Providers>,
  );
}

/**
 * What a press or a ring sets off has happened, as far as it waits for no timer: every answer here
 * is at hand. A step that takes the page real time is still missing after it, on any machine.
 */
const settle = () => act(() => new Promise((resolve) => setTimeout(resolve, 0)));

/** A press, and at once what follows from it. */
async function press(name: string): Promise<void> {
  await act(() => userEvent.click(screen.getByRole('button', { name })));
  await settle();
}

describe('the ring on the screen', () => {
  test('a box from the entry; Answer through it; the call window takes the focus; Leave', async () => {
    renderCalls();
    act(() => {
      calls.ring({ id: CALL, conversationId: CONVERSATION, startedBy: CALLER });
    });
    const box = screen.getByRole('dialog', { name: 'Ayşe Yılmaz' });
    // A call has no audio or video kind in the contract: the box says "incoming call".
    expect(box.textContent).toContain('Incoming call');
    expect(box.textContent).not.toContain('Audio');
    await press('Answer');
    expect(calls.requests.map((r) => r.method)).toEqual(['accept']);
    expect(document.activeElement).toBe(screen.getByRole('button', { name: 'Leave' }));
    expect(screen.queryByRole('dialog', { name: 'Ayşe Yılmaz' })).toBeNull();
    await press('Leave');
    expect(calls.requests.map((r) => r.method)).toEqual(['accept', 'leave']);
  });

  const sentences: [CallProblem, string][] = [
    ['ended', 'The call has ended.'],
    ['answered-elsewhere', 'The call was answered on another of your devices.'],
    ['full', 'The call is full; you cannot join right now. You can try again a little later.'],
    ['media-unavailable', 'Calls are not available right now. Messaging keeps working.'],
    ['removed', 'You were removed from this call.'],
    ['network', 'The server could not be reached. Check your connection and try again.'],
  ];
  test.each(sentences)('a refused answer (%s) is said in a sentence', async (problem, sentence) => {
    renderCalls();
    act(() => {
      calls.ring({ id: CALL, conversationId: CONVERSATION, startedBy: CALLER });
    });
    calls.refuseNext('accept', problem);
    await press('Answer');
    expect(screen.getByText(sentence)).toBeDefined();
  });

  test('the key reaches the box past an open modal dialog: the dialog closes, the focus goes to Answer', async () => {
    function OpenDialog() {
      const [open, setOpen] = useState(true);
      return (
        <Dialog open={open} onOpenChange={setOpen} title="Settings">
          <Button>Inside</Button>
        </Dialog>
      );
    }
    renderCalls(<OpenDialog />);
    act(() => {
      calls.ring({ id: CALL, conversationId: CONVERSATION, startedBy: CALLER });
    });
    expect(screen.getByRole('dialog', { name: 'Ayşe Yılmaz' })).toBeDefined();
    await userEvent.keyboard('{Control>}{Shift>} {/Shift}{/Control}');
    expect(screen.queryByRole('dialog', { name: 'Settings' })).toBeNull();
    // The focus goes two turns of the loop later: after the dialog has put its own back.
    await settle();
    await settle();
    expect(document.activeElement).toBe(screen.getByRole('button', { name: 'Answer' }));
  });
});

describe("the shell's notification", () => {
  test("follows the person's content choice: 'hidden' names nobody", async () => {
    const asked: DesktopRingRequest[] = [];
    renderCalls(undefined, {
      ...environment,
      shell: {
        ...environment.shell,
        ring: (request) => {
          asked.push(request);
          return Promise.resolve({ owner: 'shell', reason: 'raised' });
        },
      },
      policy: () => Promise.resolve({ allowed: () => true, content: () => 'hidden' }),
    });
    act(() => {
      calls.ring({ id: CALL, conversationId: CONVERSATION, startedBy: CALLER });
    });
    await settle();
    expect(asked).toHaveLength(1);
    expect(asked[0]).toMatchObject({ title: brand.name, body: 'Incoming call' });
    expect(JSON.stringify(asked[0])).not.toContain('Ayşe');
  });
});

describe('a ring is not subject to the notification switch', () => {
  test('notifications off: the box, the sound and the shell still ring; only the browser notification stays away', async () => {
    const asked: DesktopRingRequest[] = [];
    const tone = { starts: 0 };
    const made: string[] = [];
    class FakeNotification {
      onclick: (() => void) | null = null;
      constructor(title: string) {
        made.push(title);
      }
      close(): void {
        // nothing
      }
    }
    vi.stubGlobal('Notification', FakeNotification);
    renderCalls(undefined, {
      ...environment,
      shell: {
        ...environment.shell,
        ring: (request) => {
          asked.push(request);
          return Promise.resolve({ owner: 'page', reason: 'no-shell' });
        },
      },
      tone: {
        start: () => {
          tone.starts += 1;
        },
        stop: () => undefined,
      },
      // The application's own path, with the person's switch off.
      show: showNotice,
      policy: () => Promise.resolve({ allowed: () => false, content: () => 'full' }),
      // The person does not see the page: a notification would be shown if the switch allowed it.
      seen: () => false,
    });
    act(() => {
      calls.ring({ id: CALL, conversationId: CONVERSATION, startedBy: CALLER });
    });
    expect(screen.getByRole('dialog', { name: 'Ayşe Yılmaz' })).toBeDefined();
    await settle();
    expect(tone.starts).toBeGreaterThan(0);
    expect(asked).toHaveLength(1);
    // What the shell shows follows the content choice, and names the call as a call.
    expect(asked[0]).toMatchObject({ title: 'Ayşe Yılmaz is calling', body: 'Incoming call' });
    await act(() => new Promise((resolve) => setTimeout(resolve, 20)));
    expect(made).toEqual([]);
    vi.unstubAllGlobals();
  });
});

describe("the entry's end", () => {
  test('a sign-out or a hand-over leaves the call first; an ended session does not', async () => {
    await stopCalls(true, true);
    expect(calls.requests.at(-1)).toEqual({ method: 'dispose', args: [{ leave: true }] });
    const next = createFakeCallsClient();
    startCalls(
      {
        chat: new FakeChat().client,
        services: {} as AppServices,
        router: { navigate: () => Promise.resolve(), subscribe: () => () => undefined },
        registerCallSlot: () => () => undefined,
      },
      () => next,
    );
    await stopCalls(false, true);
    expect(next.requests.at(-1)).toEqual({ method: 'dispose', args: [undefined] });
  });
});
