import { Tooltip as RadixTooltip } from 'radix-ui';
import { useEffect } from 'react';
import type { FocusEvent, ReactElement, ReactNode } from 'react';

export interface TooltipProps {
  /** Short text; supplements a name, never replaces it (the trigger carries its own label). */
  readonly content: ReactNode;
  /** One element that accepts a ref and focus (a button). */
  readonly children: ReactElement;
  readonly side?: 'top' | 'right' | 'bottom' | 'left';
}

// Keys a person moves focus with: Tab, and the arrows, Home, End and the page keys of a toolbar or
// a list (list-navigation.ts).
const MOVE_KEYS = new Set([
  'Tab',
  'ArrowUp',
  'ArrowDown',
  'ArrowLeft',
  'ArrowRight',
  'Home',
  'End',
  'PageUp',
  'PageDown',
]);
// Time stamp of the last input when it was such a key; any other key or a pointer press clears it.
let lastMoveKey = Number.NEGATIVE_INFINITY;

function trackInput(event: Event): void {
  lastMoveKey =
    event instanceof KeyboardEvent &&
    MOVE_KEYS.has(event.key) &&
    !event.altKey &&
    !event.ctrlKey &&
    !event.metaKey
      ? event.timeStamp
      : Number.NEGATIVE_INFINITY;
}

/**
 * Radix opens a tooltip on every focus without a pointer press on its trigger, including focus put
 * back by program: a menu or popover closing (Enter, Escape, a click on an item), a dialog closing,
 * the window coming back. The tooltip then stayed with no pointer near it. It opens on focus only
 * when focus follows a key that moves it (the person went to the button); hover is unchanged.
 */
function openOnFocusOnlyAfterMoveKey(event: FocusEvent): void {
  if (event.timeStamp - lastMoveKey > 1000) event.preventDefault();
}

/** Hover and keyboard-focus tooltip (Radix: dismiss with Escape, shown on focus). */
export function Tooltip({ content, children, side = 'top' }: TooltipProps) {
  return (
    <RadixTooltip.Root>
      <RadixTooltip.Trigger asChild onFocus={openOnFocusOnlyAfterMoveKey}>
        {children}
      </RadixTooltip.Trigger>
      <RadixTooltip.Portal>
        <RadixTooltip.Content
          side={side}
          sideOffset={6}
          className="z-(--yk-z-tooltip) max-w-64 rounded-sm border border-line bg-fg px-2 py-1 text-xs text-canvas shadow-popover data-[state=delayed-open]:animate-fade-in"
        >
          {content}
        </RadixTooltip.Content>
      </RadixTooltip.Portal>
    </RadixTooltip.Root>
  );
}

/** Tooltip timing for the whole app; `UiProvider` mounts it. */
export function TooltipProvider({ children }: { readonly children: ReactNode }) {
  useEffect(() => {
    // Capture: seen before a toolbar's own key handler moves focus.
    document.addEventListener('keydown', trackInput, true);
    document.addEventListener('pointerdown', trackInput, true);
    return () => {
      document.removeEventListener('keydown', trackInput, true);
      document.removeEventListener('pointerdown', trackInput, true);
    };
  }, []);
  return (
    <RadixTooltip.Provider delayDuration={500} skipDelayDuration={300}>
      {children}
    </RadixTooltip.Provider>
  );
}
