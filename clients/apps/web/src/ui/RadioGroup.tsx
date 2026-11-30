import { useId } from 'react';
import { cx } from './cx.ts';

export interface RadioOption<V extends string> {
  readonly value: V;
  readonly label: string;
  readonly description?: string;
}

export interface RadioGroupProps<V extends string> {
  /** Question the group answers ("Theme"); the group's accessible name. */
  readonly legend: string;
  readonly value: V;
  readonly onValueChange: (value: V) => void;
  readonly options: readonly RadioOption<V>[];
  readonly className?: string;
}

/**
 * One-of-many choice on native radio inputs (settings: language, theme): arrow keys, form
 * semantics and high contrast come from the browser.
 */
export function RadioGroup<V extends string>({
  legend,
  value,
  onValueChange,
  options,
  className,
}: RadioGroupProps<V>) {
  const name = useId();
  return (
    <fieldset className={cx('flex flex-col gap-2', className)}>
      <legend className="mb-1 text-sm font-semibold text-fg">{legend}</legend>
      {options.map((option) => {
        const descriptionId =
          option.description === undefined ? undefined : `${name}-${option.value}`;
        return (
          <label
            key={option.value}
            className="flex cursor-pointer items-start gap-2 text-md text-fg"
          >
            <input
              type="radio"
              name={name}
              value={option.value}
              checked={option.value === value}
              onChange={() => {
                onValueChange(option.value);
              }}
              {...(descriptionId === undefined ? {} : { 'aria-describedby': descriptionId })}
              className="mt-0.5 size-(--yk-size-icon-sm) shrink-0 accent-accent"
            />
            <span className="flex flex-col">
              <span>{option.label}</span>
              {option.description === undefined ? null : (
                <span id={descriptionId} className="text-sm text-fg-muted">
                  {option.description}
                </span>
              )}
            </span>
          </label>
        );
      })}
    </fieldset>
  );
}
