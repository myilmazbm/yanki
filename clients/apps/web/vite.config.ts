import { createHmac } from 'node:crypto';
import { mkdirSync, readdirSync, readFileSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { brotliCompressSync, constants as zlibConstants, gzipSync } from 'node:zlib';
import tailwindcss from '@tailwindcss/vite';
import react from '@vitejs/plugin-react';
import { build, defineConfig } from 'vite';
import type { Plugin, ProxyOptions } from 'vite';
import { reactCompiler } from './react-compiler.ts';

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

/**
 * Where the production build puts the source maps (P17 (d)): beside `dist`, never in it. They
 * are kept to decode client error reports; the published `web` folder and the MSI carry `dist`
 * only, so the maps are never served. Emptied at the start of every build.
 */
const SOURCE_MAPS_DIR = fileURLToPath(new URL('./sourcemaps', import.meta.url));

/** Text formats worth compressing; images and fonts are compressed already. */
const COMPRESSIBLE = /\.(?:js|mjs|css|html|svg|json|txt|xml|webmanifest|wasm|ico)$/i;
/** Smaller files are served as they are (the rule the MSI script's compression step used). */
const MIN_COMPRESS_BYTES = 1024;

/** `x.br` / `x.gz` beside `x` when the variant saves at least a tenth. */
function compressed(raw: Buffer): { br: Buffer | null; gz: Buffer | null } {
  const worth = (variant: Buffer): Buffer | null =>
    variant.byteLength <= raw.byteLength * 0.9 ? variant : null;
  const br = brotliCompressSync(raw, {
    params: {
      [zlibConstants.BROTLI_PARAM_QUALITY]: zlibConstants.BROTLI_MAX_QUALITY,
      [zlibConstants.BROTLI_PARAM_SIZE_HINT]: raw.byteLength,
    },
  });
  const gz = gzipSync(raw, { level: 9 });
  // The gzip header names the operating system that wrote it (byte 9: 10 on Windows, 3 on
  // Linux); "unknown" makes the bytes the same on every build machine. No header CRC is written,
  // so nothing else depends on it.
  gz[9] = 255;
  return { br: worth(br), gz: worth(gz) };
}

function filesUnder(dir: string): string[] {
  return readdirSync(dir, { withFileTypes: true }).flatMap((entry) => {
    const path = join(dir, entry.name);
    return entry.isDirectory() ? filesUnder(path) : [path];
  });
}

/**
 * The production build's output rules (P17 (d), (e)): source maps move out of `dist`, then every
 * compressible file of `dist` gets a `.br` and a `.gz` copy, the same bytes for the same input
 * (fixed levels, no timestamps; the hosting serves them by `Accept-Encoding`).
 */
function buildOutput(): Plugin {
  let outDir = '';
  return {
    name: 'yanki-build-output',
    apply: 'build',
    enforce: 'post',
    configResolved(config) {
      outDir = resolve(config.root, config.build.outDir);
    },
    buildStart() {
      rmSync(SOURCE_MAPS_DIR, { recursive: true, force: true });
    },
    writeBundle(_options, bundle) {
      for (const fileName of Object.keys(bundle)) {
        if (!fileName.endsWith('.map')) continue;
        const target = join(SOURCE_MAPS_DIR, fileName);
        mkdirSync(dirname(target), { recursive: true });
        renameSync(join(outDir, fileName), target);
      }
    },
    closeBundle() {
      for (const path of filesUnder(outDir)) {
        if (!COMPRESSIBLE.test(path)) continue;
        const raw = readFileSync(path);
        if (raw.byteLength < MIN_COMPRESS_BYTES) continue;
        const { br, gz } = compressed(raw);
        if (br !== null) writeFileSync(`${path}.br`, br);
        if (gz !== null) writeFileSync(`${path}.gz`, gz);
      }
    },
  };
}

/** The service worker's source and the file it becomes (`src/sw/shared.ts` `WORKER_URL`). */
const WORKER_ENTRY = fileURLToPath(new URL('./src/sw/worker.ts', import.meta.url));
const WORKER_FILE = 'sw.js';

/**
 * The service worker (M5, T15 d): built on its own, after the application, into `dist/sw.js` at
 * the root (its scope is the whole application; `assets/` would narrow it), one classic script
 * with everything it uses inside, so it shares no chunk with the application and the first load
 * does not change. Not content-hashed: the browser checks it for updates by its fixed name (the
 * hosting serves it revalidated, like `index.html`). No source map. `buildOutput` compresses it
 * with the rest of `dist`.
 */
function serviceWorker(): Plugin {
  let outDir = '';
  return {
    name: 'yanki-service-worker',
    apply: 'build',
    configResolved(config) {
      outDir = resolve(config.root, config.build.outDir);
    },
    async writeBundle() {
      await build({
        configFile: false,
        logLevel: 'warn',
        publicDir: false,
        build: {
          target: 'es2022',
          outDir,
          emptyOutDir: false,
          copyPublicDir: false,
          sourcemap: false,
          minify: true,
          lib: {
            entry: WORKER_ENTRY,
            formats: ['iife'],
            name: 'yankiServiceWorker',
            fileName: () => WORKER_FILE,
          },
        },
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
  plugins: [
    react(),
    // The one definition the component tests use too (react-compiler.ts).
    reactCompiler(),
    tailwindcss(),
    devSession(),
    serviceWorker(),
    buildOutput(),
  ],
  build: {
    target: 'es2022',
    outDir: 'dist',
    // Every asset is a file: no data: URI the production CSP would have to allow.
    assetsInlineLimit: 0,
    // Maps are written for decoding client error reports, not referenced from the bundles, and
    // moved out of dist (buildOutput).
    sourcemap: 'hidden',
    rolldownOptions: {
      output: {
        // The first load is two scripts (m5-web-diet): every module the entry reaches by static
        // imports (rolldown's `$initial` tag) goes into the entry's chunk, the libraries among them
        // into one chunk of their own. Left to itself, rolldown cut what the entry shares with lazy
        // parts into a dozen small first-load chunks (13 requests); fewer files compress better and
        // carry fewer imports and exports between the pieces: 6.43 kB gzip less, 4 requests (the
        // two scripts, rolldown's 0.4 kB runtime helper, the stylesheet; README, "İlk yük"). Two
        // scripts, not one: one script of 720 kB made the cold open 30 to 140 ms slower at native
        // speed in two passes of web-perf (likely the lost parallel compile); the two scripts
        // measured even with the old split in two passes. Lazy parts import what they
        // share with the first load from these chunks, already loaded; what only lazy parts share
        // stays in shared lazy chunks. A module reached from the entry by a chain of static imports
        // ships whole in the entry's chunk, exports only lazy parts use included. For the app's own
        // barrels (no `sideEffects: false`) a re-export counts as reaching the module, so a module
        // only lazy parts use is imported from its own path, never through `ui/` or `data/`. For
        // @yanki/core and @yanki/hooks (`sideEffects: false`) a barrel's re-export does not count;
        // an import from first-load code does, even of a constant that gets inlined (this is how
        // core's sync/featureLevel.ts came in). Lazy-only code is not added to such a module.
        codeSplitting: {
          groups: [
            { name: 'vendor', tags: ['$initial'], test: /[\\/]node_modules[\\/]/, priority: 1 },
            { name: 'app', tags: ['$initial'] },
          ],
        },
      },
      // Every other log goes on to Vite's own handler unchanged: it prints warnings and fails the
      // build on an import it cannot resolve.
      onLog(level, log, handler) {
        // Tailwind's generated CSS has no source map to chain; the JS maps are what matters.
        if (
          level === 'warn' &&
          log.code === 'SOURCEMAP_BROKEN' &&
          log.plugin?.startsWith('@tailwindcss/vite')
        )
          return;
        handler(level, log);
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
