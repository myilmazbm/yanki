// The run's output folder as the watchdog matches it (watchdog.ts): the processes it stops are those whose command line
// carries this folder followed by a path separator (their profile or data folder lives in it). A folder that is too
// general would match processes that are not ours (the owner's Edge, another application's WebView2), so main.ts
// refuses to start with one and the watchdog stops no process for one. No playwright import: the watchdog loads this.
import { homedir, tmpdir } from 'node:os';
import { parse, resolve, sep } from 'node:path';

/** The folder, resolved, lower-cased, with one trailing separator: what a command line must contain to be ours. */
export function outMarker(out: string): string {
  const full = resolve(out).toLowerCase();
  return full.endsWith(sep) ? full : full + sep;
}

/**
 * Why `out` may not be the run's output folder, or null: a drive's root, or a folder that is (or holds) the user's
 * profile, its AppData folders or the temporary folder, where other programs keep their own browser profiles.
 */
export function outTooGeneral(out: string): string | null {
  const marker = outMarker(out);
  if (resolve(out) === parse(resolve(out)).root) return 'a drive root';
  const general = [
    homedir(),
    tmpdir(),
    process.env.LOCALAPPDATA,
    process.env.APPDATA,
    process.env.USERPROFILE,
    process.env.TEMP,
    process.env.TMP,
  ].filter((p): p is string => p !== undefined && p !== '');
  for (const g of general)
    if (outMarker(g).startsWith(marker))
      return 'the user profile, an AppData folder or the temporary folder itself, or a folder above one';
  return null;
}
