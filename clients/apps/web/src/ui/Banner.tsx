import { CircleAlert, Info, TriangleAlert, X } from 'lucide-react';
import type { ReactNode } from 'react';
import { IconButton } from './Button.tsx';
import { cx } from './cx.ts';
import { uiMessages } from './messages.ts';
import { useT } from './preferences.ts';

export type BannerTone = 'info' | 'warning' | 'danger';

export interface BannerProps {
  readonly tone?: BannerTone;
  readonly title?: string;
  readonly children: ReactNode;
  /** A button (e.g. "Retry", "Use here"). */
  readonly action?: ReactNode;
  readonly onDismiss?: () => void;
  readonly className?: string;
  /** No live role: the caller announces the text itself (`announce`), once and in its own tone. */
  readonly quiet?: boolean;
}

const tones: Record<BannerTone, { readonly bar: string; readonly icon: ReactNode }> = {
  info: { bar: 'border-s-accent', icon: <Info aria-hidden className="text-accent-fg" /> },
  warning: { bar: 'border-s-warning', icon: <TriangleAlert aria-hidden className="text-fg" /> },
  danger: { bar: 'border-s-danger', icon: <CircleAlert aria-hidden className="text-danger-fg" /> },
};

/**
 * Inline message (connection lost, sign-in error, "open in another tab"). The tone has its own
 * icon, not only a colour. A danger banner is an alert (read at once when it appears); the
 * others are status messages. Render it when the condition starts: content already present on
 * page load is not announced.
 */
export function Banner({
  tone = 'info',
  title,
  children,
  action,
  onDismiss,
  className,
  quiet = false,
}: BannerProps) {
  const t = useT(uiMessages);
  return (
    <div
      role={quiet ? undefined : tone === 'danger' ? 'alert' : 'status'}
      className={cx(
        'flex items-start gap-3 rounded-md border border-s-4 border-line bg-surface p-3 text-md text-fg [&>svg]:mt-0.5 [&>svg]:size-(--yk-size-icon-md) [&>svg]:shrink-0',
        tones[tone].bar,
        className,
      )}
    >
      {tones[tone].icon}
      <div className="flex min-w-0 flex-1 flex-col gap-1">
        {title === undefined ? null : <p className="font-semibold">{title}</p>}
        <div>{children}</div>
        {action === undefined ? null : <div className="pt-1">{action}</div>}
      </div>
      {onDismiss === undefined ? null : (
        <IconButton
          label={t('dismiss')}
          icon={<X aria-hidden />}
          size="sm"
          tooltip={false}
          onClick={onDismiss}
        />
      )}
    </div>
  );
}
