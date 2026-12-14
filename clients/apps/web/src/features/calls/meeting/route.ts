// The meeting link's route (docs/protocol.md "Toplantılar": the secret is in the address's fragment
// so that no request line and no server log ever carries it). In the first load, so it is as
// small as a route can be: it draws nothing. It leaves the link where the calls chunk finds it
// (`platform/meetingLink.ts`: this tab's session storage, the fragment included) and goes on to
// the app, before the sign-in guard could copy the address into a sign-in request's return path.
// The calls chunk (`root.tsx` -> `meeting/link.tsx`) opens the link when it runs:
// `/meet/<call id>#<secret>` asks to join that meeting, `/meet` offers to create one. A link inside
// the app (a message's body, the new-chat page) does not come here: it is left in the tab in place.
import { createRoute, redirect } from '@tanstack/react-router';
import { rootRoute } from '../../../router/roots.ts';
import { leaveMeetingLink } from '../../../platform/meetingLink.ts';

export { MEETING_LINK_KEY } from '../../../platform/meetingLink.ts';

export const meetingLinkRoute = createRoute({
  getParentRoute: () => rootRoute,
  path: 'meet/$',
  beforeLoad: ({ location }) => {
    leaveMeetingLink(location.href);
    // eslint-disable-next-line @typescript-eslint/only-throw-error -- the router's redirect protocol
    throw redirect({ to: '/chat', replace: true });
  },
});
