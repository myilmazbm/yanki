// "Use here" while a call runs in the active tab (docs/m5-plan.md T13, data/activeTab.ts): a tab of
// this build is told and asks its person; on yes the active tab leaves the call and hands over. A
// tab of an older build cannot ask: it keeps waiting and gets the app only once the call is over,
// never silently in the middle of it. A call that only rings needs no question.
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { setLocalePreference } from '@yanki/i18n/web';
import { STORAGE_SCHEMA_VERSION } from '@yanki/core';
import { describe, expect, test } from 'vitest';
import type { StopReason } from '../../src/data/controller.ts';
import { DataGate } from '../../src/data/Gate.tsx';
import { ALICE, signIn, tab, world } from './fakes.ts';

function releases(posted: readonly unknown[]): unknown[] {
  return posted.filter((m) => (m as { type?: unknown }).type === 'yanki.release');
}

function inCallAnswers(posted: readonly unknown[]): unknown[] {
  return posted.filter((m) => (m as { type?: unknown }).type === 'yanki.in-call');
}

describe('taking the app over while a call runs', () => {
  test('a tab of this build asks its person; on yes the active tab leaves the call first', async () => {
    const w = world();
    const a = tab(w, 'A');
    const b = tab(w, 'B');
    let inCall = true;
    const stops: StopReason[] = [];
    a.layer.setCallCheck(() => inCall);
    a.layer.onStopping((_cancel, why) => {
      stops.push(why);
      // The calls part leaves its call here (attach.ts): the call is over after this hook.
      inCall = false;
      return Promise.resolve();
    });
    await signIn(a, ALICE);
    await signIn(b, ALICE);

    b.layer.takeOver();
    await waitFor(() => {
      expect(b.layer.state.getState()).toMatchObject({ phase: 'other-tab', callElsewhere: true });
    });
    expect(inCallAnswers(w.bus.posted)).toEqual([{ type: 'yanki.in-call', from: 'A', to: 'B' }]);
    // Nothing was taken, and B stopped asking.
    expect(a.layer.state.getState().phase).toBe('active');
    const asked = releases(w.bus.posted).length;
    await new Promise((resolve) => setTimeout(resolve, 40));
    expect(releases(w.bus.posted)).toHaveLength(asked);
    expect(releases(w.bus.posted)[0]).toMatchObject({ from: 'B', asks: true });
    expect(releases(w.bus.posted)[0]).not.toHaveProperty('confirmed');

    // "Cancel": the question goes, A keeps the call.
    b.layer.dismissCallQuestion();
    expect(b.layer.state.getState()).toMatchObject({ phase: 'other-tab', callElsewhere: false });

    // Asked again, and this time the person says yes.
    b.layer.takeOver();
    await waitFor(() => {
      expect(b.layer.state.getState().callElsewhere).toBe(true);
    });
    b.layer.confirmTakeOver();
    await waitFor(() => {
      expect(b.layer.state.getState().phase).toBe('active');
    });
    expect(stops).toEqual(['hand-over']);
    expect(releases(w.bus.posted).at(-1)).toMatchObject({ from: 'B', asks: true, confirmed: true });
    expect(a.layer.state.getState().phase).toBe('other-tab');
    expect(w.dbs.log.slice(-2)).toEqual(['A:close', 'B:open']);
  });

  test('a tab of an older build is not answered while the call runs, and gets the app after it', async () => {
    const w = world();
    const a = tab(w, 'A');
    let inCall = true;
    a.layer.setCallCheck(() => inCall);
    await signIn(a, ALICE);
    // An M4 tab's request, as its code sends it (no `asks`), repeated every second.
    const old = w.bus.channel();
    const ask = (): void => {
      old.postMessage({ type: 'yanki.release', from: 'OLD', schema: STORAGE_SCHEMA_VERSION });
    };
    ask();
    await new Promise((resolve) => setTimeout(resolve, 20));
    ask();
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(a.layer.state.getState().phase).toBe('active');
    expect(a.clients[0]?.stopped).toBe(false);
    // It is not told anything it cannot read.
    expect(inCallAnswers(w.bus.posted)).toEqual([]);
    // The call ends; its next request is answered as before.
    inCall = false;
    ask();
    await waitFor(() => {
      expect(a.layer.state.getState().phase).toBe('other-tab');
    });
    expect(a.clients[0]?.stopped).toBe(true);
  });

  test("the engine's stopping hooks are told which way it stops (a sign-out leaves the call)", async () => {
    const w = world();
    const a = tab(w, 'A');
    const stops: StopReason[] = [];
    a.layer.onStopping((_cancel, why) => {
      stops.push(why);
      return Promise.resolve();
    });
    await signIn(a, ALICE);
    await a.layer.teardownStep();
    expect(stops).toEqual(['sign-out']);
  });

  test('a call that only rings needs no question', async () => {
    const w = world();
    const a = tab(w, 'A');
    const b = tab(w, 'B');
    // Ringing is not "in a call" (features/calls/session.ts, `callRunning`).
    a.layer.setCallCheck(() => false);
    await signIn(a, ALICE);
    await signIn(b, ALICE);
    b.layer.takeOver();
    await waitFor(() => {
      expect(b.layer.state.getState().phase).toBe('active');
    });
    expect(inCallAnswers(w.bus.posted)).toEqual([]);
    expect(b.layer.state.getState().callElsewhere).toBe(false);
  });
});

test('the gate asks the question and passes the answer on', async () => {
  setLocalePreference('en');
  const w = world();
  const a = tab(w, 'A');
  const b = tab(w, 'B');
  let inCall = true;
  a.layer.setCallCheck(() => inCall);
  a.layer.onStopping(() => {
    inCall = false;
    return Promise.resolve();
  });
  await signIn(a, ALICE);
  await signIn(b, ALICE);
  // The question is a lazy part: its module is transformed (with the React Compiler) on first
  // import, which under a loaded suite took longer than the dialog's wait. Loaded here first, so
  // the wait below is for the gate's answer, not for the transform.
  await import('../../src/data/takeover/CallQuestion.tsx');
  render(<DataGate layer={b.layer}>{null}</DataGate>);
  await userEvent.click(screen.getByRole('button', { name: 'Use here' }));
  const dialog = await screen.findByRole('dialog', { name: 'A call is running in the other tab' });
  expect(dialog).toBeDefined();
  await userEvent.click(screen.getByRole('button', { name: 'Leave the call and open here' }));
  await waitFor(() => {
    expect(b.layer.state.getState().phase).toBe('active');
  });
  expect(a.layer.state.getState().phase).toBe('other-tab');
});
