// An icon button's tooltip opens when a person moves to the button with the keyboard, not when
// focus is put back on it by program (a menu or a dialog closing): there it stayed on the screen
// with no pointer near it until focus left (pilot, sixth agent session).
import { cleanup, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useState } from 'react';
import { afterEach, expect, test } from 'vitest';
import { Dialog, IconButton, Menu, MenuItem, UiProvider } from '../../src/ui/index.ts';

afterEach(cleanup);

function Example() {
  const [open, setOpen] = useState(false);
  return (
    <UiProvider>
      <IconButton label="Before" icon={<span aria-hidden />} />
      <Menu trigger={<IconButton label="More" icon={<span aria-hidden />} />}>
        <MenuItem onSelect={() => undefined}>Pin</MenuItem>
        <MenuItem
          onSelect={() => {
            setOpen(true);
          }}
        >
          Delete
        </MenuItem>
      </Menu>
      <Dialog open={open} onOpenChange={setOpen} title="Delete?">
        <p>Body</p>
      </Dialog>
    </UiProvider>
  );
}

test('choosing a menu item with the pointer opens no tooltip on the menu button', async () => {
  const user = userEvent.setup();
  render(<Example />);
  const trigger = screen.getByRole('button', { name: 'More' });
  await user.click(trigger);
  await user.click(screen.getByRole('menuitem', { name: 'Pin' }));
  expect(screen.queryByRole('menu')).toBeNull();
  expect(document.activeElement).toBe(trigger);
  expect(screen.queryByRole('tooltip')).toBeNull();
});

test('a dialog opened from a menu item and closed with Escape opens no tooltip', async () => {
  const user = userEvent.setup();
  render(<Example />);
  const trigger = screen.getByRole('button', { name: 'More' });
  // Keyboard all the way: Tab to the button (its tooltip opens), Enter, choose, close.
  await user.tab();
  await user.tab();
  expect(document.activeElement).toBe(trigger);
  expect(screen.getByRole('tooltip')).toBeDefined();
  await user.keyboard('{Enter}');
  await user.keyboard('{ArrowDown}{Enter}');
  expect(screen.getByRole('dialog', { name: 'Delete?' })).toBeDefined();
  await user.keyboard('{Escape}');
  expect(screen.queryByRole('dialog')).toBeNull();
  expect(document.activeElement).toBe(trigger);
  expect(screen.queryByRole('tooltip')).toBeNull();
});

test('moving to an icon button with Tab still shows its tooltip', async () => {
  const user = userEvent.setup();
  render(<Example />);
  await user.tab();
  expect(screen.getByRole('tooltip').textContent).toContain('Before');
  await user.tab();
  expect(screen.getByRole('tooltip').textContent).toContain('More');
  // Back with Shift+Tab, as a person leaving the menu button would.
  await user.tab({ shift: true });
  expect(screen.getByRole('tooltip').textContent).toContain('Before');
});
