import { RouterProvider } from '@tanstack/react-router';
import { StrictMode } from 'react';
import { ServicesProvider } from '../platform/services.tsx';
import type { AppServices } from '../platform/services.tsx';
import { UiProvider } from '../ui/index.ts';
import type { AppRouter } from './router.ts';

/** The whole app. `initUi()` has run before it renders (`main.tsx`). */
export function App({ services, router }: { services: AppServices; router: AppRouter }) {
  return (
    <StrictMode>
      <ServicesProvider services={services}>
        <UiProvider>
          <RouterProvider router={router} />
        </UiProvider>
      </ServicesProvider>
    </StrictMode>
  );
}
