// The writing field of a conversation (m3-web-chat). The shell places it under the timeline.
import { watchSession } from './drafts.ts';

export { Composer } from './Composer.tsx';

// Drafts are message text: they go with the local data when the user signs out or the session is
// revoked (K11 (d)).
watchSession();
