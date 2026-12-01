import { act, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { setLocalePreference } from '@yanki/i18n/web';
import { expect, test } from 'vitest';
import { useChatClient, useUserName } from '../../src/data/index.ts';
import { DataGate } from '../../src/data/Gate.tsx';
import { ALICE, BOB, signIn, tab, world } from './fakes.ts';

function Screen() {
  const client = useChatClient();
  return <p>{`${useUserName(BOB)} ${client.ws.state}`}</p>;
}

test('the gate: the other-tab screen, "use here", then the shell with the client and a name placeholder', async () => {
  setLocalePreference('en');
  const w = world();
  const a = tab(w, 'A');
  const b = tab(w, 'B');
  await signIn(a, ALICE);
  await signIn(b, ALICE);
  render(
    <DataGate layer={b.layer}>
      <Screen />
    </DataGate>,
  );
  expect(screen.getByRole('heading', { name: /open in another tab/i })).toBeDefined();
  await userEvent.click(screen.getByRole('button', { name: 'Use here' }));
  // The directory is closed below feature level 3: the name is the placeholder, not an error.
  await waitFor(() => {
    expect(screen.getByText('Loading name open')).toBeDefined();
  });
  // The old tab went back to the screen.
  expect(a.layer.state.getState().phase).toBe('other-tab');
  act(() => {
    b.layer.state.setState({ phase: 'other-tab', client: null, directory: null });
  });
  expect(screen.getByRole('button', { name: 'Use here' })).toBeDefined();
});
