// Texts of the chat data layer: English, key for key with the Turkish source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  storageFailed:
    "Local data could not be opened in this browser. Check the browser's site data settings and try again.",
  storageBlocked:
    'Local data cannot be opened because {product} is open in another tab. Close the other {product} tabs and try again.',
  cleanupBlocked:
    'Local data left by an earlier session could not be deleted because {product} is open in another tab. Close the other {product} tabs and try again.',
  cleanupFailed:
    "Local data left by an earlier session could not be deleted in this browser. Try again; if it keeps failing, clear the browser's site data.",
  takeoverWaiting: 'The other tab does not respond. Close that tab; {product} will open here.',
  takeoverFailed: '{product} could not open in this tab. Try again.',
  callElsewhereTitle: 'A call is running in the other tab',
  callElsewhereBody:
    'If {product} opens here, the other tab leaves the call. {product} can stay in the other tab while the call runs.',
  callElsewhereStay: 'Cancel',
  callElsewhereTake: 'Leave the call and open here',
  pendingTitle: 'Some changes have not been sent',
  pendingBody:
    'Some of your messages or changes have not reached the server yet. If you sign out now, they are deleted from this browser and never sent.',
  pendingSignOut: 'Sign out anyway',
  pendingStay: 'Cancel',
  userPending: 'Loading name',
  untitledGroup: 'Untitled group',
  generalChannel: 'General',
  userUnknown: 'Unknown user',
  outdated:
    '{product} moved to a new version in another tab of this browser; this tab is out of date and cannot send messages. Copy anything you wrote, then reload the page.',
  outdatedTitle: 'This tab is out of date',
  outdatedTab:
    '{product} moved to a new version in this browser; this tab is out of date. Reload the page to use it here.',
  reload: 'Reload the page',
} satisfies TranslationOf<typeof tr>;
