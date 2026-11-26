import { randomUUID } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { platform } from 'node:os';
import { performance } from 'node:perf_hooks';
import * as tls from 'node:tls';
import {
  createAuthClient,
  createWsClient,
  defaultWebSocketFactory,
  MemoryStorage,
} from '@yanki/core';
import type { AuthClient, WebSocketFactory, WebSocketLike, YankiWsError } from '@yanki/core';
import { ErrorCode } from '@yanki/protocol/v1';
import { parseArgs, USAGE, UsageError, webSocketUrl } from './args.js';
import type { ProbeSettings } from './args.js';

/** One JSON object per line on stdout; never a password or a token. */
function report(event: string, fields: Record<string, unknown> = {}): void {
  process.stdout.write(`${JSON.stringify({ event, at: new Date().toISOString(), ...fields })}\n`);
}

async function readPassword(settings: ProbeSettings): Promise<string> {
  if (!settings.passwordFromStdin) {
    const value = process.env.YANKI_PROBE_PASSWORD;
    if (value === undefined || value === '') {
      throw new UsageError('Set YANKI_PROBE_PASSWORD or pass --password-stdin.');
    }
    return value;
  }
  const chunks: Buffer[] = [];
  for await (const chunk of process.stdin) chunks.push(chunk as Buffer);
  const first = Buffer.concat(chunks).toString('utf8').split(/\r?\n/)[0] ?? '';
  if (first === '') throw new UsageError('stdin carried no password.');
  return first;
}

/** Adds a PEM certificate to the default trust of this process (fetch and WebSocket use it). */
function trustCertificate(file: string): void {
  const setDefault = (tls as { setDefaultCACertificates?: (certs: string[]) => void })
    .setDefaultCACertificates;
  if (setDefault === undefined) {
    throw new UsageError('--ca-file needs Node 22.19 or later; use NODE_EXTRA_CA_CERTS instead.');
  }
  setDefault([...tls.getCACertificates('default'), readFileSync(file, 'utf8')]);
}

/** Wraps the transport so the probe sees the server's close code (the client keeps it internal). */
function recordingFactory(onClose: (code: number) => void): WebSocketFactory {
  return (url, protocols) => {
    const socket = defaultWebSocketFactory(url, protocols);
    const wrapper: WebSocketLike = {
      get readyState() {
        return socket.readyState;
      },
      send: (data) => {
        socket.send(data);
      },
      close: (code, reason) => {
        socket.close(code, reason);
      },
      get onopen() {
        return socket.onopen;
      },
      set onopen(handler) {
        socket.onopen = handler;
      },
      get onmessage() {
        return socket.onmessage;
      },
      set onmessage(handler) {
        socket.onmessage = handler;
      },
      get onerror() {
        return socket.onerror;
      },
      set onerror(handler) {
        socket.onerror = handler;
      },
      onclose: null,
    };
    let handler: WebSocketLike['onclose'] = null;
    Object.defineProperty(wrapper, 'onclose', {
      get: () => handler,
      set: (next: WebSocketLike['onclose']) => {
        handler = next;
        socket.onclose =
          next === null
            ? null
            : (event) => {
                onClose(event.code);
                next(event);
              };
      },
    });
    return wrapper;
  };
}

function sleep(ms: number): Promise<void> {
  return new Promise((resolve) => setTimeout(resolve, ms));
}

/** `nodeId` of the node that answers `GET /api/v1/ping` at `base`, or undefined. */
async function nodeIdOf(base: string, token: string): Promise<string | undefined> {
  const response = await fetch(`${base}/api/v1/ping`, {
    headers: { Authorization: `Bearer ${token}`, Accept: 'application/json' },
  });
  if (response.status !== 200) return undefined;
  const body = (await response.json()) as { nodeId?: unknown };
  return typeof body.nodeId === 'string' ? body.nodeId : undefined;
}

interface Revoked {
  started: number;
  nodeId: string | undefined;
}

async function revoke(settings: ProbeSettings, sessionId: string): Promise<Revoked> {
  const adminPassword = process.env.YANKI_PROBE_ADMIN_PASSWORD;
  if (adminPassword === undefined || adminPassword === '' || settings.adminUser === undefined) {
    throw new UsageError('--end revoke needs --admin-user and YANKI_PROBE_ADMIN_PASSWORD.');
  }
  const base = settings.revokeUrl ?? settings.url;
  const admin: AuthClient = createAuthClient({
    baseUrl: base,
    fetch,
    store: new MemoryStorage().kv,
    allowInsecurePasswordOverHttp: settings.allowInsecureHttp,
  });
  await admin.signInWithPassword(settings.adminUser, adminPassword);
  const token = await admin.getToken();
  // Which node takes the revoke: the two-node variant must not revoke on the Welcome node.
  const nodeId = await nodeIdOf(base, token);
  const started = performance.now();
  const response = await fetch(`${base}/api/v1/admin/sessions/${encodeURIComponent(sessionId)}`, {
    method: 'DELETE',
    headers: { Authorization: `Bearer ${token}` },
  });
  const requestMs = performance.now() - started;
  report('revoked', {
    sessionId,
    node: base,
    nodeId,
    twoNode: base !== settings.url,
    status: response.status,
    requestMs: round(requestMs),
  });
  await admin.signOut().catch(() => undefined);
  if (response.status !== 204) throw new Error(`revoke answered ${response.status.toString()}`);
  return { started, nodeId };
}

function round(ms: number): number {
  return Math.round(ms * 10) / 10;
}

async function run(settings: ProbeSettings): Promise<boolean> {
  if (settings.caFile !== undefined) trustCertificate(settings.caFile);
  const password = await readPassword(settings);

  const storage = new MemoryStorage();
  const auth = createAuthClient({
    baseUrl: settings.url,
    fetch,
    store: storage.kv,
    allowInsecurePasswordOverHttp: settings.allowInsecureHttp,
  });
  const signInStarted = performance.now();
  const session = await auth.signInWithPassword(settings.user, password);
  report('signedIn', {
    method: 'ldap',
    sessionId: session.sessionId,
    userId: session.userId,
    ms: round(performance.now() - signInStarted),
  });

  let closeCode: number | undefined;
  let errorCode: string | undefined;
  let reconnects = 0;
  const ws = createWsClient({
    url: webSocketUrl(settings.url),
    getToken: () => auth.getToken(),
    deviceId: randomUUID(),
    client: {
      platform: 'desktop',
      appVersion: 'signin-probe/0.1.0',
      os: platform(),
      locale: 'en-US',
    },
    webSocketFactory: recordingFactory((code) => {
      closeCode = code;
    }),
  });
  ws.on('error', (error: YankiWsError) => {
    if (error.code !== undefined) errorCode = ErrorCode[error.code];
  });
  ws.on('reconnectScheduled', () => {
    reconnects++;
  });

  let welcomeNodeId: string | undefined;
  const welcomed = new Promise<number>((resolve, reject) => {
    const timer = setTimeout(() => {
      reject(new Error('no Welcome in time'));
    }, settings.welcomeTimeoutMs);
    ws.on('welcome', (welcome) => {
      clearTimeout(timer);
      welcomeNodeId = welcome.nodeId;
      report('welcome', {
        sessionId: welcome.sessionId,
        userId: welcome.userId,
        nodeId: welcome.nodeId,
        ms: round(performance.now() - signInStarted),
      });
      resolve(performance.now());
    });
  });
  const closed = new Promise<number>((resolve) => {
    ws.on('stateChange', (state) => {
      if (state === 'closed') resolve(performance.now());
    });
  });

  ws.connect();
  const welcomeAt = await welcomed;

  let endStarted: number | undefined;
  // Two-node variant (--revoke-url differs): the revoke must reach another node than Welcome's.
  let otherNodeOk = true;
  if (settings.end !== 'wait') {
    await sleep(settings.settleMs);
    if (settings.end === 'revoke') {
      const revoked = await revoke(settings, session.sessionId);
      endStarted = revoked.started;
      if ((settings.revokeUrl ?? settings.url) !== settings.url) {
        otherNodeOk = revoked.nodeId !== undefined && revoked.nodeId !== welcomeNodeId;
      }
    } else {
      endStarted = performance.now();
      await auth.signOut();
      report('signedOut', {
        sessionId: session.sessionId,
        requestMs: round(performance.now() - endStarted),
      });
    }
  }

  const closedAt = await Promise.race([closed, sleep(settings.waitMs).then(() => undefined)]);
  if (closedAt === undefined) {
    report('result', { ok: false, reason: 'the server did not end the session in time' });
    ws.close();
    return false;
  }

  // A conforming client stays closed: give a reconnect the chance to show itself.
  await sleep(2_000);
  // A close before the revoke or sign-out was sent proves nothing about its timing.
  const ok =
    closeCode === 1008 &&
    errorCode === 'UNAUTHENTICATED' &&
    reconnects === 0 &&
    ws.state === 'closed' &&
    (endStarted === undefined || closedAt >= endStarted) &&
    otherNodeOk;
  report('closed', {
    closeCode,
    errorCode,
    sinceWelcomeMs: round(closedAt - welcomeAt),
    ...(endStarted === undefined ? {} : { sinceEndRequestMs: round(closedAt - endStarted) }),
    closedAtEpochMs: Math.round(performance.timeOrigin + closedAt),
    reconnects,
  });
  report('result', { ok });
  return ok;
}

async function main(): Promise<number> {
  let settings: ProbeSettings;
  try {
    settings = parseArgs(process.argv.slice(2), process.env);
  } catch (error) {
    if (error instanceof UsageError) {
      console.error(`${error.message}\n\n${USAGE}`);
      return 2;
    }
    throw error;
  }
  try {
    return (await run(settings)) ? 0 : 1;
  } catch (error) {
    if (error instanceof UsageError) {
      console.error(error.message);
      return 2;
    }
    const fields: Record<string, unknown> = {
      ok: false,
      error: error instanceof Error ? error.name : 'Error',
      message: error instanceof Error ? error.message : String(error),
    };
    if (error instanceof Error && 'code' in error) fields.code = error.code;
    if (error instanceof Error && 'status' in error) fields.status = error.status;
    report('result', fields);
    return 1;
  }
}

process.exitCode = await main();
