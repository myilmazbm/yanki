import { RouterProvider } from '@tanstack/react-router';
import { StrictMode } from 'react';
import { LocaleProvider } from '../platform/i18n.tsx';
import type { Locale } from '../platform/locale.ts';
import { ServicesProvider } from '../platform/services.tsx';
import type { AppServices } from '../platform/services.tsx';
import type { AppRouter } from './router.ts';

export function App({
  services,
  locale,
  router,
}: {
  services: AppServices;
  locale: Locale;
  router: AppRouter;
}) {
  return (
    <StrictMode>
      <ServicesProvider services={services}>
        <LocaleProvider locale={locale}>
          <RouterProvider router={router} />
        </LocaleProvider>
      </ServicesProvider>
    </StrictMode>
  );
}
