// The browser tab's lazy part (out of the first load): the message notifications, loaded by the
// tab's notifier (`TabNotifier.tsx`) in the page's first idle period (again later after a failure)
// and drawn once their code is there.
import { lazyPart } from '../../shell/lazyPart.ts';

/** The message notifications: loaded in the page's first idle period. */
export const notificationsPart = lazyPart('MessageNotifications', () =>
  import('./notifications.tsx').then((module) => module.MessageNotifications),
);
