import { Banner, Button, useT } from '../ui/index.ts';
import { useVersionChanged } from './chunks.ts';
import { shellMessages } from './messages.ts';

/**
 * Offers a reload once a lazy part that failed to load proved that a new version was published
 * (`chunks.ts`); a part the network did not bring never shows it.
 */
export function ReloadPrompt() {
  const t = useT(shellMessages);
  if (!useVersionChanged()) return null;
  return (
    <Banner
      tone="warning"
      className="m-2"
      action={
        <Button
          size="sm"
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
