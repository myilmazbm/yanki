import { initials } from '@yanki/i18n';
import { cx } from './cx.ts';
import { uiMessages } from './messages.ts';
import { useLocale, useT } from './preferences.ts';

export type Presence = 'online' | 'offline';
export type AvatarSize = 'sm' | 'md' | 'lg';

export interface AvatarProps {
  /** Display name; its initials are drawn. */
  readonly name: string;
  readonly size?: AvatarSize;
  readonly presence?: Presence;
  /**
   * The name is already written next to the avatar (list rows, message headers): the avatar is
   * hidden from screen readers and only the presence is read. Default true.
   */
  readonly decorative?: boolean;
  readonly className?: string;
}

const sizes: Record<AvatarSize, string> = {
  sm: 'size-(--yk-size-avatar-sm) text-xs',
  md: 'size-(--yk-size-avatar-md) text-sm',
  lg: 'size-(--yk-size-avatar-lg) text-md',
};

/**
 * Initials in a circle, with an optional presence mark. Presence is not told by colour alone: online
 * is a filled dot, offline a ring, and the state is read as text.
 */
export function Avatar({ name, size = 'md', presence, decorative = true, className }: AvatarProps) {
  const locale = useLocale();
  const t = useT(uiMessages);
  const presenceText =
    presence === undefined
      ? undefined
      : t(presence === 'online' ? 'presenceOnline' : 'presenceOffline');
  return (
    <span className={cx('relative inline-flex shrink-0', className)}>
      <span
        {...(decorative
          ? { 'aria-hidden': true }
          : {
              role: 'img',
              'aria-label': presenceText === undefined ? name : `${name}, ${presenceText}`,
            })}
        className={cx(
          'inline-flex items-center justify-center rounded-full border border-transparent bg-selected font-semibold text-accent-fg select-none',
          sizes[size],
        )}
      >
        {initials(name, locale)}
      </span>
      {presence === undefined ? null : (
        <span
          aria-hidden
          className={cx(
            // High contrast replaces fills; system colours keep the dot and the ring apart there.
            'absolute -end-0.5 -bottom-0.5 size-2.5 rounded-full border-2 forced-colors:forced-color-adjust-none',
            presence === 'online'
              ? 'border-surface bg-success forced-colors:border-[Canvas] forced-colors:bg-[CanvasText]'
              : 'border-fg-muted bg-surface forced-colors:border-[CanvasText] forced-colors:bg-[Canvas]',
          )}
        />
      )}
      {decorative && presenceText !== undefined ? (
        <span className="sr-only">{presenceText}</span>
      ) : null}
    </span>
  );
}
