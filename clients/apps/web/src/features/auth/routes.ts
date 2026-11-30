import { createRoute } from '@tanstack/react-router';
import { rootRoute } from '../../router/roots.ts';
import { SignInRoute } from './SignInPage.tsx';

/** `/signin?redirect=<local path>`: public, outside the shell. */
export const signInRoute = createRoute({
  getParentRoute: () => rootRoute,
  path: 'signin',
  validateSearch: (search: Record<string, unknown>): { redirect?: string } =>
    typeof search.redirect === 'string' ? { redirect: search.redirect } : {},
  component: SignInRoute,
});
