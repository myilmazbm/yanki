import { X } from 'lucide-react';
import { Dialog as RadixDialog } from 'radix-ui';
import { useRef } from 'react';
import type { ReactElement, ReactNode } from 'react';
import { IconButton } from './Button.tsx';
import { cx } from './cx.ts';
import { returnTargetFor } from './focus-return.ts';
import { uiMessages } from './messages.ts';
import { useT } from './preferences.ts';

/** A field that takes typed text, enabled and editable (not a checkbox, radio, button...). */
const TEXT_ENTRY = [
  'input:not([type]):not([disabled]):not([readonly])',
  ...['text', 'search', 'email', 'url', 'tel', 'number', 'password'].map(
    (type) => `input[type="${type}"]:not([disabled]):not([readonly])`,
  ),
  'textarea:not([disabled]):not([readonly])',
  '[contenteditable="true"]',
].join(', ');

export interface DialogProps {
  readonly open: boolean;
  readonly onOpenChange: (open: boolean) => void;
  /** Heading and accessible name of the dialog. */
  readonly title: string;
  /** One sentence under the title, read when the dialog opens. */
  readonly description?: string;
  readonly size?: 'sm' | 'md';
  readonly children: ReactNode;
  /** Buttons at the bottom; wrap a cancel button in `DialogClose`. */
  readonly footer?: ReactNode;
  /** The button that opens it, when there is one; otherwise open it through `open`. */
  readonly trigger?: ReactElement;
}

/**
 * Modal dialog (Radix): focus moves in (to the first text field when the dialog has one, else to
 * the first tabbable element) and is trapped, Escape and the close button close it,
 * focus returns to what had it before opening (the trigger, the control that set `open`, or the
 * button of the menu whose item opened it), the page behind is hidden from screen readers.
 */
export function Dialog({
  open,
  onOpenChange,
  title,
  description,
  size = 'sm',
  children,
  footer,
  trigger,
}: DialogProps) {
  const t = useT(uiMessages);
  // Radix returns focus to its own Trigger only; a dialog opened from elsewhere returns it here.
  // Opened from a menu item, which is gone when the dialog closes: back to the menu's button.
  const returnFocus = useRef<ReturnType<typeof returnTargetFor> | null>(null);
  const content = useRef<HTMLDivElement>(null);
  return (
    <RadixDialog.Root open={open} onOpenChange={onOpenChange}>
      {trigger === undefined ? null : <RadixDialog.Trigger asChild>{trigger}</RadixDialog.Trigger>}
      <RadixDialog.Portal>
        <RadixDialog.Overlay className="fixed inset-0 z-(--yk-z-dialog) bg-overlay data-[state=open]:animate-fade-in" />
        <RadixDialog.Content
          ref={content}
          {...(description === undefined ? { 'aria-describedby': undefined } : {})}
          onOpenAutoFocus={(event) => {
            returnFocus.current = returnTargetFor(document.activeElement);
            // Radix focuses the first tabbable element, which is the close button in the header.
            // A dialog with a text field is opened to type into it: the first one takes the focus.
            const field = content.current?.querySelector<HTMLElement>(TEXT_ENTRY);
            if (field === null || field === undefined) return;
            event.preventDefault();
            field.focus();
          }}
          onCloseAutoFocus={(event) => {
            const recorded = returnFocus.current;
            returnFocus.current = null;
            const target =
              recorded?.target?.isConnected === true
                ? recorded.target
                : recorded?.fallback?.isConnected === true
                  ? recorded.fallback
                  : null;
            if (target === null) return;
            event.preventDefault();
            target.focus();
          }}
          className={cx(
            'fixed top-1/2 left-1/2 z-(--yk-z-dialog) flex max-h-[85vh] w-[calc(100vw-2rem)] -translate-x-1/2 -translate-y-1/2 flex-col gap-3 overflow-auto rounded-lg border border-line bg-raised p-4 text-fg shadow-dialog data-[state=open]:animate-pop-in',
            size === 'sm' ? 'max-w-(--yk-layout-dialog-sm)' : 'max-w-(--yk-layout-dialog-md)',
          )}
        >
          <div className="flex items-start justify-between gap-2">
            <RadixDialog.Title className="text-lg font-semibold">{title}</RadixDialog.Title>
            <RadixDialog.Close asChild>
              <IconButton label={t('close')} icon={<X aria-hidden />} size="sm" tooltip={false} />
            </RadixDialog.Close>
          </div>
          {description === undefined ? null : (
            <RadixDialog.Description className="text-md text-fg-muted">
              {description}
            </RadixDialog.Description>
          )}
          <div className="min-h-0">{children}</div>
          {footer === undefined ? null : (
            <div className="flex flex-wrap justify-end gap-2 pt-2">{footer}</div>
          )}
        </RadixDialog.Content>
      </RadixDialog.Portal>
    </RadixDialog.Root>
  );
}

/** Closes the surrounding dialog when its child (a button) is activated. */
export function DialogClose({ children }: { readonly children: ReactElement }) {
  return <RadixDialog.Close asChild>{children}</RadixDialog.Close>;
}
