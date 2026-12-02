import { Suspense, useCallback, useState } from 'react';
import { useOperationFailureListener } from '../../data/index.ts';
import type { FailureNote } from '../../data/index.ts';
import { PartBoundary } from '../../shell/PartBoundary.tsx';
import { failureAnnouncementsPart } from './parts.ts';

/**
 * The announcing half and the texts load at the first refusal, or on idle (out of the first
 * load). It has no place on screen: when it cannot be loaded its boundary draws nothing (the row
 * still shows the note) and tries again when the connection is back.
 */
const FailureAnnouncements = failureAnnouncementsPart.Component;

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
    <PartBoundary quiet>
      <Suspense fallback={null}>
        <FailureAnnouncements notes={notes} />
      </Suspense>
    </PartBoundary>
  );
}
