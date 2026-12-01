// The production build of the web application into a folder of the caller's choice. One helper
// for the end-to-end rig and the web measurement script (clients/tools/web-perf), so both measure
// and test the build the node serves: `vite build` with the app's own config (source maps out of
// the output, .br and .gz beside each file), only the output folder differs.
import { spawn } from 'node:child_process';
import { createRequire } from 'node:module';
import { dirname, join } from 'node:path';
import { webRoot } from './paths.ts';

export interface WebBuildOptions {
  /** Where the build goes; emptied first. */
  readonly outDir: string;
  /** Extra environment of the build (`VITE_*` switches). */
  readonly env?: Readonly<Record<string, string>>;
  /** `false` keeps names readable (profiling). Default: the product's minified build. */
  readonly minify?: boolean;
}

/** Runs `vite build` of clients/apps/web; rejects when it fails. */
export function buildWeb(options: WebBuildOptions): Promise<void> {
  const fromWeb = createRequire(join(webRoot, 'package.json'));
  const vite = join(dirname(fromWeb.resolve('vite/package.json')), 'bin', 'vite.js');
  const args = [vite, 'build', '--outDir', options.outDir, '--emptyOutDir', '--logLevel', 'warn'];
  if (options.minify === false) args.push('--minify', 'false');
  return new Promise((resolve, reject) => {
    const child = spawn(process.execPath, args, {
      cwd: webRoot,
      stdio: 'inherit',
      env: { ...process.env, ...options.env },
      windowsHide: true,
    });
    child.on('error', reject);
    child.on('exit', (code) => {
      if (code === 0) resolve();
      else reject(new Error(`vite build exited with ${String(code)}`));
    });
  });
}
