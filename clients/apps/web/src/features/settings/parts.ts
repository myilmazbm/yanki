// The browser tab's lazy part (out of the first load): the message notifications, drawn inside a
// quiet `PartBoundary` by the tab's notifier (`TabNotifier.tsx`) in the page's first idle period.
import { lazyPart } from '../../shell/lazyPart.ts';

/** The message notifications: loaded in the page's first idle period. */
export const notificationsPart = lazyPart('MessageNotifications', () =>
  import('./notifications.tsx').then((module) => module.MessageNotifications),
);
