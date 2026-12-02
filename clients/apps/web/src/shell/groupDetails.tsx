import { createContext, Suspense, use, useMemo, useState } from 'react';
import type { ReactNode } from 'react';
import { groupDetailsPart } from '../features/people/parts.ts';
import { PartBoundary } from './PartBoundary.tsx';

/**
 * A group conversation's details (P20 (ge)), opened from its row's menu and from its header. The
 * shell joins the features: the list (sidebar) and the header (timeline) ask through this context,
 * the dialog is the people feature's, a lazy part in a boundary of its own (loaded when first
 * opened, or on idle with the conversation's parts).
 */
const GroupDetailsContext = createContext<((conversationId: string) => void) | null>(null);

const GroupDetailsDialog = groupDetailsPart.Component;

/** Opens a group's details; `null` where no provider is (the dialog is not offered there). */
export function useGroupDetails(): ((conversationId: string) => void) | null {
  return use(GroupDetailsContext);
}

/** Holds the one open details dialog of the Chat section (its list and its open conversation). */
export function GroupDetailsProvider({ children }: { readonly children: ReactNode }) {
  const [open, setOpen] = useState<string | null>(null);
  // The dialog's code could not be loaded: its note stands until it is closed or the load is tried
  // again (the dialog itself is closed then, so the retry never opens it by itself).
  const [failed, setFailed] = useState(false);
  const value = useMemo(
    () => (conversationId: string) => {
      setOpen(conversationId);
    },
    [],
  );
  return (
    <GroupDetailsContext value={value}>
      {children}
      {open === null && !failed ? null : (
        // A dialog whose code cannot be loaded: the note floats where the dialog would have opened.
        <PartBoundary
          className="fixed bottom-6 left-1/2 z-50 -translate-x-1/2 rounded-md border border-line bg-raised px-3 py-2 shadow-popover"
          onFailed={() => {
            setOpen(null);
            setFailed(true);
          }}
          onDismiss={() => {
            setFailed(false);
          }}
        >
          <Suspense fallback={null}>
            {open === null ? null : (
              <GroupDetailsDialog
                key={open}
                conversationId={open}
                onClose={() => {
                  setOpen(null);
                }}
              />
            )}
          </Suspense>
        </PartBoundary>
      )}
    </GroupDetailsContext>
  );
}
