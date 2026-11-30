import { LoaderCircle } from 'lucide-react';
import { cx } from './cx.ts';
import { uiMessages } from './messages.ts';
import { useT } from './preferences.ts';

export interface SpinnerProps {
  /** What is loading; read once by screen readers. Default "Loading". */
  readonly label?: string;
  readonly size?: 'sm' | 'md';
  readonly className?: string;
}

/** Busy indicator. It stops turning when reduced motion is requested; the label stays. */
export function Spinner({ label, size = 'md', className }: SpinnerProps) {
  const t = useT(uiMessages);
  return (
    <span role="status" className={cx('inline-flex items-center text-fg-muted', className)}>
      <LoaderCircle
        aria-hidden
        className={cx(
          'animate-spin',
          size === 'sm' ? 'size-(--yk-size-icon-sm)' : 'size-(--yk-size-icon-md)',
        )}
      />
      <span className="sr-only">{label ?? t('loading')}</span>
    </span>
  );
}
