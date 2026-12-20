// The take-over question is a lazy part of the gate (out of the first load, m5-web-surfaces): when
// its code cannot be loaded nothing is taken without the person's answer. The question is dropped,
// the other tab keeps the app and its call, the take-over's failure note says to try again, and
// the next "use here" asks again.
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { setLocalePreference } from '@yanki/i18n/web';
import { expect, test, vi } from 'vitest';
import { DataGate } from '../../src/data/Gate.tsx';
import { ALICE, signIn, tab, world } from './fakes.ts';

let reachable = false;
vi.mock('../../src/data/takeover/CallQuestion.tsx', async (load) => {
  if (!reachable) throw new Error('Failed to fetch dynamically imported module');
  return load();
});

test('a question whose code cannot be loaded takes nothing and says to try again', async () => {
  setLocalePreference('en');
  const w = world();
  const a = tab(w, 'A');
  const b = tab(w, 'B');
  a.layer.setCallCheck(() => true);
  await signIn(a, ALICE);
  await signIn(b, ALICE);
  // The question's module is transformed (with the React Compiler) on first import, which on a slow
  // runner took longer than the dialog's wait (call-takeover.test.tsx has the same step). The real
  // module is loaded here, past the mock that fails it, so the wait below is for the gate's answer.
  await vi.importActual('../../src/data/takeover/CallQuestion.tsx');
  render(<DataGate layer={b.layer}>{null}</DataGate>);

  await userEvent.click(screen.getByRole('button', { name: 'Use here' }));
  await screen.findByText('Yankı could not open in this tab. Try again.');
  expect(b.layer.state.getState()).toMatchObject({ phase: 'other-tab', callElsewhere: false });
  expect(screen.queryByRole('dialog')).toBeNull();
  // The other tab keeps the app and its call.
  expect(a.layer.state.getState().phase).toBe('active');
  expect(a.clients[0]?.stopped).toBe(false);

  // The code can be reached again: the next "use here" asks.
  reachable = true;
  await userEvent.click(screen.getByRole('button', { name: 'Use here' }));
  await screen.findByRole('dialog', { name: 'A call is running in the other tab' });
  await waitFor(() => {
    expect(screen.queryByText('Yankı could not open in this tab. Try again.')).toBeNull();
  });
  expect(a.layer.state.getState().phase).toBe('active');
});
