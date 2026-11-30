import { useMessages } from '../platform/i18n.tsx';
import { useConnectionState } from './connection.ts';
import { shellMessages } from './i18n.ts';

/** Says when the app is not connected; silent (but present for screen readers) when it is. */
export function ConnectionStatus() {
  const t = useMessages(shellMessages);
  const state = useConnectionState();
  return (
    <p role="status" className="text-sm">
      {state === 'connecting' && (
        <span className="rounded bg-amber-100 px-2 py-0.5 text-amber-900 dark:bg-amber-900 dark:text-amber-100">
          {t.connecting}
        </span>
      )}
      {state === 'offline' && (
        <span className="rounded bg-neutral-200 px-2 py-0.5 text-neutral-800 dark:bg-neutral-700 dark:text-neutral-100">
          {t.offline}
        </span>
      )}
    </p>
  );
}
