import { cx } from './cx.ts';
import { useFormatters } from './preferences.ts';

export interface BadgeProps {
  readonly count: number;
  /** What the number means, read instead of it ("3 unread messages"). */
  readonly label: string;
  /** Larger counts show as `max+`. Default 99. */
  readonly max?: number;
  /** `accent` draws attention (mentions); `neutral` is quieter (unread in a muted chat). */
  readonly tone?: 'accent' | 'neutral';
  readonly className?: string;
}

/** Small count (unread, mentions). Screen readers read `label`, not the drawn number. */
export function Badge({ count, label, max = 99, tone = 'accent', className }: BadgeProps) {
  const format = useFormatters();
  const text = count > max ? `${format.number(max)}+` : format.number(count);
  return (
    <span
      className={cx(
        'inline-flex h-5 min-w-5 items-center justify-center rounded-full border border-transparent px-1.5 text-xs font-semibold',
        tone === 'accent' ? 'bg-accent text-fg-on-accent' : 'bg-sunken text-fg',
        className,
      )}
    >
      <span aria-hidden>{text}</span>
      <span className="sr-only">{label}</span>
    </span>
  );
}
