import { useT } from '../ui/index.ts';
import { dataMessages } from './messages.ts';

/**
 * Where a name is drawn before the directory answered (`useDirectoryUser` is still `undefined`): a
 * quiet bar, not a word that reads like a name and then changes; screen readers hear that the
 * name is loading. A user the directory does not know is not this case: it keeps its word.
 */
export function NamePlaceholder() {
  const t = useT(dataMessages);
  return (
    <span className="inline-flex max-w-full align-middle">
      <span
        aria-hidden
        className="inline-block h-[0.75em] w-24 max-w-full rounded-sm bg-line forced-colors:bg-[GrayText] forced-colors:forced-color-adjust-none"
      />
      <span className="sr-only">{t('userPending')}</span>
    </span>
  );
}
