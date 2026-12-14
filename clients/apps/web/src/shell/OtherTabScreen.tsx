import { brand } from '@yanki/tokens';
import { useEffect, useRef } from 'react';
import { MEETING_LINK_KEY } from '../platform/meetingLink.ts';
import { Button, Logo, useT } from '../ui/index.ts';
import { requestShellFocus } from './focus.ts';
import { shellMessages } from './messages.ts';

export interface OtherTabScreenProps {
  /** "Use here": take the store over from the other tab. */
  readonly onUseHere: () => void;
  /** The takeover is running: the button says so and does nothing more. */
  readonly busy?: boolean;
}

/**
 * "Yankı is open in another tab" (T13: one active tab in M3). Shown by the data layer's shell gate
 * in place of the shell while another tab holds the local store. It takes focus when it appears,
 * so keyboard and screen reader users land on its heading rather than on a removed element. A
 * meeting's link opened into this tab waits here (P43 c): one sentence says so, and it opens when
 * the person takes the app over; nothing is taken over without them. (Only a signed-in tab shows
 * this screen: the browser keeps the site's data then, so the tab's storage is read unguarded.)
 */
export function OtherTabScreen({ onUseHere, busy = false }: OtherTabScreenProps) {
  const t = useT(shellMessages);
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => {
    heading.current?.focus();
  }, []);
  return (
    <main className="flex min-h-dvh items-center justify-center bg-canvas p-4 text-fg">
      <div className="flex w-full max-w-(--yk-layout-dialog-sm) flex-col items-center gap-4 rounded-xl border border-line bg-surface p-6 text-center shadow-popover">
        <Logo decorative className="size-(--yk-size-control-lg)" />
        <h1 ref={heading} tabIndex={-1} className="text-xl font-semibold">
          {t('otherTabTitle', { product: brand.name })}
        </h1>
        <p className="text-md text-fg-muted">{t('otherTabBody', { product: brand.name })}</p>
        {sessionStorage.getItem(MEETING_LINK_KEY) !== null ? (
          <p className="text-md">{t('meetingWaiting')}</p>
        ) : null}
        <Button
          variant="primary"
          aria-disabled={busy}
          className="aria-disabled:opacity-60"
          onClick={() => {
            if (busy) return;
            // The shell replaces this screen when the takeover succeeds: it takes the focus over.
            requestShellFocus();
            onUseHere();
          }}
        >
          {busy ? t('takingOver') : t('useHere')}
        </Button>
      </div>
    </main>
  );
}
