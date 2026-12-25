// Keyboard movement of useListNavigation: one tab stop, arrows, Home/End, the focus that waits
// for an item a virtualized list renders only after scrolling, the list as the tab stop while the
// active item is scrolled away, and the keys that belong to a text field.
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react';
import { useState } from 'react';
import { afterEach, beforeEach, expect, test, vi } from 'vitest';
import { useListNavigation } from '../../src/ui/list-navigation.ts';

const scrolled = vi.fn<(this: Element, options?: ScrollIntoViewOptions) => void>();
beforeEach(() => {
  scrolled.mockReset();
  Element.prototype.scrollIntoView = scrolled;
});
afterEach(cleanup);

/**
 * A list that renders only the items in [start, start + size); ensureVisible moves the window,
 * the "scroll" button moves it away as a mouse wheel would.
 */
function List({
  count,
  size,
  withInput = false,
}: {
  count: number;
  size: number;
  withInput?: boolean;
}) {
  const [active, setActive] = useState(0);
  const [start, setStart] = useState(0);
  const nav = useListNavigation({
    count,
    activeIndex: active,
    onActiveIndexChange: setActive,
    ensureVisible: (index) => {
      setStart((s) => (index < s ? index : index >= s + size ? index - size + 1 : s));
    },
  });
  const end = Math.min(start + size, count);
  return (
    <>
      <button
        onClick={() => {
          setStart((s) => s + size);
        }}
      >
        scroll
      </button>
      <ul role="listbox" aria-label="items" {...nav.getListProps()} onKeyDown={nav.onKeyDown}>
        {Array.from({ length: end - start }, (_, offset) => {
          const index = start + offset;
          return (
            <li
              key={index}
              role="option"
              aria-selected={index === active}
              {...nav.getItemProps(index)}
            >
              {`item ${String(index)}`}
              {withInput && index === 0 ? <input aria-label="edit" /> : null}
            </li>
          );
        })}
      </ul>
    </>
  );
}

test('arrows, Home and End move the single tab stop and the focus', () => {
  render(<List count={5} size={5} />);
  const option = (n: number) => screen.getByText(`item ${String(n)}`);
  expect(option(0).tabIndex).toBe(0);
  expect(option(1).tabIndex).toBe(-1);
  expect(screen.getByRole('listbox').hasAttribute('tabindex')).toBe(false);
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
  render(<List count={50} size={3} />);
  act(() => {
    screen.getByText('item 0').focus();
  });
  fireEvent.keyDown(screen.getByText('item 0'), { key: 'PageDown' });
  expect(document.activeElement).toBe(screen.getByText('item 10'));
});

test('while the active item is scrolled away, the list is the tab stop and hands focus on', () => {
  render(<List count={50} size={3} />);
  const list = screen.getByRole('listbox');
  fireEvent.click(screen.getByRole('button', { name: 'scroll' }));
  expect(screen.queryByText('item 0')).toBeNull();
  expect(list.tabIndex).toBe(0);
  act(() => {
    list.focus();
  });
  expect(document.activeElement).toBe(screen.getByText('item 0'));
  expect(list.hasAttribute('tabindex')).toBe(false);
});

test('a text field inside an item keeps its arrow, Home and End keys', () => {
  render(<List count={5} size={5} withInput />);
  const input = screen.getByRole('textbox', { name: 'edit' });
  act(() => {
    input.focus();
  });
  expect(fireEvent.keyDown(input, { key: 'Home' })).toBe(true);
  expect(fireEvent.keyDown(input, { key: 'ArrowDown' })).toBe(true);
  expect(document.activeElement).toBe(input);
});

function Picker() {
  const [active, setActive] = useState(0);
  const nav = useListNavigation({
    count: 3,
    activeIndex: active,
    onActiveIndexChange: setActive,
    focus: 'none',
  });
  return (
    <>
      <input
        role="combobox"
        aria-label="search"
        aria-expanded
        aria-controls="results"
        aria-activedescendant={nav.itemId(active)}
        onKeyDown={nav.onKeyDown}
      />
      <ul id="results" role="listbox" aria-label="results">
        {[0, 1, 2].map((index) => (
          <li
            key={index}
            role="option"
            aria-selected={index === active}
            {...nav.getItemProps(index)}
          >
            {`result ${String(index)}`}
          </li>
        ))}
      </ul>
    </>
  );
}

test('in a picker, arrows move the active option and Home and End stay with the text box', () => {
  render(<Picker />);
  const input = screen.getByRole('combobox', { name: 'search' });
  expect(fireEvent.keyDown(input, { key: 'End' })).toBe(true);
  expect(fireEvent.keyDown(input, { key: 'ArrowDown' })).toBe(false);
  expect(input.getAttribute('aria-activedescendant')).toBe(screen.getByText('result 1').id);
});

test('in a picker, a key brings the active option into view at the nearest edge, also at the end', () => {
  render(<Picker />);
  const input = screen.getByRole('combobox', { name: 'search' });
  const last = () => scrolled.mock.contexts.at(-1)?.textContent;
  scrolled.mockClear();
  fireEvent.keyDown(input, { key: 'ArrowDown' });
  expect(last()).toBe('result 1');
  expect(scrolled).toHaveBeenLastCalledWith({ block: 'nearest' });
  fireEvent.keyDown(input, { key: 'PageDown' });
  expect(last()).toBe('result 2');
  expect(scrolled).toHaveBeenCalledTimes(2);
  // Already the last one, but the wheel may have scrolled it away.
  fireEvent.keyDown(input, { key: 'ArrowDown' });
  expect(last()).toBe('result 2');
  expect(scrolled).toHaveBeenCalledTimes(3);
});
