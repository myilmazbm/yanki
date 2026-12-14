// The calls chunk on the screen (features/calls): the ring's box from the entry, Answer through the
// entry into the call window's stand-in, each refusal said in a sentence, the key that reaches the
// box past an open modal dialog, and the entry's end (a leave first on a sign-out or a hand-over).
import { act, cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { createFakeCallsClient } from '@yanki/core/testing/calls';
import type { FakeCallsClient } from '@yanki/core/testing/calls';
import type { CallProblem } from '@yanki/core/calls';
import { setLocalePreference } from '@yanki/i18n/web';
import { brand } from '@yanki/tokens';
import { useState } from 'react';
import { afterEach, beforeEach, describe, expect, test } from 'vitest';
import { CallsRoot } from '../../src/features/calls/root.tsx';
import type { RingEnvironment } from '../../src/features/calls/ring/RingLayer.tsx';
import { startCalls, stopCalls } from '../../src/features/calls/session.ts';
import type { DesktopRingRequest } from '../../src/platform/desktopCall.ts';
import type { AppServices } from '../../src/platform/services.tsx';
import { Button, Dialog } from '../../src/ui/index.ts';
import { CONVERSATION, FakeChat, providers } from '../timeline/chat.tsx';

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
  chat = new FakeChat();
  chat.directory.remember([{ id: CALLER, displayName: 'Ayşe Yılmaz', active: true }]);
  calls = createFakeCallsClient();
  startCalls(
    {
      chat: chat.client,
      services: {} as AppServices,
      router: { navigate: () => Promise.resolve() },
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

describe('the ring on the screen', () => {
  test('a box from the entry; Answer through it; the call window (stand-in) takes the focus; Leave', async () => {
    renderCalls();
    act(() => {
      calls.ring({ id: CALL, conversationId: CONVERSATION, startedBy: CALLER });
    });
    const box = await screen.findByRole('dialog', { name: 'Ayşe Yılmaz' });
    expect(box.textContent).toContain('Audio call');
    await userEvent.click(screen.getByRole('button', { name: 'Answer' }));
    expect(calls.requests.map((r) => r.method)).toEqual(['accept']);
    const leave = await screen.findByRole('button', { name: 'Leave' });
    await waitFor(() => {
      expect(document.activeElement).toBe(leave);
    });
    expect(screen.queryByRole('dialog', { name: 'Ayşe Yılmaz' })).toBeNull();
    await userEvent.click(leave);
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
    await userEvent.click(await screen.findByRole('button', { name: 'Answer' }));
    expect(await screen.findByText(sentence)).toBeDefined();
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
    await screen.findByRole('dialog', { name: 'Ayşe Yılmaz' });
    await userEvent.keyboard('{Control>}{Shift>} {/Shift}{/Control}');
    await waitFor(() => {
      expect(screen.queryByRole('dialog', { name: 'Settings' })).toBeNull();
    });
    await waitFor(() => {
      expect(document.activeElement).toBe(screen.getByRole('button', { name: 'Answer' }));
    });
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
    await waitFor(() => {
      expect(asked).toHaveLength(1);
    });
    expect(asked[0]).toMatchObject({ title: brand.name, body: 'Incoming call' });
    expect(JSON.stringify(asked[0])).not.toContain('Ayşe');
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
        router: { navigate: () => Promise.resolve() },
        registerCallSlot: () => () => undefined,
      },
      () => next,
    );
    await stopCalls(false, true);
    expect(next.requests.at(-1)).toEqual({ method: 'dispose', args: [undefined] });
  });
});
