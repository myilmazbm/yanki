// The kit's wiring around Radix Dialog: named by its title, a named close button, Escape closes
// and focus returns to the opener; a text field takes the focus on open; kit texts follow the
// page language.
import { cleanup, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useState } from 'react';
import { afterEach, expect, test } from 'vitest';
import { Button, Dialog, setLocalePreference, UiProvider } from '../../src/ui/index.ts';

afterEach(() => {
  cleanup();
  setLocalePreference('system');
});

function Example() {
  const [open, setOpen] = useState(false);
  return (
    <UiProvider>
      <Button
        onClick={() => {
          setOpen(true);
        }}
      >
        Open
      </Button>
      <Dialog open={open} onOpenChange={setOpen} title="Yeni sohbet">
        <input aria-label="Kişi ara" />
      </Dialog>
    </UiProvider>
  );
}

test('dialog is named, closable by keyboard, and returns focus', async () => {
  setLocalePreference('tr');
  const user = userEvent.setup();
  render(<Example />);
  const opener = screen.getByRole('button', { name: 'Open' });
  await user.click(opener);
  const dialog = screen.getByRole('dialog', { name: 'Yeni sohbet' });
  expect(dialog.contains(document.activeElement)).toBe(true);
  // A dialog with a text field opens in it, not on the close button (Ctrl+K typed into nothing).
  expect(document.activeElement).toBe(screen.getByRole('textbox', { name: 'Kişi ara' }));
  expect(screen.getByRole('button', { name: 'Kapat' })).toBeDefined();
  await user.keyboard('{Escape}');
  expect(screen.queryByRole('dialog')).toBeNull();
  expect(document.activeElement).toBe(opener);
});

test('kit texts follow the language choice', async () => {
  setLocalePreference('en');
  const user = userEvent.setup();
  render(<Example />);
  await user.click(screen.getByRole('button', { name: 'Open' }));
  expect(screen.getByRole('button', { name: 'Close' })).toBeDefined();
});
