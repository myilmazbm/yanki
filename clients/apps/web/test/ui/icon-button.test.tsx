// An icon button's tooltip repeats its name: it must not also become its description, or screen
// readers announce every icon button twice.
import { cleanup, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, expect, test } from 'vitest';
import { IconButton, UiProvider } from '../../src/ui/index.ts';

afterEach(cleanup);

test('the tooltip of an icon button is not read as its description', async () => {
  const user = userEvent.setup();
  render(
    <UiProvider>
      <IconButton label="More" icon={<span aria-hidden />} />
    </UiProvider>,
  );
  const button = screen.getByRole('button', { name: 'More' });
  // The tooltip opens on focus that a key moved there (Tooltip.tsx), not on focus by program.
  await user.tab();
  expect(document.activeElement).toBe(button);
  expect(screen.getByRole('tooltip')).toBeDefined();
  expect(button.hasAttribute('aria-describedby')).toBe(false);
});
