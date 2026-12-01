import { createContext, useContext } from 'react';

/**
 * `true` once a newer version closed this tab's local store (the gate's out-of-date banner): the
 * engine has stopped and nothing can be queued any more, so a screen offers the reload, never
 * "try again". The data gate provides it.
 */
export const OutdatedContext = createContext(false);

/** Whether this tab is out of date ({@link OutdatedContext}). */
export function useOutdated(): boolean {
  return useContext(OutdatedContext);
}
