// A confirmation dialog opened from a menu item (the common "Sil?" pattern): when it closes, focus
// goes back to the menu's button, not to the top of the page, and the page stays clickable.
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
      <Menu trigger={<IconButton label="More" icon={<span aria-hidden />} tooltip={false} />}>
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

test('a dialog opened from a menu item returns focus to the menu button', async () => {
  const user = userEvent.setup();
  render(<Example />);
  const trigger = screen.getByRole('button', { name: 'More' });
  await user.click(trigger);
  await user.click(screen.getByRole('menuitem', { name: 'Delete' }));
  expect(screen.getByRole('dialog', { name: 'Delete?' })).toBeDefined();
  await user.keyboard('{Escape}');
  expect(screen.queryByRole('dialog')).toBeNull();
  expect(document.activeElement).toBe(trigger);
  expect(document.body.style.pointerEvents).not.toBe('none');
});
