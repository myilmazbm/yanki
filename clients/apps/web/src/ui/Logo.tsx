import { brand } from '@yanki/tokens';
import type { LogoShape } from '@yanki/tokens';
import { cx } from './cx.ts';

const role = (value: LogoShape['fill']): string =>
  value === 'accent'
    ? 'var(--color-accent)'
    : value === 'fgOnAccent'
      ? 'var(--color-fg-on-accent)'
      : 'none';

export interface LogoProps {
  /** Default: the size of the surrounding text's icons. */
  readonly className?: string;
  /** Next to the product name already written: hidden from screen readers. */
  readonly decorative?: boolean;
}

/** The product logo from `@yanki/tokens` (`src/brand.ts`), in the theme's accent colours. */
export function Logo({ className, decorative = false }: LogoProps) {
  return (
    <svg
      viewBox={brand.logo.viewBox}
      className={cx('size-(--yk-size-avatar-md) shrink-0', className)}
      {...(decorative ? { 'aria-hidden': true } : { role: 'img', 'aria-label': brand.name })}
    >
      {brand.logo.shapes.map((shape) => (
        <path
          key={shape.d}
          d={shape.d}
          fill={role(shape.fill)}
          stroke={role(shape.stroke)}
          {...(shape.strokeWidth === undefined
            ? {}
            : { strokeWidth: shape.strokeWidth, strokeLinecap: 'round' as const })}
        />
      ))}
    </svg>
  );
}
