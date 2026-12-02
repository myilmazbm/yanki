// The heavy half of the data layer: the chat engine (sync, outbox, realtime client, protobuf) and
// the IndexedDB adapter. `attach.ts` imports it dynamically when the app starts, so it downloads in
// parallel with the session check and stays out of the first-load bundle (the sign-in page never
// needs it); the sign-in step waits for it before it opens the store. The client-errors module is
// here too: its HTTP helpers share the engine's message parsing (and with it protobuf). So is the
// loss audit's schedule (`lossAudit.ts`), which runs only beside a running engine.
import { createChatClient, createOpsApi } from '@yanki/core';
import type { ChatClient, ClientErrorReport, CurrentSessionResponse, Storage } from '@yanki/core';
import { getLocale } from '@yanki/i18n/web';
import { IdbStorage } from '@yanki/storage-idb';
import type { AppServices } from '../platform/services.tsx';
import {
  browserNetwork,
  clientDescriptor,
  consoleLogger,
  deviceId,
  realtimeUrl,
} from '../platform/webPlatform.ts';
import { scheduleLossAudit } from './lossAudit.ts';
import type { LossAuditScheduleOptions } from './lossAudit.ts';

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

/** Each client's HTTP gate: closed when the data layer stops the client (see scheduleLossAudit). */
const gates = new WeakMap<ChatClient, { open: boolean }>();

export function createClient(context: {
  session: CurrentSessionResponse;
  services: AppServices;
  storage: Storage;
}): ChatClient {
  const { session, services, storage } = context;
  const gate = { open: true };
  const client = createChatClient({
    endpoints: [realtimeUrl()],
    baseUrl: services.origin,
    fetch: (url, init) =>
      gate.open ? services.fetch(url, init) : Promise.reject(new Error('the client has stopped')),
    getToken: () => services.auth.getToken(),
    deviceId: deviceId(),
    userId: session.userId,
    client: clientDescriptor(getLocale()),
    storage,
    logger: consoleLogger,
    credentials: 'include',
    checkSession: () => services.auth.checkSession(),
    // The browser's signal: no climbing backoff while it says offline, a prompt attempt when it
    // says the network is back, a probe of the open link when it changes.
    ws: { network: browserNetwork },
  });
  gates.set(client, gate);
  return client;
}

/**
 * The loss audit's schedule for a running client (`lossAudit.ts`). Its stop function is called
 * when the data layer stops the client (sign-out, end of session, hand-over to another tab, out of
 * date), before `shutdown`: it also closes the client's HTTP, so a run aborted mid-way cannot send
 * its completion report later, under another session's cookie.
 */
export function scheduleClientLossAudit(
  options: LossAuditScheduleOptions & { readonly client: ChatClient },
): () => void {
  const stop = scheduleLossAudit(options);
  return () => {
    stop();
    const gate = gates.get(options.client);
    if (gate !== undefined) gate.open = false;
  };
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
