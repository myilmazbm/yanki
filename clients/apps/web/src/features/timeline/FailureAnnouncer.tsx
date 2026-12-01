import { lazy, Suspense, useCallback, useState } from 'react';
import { useOperationFailureListener } from '../../data/index.ts';
import type { FailureNote } from '../../data/index.ts';

/** The announcing half and the texts load at the first refusal (out of the first load). */
const FailureAnnouncements = lazy(() =>
  import('./FailureNote.tsx').then((module) => ({ default: module.FailureAnnouncements })),
);

/** The latest refusals kept for announcing (a burst is told in order). */
const KEPT = 10;

/**
 * Announces every refused edit, delete or reaction once, while a conversation is on screen (the
 * shell mounts one): screen reader users hear what the row shows. It listens from its mount and
 * hands the notes to the announcing part, which loads at the first one.
 */
export function OperationFailureAnnouncer() {
  const [notes, setNotes] = useState<readonly FailureNote[]>([]);
  const listener = useCallback((note: FailureNote) => {
    setNotes((previous) => [...previous.slice(1 - KEPT), note]);
  }, []);
  useOperationFailureListener(listener);
  if (notes.length === 0) return null;
  return (
    <Suspense fallback={null}>
      <FailureAnnouncements notes={notes} />
    </Suspense>
  );
}
