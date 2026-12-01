import { Check, Dot } from 'lucide-react';
import { DropdownMenu } from 'radix-ui';
import { useRef } from 'react';
import type { ReactElement, ReactNode } from 'react';
import { cx } from './cx.ts';
import { rememberMenuTrigger } from './focus-return.ts';

export interface MenuProps {
  /** The button that opens the menu (an `IconButton` or `Button`). */
  readonly trigger: ReactElement;
  readonly children: ReactNode;
  readonly align?: 'start' | 'center' | 'end';
  readonly side?: 'top' | 'right' | 'bottom' | 'left';
  /** The menu opened or closed (a caller that shows its button only on hover keeps it then). */
  readonly onOpenChange?: (open: boolean) => void;
}

/**
 * Menu of actions (Radix): opens with Enter, Space or Arrow Down on its button, arrow keys and
 * type-ahead move between items, Escape closes and returns focus.
 */
export function Menu({
  trigger,
  children,
  align = 'start',
  side = 'bottom',
  onOpenChange,
}: MenuProps) {
  const triggerRef = useRef<HTMLButtonElement>(null);
  return (
    <DropdownMenu.Root
      onOpenChange={(open) => {
        // A dialog opened from one of the items returns focus to this button (focus-return.ts).
        if (open) rememberMenuTrigger(triggerRef.current);
        onOpenChange?.(open);
      }}
    >
      <DropdownMenu.Trigger ref={triggerRef} asChild>
        {trigger}
      </DropdownMenu.Trigger>
      <DropdownMenu.Portal>
        <DropdownMenu.Content
          align={align}
          side={side}
          sideOffset={4}
          collisionPadding={8}
          className="z-(--yk-z-popover) min-w-48 rounded-md border border-line bg-raised p-1 text-md text-fg shadow-popover data-[state=open]:animate-fade-in"
        >
          {children}
        </DropdownMenu.Content>
      </DropdownMenu.Portal>
    </DropdownMenu.Root>
  );
}

// Radix moves DOM focus to the highlighted item: the global focus ring (inset here) marks it for
// keyboard users and under high contrast; the hover fill is for the pointer.
const item =
  'focus-inset relative flex h-(--yk-size-control-md) cursor-default items-center gap-2 rounded-sm ps-8 pe-2 select-none data-disabled:opacity-60 data-highlighted:bg-hover';

export interface MenuItemProps {
  readonly children: ReactNode;
  readonly onSelect: () => void;
  /** Decorative icon before the text (lucide-react, `aria-hidden`). */
  readonly icon?: ReactElement;
  /** Destructive action (delete): drawn in the danger colour. */
  readonly danger?: boolean;
  readonly disabled?: boolean;
}

export function MenuItem({
  children,
  onSelect,
  icon,
  danger = false,
  disabled = false,
}: MenuItemProps) {
  return (
    <DropdownMenu.Item
      onSelect={onSelect}
      disabled={disabled}
      className={cx(item, danger && 'text-danger-fg')}
    >
      {icon === undefined ? null : (
        <span className="absolute start-2 flex [&_svg]:size-(--yk-size-icon-sm)">{icon}</span>
      )}
      {children}
    </DropdownMenu.Item>
  );
}

export interface MenuCheckboxItemProps {
  readonly children: ReactNode;
  readonly checked: boolean;
  readonly onCheckedChange: (checked: boolean) => void;
}

/** On/off item (e.g. mute); Radix keeps the menu open state and `aria-checked`. */
export function MenuCheckboxItem({ children, checked, onCheckedChange }: MenuCheckboxItemProps) {
  return (
    <DropdownMenu.CheckboxItem checked={checked} onCheckedChange={onCheckedChange} className={item}>
      <DropdownMenu.ItemIndicator className="absolute start-2 flex [&_svg]:size-(--yk-size-icon-sm)">
        <Check aria-hidden />
      </DropdownMenu.ItemIndicator>
      {children}
    </DropdownMenu.CheckboxItem>
  );
}

export interface MenuRadioGroupProps {
  readonly value: string;
  readonly onValueChange: (value: string) => void;
  readonly children: ReactNode;
}

/** One-of-many items (e.g. notification level). */
export function MenuRadioGroup({ value, onValueChange, children }: MenuRadioGroupProps) {
  return (
    <DropdownMenu.RadioGroup value={value} onValueChange={onValueChange}>
      {children}
    </DropdownMenu.RadioGroup>
  );
}

export function MenuRadioItem({
  value,
  children,
}: {
  readonly value: string;
  readonly children: ReactNode;
}) {
  return (
    <DropdownMenu.RadioItem value={value} className={item}>
      <DropdownMenu.ItemIndicator className="absolute start-2 flex [&_svg]:size-(--yk-size-icon-md)">
        <Dot aria-hidden />
      </DropdownMenu.ItemIndicator>
      {children}
    </DropdownMenu.RadioItem>
  );
}

export function MenuSeparator() {
  return <DropdownMenu.Separator className="my-1 h-px bg-line" />;
}
