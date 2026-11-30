import { Banner, Button, useT } from '../ui/index.ts';
import { useChunkFailure } from './chunks.ts';
import { shellMessages } from './messages.ts';

/** Offers a reload after a lazy chunk failed to load. */
export function ReloadPrompt() {
  const t = useT(shellMessages);
  if (!useChunkFailure()) return null;
  return (
    <Banner
      tone="warning"
      className="m-2"
      action={
        <Button
          size="sm"
          className="enabled:border-line-strong"
          onClick={() => {
            window.location.reload();
          }}
        >
          {t('reload')}
        </Button>
      }
    >
      {t('chunkFailed')}
    </Banner>
  );
}
