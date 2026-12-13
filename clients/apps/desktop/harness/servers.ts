// The local stand-ins the scenarios put around the node, all on 127.0.0.1:
// - the front: a reverse proxy whose origin is the node's PublicUrl. It can go down (nothing listening), answer
//   every request with a captive portal's page, send the first visit to an identity provider, slow down or alter
//   `/api/v1/ping`, and serve test files; it records what it saw.
// - the side server: a second origin with an identity provider's page and a portal page.
// - the forward proxy: given to the shell's WebView2 with the loopback exception removed; it forwards loopback and
//   refuses (and records) everything else, so nothing leaves the machine while we see what would.
import { createHash } from 'node:crypto';
import { connect } from 'node:net';
import type { Socket } from 'node:net';
import { createServer, request as httpRequest } from 'node:http';
import type { IncomingMessage, Server, ServerResponse } from 'node:http';
import { setTimeout as sleep } from 'node:timers/promises';
import { SESSION_COOKIE } from '../../web/e2e/rig/rig-info.ts';
import { freePort } from '../../web/e2e/rig/server.ts';

export interface Front {
  readonly port: number;
  readonly origin: string;
  /** `pass`, `absent` (no publicOrigin), `different` (another origin), `delay`. */
  pingMode: 'pass' | 'absent' | 'different' | 'delay';
  pingDelayMs: number;
  /** The next this many pings answer 503 (a front proxy while the node restarts). */
  pingFailures: number;
  portal: boolean;
  /** The first visit of `/` goes to the identity provider stand-in, which sends the user back. */
  idpFirst: string | null;
  /** The next this many requests of `/` wait `pageDelayMs` before they pass (a slow page; the ping is not delayed). */
  pageDelays: number;
  pageDelayMs: number;
  readonly pings: {
    at: number;
    cookie: boolean;
    fetchMode: string | undefined;
    via: string | undefined;
  }[];
  /**
   * Every plain request (not a WebSocket upgrade): `session` names the session cookie it carried by the first 16 hex
   * digits of the value's SHA-256 (`sessionTag`; the value itself is never kept), `status` is the answer's status
   * once it was sent.
   */
  readonly requests: FrontRequest[];
  /** Every WebSocket upgrade (a new realtime connection), with the time it ended once it ended. */
  readonly upgrades: {
    readonly at: number;
    readonly path: string;
    readonly session: string | undefined;
    closedAt?: number;
  }[];
  readonly files: Map<string, { bytes: Buffer; name: string }>;
  /** Answers a path in place of the node (the update round's altered manifests and packages); `undefined` passes. */
  intercept: ((path: string) => { status: number; body: Buffer; type: string } | undefined) | null;
  down(): Promise<void>;
  up(): Promise<void>;
  close(): Promise<void>;
}

export interface FrontRequest {
  readonly at: number;
  readonly method: string;
  readonly path: string;
  readonly session: string | undefined;
  /** The request's User-Agent (the shell's WinHTTP requests say `Yanki-Desktop/<version>`). */
  readonly agent: string | undefined;
  status: number | undefined;
}

/** The name the front records for a session cookie's value. */
export const sessionTag = (value: string) =>
  createHash('sha256').update(value).digest('hex').slice(0, 16);

function sessionOf(cookie: string | undefined): string | undefined {
  for (const part of (cookie ?? '').split(';')) {
    const at = part.indexOf('=');
    if (at > 0 && part.slice(0, at).trim() === SESSION_COOKIE)
      return sessionTag(part.slice(at + 1).trim());
  }
  return undefined;
}

function pipeUpgrade(
  req: IncomingMessage,
  socket: Socket,
  head: Buffer,
  port: number,
  sockets: Set<Socket>,
) {
  const upstream = connect(port, '127.0.0.1', () => {
    const lines = [`${req.method ?? 'GET'} ${req.url ?? '/'} HTTP/1.1`];
    for (let i = 0; i < req.rawHeaders.length; i += 2)
      lines.push(`${req.rawHeaders[i] ?? ''}: ${req.rawHeaders[i + 1] ?? ''}`);
    upstream.write(lines.join('\r\n') + '\r\n\r\n');
    if (head.length > 0) upstream.write(head);
    upstream.pipe(socket);
    socket.pipe(upstream);
  });
  sockets.add(upstream);
  upstream.on('close', () => sockets.delete(upstream));
  upstream.on('error', () => socket.destroy());
  socket.on('error', () => upstream.destroy());
}

export async function startFront(upstreamPort: number): Promise<Front> {
  const port = await freePort();
  const sockets = new Set<Socket>();
  let server: Server | null = null;

  const passThrough = (
    req: IncomingMessage,
    res: ServerResponse,
    rewrite?: (body: Buffer) => Buffer,
  ) => {
    const upstream = httpRequest(
      {
        host: '127.0.0.1',
        port: upstreamPort,
        method: req.method,
        path: req.url,
        headers: req.headers,
      },
      (up) => {
        if (rewrite === undefined) {
          res.writeHead(up.statusCode ?? 502, up.headers);
          up.pipe(res);
          return;
        }
        const chunks: Buffer[] = [];
        up.on('data', (c: Buffer) => chunks.push(c));
        up.on('end', () => {
          const body = rewrite(Buffer.concat(chunks));
          const headers = { ...up.headers, 'content-length': String(body.length) };
          delete headers['transfer-encoding'];
          res.writeHead(up.statusCode ?? 502, headers);
          res.end(body);
        });
      },
    );
    upstream.on('error', () => res.destroy());
    // The front stands for the node's own listener: a client connection that dies (a cut of the test proxy) ends the
    // request at the node too, as a reset would. Kept open, the node would wait for the rest of a part's body. A
    // silent cut (cutproxy.ts) keeps the proxy's side of this connection open, so nothing reaches here and the node is
    // left waiting, which is the case the silent mode is for.
    res.on('close', () => {
      if (!res.writableFinished) upstream.destroy();
    });
    req.pipe(upstream);
  };

  const front: Front = {
    port,
    origin: `http://127.0.0.1:${String(port)}`,
    pingMode: 'pass',
    pingDelayMs: 0,
    pingFailures: 0,
    portal: false,
    idpFirst: null,
    pageDelays: 0,
    pageDelayMs: 0,
    pings: [],
    requests: [],
    upgrades: [],
    files: new Map(),
    intercept: null,
    async down() {
      const s = server;
      server = null;
      for (const socket of sockets) socket.destroy();
      if (s)
        await new Promise<void>((ok) =>
          s.close(() => {
            ok();
          }),
        );
    },
    async up() {
      if (server) return;
      const s = createServer((req, res) => void handle(req, res));
      // The front stands for the node's own listener: no timeout of Node's server ends a request the node is still
      // reading (its default, 300 s, freed the part cut half way in the silent cut drill before the node's own rule
      // existed: README, "Kesinti tatbikatı").
      s.requestTimeout = 0;
      s.on('connection', (socket) => {
        sockets.add(socket);
        socket.on('close', () => sockets.delete(socket));
      });
      s.on('upgrade', (req: IncomingMessage, socket: Socket, head: Buffer) => {
        const upgrade: Front['upgrades'][number] = {
          at: Date.now(),
          path: new URL(req.url ?? '/', 'http://front').pathname,
          session: sessionOf(req.headers.cookie),
        };
        front.upgrades.push(upgrade);
        socket.on('close', () => {
          upgrade.closedAt = Date.now();
        });
        pipeUpgrade(req, socket, head, upstreamPort, sockets);
      });
      await new Promise<void>((ok) => s.listen(port, '127.0.0.1', ok));
      server = s;
    },
    async close() {
      await front.down();
    },
  };

  const handle = async (req: IncomingMessage, res: ServerResponse) => {
    const url = new URL(req.url ?? '/', front.origin);
    const seen: FrontRequest = {
      at: Date.now(),
      method: req.method ?? '',
      path: url.pathname,
      session: sessionOf(req.headers.cookie),
      agent: req.headers['user-agent'],
      status: undefined,
    };
    front.requests.push(seen);
    res.on('finish', () => {
      seen.status = res.statusCode;
    });
    if (front.portal) {
      res.writeHead(200, {
        'Content-Type': 'text/html; charset=utf-8',
        'Cache-Control': 'no-store',
      });
      res.end(
        '<!doctype html><html><head><title>Guest network</title></head><body><h1>Sign in to the guest network</h1></body></html>',
      );
      return;
    }
    if (url.pathname === '/api/v1/ping') {
      front.pings.push({
        at: Date.now(),
        cookie: req.headers.cookie !== undefined,
        fetchMode: req.headers['sec-fetch-mode'],
        via: req.headers['x-forwarded-by'] as string | undefined,
      });
      if (front.pingFailures > 0) {
        front.pingFailures -= 1;
        res.writeHead(503, { 'Content-Type': 'text/plain' });
        res.end('unavailable');
        return;
      }
      if (front.pingMode === 'delay') await sleep(front.pingDelayMs);
      if (front.pingMode === 'absent' || front.pingMode === 'different') {
        const mode = front.pingMode;
        passThrough(req, res, (body) => {
          const json = JSON.parse(body.toString('utf8')) as Record<string, unknown>;
          if (mode === 'absent') delete json.publicOrigin;
          else json.publicOrigin = 'http://127.0.0.1:1';
          return Buffer.from(JSON.stringify(json));
        });
        return;
      }
      passThrough(req, res);
      return;
    }
    if (url.pathname === '/' && front.pageDelays > 0) {
      front.pageDelays -= 1;
      await sleep(front.pageDelayMs);
    }
    const answer = front.intercept?.(url.pathname);
    if (answer !== undefined) {
      res.writeHead(answer.status, {
        'Content-Type': answer.type,
        'Content-Length': String(answer.body.length),
        'Cache-Control': 'no-store',
      });
      res.end(answer.body);
      return;
    }
    const file = url.pathname.startsWith('/test-files/')
      ? front.files.get(url.pathname.slice(12))
      : undefined;
    if (file) {
      res.writeHead(200, {
        'Content-Type': 'application/octet-stream',
        'Content-Length': String(file.bytes.length),
        'Content-Disposition': `attachment; filename="${file.name}"`,
        'X-Content-Type-Options': 'nosniff',
      });
      res.end(file.bytes);
      return;
    }
    if (
      front.idpFirst !== null &&
      url.pathname === '/' &&
      !(req.headers.cookie ?? '').includes('idp_done=1')
    ) {
      res.writeHead(302, {
        Location: `${front.idpFirst}/authorize?return=${encodeURIComponent(`${front.origin}/idp-return`)}`,
      });
      res.end();
      return;
    }
    if (url.pathname === '/idp-return') {
      res.writeHead(302, { Location: '/', 'Set-Cookie': 'idp_done=1; Path=/; SameSite=Lax' });
      res.end();
      return;
    }
    passThrough(req, res);
  };

  await front.up();
  return front;
}

export interface Side {
  readonly port: number;
  readonly origin: string;
  readonly hits: { at: number; path: string }[];
  close(): Promise<void>;
}

/** A second local origin: `/authorize` (an identity provider's page with a form back), `/portal`, 404 otherwise. */
export async function startSide(): Promise<Side> {
  const port = await freePort();
  const hits: Side['hits'] = [];
  const server = createServer((req, res) => {
    const url = new URL(req.url ?? '/', 'http://127.0.0.1');
    hits.push({ at: Date.now(), path: url.pathname });
    const html = (body: string) => {
      res.writeHead(200, {
        'Content-Type': 'text/html; charset=utf-8',
        'Cache-Control': 'no-store',
      });
      res.end(
        `<!doctype html><html><head><meta charset="utf-8"><title>side</title></head><body>${body}</body></html>`,
      );
    };
    if (url.pathname === '/authorize') {
      const back = url.searchParams.get('return') ?? '/';
      html(
        `<form id="back" method="get" action="${back.replace(/"/g, '')}"><button id="go">Continue</button></form>`,
      );
      return;
    }
    if (url.pathname === '/portal') {
      html('<h1>Sign in to the guest network</h1>');
      return;
    }
    res.writeHead(404, { 'Content-Type': 'text/plain' });
    res.end('not found');
  });
  await new Promise<void>((ok) => server.listen(port, '127.0.0.1', ok));
  return {
    port,
    origin: `http://127.0.0.1:${String(port)}`,
    hits,
    close: () =>
      new Promise<void>((ok) =>
        server.close(() => {
          ok();
        }),
      ),
  };
}

export interface ForwardProxy {
  readonly port: number;
  /** Requests it forwarded (loopback) and refused (anything else), host and path only. */
  readonly forwarded: { at: number; host: string; path: string }[];
  readonly refused: { at: number; host: string }[];
  close(): Promise<void>;
}

const CRLF = String.fromCharCode(13, 10);
const FORBIDDEN = `HTTP/1.1 403 Forbidden${CRLF}${CRLF}`;
const ESTABLISHED = `HTTP/1.1 200 Connection Established${CRLF}${CRLF}`;

const isLoopback = (host: string) =>
  host === '127.0.0.1' || host === 'localhost' || host === '[::1]';

export async function startForwardProxy(): Promise<ForwardProxy> {
  const port = await freePort();
  const forwarded: ForwardProxy['forwarded'] = [];
  const refused: ForwardProxy['refused'] = [];
  const sockets = new Set<Socket>();
  const server = createServer((req, res) => {
    const target = new URL(req.url ?? '/');
    if (!isLoopback(target.hostname)) {
      refused.push({ at: Date.now(), host: target.hostname });
      res.writeHead(403);
      res.end();
      return;
    }
    forwarded.push({ at: Date.now(), host: target.host, path: target.pathname });
    const upstream = httpRequest(
      {
        host: target.hostname,
        port: Number(target.port || 80),
        method: req.method,
        path: target.pathname + target.search,
        headers: { ...req.headers, 'x-forwarded-by': 'test-proxy' },
      },
      (up) => {
        res.writeHead(up.statusCode ?? 502, up.headers);
        up.pipe(res);
      },
    );
    upstream.on('error', () => res.destroy());
    req.pipe(upstream);
  });
  server.on('connection', (socket) => {
    sockets.add(socket);
    socket.on('close', () => sockets.delete(socket));
  });
  server.on('upgrade', (req: IncomingMessage, socket: Socket, head: Buffer) => {
    const target = new URL(req.url ?? '/');
    if (!isLoopback(target.hostname)) {
      refused.push({ at: Date.now(), host: target.hostname });
      socket.destroy();
      return;
    }
    forwarded.push({ at: Date.now(), host: target.host, path: target.pathname });
    const forwardedReq = Object.assign(Object.create(req) as IncomingMessage, {
      url: target.pathname + target.search,
    });
    pipeUpgrade(forwardedReq, socket, head, Number(target.port || 80), sockets);
  });
  server.on('connect', (req: IncomingMessage, socket: Socket, head: Buffer) => {
    const [host = '', p = '443'] = (req.url ?? '').split(':');
    if (!isLoopback(host)) {
      refused.push({ at: Date.now(), host });
      socket.end(FORBIDDEN);
      return;
    }
    // A tunnel to loopback: Chromium sends ws:// through an explicit proxy this way.
    forwarded.push({ at: Date.now(), host: req.url ?? '', path: '(tunnel)' });
    const upstream = connect(Number(p), '127.0.0.1', () => {
      socket.write(ESTABLISHED);
      if (head.length > 0) upstream.write(head);
      upstream.pipe(socket);
      socket.pipe(upstream);
    });
    sockets.add(upstream);
    upstream.on('close', () => sockets.delete(upstream));
    upstream.on('error', () => socket.destroy());
    socket.on('error', () => upstream.destroy());
  });
  await new Promise<void>((ok) => server.listen(port, '127.0.0.1', ok));
  return {
    port,
    forwarded,
    refused,
    close: () =>
      new Promise<void>((ok) => {
        for (const s of sockets) s.destroy();
        server.close(() => {
          ok();
        });
      }),
  };
}
