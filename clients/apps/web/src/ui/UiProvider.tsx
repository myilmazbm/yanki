import { initLocale } from '@yanki/i18n/web';
import { initTheme } from '@yanki/tokens/web';
import type { ReactNode } from 'react';
import { mountAnnouncer } from './announcer.ts';
import { TooltipProvider } from './Tooltip.tsx';

/**
 * Prepares the page before the first render: applies the stored or system theme and language
 * (`<html data-theme>`, `<html lang>`) and creates the screen reader live regions. Call once in
 * `main.tsx`, before `createRoot(...).render`.
 */
export function initUi(): void {
  initTheme();
  initLocale();
  mountAnnouncer();
}

/** Context the kit's components need (tooltip timing). Wraps the whole app once. */
export function UiProvider({ children }: { readonly children: ReactNode }) {
  return <TooltipProvider>{children}</TooltipProvider>;
}
