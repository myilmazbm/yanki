import { useNavigate, useRouterState } from '@tanstack/react-router';
import { useEffect } from 'react';
import type { ReactNode } from 'react';
import { isSearchShortcut, requestSearchFocus } from './focus.ts';

/**
 * The shell, and around it the search shortcut (`focus.ts`): it opens `/search` and puts the focus
 * in its field, or only moves the focus there when the search screen is already open.
 */
export function SearchShortcutGate({ children }: { readonly children: ReactNode }) {
  const navigate = useNavigate();
  const onSearch = useRouterState({ select: (state) => state.location.pathname === '/search' });
  useEffect(() => {
    function onKeyDown(event: KeyboardEvent) {
      if (!isSearchShortcut(event)) return;
      event.preventDefault();
      requestSearchFocus();
      if (!onSearch) void navigate({ to: '/search' });
    }
    window.addEventListener('keydown', onKeyDown);
    return () => {
      window.removeEventListener('keydown', onKeyDown);
    };
  }, [navigate, onSearch]);
  return children;
}
