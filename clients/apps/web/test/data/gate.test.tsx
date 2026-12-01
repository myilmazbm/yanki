import { act, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { setLocalePreference } from '@yanki/i18n/web';
import { expect, test } from 'vitest';
import { useChatClient, useUserName } from '../../src/data/index.ts';
import { DataGate } from '../../src/data/Gate.tsx';
import { databaseName } from '../../src/data/localData.ts';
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

test('a newer version takes the store over: the engine stops, the shell stays, the gate offers the reload', async () => {
  setLocalePreference('en');
  const w = world();
  const a = tab(w, 'A');
  const b = tab(w, 'B');
  await signIn(a, ALICE);
  render(
    <DataGate layer={a.layer}>
      <Screen />
    </DataGate>,
  );
  act(() => {
    w.dbs.upgradeElsewhere(databaseName(ALICE));
  });
  expect(screen.getByRole('button', { name: 'Reload the page' })).toBeDefined();
  expect(screen.getByText(/this tab is out of date/)).toBeDefined();
  // Stopped for good (no retry against the closed store), drawn over the stopped client.
  await waitFor(() => {
    expect(a.clients[0]?.stopped).toBe(true);
  });
  expect(screen.getByText(/^Loading name /)).toBeDefined();
  // The other path of an upgrade is unchanged: a new tab waits for the lock and takes it over;
  // the old one only lets the lock go and keeps saying it is out of date.
  await signIn(b, ALICE);
  expect(b.layer.state.getState().phase).toBe('other-tab');
  b.layer.takeOver();
  await waitFor(() => {
    expect(b.layer.state.getState().phase).toBe('active');
  });
  expect(a.layer.state.getState()).toMatchObject({ phase: 'active', outdated: true });
  expect(screen.getByRole('button', { name: 'Reload the page' })).toBeDefined();
});
