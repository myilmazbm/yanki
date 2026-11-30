import { brand } from '@yanki/tokens';
import { Logo, Spinner, useT } from '../ui/index.ts';
import { shellMessages } from './messages.ts';

/** Shown while the session is checked and the sign-in steps run, once that takes a moment. */
export function AppPending() {
  const t = useT(shellMessages);
  return (
    <div className="flex min-h-dvh flex-col items-center justify-center gap-4 bg-canvas text-fg">
      <Logo decorative className="size-(--yk-size-control-lg)" />
      <Spinner label={t('opening', { product: brand.name })} />
    </div>
  );
}
