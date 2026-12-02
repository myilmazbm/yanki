import { useId } from 'react';
import { cx } from './cx.ts';

export interface SwitchProps {
  readonly label: string;
  readonly description?: string;
  readonly checked: boolean;
  readonly onCheckedChange: (checked: boolean) => void;
  readonly disabled?: boolean;
  readonly className?: string;
}

/**
 * On/off setting that takes effect at once (notifications). A native checkbox with the switch
 * role: Space toggles it, screen readers say "on"/"off". The thumb's position, not its colour,
 * shows the state.
 */
export function Switch({
  label,
  description,
  checked,
  onCheckedChange,
  disabled = false,
  className,
}: SwitchProps) {
  const id = useId();
  const descriptionId = description === undefined ? undefined : `${id}-description`;
  return (
    <div className={cx('flex items-start justify-between gap-4', className)}>
      {/* The name is the label alone; the description is read once, as the description. */}
      <div className="flex flex-col text-md text-fg">
        <label htmlFor={id}>{label}</label>
        {description === undefined ? null : (
          <span id={descriptionId} className="text-sm text-fg-muted">
            {description}
          </span>
        )}
      </div>
      <input
        id={id}
        type="checkbox"
        role="switch"
        checked={checked}
        disabled={disabled}
        onChange={(event) => {
          onCheckedChange(event.currentTarget.checked);
        }}
        {...(descriptionId === undefined ? {} : { 'aria-describedby': descriptionId })}
        className={cx(
          // Track with a thumb drawn by its background; the thumb moves to the end when on.
          'relative h-5 w-9 shrink-0 cursor-pointer appearance-none rounded-full border border-line-strong bg-surface transition-colors duration-(--yk-duration-fast)',
          "before:absolute before:top-0.5 before:start-0.5 before:size-3.5 before:rounded-full before:bg-fg-muted before:transition-transform before:duration-(--yk-duration-fast) before:content-['']",
          'checked:border-accent checked:bg-accent checked:before:translate-x-4 checked:before:bg-fg-on-accent',
          'disabled:cursor-not-allowed disabled:opacity-60',
          'forced-colors:before:bg-[CanvasText] forced-colors:checked:before:bg-[HighlightText] forced-colors:checked:bg-[Highlight] forced-colors:forced-color-adjust-none',
        )}
      />
    </div>
  );
}
