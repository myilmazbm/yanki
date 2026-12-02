// The lazy parts an open conversation's actions need (out of the first load), and their fetch on
// idle (P20 (fy)): once a conversation is drawn and the connection is open, every part behind its
// actions is loaded, one per idle period, so that an action taken after the network is cut
// queues as the plan says instead of needing code it cannot fetch. Then the sections that work
// from the local store. Once per page; a run cut short by the network resumes at the next open.
import { mentionPickerPart } from '../features/composer/index.ts';
import { groupDetailsPart } from '../features/people/parts.ts';
import { preloadReactionParts } from '../features/reactions/index.ts';
import { preloadTimelineParts } from '../features/timeline/index.ts';
import { preloadActivitySection } from '../features/activity/routes.ts';
import { preloadSettingsSection } from '../features/settings/routes.ts';
import { preloadTeamsSection } from '../features/teams/routes.ts';
import { lazyPart } from './lazyPart.ts';

/** The thread panel: loaded when a thread is first opened, or on idle. */
export const threadPanelPart = lazyPart('ThreadPanel', () =>
  import('../features/threads/ThreadPanel.tsx').then((module) => module.default),
);
/** The thread panel's message list (the timeline's): loaded with the panel, or on idle. */
export const messageListPart = lazyPart('MessageList', () =>
  import('../features/timeline/MessageList.tsx').then((module) => module.MessageList),
);
/** A row's "add a reaction": loaded with its actions, or on idle. */
export const reactButtonPart = lazyPart('ReactButton', () =>
  import('../features/reactions/ReactButton.tsx').then((module) => module.ReactButton),
);
/** A row's editor: loaded when a message is first edited, or on idle. */
export const messageEditorPart = lazyPart('MessageEditor', () =>
  import('../features/composer/MessageEditor.tsx').then((module) => module.MessageEditor),
);

/** In the order a user is likely to need them: the row's actions first, the sections last. */
const STEPS: readonly (() => Promise<boolean>)[] = [
  preloadTimelineParts,
  reactButtonPart.preload,
  preloadReactionParts,
  messageEditorPart.preload,
  mentionPickerPart.preload,
  threadPanelPart.preload,
  messageListPart.preload,
  groupDetailsPart.preload,
  // The sections whose screens work from the local store (search, a new chat and the admin panel
  // need the server; they load when opened).
  preloadSettingsSection,
  preloadActivitySection,
  preloadTeamsSection,
];

/** No step starts sooner than this after the conversation screen asked (its first paint first). */
const START_DELAY_MS = 1_000;
/** An idle period is waited for at most this long. */
const IDLE_TIMEOUT_MS = 5_000;

function idle(): Promise<void> {
  return new Promise((resolve) => {
    if (typeof window.requestIdleCallback === 'function') {
      window.requestIdleCallback(
        () => {
          resolve();
        },
        { timeout: IDLE_TIMEOUT_MS },
      );
    } else {
      setTimeout(resolve, 50);
    }
  });
}

let state: 'idle' | 'running' | 'done' = 'idle';

/**
 * Fetches the parts on idle, one per idle period, unless it is done or running. The conversation
 * screen calls it while the connection is open; a step that fails ends the run (the network went),
 * and the next call resumes it, skipping what is loaded.
 */
export function preloadConversationParts(): void {
  if (state !== 'idle') return;
  state = 'running';
  void (async () => {
    await new Promise((resolve) => setTimeout(resolve, START_DELAY_MS));
    for (const step of STEPS) {
      await idle();
      if (!(await step())) {
        state = 'idle';
        return;
      }
    }
    state = 'done';
  })();
}
