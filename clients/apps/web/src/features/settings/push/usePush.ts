// The page's push instance and its attachment to the running chat client: drawn by the message
// notifications' lazy part (`notifications.tsx`), so it loads in the page's first idle period and
// never in the first load.
import type { ChatClient } from '@yanki/core';
import { useEffect, useSyncExternalStore } from 'react';
import {
  getSessionState,
  registerSignOutStep,
  subscribeSession,
} from '../../../platform/lifecycle.ts';
import { registerNoticeRegistration } from '../../../platform/notifyPolicy.ts';
import { deviceId } from '../../../platform/webPlatform.ts';
import { closeStaleRings, OPEN_MESSAGE } from '../../../sw/shared.ts';
import { idOf } from '../../../sw/shared.ts';
import { useLocale } from '../../../ui/index.ts';
import { useNotifyPermission, useNotifyPrefs } from '../notifyPrefs.ts';
import { browserDeps, WebPush } from './webPush.ts';
import type { PushStatus } from './webPush.ts';

let instance: WebPush | null = null;

/**
 * The page's one instance. Made on first use; from then on the sign-out step and the session's
 * end are watched for the whole page (a later session of the same page reuses it).
 */
export function pagePush(): WebPush {
  if (instance !== null) return instance;
  const push = new WebPush(browserDeps(deviceId));
  instance = push;
  // The calls' ring and missed call show through the registration while push is on (P38 c).
  registerNoticeRegistration(() => push.activeRegistration());
  // A ring box an earlier page of this browser showed through the registration outlives that page
  // (closed or reloaded during the ring): closed when push first turns on here. A ring still going
  // is shown again by this page; one that is over has nothing else to close it (P38 c).
  const pageStart = performance.timeOrigin;
  const stopSweep = push.subscribe(() => {
    const registration = push.activeRegistration();
    if (registration === null) return;
    stopSweep();
    void registration
      .getNotifications()
      .then((open) => {
        closeStaleRings(open, Date.now(), pageStart);
      })
      .catch(() => undefined);
  });
  // After the data layer's steps (its warning may cancel; lifecycle.ts): the server's session
  // still exists while the steps run, so the subscription is deleted with it.
  registerSignOutStep(async () => {
    await push.signOut();
    return 'continue';
  });
  let signedIn = getSessionState().status === 'signed-in';
  subscribeSession(() => {
    const state = getSessionState();
    const now = state.status === 'signed-in';
    // Revoked or expired (the sign-out's own steps already ran): this browser's side goes too.
    if (signedIn && !now && state.status === 'signed-out' && state.ended !== undefined)
      void push.sessionEnded();
    signedIn = now;
  });
  return push;
}

/** What the settings line shows. */
export function usePushStatus(): PushStatus {
  const push = pagePush();
  return useSyncExternalStore(
    (listener) => push.subscribe(listener),
    () => push.status(),
  );
}

/** The `Welcome` facts push needs, `null` while no connection was ever open. */
function serverOf(client: ChatClient) {
  const welcome = client.ws.welcome;
  if (welcome === null) return null;
  return {
    level: client.store.getState().featureLevel,
    key: welcome.limits?.webPushPublicKey,
    ringSeconds: welcome.limits?.ringSeconds ?? 0,
    welcome,
  };
}

/**
 * Keeps push in step with the running client (every `Welcome`), the person's choice, the
 * browser's permission and the language; opens the conversation a clicked notification names.
 */
export function useWebPush(
  client: ChatClient,
  openConversation: (conversationId: string) => void,
): void {
  const userId = client.store.getState().userId;
  const prefs = useNotifyPrefs(userId);
  const permission = useNotifyPermission();
  const locale = useLocale();

  useEffect(() => {
    pagePush().setPerson({
      userId,
      enabled: prefs.enabled,
      permission,
      content: prefs.content,
      locale,
    });
  }, [userId, prefs.enabled, prefs.content, permission, locale]);

  useEffect(() => {
    const push = pagePush();
    const update = () => {
      const server = serverOf(client);
      if (server !== null) push.setServer(server);
    };
    // Push is an extra of this part: whatever fails here leaves the message notifications as
    // they are (a client without its realtime half, as the tests' fakes, leaves push unknown).
    try {
      update();
      return client.ws.on('welcome', () => {
        try {
          update();
        } catch {
          // The next Welcome tries again.
        }
      });
    } catch {
      return undefined;
    }
  }, [client]);

  useEffect(() => {
    if (!('serviceWorker' in navigator) || '__TAURI_INTERNALS__' in window) return undefined;
    const container = navigator.serviceWorker;
    const onMessage = (event: MessageEvent) => {
      const data = event.data as { type?: unknown; conversationId?: unknown } | null;
      if (data?.type !== OPEN_MESSAGE) return;
      const conversationId = idOf(data.conversationId);
      if (conversationId !== undefined) openConversation(conversationId);
    };
    container.addEventListener('message', onMessage);
    return () => {
      container.removeEventListener('message', onMessage);
    };
  }, [openConversation]);
}
