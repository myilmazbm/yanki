import { useMessages } from '../platform/i18n.tsx';
import { useChunkFailure } from './chunks.ts';
import { shellMessages } from './i18n.ts';

/** Offers a reload after a lazy chunk failed to load. */
export function ReloadPrompt() {
  const t = useMessages(shellMessages);
  if (!useChunkFailure()) return null;
  return (
    <div
      role="alert"
      className="flex items-center gap-3 bg-amber-100 px-4 py-2 text-sm text-amber-900 dark:bg-amber-900 dark:text-amber-100"
    >
      <span>{t.chunkFailed}</span>
      <button
        type="button"
        onClick={() => {
          window.location.reload();
        }}
        className="rounded border border-current px-2 py-0.5 font-medium"
      >
        {t.reload}
      </button>
    </div>
  );
}
