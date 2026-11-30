import type { ComponentPropsWithRef, ReactElement } from 'react';
import { cx } from './cx.ts';
import { Tooltip } from './Tooltip.tsx';

export type ButtonVariant = 'primary' | 'secondary' | 'ghost' | 'danger';
export type ButtonSize = 'sm' | 'md';

export interface ButtonProps extends ComponentPropsWithRef<'button'> {
  readonly variant?: ButtonVariant;
  readonly size?: ButtonSize;
}

// Every button has a border; its colour belongs to the variant (a colour in the base would compete
// with the variant's). A transparent border becomes visible under Windows high contrast, where
// backgrounds are replaced: the button keeps its outline there.
const base =
  'inline-flex shrink-0 items-center justify-center gap-2 rounded-md border font-semibold whitespace-nowrap select-none transition-colors duration-(--yk-duration-fast) ease-standard disabled:cursor-not-allowed disabled:opacity-60';

const variants: Record<ButtonVariant, string> = {
  primary:
    'border-transparent bg-accent text-fg-on-accent enabled:hover:bg-accent-hover enabled:active:bg-accent-active',
  secondary: 'border-line-strong bg-surface text-fg enabled:hover:bg-hover',
  ghost: 'border-transparent bg-transparent text-fg enabled:hover:bg-hover',
  danger:
    'border-transparent bg-danger text-fg-on-danger enabled:hover:bg-danger-hover enabled:active:bg-danger-hover',
};

const sizes: Record<ButtonSize, string> = {
  sm: 'h-(--yk-size-control-sm) px-2 text-sm',
  md: 'h-(--yk-size-control-md) px-3 text-md',
};

/** Text button. `type` defaults to `button`; pass `submit` inside forms. */
export function Button({
  variant = 'secondary',
  size = 'md',
  type = 'button',
  className,
  ...rest
}: ButtonProps) {
  return (
    <button type={type} className={cx(base, variants[variant], sizes[size], className)} {...rest} />
  );
}

export interface IconButtonProps extends Omit<ButtonProps, 'children' | 'aria-label'> {
  /** Accessible name, also shown as the tooltip. */
  readonly label: string;
  /** One icon, e.g. `<X aria-hidden />` from lucide-react (import each icon by name). */
  readonly icon: ReactElement;
  /** Show the label as a tooltip on hover and focus. Default true. */
  readonly tooltip?: boolean;
}

const iconSizes: Record<ButtonSize, string> = {
  sm: 'size-(--yk-size-control-sm) [&_svg]:size-(--yk-size-icon-sm)',
  md: 'size-(--yk-size-control-md) [&_svg]:size-(--yk-size-icon-md)',
};

interface TooltipTargetProps extends ComponentPropsWithRef<'button'> {
  /** The caller's own description, if any. */
  readonly describedBy: string | undefined;
}

/**
 * The button under an icon button's tooltip. Radix adds the open tooltip to the trigger's
 * `aria-describedby`; that tooltip repeats the button's name, so screen readers would read the
 * label twice. Only the caller's own description is kept.
 */
function TooltipTarget({ describedBy, ...props }: TooltipTargetProps) {
  return <button {...props} type={props.type ?? 'button'} aria-describedby={describedBy} />;
}

/** Square button with an icon only. The label is its name for screen readers and the tooltip. */
export function IconButton({
  label,
  icon,
  tooltip = true,
  variant = 'ghost',
  size = 'md',
  type = 'button',
  className,
  'aria-describedby': describedBy,
  ...rest
}: IconButtonProps) {
  const classes = cx(base, variants[variant], iconSizes[size], 'px-0', className);
  if (!tooltip) {
    return (
      <button
        type={type}
        aria-label={label}
        aria-describedby={describedBy}
        className={classes}
        {...rest}
      >
        {icon}
      </button>
    );
  }
  return (
    <Tooltip content={label}>
      <TooltipTarget
        type={type}
        aria-label={label}
        describedBy={describedBy}
        className={classes}
        {...rest}
      >
        {icon}
      </TooltipTarget>
    </Tooltip>
  );
}
