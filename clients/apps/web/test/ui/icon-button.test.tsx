// An icon button's tooltip repeats its name: it must not also become its description, or screen
// readers announce every icon button twice.
import { act, cleanup, render, screen } from '@testing-library/react';
import { afterEach, expect, test } from 'vitest';
import { IconButton, UiProvider } from '../../src/ui/index.ts';

afterEach(cleanup);

test('the tooltip of an icon button is not read as its description', () => {
  render(
    <UiProvider>
      <IconButton label="More" icon={<span aria-hidden />} />
    </UiProvider>,
  );
  const button = screen.getByRole('button', { name: 'More' });
  act(() => {
    button.focus();
  });
  expect(screen.getByRole('tooltip')).toBeDefined();
  expect(button.hasAttribute('aria-describedby')).toBe(false);
});
