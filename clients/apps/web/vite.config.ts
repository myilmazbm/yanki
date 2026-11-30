import { createHmac } from 'node:crypto';
import { readFileSync } from 'node:fs';
import babel from '@rolldown/plugin-babel';
import tailwindcss from '@tailwindcss/vite';
import react, { reactCompilerPreset } from '@vitejs/plugin-react';
import { defineConfig } from 'vite';
import type { Plugin, ProxyOptions } from 'vite';

/**
 * The node `pnpm dev` talks to. Its `Yanki:Server:PublicUrl` must be this same origin: the proxy
 * rewrites `Origin` to it (development configuration only, decision T13), so the node's cookie
 * and `Origin` rules apply unchanged and nothing is added to the product for development.
 */
const DEV_NODE = process.env.YANKI_DEV_NODE ?? 'https://localhost:8443';

/** Name of the browser session cookie (`docs/identity-sessions.md`). */
const SESSION_COOKIE = '__Host-yanki_session';

/** Same derivation as `server/tools/Shared/LoadSessionTokens.cs` and the same variable. */
const RUN_SECRET_VARIABLE = 'YANKILOAD_RUN_SECRET';
const LOAD_SESSION_CONTEXT = 'yanki-load-session/v1/';

function proxyTo(target: string, ws: boolean): ProxyOptions {
  const origin = new URL(target).origin;
  return {
    target,
    ws,
    changeOrigin: true,
    // A local node runs on the ASP.NET development certificate, which Node does not trust.
    secure: false,
    configure(proxy) {
      proxy.on('proxyReq', (request) => {
        if (request.getHeader('origin') !== undefined) request.setHeader('origin', origin);
      });
      proxy.on('proxyReqWs', (request) => {
        request.setHeader('origin', origin);
      });
    },
  };
}

/**
 * `GET /__dev/session?user=<ordinal>` (dev server only): puts the session of a seeded user into
 * the browser as the node's own cookie. The token is derived like the load tools derive it from
 * the seed's run secret (`docs/load-tools.md`): `yanki-seed` wrote its hash, so the node knows the
 * session; no sign-in endpoint is added to the product. The token is never printed or logged.
 */
function devSession(): Plugin {
  return {
    name: 'yanki-dev-session',
    apply: 'serve',
    configureServer(server) {
      server.middlewares.use('/__dev/session', (request, response) => {
        const secret = process.env[RUN_SECRET_VARIABLE];
        const ordinal = new URL(request.url ?? '', 'http://dev').searchParams.get('user') ?? '0';
        response.setHeader('Cache-Control', 'no-store');
        if (secret === undefined || secret.length < 32 || !/^\d{1,9}$/.test(ordinal)) {
          response.statusCode = 400;
          response.setHeader('Content-Type', 'text/plain; charset=utf-8');
          response.end(
            `Set ${RUN_SECRET_VARIABLE} (the seed's run secret, 32+ characters) before pnpm dev and pass ?user=<ordinal>.\n`,
          );
          return;
        }
        const token = createHmac('sha256', secret)
          .update(LOAD_SESSION_CONTEXT + String(Number(ordinal)), 'ascii')
          .digest('base64url');
        server.config.logger.info(`dev session cookie set for seeded user ${ordinal}`);
        response.statusCode = 303;
        response.setHeader(
          'Set-Cookie',
          `${SESSION_COOKIE}=${token}; Path=/; Secure; HttpOnly; SameSite=Lax`,
        );
        response.setHeader('Location', '/');
        response.end();
      });
    },
  };
}

const { version } = JSON.parse(
  readFileSync(new URL('./package.json', import.meta.url), 'utf8'),
) as {
  version: string;
};

export default defineConfig({
  define: { __YANKI_WEB_VERSION__: JSON.stringify(version) },
  plugins: [react(), babel({ presets: [reactCompilerPreset()] }), tailwindcss(), devSession()],
  build: {
    target: 'es2022',
    outDir: 'dist',
    // Every asset is a file: no data: URI the production CSP would have to allow.
    assetsInlineLimit: 0,
    // Maps are written for decoding client error reports but not referenced from the bundles.
    sourcemap: 'hidden',
    rolldownOptions: {
      onwarn(warning, warn) {
        // Tailwind's generated CSS has no source map to chain; the JS maps are what matters.
        if (warning.code === 'SOURCEMAP_BROKEN' && warning.plugin?.startsWith('@tailwindcss/vite'))
          return;
        warn(warning);
      },
    },
  },
  server: {
    port: 5173,
    strictPort: true,
    proxy: {
      '/api': proxyTo(DEV_NODE, false),
      '/ws': proxyTo(DEV_NODE, true),
    },
  },
});
