// The heavy half of the data layer: the chat engine (sync, outbox, realtime client, protobuf) and
// the IndexedDB adapter. `attach.ts` imports it dynamically when the app starts, so it downloads in
// parallel with the session check and stays out of the first-load bundle (the sign-in page never
// needs it); the sign-in step waits for it before it opens the store. The client-errors module is
// here too: its HTTP helpers share the engine's message parsing (and with it protobuf).
import { createChatClient, createOpsApi } from '@yanki/core';
import type { ChatClient, ClientErrorReport, CurrentSessionResponse, Storage } from '@yanki/core';
import { getLocale } from '@yanki/i18n/web';
import { IdbStorage } from '@yanki/storage-idb';
import type { AppServices } from '../platform/services.tsx';
import { clientDescriptor, consoleLogger, deviceId, realtimeUrl } from '../platform/webPlatform.ts';

export function openStorage(
  name: string,
  onBlocked: () => void,
  onVersionChange: () => void,
): Storage {
  return new IdbStorage({ name, onBlocked, onVersionChange });
}

export function destroyDatabase(name: string, onBlocked: () => void): Promise<void> {
  return new IdbStorage({ name, onBlocked }).destroy();
}

export function createClient(context: {
  session: CurrentSessionResponse;
  services: AppServices;
  storage: Storage;
}): ChatClient {
  const { session, services, storage } = context;
  return createChatClient({
    endpoints: [realtimeUrl()],
    baseUrl: services.origin,
    fetch: services.fetch,
    getToken: () => services.auth.getToken(),
    deviceId: deviceId(),
    userId: session.userId,
    client: clientDescriptor(getLocale()),
    storage,
    logger: consoleLogger,
    credentials: 'include',
    checkSession: () => services.auth.checkSession(),
  });
}

/** Sends one client error report of the session (`OpsApi.reportClientError`). */
export function sendReport(services: AppServices, report: ClientErrorReport): Promise<void> {
  return createOpsApi({
    baseUrl: services.origin,
    fetch: services.fetch,
    getToken: () => services.auth.getToken(),
    credentials: 'include',
  }).reportClientError(report);
}
