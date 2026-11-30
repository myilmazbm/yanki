import { LoaderCircle, WifiOff } from 'lucide-react';
import { useConnectionState } from '../platform/connection.ts';
import { useT } from '../ui/index.ts';
import { shellMessages } from './messages.ts';

/**
 * Says when the app is not connected; empty (but present, so a change is read) when it is. The
 * state has an icon and a text, not only a colour.
 */
export function ConnectionStatus() {
  const t = useT(shellMessages);
  const state = useConnectionState();
  return (
    <p role="status" className="flex min-w-0 items-center text-sm">
      {state === 'online' ? null : (
        <span className="inline-flex min-w-0 items-center gap-1.5 rounded-full border border-line bg-sunken px-2.5 py-0.5 text-fg [&_svg]:size-(--yk-size-icon-sm) [&_svg]:shrink-0">
          {state === 'connecting' ? (
            <LoaderCircle aria-hidden className="animate-spin text-fg-muted" />
          ) : (
            <WifiOff aria-hidden className="text-warning" />
          )}
          <span className="truncate">
            {state === 'connecting' ? t('connecting') : t('offline')}
          </span>
        </span>
      )}
    </p>
  );
}
