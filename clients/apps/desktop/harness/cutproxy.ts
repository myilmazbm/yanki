// The test proxy the client's whole traffic passes through (docs/m4-plan.md §6, T17): a forward proxy on 127.0.0.1
// that can cut the network for real and counts what the client sent. A cut destroys every socket the proxy holds
// (the client's connections, the WebSocket tunnels, the connections to the node) and refuses every new connection
// until it ends, so the client sees what a lost network looks like: open sockets die, new ones fail. DevTools'
// offline switch is not used (it leaves an open WebSocket open).
//
// What it counts is measured here, not taken from the client: the body bytes of every part request it received (also
// of a request it cut half way), how each part request ended, the completion requests and what the node answered them,
// and the raw bytes it read from the client's sockets.
//
// A cut plan names three places: in the middle of a part (once that part's body reached half its size), between two
// parts (when the next part's request arrives, before any of it is forwarded), and on the completion request (forwarded,
// the node's answer read, then the client's socket destroyed without it: the node completed, the client does not know).
//
// Two kinds of cut (`CutPlan.silent`). A loud cut (the default) also destroys the proxy's connections to the node, so
// the node is told at once, as when something between the two closes them. A silent cut destroys only the client's
// side and keeps every connection to the node open and idle, as when a laptop's network is lost and nothing resets the
// node's sockets: a part cut half way is then still being read at the node, which hears nothing until its own timers.
import { connect } from 'node:net';
import type { Socket } from 'node:net';
import { createServer, request as httpRequest } from 'node:http';
import type { IncomingMessage, ServerResponse } from 'node:http';
import { freePort } from '../../web/e2e/rig/server.ts';

const CRLF = String.fromCharCode(13, 10);
const ESTABLISHED = `HTTP/1.1 200 Connection Established${CRLF}${CRLF}`;
const PART = /^\/api\/v1\/uploads\/([^/]+)\/parts\/(\d+)$/;
const COMPLETE = /^\/api\/v1\/uploads\/([^/]+)\/complete$/;

const isLoopback = (host: string) =>
  host === '127.0.0.1' || host === 'localhost' || host === '[::1]';

export type CutPlace = 'mid-part' | 'between-parts' | 'complete' | 'manual';

export interface CutPlan {
  /** Cut once this part's body reached half the part size. */
  readonly midPart?: number;
  /** Cut when this part's request arrives (the one before it answered), before any of it is forwarded. */
  readonly beforePart?: number;
  /** Cut on the first completion request, after the node answered it. */
  readonly onComplete?: boolean;
  /** How long each cut lasts. */
  readonly ms: number;
  /** The part size the client uses (FileContract.PartBytes). */
  readonly partBytes: number;
  /** A silent cut: only the client's side dies; the connections to the node stay open and idle (see the top). */
  readonly silent?: boolean;
}

export interface PartAttempt {
  readonly at: number;
  readonly uploadId: string;
  readonly part: number;
  bodyBytes: number;
  /** The node's status, as soon as the node answered (whether or not the client got it), and when. */
  nodeStatus?: number;
  nodeAt?: number;
  /** When the proxy's request to the node ended (answered and read, or broken: `nodeError`). */
  nodeEndedAt?: number;
  nodeError?: string;
  /** The node's status, once the client was sent the answer. */
  status?: number;
  /** The request was destroyed by a cut (and where). */
  cut?: CutPlace;
}

export interface CompleteAttempt {
  readonly at: number;
  readonly uploadId: string;
  /** What the node answered. */
  nodeStatus?: number;
  /** Whether the client was given the answer. */
  delivered: boolean;
}

export interface Cut {
  readonly place: CutPlace;
  readonly silent: boolean;
  readonly at: number;
  endedAt?: number;
  /** Sockets destroyed when it began (client connections, tunnels; for a loud cut also the connections to the node). */
  readonly socketsDestroyed: number;
  /** For a silent cut: the connections to the node left open. */
  readonly nodeSocketsKept: number;
  /** Connections the client tried while it lasted, each refused. */
  refused: number;
  /** For a part cut: the part and the bytes of it the proxy had received. */
  readonly part?: number;
  readonly partBytesReceived?: number;
  /** For the completion cut: what the node had answered. */
  readonly nodeStatus?: number;
}

export interface CutProxy {
  readonly port: number;
  readonly parts: PartAttempt[];
  readonly completes: CompleteAttempt[];
  readonly cuts: Cut[];
  plan: CutPlan | null;
  /** While set, part requests wait at the proxy before any byte is forwarded (an upload in flight that does not move). */
  holdParts: boolean;
  /** Raw bytes read from the client's sockets since the proxy started. */
  clientBytes(): number;
  /** Cuts now for `ms`; resolves when the cut ends. */
  cut(place: CutPlace, ms: number): Promise<void>;
  /** Whether a cut is going on now. */
  isDown(): boolean;
  close(): Promise<void>;
}

export async function startCutProxy(): Promise<CutProxy> {
  const port = await freePort();
  const sockets = new Set<Socket>();
  const clientSockets = new Set<Socket>();
  let closedClientBytes = 0;
  let down = false;
  /** The cut going on now is silent: a request whose client died leaves its connection to the node as it is. */
  let silentNow = false;
  const done = { mid: false, before: false, complete: false };
  const waiting = new Set<() => void>();

  const destroyAll = () => {
    const n = sockets.size;
    for (const s of [...sockets]) s.destroy();
    return n;
  };
  const track = (s: Socket) => {
    // A pooled connection to the node is handed to many requests: tracked once.
    if (sockets.has(s)) return;
    sockets.add(s);
    s.on('close', () => sockets.delete(s));
  };

  const proxy: CutProxy = {
    port,
    parts: [],
    completes: [],
    cuts: [],
    plan: null,
    holdParts: false,
    clientBytes: () =>
      closedClientBytes + [...clientSockets].reduce((sum, s) => sum + s.bytesRead, 0),
    isDown: () => down,
    cut(place, ms) {
      return startCut(place, ms, {}, proxy.plan?.silent === true);
    },
    close: () =>
      new Promise<void>((ok) => {
        for (const release of waiting) release();
        destroyAll();
        server.close(() => {
          ok();
        });
      }),
  };

  function startCut(
    place: CutPlace,
    ms: number,
    detail: { part?: number; partBytesReceived?: number; nodeStatus?: number },
    silent = proxy.plan?.silent === true,
  ): Promise<void> {
    down = true;
    silentNow = silent;
    let destroyed: number;
    let kept = 0;
    if (silent) {
      destroyed = clientSockets.size;
      kept = sockets.size - clientSockets.size;
      for (const s of [...clientSockets]) s.destroy();
    } else destroyed = destroyAll();
    const record: Cut = {
      place,
      silent,
      at: Date.now(),
      socketsDestroyed: destroyed,
      nodeSocketsKept: kept,
      refused: 0,
      ...detail,
    };
    proxy.cuts.push(record);
    return new Promise((ok) =>
      setTimeout(() => {
        down = false;
        silentNow = false;
        record.endedAt = Date.now();
        ok();
      }, ms),
    );
  }

  const release = (go: () => void) => {
    if (!proxy.holdParts) {
      go();
      return;
    }
    const wake = () => {
      waiting.delete(wake);
      go();
    };
    waiting.add(wake);
    const poll = setInterval(() => {
      if (!proxy.holdParts) {
        clearInterval(poll);
        wake();
      }
    }, 50);
  };

  const forward = (
    req: IncomingMessage,
    res: ServerResponse,
    target: URL,
    onBody?: (bytes: number) => void,
    onAnswer?: (status: number) => void,
    onNodeAnswer?: (status: number) => void,
    onNodeEnd?: (error?: string) => void,
  ) => {
    let ended = false;
    const end = (error?: string) => {
      if (ended) return;
      ended = true;
      onNodeEnd?.(error);
    };
    const upstream = httpRequest(
      {
        host: target.hostname,
        port: Number(target.port || 80),
        method: req.method,
        path: target.pathname + target.search,
        headers: req.headers,
      },
      (up) => {
        onNodeAnswer?.(up.statusCode ?? 502);
        up.on('end', () => {
          end();
        });
        if (res.destroyed) {
          // The client is gone (a silent cut kept this request open at the node): the answer is read and dropped.
          up.resume();
          return;
        }
        res.writeHead(up.statusCode ?? 502, up.headers);
        up.pipe(res);
        res.on('finish', () => {
          onAnswer?.(up.statusCode ?? 502);
        });
      },
    );
    upstream.on('socket', track);
    upstream.on('error', (error: NodeJS.ErrnoException) => {
      end(error.code ?? error.message);
      res.destroy();
    });
    upstream.on('close', () => {
      end('closed');
    });
    res.on('close', () => {
      // A loud cut (or a client that went on its own) ends the request at the node; a silent cut leaves it open.
      if (!res.writableFinished && !(down && silentNow)) upstream.destroy();
    });
    if (onBody !== undefined)
      req.on('data', (chunk: Buffer) => {
        onBody(chunk.length);
      });
    req.pipe(upstream);
  };

  const server = createServer((req, res) => {
    const target = new URL(req.url ?? '/');
    if (!isLoopback(target.hostname)) {
      res.writeHead(403);
      res.end();
      return;
    }
    const plan = proxy.plan;
    const part = PART.exec(target.pathname);
    if (part !== null && req.method === 'PUT') {
      const attempt: PartAttempt = {
        at: Date.now(),
        uploadId: part[1] ?? '',
        part: Number(part[2]),
        bodyBytes: 0,
      };
      proxy.parts.push(attempt);
      req.on('data', (chunk: Buffer) => {
        attempt.bodyBytes += chunk.length;
      });
      if (plan?.beforePart === attempt.part && !done.before) {
        done.before = true;
        attempt.cut = 'between-parts';
        void startCut('between-parts', plan.ms, { part: attempt.part, partBytesReceived: 0 });
        return;
      }
      req.pause();
      release(() => {
        if (down || req.destroyed) {
          req.destroy();
          return;
        }
        forward(
          req,
          res,
          target,
          () => {
            if (
              plan?.midPart === attempt.part &&
              !done.mid &&
              attempt.bodyBytes >= plan.partBytes / 2
            ) {
              done.mid = true;
              attempt.cut = 'mid-part';
              void startCut('mid-part', plan.ms, {
                part: attempt.part,
                partBytesReceived: attempt.bodyBytes,
              });
            }
          },
          (status) => {
            attempt.status = status;
          },
          (status) => {
            attempt.nodeStatus = status;
            attempt.nodeAt = Date.now();
          },
          (error) => {
            attempt.nodeEndedAt = Date.now();
            if (error !== undefined) attempt.nodeError = error;
          },
        );
        req.resume();
      });
      return;
    }
    const complete = COMPLETE.exec(target.pathname);
    if (complete !== null && req.method === 'POST') {
      const attempt: CompleteAttempt = {
        at: Date.now(),
        uploadId: complete[1] ?? '',
        delivered: false,
      };
      proxy.completes.push(attempt);
      if (plan?.onComplete === true && !done.complete) {
        done.complete = true;
        // The node completes; its answer never reaches the client.
        const upstream = httpRequest(
          {
            host: target.hostname,
            port: Number(target.port || 80),
            method: req.method,
            path: target.pathname + target.search,
            headers: req.headers,
          },
          (up) => {
            up.resume();
            up.on('end', () => {
              const status = up.statusCode ?? 0;
              attempt.nodeStatus = status;
              void startCut('complete', plan.ms, { nodeStatus: status });
            });
          },
        );
        upstream.on('socket', track);
        upstream.on('error', () => res.destroy());
        req.pipe(upstream);
        return;
      }
      forward(req, res, target, undefined, (status) => {
        attempt.nodeStatus = status;
        attempt.delivered = true;
      });
      return;
    }
    forward(req, res, target);
  });
  // The proxy stands for the network: no timeout of Node's server ends a request on its way (its default is 300 s).
  server.requestTimeout = 0;
  server.on('connection', (socket: Socket) => {
    if (down) {
      const current = proxy.cuts.at(-1);
      if (current !== undefined) current.refused += 1;
      socket.destroy();
      return;
    }
    track(socket);
    clientSockets.add(socket);
    socket.on('close', () => {
      clientSockets.delete(socket);
      closedClientBytes += socket.bytesRead;
    });
  });
  server.on('upgrade', (req: IncomingMessage, socket: Socket, head: Buffer) => {
    const target = new URL(req.url ?? '/');
    if (!isLoopback(target.hostname) || down) {
      socket.destroy();
      return;
    }
    const upstream = connect(Number(target.port || 80), '127.0.0.1', () => {
      const lines = [`${req.method ?? 'GET'} ${target.pathname}${target.search} HTTP/1.1`];
      for (let i = 0; i < req.rawHeaders.length; i += 2)
        lines.push(`${req.rawHeaders[i] ?? ''}: ${req.rawHeaders[i + 1] ?? ''}`);
      upstream.write(lines.join(CRLF) + CRLF + CRLF);
      if (head.length > 0) upstream.write(head);
      upstream.pipe(socket);
      socket.pipe(upstream);
    });
    track(upstream);
    upstream.on('error', () => socket.destroy());
    socket.on('error', () => upstream.destroy());
  });
  // Chromium sends ws:// through an explicit proxy as a tunnel.
  server.on('connect', (req: IncomingMessage, socket: Socket, head: Buffer) => {
    const [host = '', p = '443'] = (req.url ?? '').split(':');
    if (!isLoopback(host) || down) {
      socket.destroy();
      return;
    }
    const upstream = connect(Number(p), '127.0.0.1', () => {
      socket.write(ESTABLISHED);
      if (head.length > 0) upstream.write(head);
      upstream.pipe(socket);
      socket.pipe(upstream);
    });
    track(upstream);
    upstream.on('error', () => socket.destroy());
    socket.on('error', () => upstream.destroy());
  });
  await new Promise<void>((ok) => server.listen(port, '127.0.0.1', ok));
  return proxy;
}

/** Sums of what the proxy saw of one upload. */
export function partSummary(proxy: CutProxy, uploadId: string) {
  const attempts = proxy.parts.filter((p) => p.uploadId === uploadId);
  const ok = (status: number | undefined) => status !== undefined && status >= 200 && status < 300;
  const accepted = new Map<number, number>();
  const delivered = new Map<number, number>();
  for (const a of attempts) {
    if (ok(a.nodeStatus)) accepted.set(a.part, (accepted.get(a.part) ?? 0) + 1);
    if (ok(a.status)) delivered.set(a.part, (delivered.get(a.part) ?? 0) + 1);
  }
  return {
    attempts: attempts.length,
    bodyBytes: attempts.reduce((sum, a) => sum + a.bodyBytes, 0),
    /** Part number → how many times the node accepted it (answered 2xx), whether or not the client got the answer. */
    accepted,
    /** Part number → how many times the client was given a 2xx answer for it. */
    delivered,
    cutAttempts: attempts
      .filter((a) => a.cut !== undefined)
      .map((a) => ({
        part: a.part,
        cut: a.cut,
        bodyBytes: a.bodyBytes,
      })),
  };
}
