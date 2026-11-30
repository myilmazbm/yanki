// Keyboard movement of useListNavigation: one tab stop, arrows, Home/End, and the focus that waits
// for an item a virtualized list renders only after scrolling.
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react';
import { useState } from 'react';
import { afterEach, expect, test } from 'vitest';
import { useListNavigation } from '../../src/ui/list-navigation.ts';

afterEach(cleanup);

/** A list that renders only items in [0, rendered); ensureVisible extends the window. */
function List({ count, initiallyRendered }: { count: number; initiallyRendered: number }) {
  const [active, setActive] = useState(0);
  const [rendered, setRendered] = useState(initiallyRendered);
  const nav = useListNavigation({
    count,
    activeIndex: active,
    onActiveIndexChange: setActive,
    ensureVisible: (index) => {
      setRendered((current) => Math.max(current, index + 1));
    },
  });
  return (
    <ul role="listbox" aria-label="items" onKeyDown={nav.onKeyDown}>
      {Array.from({ length: Math.min(rendered, count) }, (_, index) => (
        <li key={index} role="option" aria-selected={index === active} {...nav.getItemProps(index)}>
          {`item ${String(index)}`}
        </li>
      ))}
    </ul>
  );
}

test('arrows, Home and End move the single tab stop and the focus', () => {
  render(<List count={5} initiallyRendered={5} />);
  const option = (n: number) => screen.getByText(`item ${String(n)}`);
  expect(option(0).tabIndex).toBe(0);
  expect(option(1).tabIndex).toBe(-1);
  act(() => {
    option(0).focus();
  });
  fireEvent.keyDown(option(0), { key: 'ArrowDown' });
  expect(document.activeElement).toBe(option(1));
  expect(option(0).tabIndex).toBe(-1);
  fireEvent.keyDown(option(1), { key: 'End' });
  expect(document.activeElement).toBe(option(4));
  fireEvent.keyDown(option(4), { key: 'ArrowDown' });
  expect(document.activeElement).toBe(option(4));
  fireEvent.keyDown(option(4), { key: 'Home' });
  expect(document.activeElement).toBe(option(0));
});

test('an item rendered after ensureVisible takes the focus', () => {
  render(<List count={50} initiallyRendered={3} />);
  act(() => {
    screen.getByText('item 0').focus();
  });
  fireEvent.keyDown(screen.getByText('item 0'), { key: 'PageDown' });
  expect(document.activeElement).toBe(screen.getByText('item 10'));
});
