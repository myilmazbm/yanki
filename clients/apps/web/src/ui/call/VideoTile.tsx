/**
 * One participant's (or one screen share's) tile. The caller owns the `<video>` element and its
 * stream; the kit never touches either. The element stays mounted when the video is off (it is
 * hidden, so the caller's ref and `srcObject` survive), and the tile's size comes from its box,
 * not from the video: nothing moves when video starts or stops.
 */
import { initials } from '@yanki/i18n';
import { AudioLines, MicOff, Pin, ScreenShare, SignalLow, WifiOff } from 'lucide-react';
import type { ReactNode } from 'react';
import { cx, useLocale, useT } from '../index.ts';
import './call.css';
import { callMessages } from './messages.ts';

export type ConnectionQuality = 'good' | 'poor' | 'lost';

export interface VideoTileProps {
  /** The participant's display name. */
  readonly name: string;
  /** The person's own tile: "(you)" is added to the name. */
  readonly self?: boolean;
  /** Whether the video is shown; otherwise the person's initials are. */
  readonly videoOn: boolean;
  /**
   * The caller's `<video>` element (`autoPlay`, `playsInline`, `muted` for one's own camera). It
   * is laid over the whole tile and cropped to fill it (a screen share is fitted, not cropped).
   */
  readonly children?: ReactNode;
  /** `screen`: a shared screen (named "Screen: <name>", fitted, never mirrored by the kit). */
  readonly variant?: 'camera' | 'screen';
  /** The participant's microphone is off. */
  readonly muted?: boolean;
  /** The participant is speaking now (a ring and a sound mark; not read aloud). */
  readonly speaking?: boolean;
  readonly pinned?: boolean;
  /** Shown only when not good. */
  readonly quality?: ConnectionQuality;
  /** The host's actions: a `Menu` with its trigger (an `IconButton`). */
  readonly menu?: ReactNode;
  /**
   * Fill the parent box (the speaker view's large tile, whose box the grid sizes) instead of
   * keeping 16:9 at the parent's width.
   */
  readonly fill?: boolean;
  readonly className?: string;
}

/**
 * A group named by the person; the marks (microphone off, pinned, weak connection) are read as
 * text inside it. Speaking is drawn, not read: it changes too often to be spoken.
 */
export function VideoTile({
  name,
  self = false,
  videoOn,
  children,
  variant = 'camera',
  muted = false,
  speaking = false,
  pinned = false,
  quality = 'good',
  menu,
  fill = false,
  className,
}: VideoTileProps) {
  const t = useT(callMessages);
  const locale = useLocale();
  const shownName = self ? t('you', { name }) : name;
  const title = variant === 'screen' ? t('screenOf', { name: shownName }) : shownName;
  const marks = [
    muted ? t('mutedMark') : null,
    pinned ? t('pinnedMark') : null,
    quality === 'poor' ? t('qualityPoor') : quality === 'lost' ? t('qualityLost') : null,
  ].filter((mark) => mark !== null);
  return (
    <div
      role="group"
      aria-label={title}
      data-speaking={speaking ? '' : undefined}
      className={cx(
        'yc:@container yc:relative yc:overflow-hidden yc:rounded-lg yc:border yc:border-line yc:bg-sunken yc:text-fg',
        fill ? 'yc:size-full' : 'yc:aspect-video yc:w-full',
        className,
      )}
    >
      {/* The caller's video: hidden while off (not removed), and not for screen readers. */}
      <div
        aria-hidden
        className={cx(
          'yc:absolute yc:inset-0 yc:[&>video]:size-full',
          variant === 'screen' ? 'yc:[&>video]:object-contain' : 'yc:[&>video]:object-cover',
          videoOn ? null : 'yc:invisible',
        )}
      >
        {children}
      </div>
      {videoOn ? null : (
        <div
          aria-hidden
          className="yc:absolute yc:inset-0 yc:flex yc:items-center yc:justify-center"
        >
          <span className="yc:flex yc:aspect-square yc:h-2/5 yc:items-center yc:justify-center yc:rounded-full yc:border yc:border-transparent yc:bg-selected yc:text-md yc:font-semibold yc:text-accent-fg yc:select-none yc:@xs:text-xl yc:@md:text-2xl">
            {initials(name, locale)}
          </span>
        </div>
      )}
      {/* The speaking ring, over the video. A leaf of its own: high contrast keeps its system
          colour only with forced-color-adjust none, which must not reach the tile's text. */}
      {speaking ? (
        <span
          aria-hidden
          className="yc:pointer-events-none yc:absolute yc:inset-0 yc:rounded-lg yc:border-4 yc:border-accent yc:forced-colors:border-[Highlight] yc:forced-colors:forced-color-adjust-none"
        />
      ) : null}
      {/* A lost connection is said in words beside its icon; drawn only: `marks` below is what a
          screen reader reads. It leaves the menu's corner free and wraps on a small tile. */}
      {quality === 'good' ? null : (
        <div
          aria-hidden
          className={cx(
            'yc:pointer-events-none yc:absolute yc:start-2 yc:top-2 yc:flex',
            menu === undefined ? 'yc:end-2' : 'yc:end-12',
          )}
        >
          <span className="yc:flex yc:min-w-0 yc:items-center yc:gap-1 yc:rounded-md yc:border yc:border-line yc:bg-surface yc:p-1 yc:text-xs yc:text-danger-fg yc:[&_svg]:size-(--yk-size-icon-sm) yc:[&_svg]:shrink-0">
            {quality === 'lost' ? <WifiOff /> : <SignalLow />}
            {quality === 'lost' ? <span data-lost-mark>{t('qualityLost')}</span> : null}
          </span>
        </div>
      )}
      {menu === undefined ? null : (
        <div className="yc:absolute yc:end-2 yc:top-2 yc:rounded-md yc:bg-surface">{menu}</div>
      )}
      <div className="yc:absolute yc:inset-x-2 yc:bottom-2 yc:flex">
        <div className="yc:flex yc:max-w-full yc:min-w-0 yc:items-center yc:gap-1 yc:rounded-md yc:border yc:border-line yc:bg-surface yc:px-2 yc:py-0.5 yc:text-sm yc:[&_svg]:size-(--yk-size-icon-sm) yc:[&_svg]:shrink-0">
          {pinned ? <Pin aria-hidden /> : null}
          {variant === 'screen' ? <ScreenShare aria-hidden /> : null}
          {speaking ? <AudioLines aria-hidden className="yc:text-accent-fg" /> : null}
          <span aria-hidden className="yc:truncate">
            {title}
          </span>
          {muted ? <MicOff aria-hidden className="yc:text-danger-fg" /> : null}
          {marks.length === 0 ? null : <span className="yc:sr-only">{marks.join(', ')}</span>}
        </div>
      </div>
    </div>
  );
}
