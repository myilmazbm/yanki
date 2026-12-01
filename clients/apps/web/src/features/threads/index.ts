// Threads ("Thread (T1)", K3): a root's summary in its row (the shell hands it to the timeline's
// rows) and the thread panel of the side pane, which the shell loads when a thread is first
// opened (`ThreadPanel.tsx`, its default export; not exported here so it stays out of the first
// load).
export { ThreadSummary } from './ThreadSummary.tsx';
export type { ThreadPanelProps } from './ThreadPanel.tsx';
