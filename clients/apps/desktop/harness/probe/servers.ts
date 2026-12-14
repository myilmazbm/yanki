// The two loopback origins of the media scenarios (harness/media.ts) and the CI probe (media-probe.ts). A is what the
// shell pins: it answers /api/v1/ping with its own publicOrigin and serves the page with its frames. B is "another
// origin": frames inside A's page, and a page the window reaches by a redirect from A. 127.0.0.1 only.
import { createServer } from 'node:http';
import type { Server } from 'node:http';
import type { Socket } from 'node:net';
import { freePort } from '../../../web/e2e/rig/server.ts';
import { FRAME_PAGE, PROBE_JS, mainPage, nestPage } from './page.ts';

export interface Origin {
  readonly origin: string;
  /** The page's beacons (`/beacon/<name>`), as they arrived: the ring scenarios' proof that the page acted in time. */
  readonly beacons: { readonly name: string; readonly at: number }[];
  /** More answers by path (the ring scenarios' update manifest and package). */
  readonly routes: Map<string, { readonly type: string; readonly body: Buffer }>;
  close(): Promise<void>;
}

async function startOrigin(page: (self: string) => string, nest: string): Promise<Origin> {
  const beacons: { name: string; at: number }[] = [];
  const routes = new Map<string, { type: string; body: Buffer }>();
  const port = await freePort();
  const origin = `http://127.0.0.1:${String(port)}`;
  const sockets = new Set<Socket>();
  const server: Server = createServer((req, res) => {
    const path = (req.url ?? '/').split('?')[0] ?? '/';
    const send = (
      status: number,
      type: string,
      body: string,
      extra: Record<string, string> = {},
    ) => {
      res.writeHead(status, { 'content-type': type, 'cache-control': 'no-store', ...extra });
      res.end(body);
    };
    const route = routes.get(path);
    if (route !== undefined) {
      res.writeHead(200, { 'content-type': route.type, 'cache-control': 'no-store' });
      res.end(route.body);
      return;
    }
    if (path.startsWith('/beacon/')) {
      beacons.push({ name: path.slice('/beacon/'.length), at: Date.now() });
      req.resume();
      send(204, 'text/plain', '');
      return;
    }
    switch (path) {
      case '/':
        send(200, 'text/html; charset=utf-8', page(origin));
        return;
      case '/frame.html':
        send(200, 'text/html; charset=utf-8', FRAME_PAGE);
        return;
      case '/nest.html':
        send(200, 'text/html; charset=utf-8', nest);
        return;
      case '/probe.js':
        send(200, 'text/javascript; charset=utf-8', PROBE_JS);
        return;
      case '/api/v1/ping':
        send(
          200,
          'application/json',
          JSON.stringify({
            version: '1',
            nodeId: 'media',
            roles: ['api'],
            time: new Date().toISOString(),
            publicOrigin: origin,
          }),
        );
        return;
      default:
        if (path.startsWith('/redirect/'))
          send(302, 'text/plain', '', {
            location: decodeURIComponent(path.slice('/redirect/'.length)),
          });
        else send(404, 'text/plain', 'not found');
    }
  });
  server.on('connection', (s) => {
    sockets.add(s);
    s.on('close', () => sockets.delete(s));
  });
  await new Promise<void>((ok) => server.listen(port, '127.0.0.1', ok));
  return {
    origin,
    beacons,
    routes,
    close: () =>
      new Promise<void>((done) => {
        for (const s of sockets) s.destroy();
        server.close(() => {
          done();
        });
      }),
  };
}

/** The pair: A (pinned) with its frames, and B. */
export async function startPair(): Promise<{ a: Origin; b: Origin }> {
  const b = await startOrigin(() => FRAME_PAGE, FRAME_PAGE);
  const a = await startOrigin(() => mainPage(b.origin), nestPage(b.origin));
  return { a, b };
}
