/**
 * Keyboard movement inside a list (conversation list, timeline, people picker results).
 *
 * The list is one tab stop; arrow keys move between items, Home and End go to the ends, Page Up
 * and Page Down move by `pageSize`. The active index is the caller's state, so selection, URL and
 * virtualization stay in the caller's hands.
 *
 * - `focus: 'roving'` (default): the active item has `tabIndex=0` and receives focus as it moves.
 *   A virtualized list passes `ensureVisible` (e.g. react-virtuoso's `scrollToIndex`); an item
 *   that mounts later takes the focus when it appears. Spread `getListProps()` on the list
 *   element: while the active item is not rendered (scrolled away with the mouse), the list
 *   itself is the tab stop and hands focus on to the item.
 * - `focus: 'none'`: focus stays where the key was pressed (the search input of a picker); the
 *   caller points `aria-activedescendant` at `itemId(activeIndex)` and puts that id on the item. A
 *   key brings the active item into view (nearest edge); when the text changes, the caller takes
 *   the list back to its top. Home and End stay with the text box (they move its caret), as in the
 *   APG combobox pattern.
 *
 * Keys pressed in a text field inside an item (an inline message edit) belong to the field.
 */
import { useEffect, useId, useRef } from 'react';
import type { FocusEvent, KeyboardEvent } from 'react';

const nonTextInputs = new Set(['button', 'checkbox', 'radio', 'reset', 'submit']);

/** Whether an element uses arrow, Home and End keys itself (text fields, selects, editors). */
function isEditable(element: EventTarget): boolean {
  if (!(element instanceof HTMLElement)) return false;
  if (element instanceof HTMLInputElement) return !nonTextInputs.has(element.type);
  if (element instanceof HTMLTextAreaElement || element instanceof HTMLSelectElement) return true;
  return (
    element.isContentEditable ||
    element.closest('[contenteditable]:not([contenteditable="false"])') !== null
  );
}

export interface ListNavigationOptions {
  readonly count: number;
  readonly activeIndex: number;
  readonly onActiveIndexChange: (index: number) => void;
  readonly orientation?: 'vertical' | 'horizontal';
  /** Wrap from the last item to the first and back. Default false. */
  readonly loop?: boolean;
  /** Items moved by Page Up / Page Down. Default 10. */
  readonly pageSize?: number;
  readonly focus?: 'roving' | 'none';
  /** Called before focus moves to `index`; scroll it into the rendered range. */
  readonly ensureVisible?: (index: number) => void;
}

export interface ListItemProps {
  readonly id: string;
  readonly tabIndex: number;
  readonly 'data-active'?: '';
  readonly ref: (element: HTMLElement | null) => (() => void) | undefined;
  readonly onFocus: (event: FocusEvent<HTMLElement>) => void;
}

export interface ListProps {
  readonly ref: (element: HTMLElement | null) => (() => void) | undefined;
  readonly onFocus: (event: FocusEvent<HTMLElement>) => void;
}

export interface ListNavigation {
  /** Put on the element that receives the keys (the list, or the picker's input). */
  readonly onKeyDown: (event: KeyboardEvent<HTMLElement>) => void;
  /**
   * Roving mode: spread on the list element. It manages the list's `tabIndex` (do not set one):
   * the list is a tab stop only while the active item is not rendered.
   */
  readonly getListProps: () => ListProps;
  readonly getItemProps: (index: number) => ListItemProps;
  /** DOM id of an item, for `aria-activedescendant`. */
  readonly itemId: (index: number) => string;
}

export function useListNavigation(options: ListNavigationOptions): ListNavigation {
  const {
    count,
    activeIndex,
    onActiveIndexChange,
    orientation = 'vertical',
    loop = false,
    pageSize = 10,
    focus = 'roving',
    ensureVisible,
  } = options;
  const baseId = useId();
  const items = useRef(new Map<number, HTMLElement>());
  const list = useRef<HTMLElement | null>(null);
  const pendingFocus = useRef(false);

  // The list is the tab stop only while the active item is not rendered (roving mode).
  const syncListTabStop = (index: number): void => {
    const element = list.current;
    if (element === null || focus !== 'roving') return;
    if (items.current.has(index)) element.removeAttribute('tabindex');
    else element.tabIndex = 0;
  };

  // After the active index changed by key, focus its item if it is already rendered.
  useEffect(() => {
    if (!pendingFocus.current) return;
    const element = items.current.get(activeIndex);
    if (element === undefined) return;
    pendingFocus.current = false;
    element.focus();
  }, [activeIndex]);

  const itemId = (index: number): string => `${baseId}-item-${String(index)}`;

  const focusIfRendered = (index: number): void => {
    const element = items.current.get(index);
    if (element === undefined) return;
    pendingFocus.current = false;
    element.focus();
  };

  const moveTo = (target: number): void => {
    if (count === 0) return;
    let next = target;
    if (loop) next = ((target % count) + count) % count;
    else next = Math.min(Math.max(target, 0), count - 1);
    if (focus === 'roving') {
      pendingFocus.current = true;
      ensureVisible?.(next);
    } else document.getElementById(itemId(next))?.scrollIntoView({ block: 'nearest' });
    if (next !== activeIndex) onActiveIndexChange(next);
    else if (focus === 'roving') focusIfRendered(next);
  };

  const onKeyDown = (event: KeyboardEvent<HTMLElement>): void => {
    if (event.altKey || event.ctrlKey || event.metaKey || event.defaultPrevented) return;
    // A text field inside an item keeps its own keys; the picker's input (the element holding
    // this handler in 'none' mode) keeps Home and End.
    if (event.target !== event.currentTarget && isEditable(event.target)) return;
    if (focus === 'none' && (event.key === 'Home' || event.key === 'End')) return;
    const back = orientation === 'vertical' ? 'ArrowUp' : 'ArrowLeft';
    const forward = orientation === 'vertical' ? 'ArrowDown' : 'ArrowRight';
    let target: number;
    switch (event.key) {
      case back:
        target = activeIndex - 1;
        break;
      case forward:
        target = activeIndex + 1;
        break;
      case 'Home':
        target = 0;
        break;
      case 'End':
        target = count - 1;
        break;
      case 'PageUp':
        target = Math.max(activeIndex - pageSize, 0);
        break;
      case 'PageDown':
        target = Math.min(activeIndex + pageSize, count - 1);
        break;
      default:
        return;
    }
    event.preventDefault();
    moveTo(target);
  };

  const getItemProps = (index: number): ListItemProps => {
    const active = index === activeIndex;
    return {
      id: itemId(index),
      tabIndex: focus === 'roving' && active ? 0 : -1,
      ...(active ? { 'data-active': '' as const } : {}),
      ref: (element) => {
        if (element === null) return undefined;
        const map = items.current;
        map.set(index, element);
        if (active) syncListTabStop(index);
        // A virtualized item that mounts after `ensureVisible` takes the pending focus.
        if (active && pendingFocus.current) {
          pendingFocus.current = false;
          element.focus();
        }
        return () => {
          if (map.get(index) === element) map.delete(index);
          if (active) syncListTabStop(index);
        };
      },
      onFocus: () => {
        if (!active) onActiveIndexChange(index);
      },
    };
  };

  const getListProps = (): ListProps => ({
    ref: (element) => {
      list.current = element;
      syncListTabStop(activeIndex);
      return () => {
        if (list.current === element) list.current = null;
      };
    },
    onFocus: (event) => {
      // Tabbed onto the list itself: bring the active item into view and hand focus to it.
      if (event.target !== event.currentTarget || focus !== 'roving') return;
      pendingFocus.current = true;
      ensureVisible?.(activeIndex);
      focusIfRendered(activeIndex);
    },
  });

  return { onKeyDown, getListProps, getItemProps, itemId };
}
