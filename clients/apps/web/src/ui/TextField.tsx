import { useId } from 'react';
import type { ComponentPropsWithRef } from 'react';
import { cx } from './cx.ts';

export interface TextFieldProps extends Omit<ComponentPropsWithRef<'input'>, 'id' | 'size'> {
  /** Visible label; with `hideLabel` it stays the field's accessible name only. */
  readonly label: string;
  readonly hideLabel?: boolean;
  /** Help under the field, read with it. */
  readonly hint?: string;
  /** Error under the field; marks it invalid. */
  readonly error?: string;
}

/** Single-line text input with its label, hint and error wired for screen readers. */
export function TextField({
  label,
  hideLabel = false,
  hint,
  error,
  className,
  ...input
}: TextFieldProps) {
  const id = useId();
  const hintId = hint === undefined ? undefined : `${id}-hint`;
  const errorId = error === undefined ? undefined : `${id}-error`;
  const describedBy = [hintId, errorId].filter((part) => part !== undefined).join(' ');
  return (
    <div className={cx('flex flex-col gap-1', className)}>
      <label htmlFor={id} className={hideLabel ? 'sr-only' : 'text-sm font-semibold text-fg'}>
        {label}
      </label>
      <input
        id={id}
        aria-invalid={error === undefined ? undefined : true}
        {...(describedBy === '' ? {} : { 'aria-describedby': describedBy })}
        className="h-(--yk-size-control-md) w-full min-w-0 rounded-md border border-line-strong bg-surface px-2 text-md text-fg placeholder:text-fg-muted aria-invalid:border-danger disabled:cursor-not-allowed disabled:opacity-60"
        {...input}
      />
      {hint === undefined ? null : (
        <p id={hintId} className="text-sm text-fg-muted">
          {hint}
        </p>
      )}
      {error === undefined ? null : (
        <p id={errorId} className="text-sm text-danger-fg">
          {error}
        </p>
      )}
    </div>
  );
}
