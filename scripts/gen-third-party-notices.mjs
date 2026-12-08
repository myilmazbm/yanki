#!/usr/bin/env node
// Generates the dependency part of THIRD-PARTY-NOTICES.md: every NuGet package that ends up in yanki.exe or next to it,
// every npm package that ends up in the published web application, every Rust crate that is compiled for the desktop
// application, with version, licence and the licence and notice texts. Everything above the generated marker in the
// file is kept as written (the hand-written entries, such as the emoji data).
//
//   node scripts/gen-third-party-notices.mjs           rewrite the generated part
//   node scripts/gen-third-party-notices.mjs --check   exit 1 when the file's package lists differ from the inputs
//   node scripts/gen-third-party-notices.mjs --check --release
//                                                      the release gate: what --check does, then exit 2 when the
//                                                      committed file lists a package as pending (releaseGate below);
//                                                      CI runs it on release tags before an installer is uploaded.
//                                                      Plain --check never fails for a pending package, so a decision
//                                                      that takes days does not turn main red; --release alone is refused
//
// Inputs, read locally; the script makes no network request:
//   server/src/Yanki.Server/obj/project.assets.json    the restore output of yanki.exe (`dotnet restore server/Yanki.slnx`)
//   clients/pnpm-lock.yaml                             the npm lock file; the closure of @yanki/web's dependencies and
//                                                      the build tools that write code into the bundle (BUILD_INJECTED)
//   clients/apps/desktop/src-tauri/Cargo.lock          the desktop shell's lock file
//   the platform manifests of the shared frameworks    <dotnet root>/packs/<framework>.Ref/<version>/data
//   (generation only) the NuGet package folder         licence metadata (.nuspec) and licence and notice files
//   (generation only) clients/node_modules             licence field and licence and notice files (`pnpm install`)
//   (generation only) cargo's registry sources         `cargo metadata` and `cargo tree` with --offline --locked
//                                                      (cargo's own commands, told not to touch the network) give the
//                                                      crates of the desktop target, their use and where their sources
//                                                      are; a build or `cargo fetch` of the shell has put them there
//
// --check needs only the first four and the shell's Cargo.toml (no node_modules, no package folder, no cargo): it
// compares the package names and versions the inputs give with the tables in the file, and the fingerprint of
// Cargo.lock and Cargo.toml with the one the file records (the manifest's features decide which crates are built and how
// each is used), so CI can run it right after `dotnet restore`.
//
// Exit codes: 0 done (or up to date); 1 the file is behind (--check) or an input is missing; 2 generated, but a package
// is pending: the owner must decide on it before a release (under --check --release: the file is up to date, but it
// lists a pending package). One rule for NuGet, npm and crates: a package is pending
// only when it is distributed (it ends up in yanki.exe or next to it, in the published web application, or compiled
// into the desktop executable) AND either its licence is not plainly permissive, or it brings material or binaries
// under other or unstated terms into the distributed program. Everything else that deserves a look is reported and
// leaves the exit code alone:
//   - a package whose licence is plainly permissive but that carries no licence text gets the standard text, with a note
//     that says whether the package names a holder;
//   - a crate that is used only at build time or is not built is listed with its text and reported when its licence is
//     not plainly permissive or it carries material under other terms, but it is not distributed;
//   - material under other terms inside a crate (a third-party licence file, vendored sources, binaries) that a reading
//     found to be tests, examples, benches or build-machine tools only (REVIEWED_OTHER_TERMS, REVIEWED_BUNDLED).
// Material inside a crate that is compiled into the executable and has not been read yet counts as unstated terms:
// pending until someone reads it and records the reading in one of those two lists.
//
// The owner's decisions (ACCEPTED_BY_OWNER): a package the rule above makes pending is accepted only when it is in that
// list by its exact ecosystem and name AND the licence identity the list records is the one the package ships: the SPDX
// expression where the package states one, the SHA-256 of the licence file's bytes where it only points at a file, the
// native files a NuGet package lays down, and for a crate every piece of material that made it pending (the expression
// when it is not plainly permissive; bundled files and other-terms files, by path, that a reading found compiled in).
// The version is not part of the identity: an update under the same identity stays accepted. Anything else (a changed
// expression or text, new material, a package not in the list) is pending as before, and the exit code is 2 as before.
// An accepted package is listed under "Accepted by the owner's decision" with the condition the project observes.
//
// Licence texts the generator adds from outside a package (COMPANION_LICENSES): the WebView2 SDK's licence for the loader
// that webview2-com-sys links statically, committed under scripts/licenses/ from Microsoft's own package of the SDK
// version the crate was built from. The generator stops with exit code 1 when the crate's SDK version is not the version
// the committed text names, so that the text is renewed when the crate moves.

import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { existsSync, readdirSync, readFileSync, realpathSync, statSync, writeFileSync } from 'node:fs';
import { homedir } from 'node:os';
import { delimiter, dirname, join, relative, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const repoRoot = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const noticesPath = join(repoRoot, 'THIRD-PARTY-NOTICES.md');
const assetsPath = join(repoRoot, 'server/src/Yanki.Server/obj/project.assets.json');
const lockPath = join(repoRoot, 'clients/pnpm-lock.yaml');
const webImporter = 'apps/web';
const clientsRoot = join(repoRoot, 'clients');
const licenseDir = join(repoRoot, 'scripts/licenses');
const desktopDir = join(repoRoot, 'clients/apps/desktop/src-tauri');
const cargoLockPath = join(desktopDir, 'Cargo.lock');
const cargoManifestPath = join(desktopDir, 'Cargo.toml');
// The target the desktop application is built for: Windows on x64 (the shell's build names no other).
const DESKTOP_TARGET = 'x86_64-pc-windows-msvc';

const MARKER =
  '<!-- Generated by scripts/gen-third-party-notices.mjs from server/src/Yanki.Server/obj/project.assets.json, ' +
  'clients/pnpm-lock.yaml and clients/apps/desktop/src-tauri/Cargo.lock. Do not edit below this line; run the script. -->';
const SERVER_HEADING = '## yanki.exe and the files next to it';
const WEB_HEADING = '## The web application';
const DESKTOP_HEADING = '## The desktop application';
const DESKTOP_OTHER_HEADING = '## The desktop application: crates of other targets';
const FINGERPRINT_LABEL = 'Cargo.lock and Cargo.toml fingerprint';
const PENDING_HEADING = '## Decision pending';
const TEXTS_HEADING = '## Licence and notice texts';

// Licences that need nothing but their text (and a NOTICE file where the package has one) to be redistributed.
const PERMISSIVE = new Set([
  '0BSD',
  'Apache-2.0',
  'BSD-2-Clause',
  'BSD-3-Clause',
  'BlueOak-1.0.0',
  'CC0-1.0',
  'ISC',
  'MIT',
  'MIT-0',
  'Unicode-3.0',
  'Zlib',
]);

// Development tools of @yanki/web whose own code `vite build` writes into the published files. A parent names the
// package whose lock entry resolves the version; without one it is a devDependency of @yanki/web.
const BUILD_INJECTED = [
  // The generated stylesheet: preflight and the utility classes.
  { name: 'tailwindcss' },
  // The module preload helper and polyfill.
  { name: 'vite' },
  // Vite's bundler: the runtime helpers for CommonJS interop (React is CommonJS).
  { name: 'rolldown', parent: 'vite' },
];

// NuGet packages whose nuspec names a licence file instead of an SPDX expression: read and classified by hand. A
// package with a licence file that is not listed here is reported, never guessed.
const REVIEWED_LICENSE_FILES = new Map([
  ['J2N', 'Apache-2.0'],
  ['Lucene.Net', 'Apache-2.0'],
  ['Lucene.Net.Analysis.Common', 'Apache-2.0'],
]);

const WEBVIEW2_LOADER_FILES = [
  'arm64/WebView2Loader.dll',
  'arm64/WebView2Loader.dll.lib',
  'arm64/WebView2LoaderStatic.lib',
  'x64/WebView2Loader.dll',
  'x64/WebView2Loader.dll.lib',
  'x64/WebView2LoaderStatic.lib',
  'x86/WebView2Loader.dll',
  'x86/WebView2Loader.dll.lib',
  'x86/WebView2LoaderStatic.lib',
];

// The owner's decisions on packages that the rule makes pending (see the head of this file). `identity` is what was
// accepted; the generator compares it with what the package ships, field by field, and a difference makes the package
// pending again. `condition` is what the project observes for it, printed in the file.
export const ACCEPTED_BY_OWNER = [
  {
    ecosystem: 'nuget',
    name: 'Microsoft.Data.SqlClient.SNI.runtime',
    decided: '2026-12-08',
    where: 'yanki.exe',
    identity: {
      licenseFile: 'LICENSE.txt',
      sha256: '9335e8bad875dd7be4eebd55d2335eb6433d1cea61aadb3817af7807bef8932a',
      natives: ['Microsoft.Data.SqlClient.SNI.dll'],
    },
    condition:
      'its Distributable Code terms (reproduced below): the native library is shipped unmodified, in object code form, ' +
      "only as part of yanki.exe's program files and never on its own, and Microsoft's trademarks are not used in the " +
      "product's name",
  },
  {
    ecosystem: 'nuget',
    name: 'Microsoft.Identity.Client.NativeInterop',
    decided: '2026-12-08',
    where: 'yanki.exe',
    identity: {
      licenseFile: 'LICENSE',
      sha256: '0fe665c2ada5962fd01190ab5b2947b9a9d2c625a9f8225577441eb3256e14e3',
      natives: ['msalruntime.dll'],
    },
    condition:
      'only the managed assembly is distributed, unmodified (it comes with Microsoft.Data.SqlClient); the native broker ' +
      'library msalruntime.dll is not installed: the MSI excludes it and Install-Yanki.ps1 leaves it out, and the install ' +
      'test (deploy/windows/msi/Test-Msi.ps1) checks that it is absent',
  },
  {
    ecosystem: 'npm',
    name: 'isbot',
    decided: '2026-12-08',
    where: 'web application',
    identity: { expression: 'Unlicense' },
    condition: 'a public-domain dedication that asks for nothing; its text is reproduced below as the package ships it',
  },
  {
    ecosystem: 'cargo',
    name: 'option-ext',
    decided: '2026-12-08',
    where: 'desktop application, compiled in',
    identity: { expression: 'MPL-2.0', material: [] },
    sourcePointer: true,
    condition:
      'MPL-2.0 section 3.2: the crate is compiled in unmodified, its licence text is reproduced below, and the recipient is ' +
      'told where the source code of exactly the distributed version is',
  },
  // The SDK package's NOTICE.txt (Antlr3.Runtime, StringTemplate4) covers its tools/wv2winrt code generator only, not the
  // loader: the crate's x64/WebView2LoaderStatic.lib is byte-identical to the package's build/native/x64 copy (1.0.3800.47)
  // and names neither component, so nothing of NOTICE.txt is reproduced.
  {
    ecosystem: 'cargo',
    name: 'webview2-com-sys',
    decided: '2026-12-08',
    where: 'desktop application, compiled in',
    identity: {
      expression: 'MIT',
      material: [{ kind: 'bundled', files: WEBVIEW2_LOADER_FILES }],
      companionSha256: '0af8f1b807512aae39c2ac1aa4d0cae65cabecb6fd554b8439a5162a0d6eca55',
    },
    condition:
      "Microsoft's WebView2 loader (x64/WebView2LoaderStatic.lib) is linked statically and unmodified; the WebView2 SDK's " +
      'licence, which asks binary redistributions to reproduce its notice, is reproduced below from the SDK package the ' +
      'crate was built from',
  },
];

const check = process.argv.includes('--check');
const release = process.argv.includes('--release');

function fail(message) {
  console.error(`gen-third-party-notices: ${message}`);
  process.exit(1);
}

function readText(path) {
  return readFileSync(path, 'utf8').replace(/^﻿/, '').replace(/\r\n?/g, '\n').trimEnd();
}

function compareOrdinal(a, b) {
  return a < b ? -1 : a > b ? 1 : 0;
}

// ---------------------------------------------------------------------------------------------------------------------
// NuGet: yanki.exe and the files next to it

function findDotnetRoot() {
  const candidates = [process.env.DOTNET_ROOT, process.env.DOTNET_INSTALL_DIR];
  for (const dir of (process.env.PATH ?? '').split(delimiter)) {
    for (const exe of ['dotnet.exe', 'dotnet']) {
      const path = join(dir, exe);
      if (dir && existsSync(path) && statSync(path).isFile()) candidates.push(dirname(realpathSync(path)));
    }
  }
  return candidates.find((dir) => dir && existsSync(join(dir, 'packs')));
}

function versionKey(version) {
  return version.split(/[.-]/).map((part) => (/^\d+$/.test(part) ? part.padStart(8, '0') : part));
}

function newestVersionDir(parent, prefix) {
  if (!existsSync(parent)) return undefined;
  const versions = readdirSync(parent).filter((name) => name.startsWith(prefix));
  versions.sort((a, b) => compareOrdinal(versionKey(a).join('.'), versionKey(b).join('.')));
  return versions.length === 0 ? undefined : join(parent, versions[versions.length - 1]);
}

/** File names (lowercase) that the shared frameworks supply: a package whose assemblies are all among them ships the framework's copy. */
function sharedFrameworkFiles(frameworks, tfmVersion) {
  const root = findDotnetRoot();
  if (!root) fail('no .NET SDK found (DOTNET_ROOT or dotnet on PATH); its targeting packs say which assemblies the shared frameworks supply.');
  const files = new Set();
  for (const framework of frameworks) {
    const pack = newestVersionDir(join(root, 'packs', `${framework}.Ref`), `${tfmVersion}.`);
    const manifest = pack && join(pack, 'data', 'PlatformManifest.txt');
    if (!manifest || !existsSync(manifest)) fail(`no ${framework}.Ref ${tfmVersion} targeting pack under ${join(root, 'packs')}.`);
    for (const line of readText(manifest).split('\n')) {
      const name = line.split('|')[0].trim().toLowerCase();
      if (name) files.add(name);
    }
  }
  return files;
}

function readServerPackages() {
  if (!existsSync(assetsPath)) {
    fail(`${relative(repoRoot, assetsPath)} is missing: run \`dotnet restore server/Yanki.slnx\` first.`);
  }
  const assets = JSON.parse(readFileSync(assetsPath, 'utf8'));
  const tfm = Object.keys(assets.project.frameworks)[0];
  const tfmVersion = /^net(\d+\.\d+)$/.exec(tfm)?.[1];
  if (!tfmVersion) fail(`unexpected target framework '${tfm}' in ${relative(repoRoot, assetsPath)}.`);
  // The RID-specific target when the restore had one; otherwise the plain one with its runtime targets.
  const targetKey = Object.keys(assets.targets).find((key) => key === `${tfm}/win-x64`) ?? tfm;
  const target = assets.targets[targetKey];
  const frameworks = ['Microsoft.NETCore.App', ...Object.keys(assets.project.frameworks[tfm].frameworkReferences ?? {})];
  const shared = sharedFrameworkFiles([...new Set(frameworks)], tfmVersion);

  const packages = [];
  for (const [key, entry] of Object.entries(target)) {
    if (entry.type !== 'package') continue;
    const [id, version] = key.split('/');
    const real = (assetMap) => Object.keys(assetMap ?? {}).filter((path) => !path.endsWith('/_._'));
    const runtime = [...real(entry.runtime), ...real(entry.resource)];
    const native = real(entry.native);
    for (const [path, info] of Object.entries(entry.runtimeTargets ?? {})) {
      if (path.endsWith('/_._') || !['win', 'win-x64'].includes(info.rid)) continue;
      (info.assetType === 'native' ? native : runtime).push(path);
    }
    if (runtime.length === 0 && native.length === 0) continue; // analyzers, build tasks: nothing ships
    const managed = runtime.map((path) => path.split('/').pop().toLowerCase());
    if (native.length === 0 && managed.every((name) => shared.has(name))) continue; // the framework's copy ships
    packages.push({ ecosystem: 'nuget', name: id, version, natives: native.map((path) => path.split('/').pop()) });
  }
  packages.sort((a, b) => compareOrdinal(a.name.toLowerCase(), b.name.toLowerCase()));
  return { packages, tfmVersion, frameworks: [...new Set(frameworks)] };
}

function nugetRoot() {
  return process.env.NUGET_PACKAGES ?? join(homedir(), '.nuget', 'packages');
}

function xmlValue(xml, tag) {
  const match = new RegExp(`<${tag}(\\s[^>]*)?>([\\s\\S]*?)</${tag}>`).exec(xml);
  if (!match) return undefined;
  const value = match[2]
    .replace(/&lt;/g, '<')
    .replace(/&gt;/g, '>')
    .replace(/&quot;/g, '"')
    .replace(/&apos;/g, "'")
    .replace(/&amp;/g, '&')
    .trim();
  return { attributes: match[1] ?? '', value };
}

/** Licence and notice files at the top of a package folder (one per name, whatever the file system's case). */
function packageFiles(dir) {
  const seen = new Map();
  for (const name of readdirSync(dir)) {
    const path = join(dir, name);
    if (!statSync(path).isFile()) continue;
    const lower = name.toLowerCase();
    if (seen.has(lower)) continue;
    if (/^(licen[cs]e|copying)(\.(txt|md|markdown))?$/.test(lower) || /^licen[cs]e[-_.]/.test(lower)) {
      seen.set(lower, { kind: 'license', path });
    } else if (/^(notice|third-party-notices|thirdpartynotices)(\.(txt|md))?$/.test(lower)) {
      seen.set(lower, { kind: 'notice', path });
    }
  }
  return [...seen.values()].sort((a, b) => compareOrdinal(a.path, b.path));
}

function describeNugetPackage(pkg) {
  const dir = join(nugetRoot(), pkg.name.toLowerCase(), pkg.version.toLowerCase());
  const nuspec = existsSync(dir) ? readdirSync(dir).find((name) => name.toLowerCase().endsWith('.nuspec')) : undefined;
  if (!nuspec) return { ...pkg, license: 'unknown', problem: `not in the NuGet package folder (${nugetRoot()}): restore first` };
  const xml = readFileSync(join(dir, nuspec), 'utf8');
  const license = xmlValue(xml, 'license');
  const copyright = xmlValue(xml, 'copyright')?.value ?? xmlValue(xml, 'authors')?.value ?? '';
  const files = packageFiles(dir);
  const notices = files.filter((file) => file.kind === 'notice').map((file) => readText(file.path));
  if (license && /type="expression"/.test(license.attributes)) {
    return { ...pkg, license: license.value, copyright, licenseText: undefined, notices };
  }
  if (license && /type="file"/.test(license.attributes)) {
    const path = join(dir, license.value);
    const text = existsSync(path) ? readText(path) : undefined;
    const reviewed = REVIEWED_LICENSE_FILES.get(pkg.name);
    return {
      ...pkg,
      license: reviewed ?? `see ${license.value} in the package`,
      // The licence's identity for the owner's decisions: the file's name and the SHA-256 of its bytes as shipped.
      licenseFile: license.value,
      licenseSha256: text === undefined ? undefined : createHash('sha256').update(readFileSync(path)).digest('hex'),
      copyright,
      licenseText: text,
      notices,
      problem: text === undefined ? `licence file ${license.value} missing from the package folder` : undefined,
    };
  }
  const url = xmlValue(xml, 'licenseUrl')?.value;
  return { ...pkg, license: url ? `licence at ${url}` : 'none declared', copyright, licenseText: undefined, notices };
}

// ---------------------------------------------------------------------------------------------------------------------
// npm: the published web application

/** The parts of pnpm-lock.yaml (lockfile v9) the closure needs: importers' dependencies and the snapshots' edges. */
function parseLock(text) {
  const importers = new Map();
  const snapshots = new Map();
  let section = '';
  let current;
  let field = '';
  let depName;
  for (const raw of text.split('\n')) {
    const line = raw.replace(/\r$/, '');
    if (line.trim() === '') continue;
    const indent = line.length - line.trimStart().length;
    const content = line.trim();
    if (indent === 0) {
      section = content.replace(/:.*$/, '');
      current = undefined;
      continue;
    }
    const unquote = (value) => value.replace(/^'(.*)'$/, '$1');
    if (section === 'importers') {
      if (indent === 2) {
        current = { dependencies: new Map(), devDependencies: new Map() };
        importers.set(unquote(content.replace(/:$/, '')), current);
      } else if (indent === 4) {
        field = content.replace(/:$/, '');
        depName = undefined;
      } else if (indent === 6) {
        depName = current && (field === 'dependencies' || field === 'optionalDependencies' || field === 'devDependencies') ? unquote(content.replace(/:$/, '')) : undefined;
      } else if (indent === 8 && current && depName && content.startsWith('version:')) {
        const target = field === 'devDependencies' ? current.devDependencies : current.dependencies;
        target.set(depName, content.slice('version:'.length).trim());
      }
    } else if (section === 'snapshots') {
      if (indent === 2) {
        const key = unquote(content.replace(/:( \{\})?$/, ''));
        current = { dependencies: new Map() };
        snapshots.set(key, current);
      } else if (indent === 4) {
        field = content.replace(/:$/, '');
      } else if (indent === 6 && current && (field === 'dependencies' || field === 'optionalDependencies')) {
        const colon = content.search(/: /);
        current.dependencies.set(unquote(content.slice(0, colon)), content.slice(colon + 2).trim());
      }
    }
  }
  return { importers, snapshots };
}

/** The top-level parenthesised groups of a snapshot version: the resolved peers, each one a snapshot key itself. */
function peerKeys(version) {
  const keys = [];
  let depth = 0;
  let start = -1;
  for (let i = 0; i < version.length; i++) {
    if (version[i] === '(') {
      if (depth === 0) start = i + 1;
      depth++;
    } else if (version[i] === ')') {
      depth--;
      if (depth === 0) keys.push(version.slice(start, i));
    }
  }
  return keys;
}

function splitKey(key) {
  const at = key.indexOf('@', 1);
  const name = key.slice(0, at);
  const full = key.slice(at + 1);
  return { name, version: full.replace(/\(.*$/, ''), full };
}

/** Node's resolution from a package's real folder: the nearest node_modules/<name> above it. */
function resolveFrom(dir, name) {
  for (let current = dir; ; current = dirname(current)) {
    const candidate = join(current, 'node_modules', name);
    if (existsSync(join(candidate, 'package.json'))) return realpathSync(candidate);
    if (dirname(current) === current) return undefined;
  }
}

function readWebPackages(withFolders) {
  if (!existsSync(lockPath)) fail(`${relative(repoRoot, lockPath)} is missing.`);
  const { importers, snapshots } = parseLock(readFileSync(lockPath, 'utf8'));
  if (!importers.has(webImporter)) fail(`importer ${webImporter} not found in ${relative(repoRoot, lockPath)}.`);
  const found = new Map();
  const missing = [];
  const visitedImporters = new Set();

  const visitSnapshot = (key, dir) => {
    const { name, version } = splitKey(key);
    // Type declarations are compile-time only: nothing of them is in the bundle.
    if (name.startsWith('@types/')) return;
    const id = `${name}@${version}`;
    const known = found.get(id);
    if (known?.keys.has(key)) return;
    const entry = known ?? { ecosystem: 'npm', name, version, dir, keys: new Set() };
    entry.keys.add(key);
    if (!entry.dir) entry.dir = dir;
    found.set(id, entry);
    const snapshot = snapshots.get(key);
    if (!snapshot) {
      missing.push(key);
      return;
    }
    for (const [child, childVersion] of snapshot.dependencies) {
      visitSnapshot(`${child}@${childVersion}`, withFolders && dir ? resolveFrom(dir, child) : undefined);
    }
    for (const peer of peerKeys(splitKey(key).full)) {
      const peerName = splitKey(peer).name;
      visitSnapshot(peer, withFolders && dir ? resolveFrom(dir, peerName) : undefined);
    }
  };

  const visitImporter = (path) => {
    if (visitedImporters.has(path)) return;
    visitedImporters.add(path);
    const importer = importers.get(path);
    if (!importer) {
      missing.push(path);
      return;
    }
    const dir = join(clientsRoot, path);
    for (const [name, version] of importer.dependencies) {
      if (version.startsWith('link:')) {
        visitImporter(relative(clientsRoot, resolve(dir, version.slice('link:'.length))).replace(/\\/g, '/'));
      } else {
        visitSnapshot(`${name}@${version}`, withFolders ? resolveFrom(dir, name) : undefined);
      }
    }
  };

  visitImporter(webImporter);

  // Build tools whose own code the build writes into the bundle: the package itself is listed, not its dependencies
  // (they run at build time only).
  const injected = new Map();
  for (const { name, parent } of BUILD_INJECTED) {
    const from = parent ? injected.get(parent) : undefined;
    const version = parent
      ? snapshots.get(from.key)?.dependencies.get(name)
      : importers.get(webImporter).devDependencies.get(name);
    if (!version) fail(`${name} not found in ${relative(repoRoot, lockPath)} (${parent ? `a dependency of ${parent}` : `a devDependency of ${webImporter}`}).`);
    const key = `${name}@${version}`;
    const dir = !withFolders ? undefined : parent ? from.dir && resolveFrom(from.dir, name) : resolveFrom(join(clientsRoot, webImporter), name);
    injected.set(name, { key, dir });
    const id = `${name}@${splitKey(key).version}`;
    if (!found.has(id)) found.set(id, { ecosystem: 'npm', name, version: splitKey(key).version, dir, keys: new Set([key]) });
  }

  if (missing.length > 0) fail(`not in ${relative(repoRoot, lockPath)}: ${missing.join(', ')}`);
  const packages = [...found.values()].map(({ keys, ...pkg }) => pkg);
  packages.sort((a, b) => compareOrdinal(`${a.name}@${a.version}`, `${b.name}@${b.version}`));
  return packages;
}

function describeNpmPackage(pkg) {
  if (!pkg.dir) return { ...pkg, license: 'unknown', problem: 'not installed under clients/node_modules: run pnpm install first' };
  const manifest = JSON.parse(readFileSync(join(pkg.dir, 'package.json'), 'utf8'));
  let license = manifest.license;
  if (typeof license === 'object' && license !== null) license = license.type;
  if (!license && Array.isArray(manifest.licenses)) license = manifest.licenses.map((item) => item.type).join(' OR ');
  const files = packageFiles(pkg.dir);
  const licenseFiles = files.filter((file) => file.kind === 'license');
  // The author's name (never an address): the holder line of a standard text when the package carries no licence file.
  const author = typeof manifest.author === 'string' ? manifest.author.replace(/\s*[<(].*$/, '').trim() : manifest.author?.name;
  return {
    ...pkg,
    copyright: author ? `Copyright (c) ${author}` : undefined,
    license: license ? String(license) : 'none declared',
    licenseText: licenseFiles.length > 0 ? licenseFiles.map((file) => readText(file.path)).join('\n\n') : undefined,
    notices: files.filter((file) => file.kind === 'notice').map((file) => readText(file.path)),
  };
}

// ---------------------------------------------------------------------------------------------------------------------
// Cargo: the desktop application

/** The [[package]] entries of a Cargo.lock (version 3 or 4): name, version, source, checksum, dependencies. */
function parseCargoLock(text) {
  const packages = [];
  let current;
  let inDependencies = false;
  const unquote = (value) => /^"(.*)"$/.exec(value)?.[1] ?? value;
  for (const raw of text.split('\n')) {
    const line = raw.replace(/\r$/, '').trim();
    if (line === '' || line.startsWith('#')) continue;
    if (inDependencies) {
      if (line === ']') inDependencies = false;
      else current.dependencies.push(unquote(line.replace(/,$/, '')));
      continue;
    }
    if (line.startsWith('[')) {
      current = line === '[[package]]' ? { dependencies: [] } : undefined;
      if (current) packages.push(current);
      continue;
    }
    const pair = /^([A-Za-z0-9_-]+)\s*=\s*(.*)$/.exec(line);
    if (!current || !pair) continue;
    if (pair[1] === 'dependencies') {
      if (pair[2] === '[') inDependencies = true;
      else current.dependencies.push(...[...pair[2].matchAll(/"([^"]*)"/g)].map((match) => match[1]));
    } else {
      current[pair[1]] = unquote(pair[2]);
    }
  }
  return packages;
}

/**
 * The lock file's crates (everything with a source: the registry or git; the shell itself has none) and a fingerprint
 * of every entry with its dependency list and of the shell's manifest, so that --check notices a change that keeps the
 * set of versions without building anything: an edge that moves a crate onto the Windows target, or a feature in
 * Cargo.toml that builds a crate the lock already holds for another target or changes how one is used. The manifest is
 * hashed as text with its line endings normalised, so any edit to it asks for a regeneration.
 */
function readCargoLock() {
  if (!existsSync(cargoLockPath)) fail(`${relative(repoRoot, cargoLockPath)} is missing.`);
  const entries = parseCargoLock(readFileSync(cargoLockPath, 'utf8'));
  if (entries.length === 0) fail(`no [[package]] entry in ${relative(repoRoot, cargoLockPath)}.`);
  if (!existsSync(cargoManifestPath)) fail(`${relative(repoRoot, cargoManifestPath)} is missing.`);
  const lines = entries.map((entry) =>
    [entry.name, entry.version, entry.source ?? '', entry.checksum ?? '', [...entry.dependencies].sort(compareOrdinal).join(',')].join(' '),
  );
  lines.sort(compareOrdinal);
  const fingerprint = createHash('sha256')
    .update(`${lines.join('\n')}\n\0Cargo.toml\n${readText(cargoManifestPath)}`, 'utf8')
    .digest('hex');
  const crates = entries
    .filter((entry) => entry.source)
    .map((entry) => ({ name: entry.name, version: entry.version, source: entry.source, checksum: entry.checksum }))
    .sort((a, b) => compareOrdinal(`${a.name}@${a.version}`, `${b.name}@${b.version}`));
  return { crates, fingerprint };
}

/**
 * Cargo's own commands for the desktop crates (`cargo metadata`, `cargo tree`), with --offline (cargo reads its local
 * index cache and the unpacked sources and never opens a connection; without them it fails) and --locked (the lock file
 * as it is, never rewritten). Nothing is built.
 *
 * The uses: "compiled in" is a crate `cargo tree --edges normal,no-proc-macro` reaches from the shell: its code is
 * linked into the executable. "Build time" is one more that `--edges normal,build` reaches: a build script, a
 * procedural macro or their dependencies. They run on the build machine, not on the desk, but a procedural macro or a
 * build script writes code and data into the executable (serde's derives, Tauri's context and resources), so they are
 * listed too, with their texts. "Not built" is a crate cargo's resolver names for the target that the features in use
 * do not build; listed too, so that a feature change cannot build something unlisted. Crates the lock file names only
 * for other targets are compiled for none of it and are listed by name only (DESKTOP_OTHER_HEADING), so that --check
 * accounts for every lock entry.
 */
function cargo(args) {
  try {
    return execFileSync('cargo', [...args, '--offline', '--locked', '--manifest-path', join(desktopDir, 'Cargo.toml')], {
      cwd: desktopDir,
      encoding: 'utf8',
      maxBuffer: 256 * 1024 * 1024,
      stdio: ['ignore', 'pipe', 'pipe'],
      env: { ...process.env, CARGO_NET_OFFLINE: 'true' },
    });
  } catch (error) {
    const detail = String(error.stderr ?? error.message).trim().split('\n').slice(-3).join(' ');
    return fail(
      `cargo ${args[0]} failed for ${relative(repoRoot, desktopDir)} (${detail}). The crate sources must be on this machine: ` +
        'build the shell once (`cargo build --release` there) or run `cargo fetch` there.',
    );
  }
}

/** name@version of every crate `cargo tree` prints for the desktop target over the given edge kinds. */
function cargoTree(edges) {
  const lines = cargo(['tree', '--edges', edges, '--target', DESKTOP_TARGET, '--prefix', 'none', '--format', '{p}']).split('\n');
  return new Set(lines.map((line) => /^(\S+) v(\S+)/.exec(line.trim())).filter(Boolean).map((match) => `${match[1]}@${match[2]}`));
}

function readDesktopCrates(lockCrates) {
  // The list: every crate cargo's resolver names for the target. Its graph unifies features across the build, so it can
  // name a crate that is not built at all; the use comes from `cargo tree`, which applies the feature resolver the
  // build uses (resolver 2: a feature a build script or macro turns on does not reach the executable's copy).
  const metadata = JSON.parse(cargo(['metadata', '--format-version', '1', '--filter-platform', DESKTOP_TARGET]));
  const linked = cargoTree('normal,no-proc-macro');
  const built = cargoTree('normal,build');
  const inLock = new Map(lockCrates.map((crate) => [`${crate.name}@${crate.version}`, crate]));
  const crates = [];
  for (const pkg of metadata.packages) {
    if (!pkg.source) continue; // the shell itself
    const id = `${pkg.name}@${pkg.version}`;
    if (!inLock.has(id)) fail(`cargo metadata names ${id}, which ${relative(repoRoot, cargoLockPath)} does not list.`);
    crates.push({
      ecosystem: 'cargo',
      name: pkg.name,
      version: pkg.version,
      use: linked.has(id) ? 'compiled in' : built.has(id) ? 'build time' : 'not built',
      expression: pkg.license ?? undefined,
      licenseFile: pkg.license_file ?? undefined,
      authors: pkg.authors ?? [],
      repository: pkg.repository ?? undefined,
      source: pkg.source,
      checksum: inLock.get(id).checksum,
      dir: dirname(pkg.manifest_path),
    });
  }
  const listed = new Set(crates.map((crate) => `${crate.name}@${crate.version}`));
  for (const id of built) {
    if (inLock.has(id) && !listed.has(id)) fail(`cargo tree builds ${id} for ${DESKTOP_TARGET}, but cargo metadata does not name it.`);
  }
  crates.sort((a, b) => compareOrdinal(`${a.name}@${a.version}`, `${b.name}@${b.version}`));
  const shipped = new Set(crates.map((crate) => `${crate.name}@${crate.version}`));
  const other = lockCrates.filter((crate) => !shipped.has(`${crate.name}@${crate.version}`));
  return { crates, other };
}

// The licences the generator recognises from a file's text (whitespace collapsed), to pick the file of the licence the
// project takes and to recognise material under other terms. A file can carry several (chrono's LICENSE.txt).
const TEXT_SIGNATURES = [
  ['Apache-2.0', /TERMS AND CONDITIONS FOR USE, REPRODUCTION, AND DISTRIBUTION/i],
  ['MIT', /Permission is hereby granted, free of charge, to any person obtaining a copy.*The above copyright notice and this permission notice (\(including the next paragraph\) )?shall be included/is],
  ['MIT-0', /Permission is hereby granted, free of charge, to any person obtaining a copy.*to permit persons to whom the Software is furnished to do so\. THE SOFTWARE IS PROVIDED/is],
  ['BSD-3-Clause', /Redistribution and use in source and binary forms.*(Neither the name|names of its contributors may be used)/is],
  ['BSD-2-Clause', /^(?!.*(Neither the name|names of its contributors may be used)).*Redistribution and use in source and binary forms/is],
  ['ISC', /Permission to use, copy, modify, and\/or distribute this software for any purpose with or without fee is hereby granted, provided that/i],
  ['0BSD', /Permission to use, copy, modify, and\/or distribute this software for any purpose with or without fee is hereby granted\./i],
  ['Zlib', /This software is provided ['‘]as-is['’], without any express or implied warranty/i],
  ['Unicode-3.0', /UNICODE LICENSE V3|UNICODE, INC\. LICENSE AGREEMENT|Unicode Data Files include all data files under the directories/i],
  ['Unlicense', /This is free and unencumbered software released into the public domain/i],
  ['CC0-1.0', /CC0 1\.0 Universal|Creative Commons Legal Code CC0/i],
  ['CC-BY-3.0', /creativecommons\.org\/licenses\/by\/3\.0|Attribution 3\.0 Unported/i],
  ['MPL-2.0', /Mozilla Public License,? (Version|v\.?) ?2\.0/i],
  ['BSL-1.0', /Boost Software License - Version 1\.0/i],
  ['GPL', /GNU (LESSER |AFFERO )?GENERAL PUBLIC LICENSE/i],
];

function licensesInText(text) {
  const flat = text.replace(/\s+/g, ' ');
  return TEXT_SIGNATURES.filter(([, pattern]) => pattern.test(flat)).map(([id]) => id);
}

// Native code or binaries inside a crate (outside its tests, examples, benches and fuzz targets, which Cargo never
// builds into a dependent). Each one is reported; a crate whose files were read is named here with the exact list, so
// that a new or changed file counts as unread again. `linked` records that the reading found them compiled or linked
// into the executable: the crate is pending when it is compiled in.
const BUNDLED_FILE = /\.(c|cc|cpp|cxx|m|mm|asm|s|dll|lib|a|o|obj|exe|so|dylib|wasm)$/i;
const SKIPPED_DIRS = new Set(['tests', 'examples', 'benches', 'fuzz', 'target', '.github']);
const REVIEWED_BUNDLED = new Map([
  ['brotli-decompressor', { files: ['scripts/dict_corpus/harness.c'], note: 'a fuzzing harness that Cargo does not build' }],
  [
    'cc',
    {
      files: ['src/detect_compiler_family.c', 'src/detect_cpp_stdlib.cpp'],
      note: 'probes the crate preprocesses on the build machine to identify the C compiler; nothing of them is in the executable',
    },
  ],
  [
    'vswhom-sys',
    {
      files: ['ext/vswhom.cpp'],
      note: 'C++ source (MIT, its header says) compiled into the build-time helper that finds the resource compiler; nothing of it is in the executable',
    },
  ],
  ['walkdir', { files: ['compare/nftw.c'], note: 'a comparison program that Cargo does not build' }],
  [
    'webview2-com-sys',
    {
      files: WEBVIEW2_LOADER_FILES,
      linked: true,
      note:
        "Microsoft's WebView2 loader from the WebView2 SDK, as binaries; on the MSVC target x64/WebView2LoaderStatic.lib is " +
        'linked statically into the executable. The crate states no licence for them and carries no licence text; the ' +
        "SDK's own licence is reproduced from scripts/licenses (COMPANION_LICENSES)",
    },
  ],
]);

// Licence files inside a crate that cover material under terms other than the crate's own and not plainly permissive,
// read by hand: the file's path and the other licences the generator finds in it, so that a changed file counts as
// unread again. `linked` as in REVIEWED_BUNDLED.
const REVIEWED_OTHER_TERMS = new Map([
  [
    'crossbeam-channel',
    {
      path: 'LICENSE-THIRD-PARTY',
      ids: ['BSD-3-Clause', 'CC-BY-3.0'],
      note:
        "covers ports of Go's and Rust's channel tests and of a Go example (tests/golang.rs, tests/mpsc.rs, " +
        'examples/matching.rs), which Cargo does not build into a dependent; the compiled src/ cites only a published ' +
        'queue algorithm',
    },
  ],
]);

/** Files under a crate's folder (relative, with forward slashes, sorted), outside SKIPPED_DIRS at the top. */
function crateFiles(dir, filter) {
  const found = [];
  const walk = (current, rel) => {
    for (const entry of readdirSync(current, { withFileTypes: true })) {
      const path = rel ? `${rel}/${entry.name}` : entry.name;
      if (entry.isDirectory()) {
        if (!(rel === '' && SKIPPED_DIRS.has(entry.name))) walk(join(current, entry.name), path);
      } else if (filter(entry.name, path)) {
        found.push(path);
      }
    }
  };
  walk(dir, '');
  return found.sort(compareOrdinal);
}

const LICENSE_FILE = /^(licen[cs]e|copying|unlicen[cs]e|copyright|notice|third[-_]?party[-_]?notices?)([-_.].*)?$/i;

/** A parsed SPDX expression: { id, exception } or { op: 'AND' | 'OR', items }. crates.io's old "A/B" is "A OR B". */
function parseSpdx(expression) {
  const tokens = expression.replace(/\//g, ' OR ').match(/\(|\)|[^\s()]+/g) ?? [];
  let at = 0;
  const atom = () => {
    if (tokens[at] === '(') {
      at++;
      const inner = or();
      if (tokens[at++] !== ')') throw new Error('unbalanced');
      return inner;
    }
    const id = tokens[at++];
    if (!id || ['AND', 'OR', 'WITH', ')'].includes(id)) throw new Error('expected a licence');
    if (tokens[at] === 'WITH') {
      at++;
      return { id, exception: tokens[at++] };
    }
    return { id };
  };
  const chain = (op, next) => () => {
    const items = [next()];
    while (tokens[at] === op) {
      at++;
      items.push(next());
    }
    return items.length === 1 ? items[0] : { op, items };
  };
  const and = chain('AND', atom);
  const or = chain('OR', and);
  const tree = or();
  if (at !== tokens.length) throw new Error('trailing tokens');
  return tree;
}

/** The ways an expression can be satisfied, in the crate's own order: each a list of licences that all apply. */
function spdxOptions(node) {
  if (node.id) return [[node.exception ? `${node.id} WITH ${node.exception}` : node.id]];
  const parts = node.items.map(spdxOptions);
  if (node.op === 'OR') return parts.flat();
  return parts.reduce((acc, options) => acc.flatMap((left) => options.map((right) => [...left, ...right])), [[]]);
}

function spdxIds(node) {
  return node.id ? [node.id] : node.items.flatMap(spdxIds);
}

/**
 * The end of the note before a standard text: who the holder line names. Only MIT and BSD-3-Clause have one; when the
 * package names nobody, the note says so instead of promising a holder.
 */
function holderNote(ids, holder, field) {
  if (!ids.some((id) => id === 'MIT' || id === 'BSD-3-Clause')) return '';
  return holder ? `, with the holder its ${field} field names` : `; its ${field} field is empty, so it names no copyright holder`;
}

function standardLicenseText(id, holder) {
  const line = holder ?? 'Copyright holder: not named in the package.';
  if (id === 'MIT') return `MIT License\n\n${line}\n\n${MIT_TEXT}`;
  if (id === 'BSD-3-Clause') return `BSD 3-Clause License\n\n${line}\n\n${BSD3_TEXT}`;
  if (id === 'Apache-2.0') return readText(join(licenseDir, 'Apache-2.0.txt'));
  return undefined;
}

/**
 * Licence, texts and the reasons for a decision, from the crate's unpacked source. Under a choice the project takes the
 * first plainly permissive option in the crate's own order whose text the crate carries (the npm and NuGet rule, with
 * the text as the tie-breaker); the files of the other options are left out. Licence files that belong to none of the
 * crate's own licences (another project's code inside it) are reproduced as notices and reported.
 */
function describeCrate(crate) {
  const reasons = [];
  // One cause per reason, in a form the owner's decisions compare (ownerAcceptance): what made the crate pending.
  const causes = [];
  const pend = (message, cause) => {
    reasons.push(message);
    causes.push(cause);
  };
  const looks = [];
  const files = crateFiles(crate.dir, (name) => LICENSE_FILE.test(name) && !/\.spdx$/i.test(name)).map((path) => {
    const text = readText(join(crate.dir, path));
    return { path, text, ids: licensesInText(text) };
  });
  const top = files.filter((file) => !file.path.includes('/'));
  const nested = files.filter((file) => file.path.includes('/'));

  let license = crate.expression;
  let tree;
  if (!license) {
    license = crate.licenseFile ? `see ${crate.licenseFile} in the crate` : 'none declared';
  } else {
    try {
      tree = parseSpdx(license);
    } catch {
      license = `${license} (not a valid SPDX expression)`;
    }
  }
  const own = new Set(tree ? spdxIds(tree) : []);
  // A file that also carries a licence outside the crate's own expression (crossbeam's LICENSE-THIRD-PARTY) is about
  // other material, never the crate's own text, even where it quotes one of the crate's licences.
  const ownFiles = top.filter((file) => file.ids.length > 0 && file.ids.every((id) => own.has(id)));
  const textsFor = (id) => ownFiles.filter((file) => file.ids.includes(id));
  const permissive = tree ? spdxOptions(tree).filter((option) => option.every((id) => PERMISSIVE.has(id))) : [];
  const option = permissive.find((ids) => ids.every((id) => textsFor(id).length > 0)) ?? permissive[0];
  const used = option?.join(' AND ');
  if (!used) pend(tree ? 'not plainly permissive' : `no SPDX expression (${license})`, { kind: tree ? 'licence' : 'no-spdx' });

  const chosen = [];
  const notices = [];
  let text;
  if (option) {
    for (const id of option) {
      for (const file of textsFor(id)) if (!chosen.includes(file)) chosen.push(file);
    }
    const missing = option.filter((id) => textsFor(id).length === 0);
    if (missing.length > 0) {
      looks.push(`the crate carries no ${missing.join(' or ')} licence text; the standard text is reproduced`);
      const authors = crate.authors.map((author) => author.replace(/\s*[<(].*$/, '').trim()).filter(Boolean);
      const holder = authors.length > 0 ? `Copyright (c) ${authors.join(', ')}` : undefined;
      const standard = missing.map((id) => standardLicenseText(id, holder));
      if (standard.every(Boolean)) {
        const note = `(The crate carries no ${missing.join(' or ')} licence file; the standard text follows${holderNote(missing, holder, 'authors')}.)`;
        text = [...chosen.map((file) => file.text), note, ...standard].join('\n\n');
      }
    }
    if (text === undefined && chosen.length > 0 && missing.length === 0) text = chosen.map((file) => file.text).join('\n\n');
  } else {
    // Not plainly permissive: every licence file is reproduced, so that the file stays complete while it waits.
    chosen.push(...top.filter((file) => file.ids.length > 0 || file.path === crate.licenseFile));
    if (crate.licenseFile && !chosen.some((file) => file.path === crate.licenseFile) && existsSync(join(crate.dir, crate.licenseFile))) {
      chosen.push({ path: crate.licenseFile, text: readText(join(crate.dir, crate.licenseFile)), ids: [] });
    }
    if (chosen.length > 0) text = chosen.map((file) => file.text).join('\n\n');
  }

  // Material under other terms is reported; it counts towards a decision unless its terms are plainly permissive or a
  // reading found it outside what the executable is built from.
  const otherTerms = (file, ids, message) => {
    if (ids.length > 0 && ids.every((id) => PERMISSIVE.has(id))) return looks.push(message);
    const reviewed = REVIEWED_OTHER_TERMS.get(crate.name);
    const same = reviewed && reviewed.path === file.path && reviewed.ids.join(',') === ids.join(',');
    if (!same) return pend(`${message}, not read yet`, { kind: 'other-terms', path: file.path, ids, read: false });
    if (reviewed.linked) return pend(`${message}: ${reviewed.note}`, { kind: 'other-terms', path: file.path, ids, read: true });
    return looks.push(`${message}: ${reviewed.note}`);
  };
  for (const file of top) {
    if (chosen.includes(file)) continue;
    if (file.ids.length > 0 && file.ids.every((id) => own.has(id))) continue; // an option the project does not take
    notices.push(file.text);
    const foreign = file.ids.filter((id) => !own.has(id));
    if (foreign.length > 0) otherTerms(file, foreign, `${file.path} carries material under ${foreign.join(', ')}`);
  }
  for (const file of nested) {
    notices.push(`${crate.name} ${crate.version}, ${file.path}:\n\n${file.text}`);
    otherTerms(file, file.ids, `${file.path} (${file.ids.join(', ') || 'licence not recognised'}) covers material inside the crate`);
  }

  const bundled = crateFiles(crate.dir, (name) => BUNDLED_FILE.test(name));
  if (bundled.length > 0) {
    const reviewed = REVIEWED_BUNDLED.get(crate.name);
    const same = reviewed && reviewed.files.length === bundled.length && reviewed.files.every((path, i) => path === bundled[i]);
    if (!same) pend(`bundles native code or binaries, not read yet: ${bundled.join(', ')}`, { kind: 'bundled', files: bundled, read: false });
    else if (reviewed.linked) pend(`${bundled.join(', ')}: ${reviewed.note}`, { kind: 'bundled', files: bundled, read: true });
    else looks.push(`${bundled.join(', ')}: ${reviewed.note}`);
  }

  const companion = COMPANION_LICENSES.get(crate.name)?.(crate);

  // Pending only when distributed: a crate used at build time or not built keeps its reasons in the report.
  return { ...crate, license, used, text, notices, companion, reasons, causes, looks, pending: crate.use === 'compiled in' && reasons.length > 0 };
}

/**
 * The WebView2 SDK version webview2-com-sys was built from: its bindings name the SDK's target product version
 * (CORE_WEBVIEW_TARGET_PRODUCT_VERSION, "<browser major>.0.<build>.<patch>", the SDK being 1.0.<build>.<patch>), and the
 * loader DLL the crate ships next to the static library of the target (same SDK, same folder) carries the SDK version in
 * its version resource (UTF-16); the two must agree. The static library itself carries no version string.
 */
function webview2SdkVersion(crate) {
  const bindings = join(crate.dir, 'src', 'bindings.rs');
  const product = existsSync(bindings)
    ? /CORE_WEBVIEW_TARGET_PRODUCT_VERSION\s*:[^=]*=\s*windows_core::w!\("\d+\.0\.(\d+)\.(\d+)"\)/.exec(readFileSync(bindings, 'utf8'))
    : undefined;
  if (!product) fail(`${crate.name} ${crate.version}: no CORE_WEBVIEW_TARGET_PRODUCT_VERSION in src/bindings.rs; read the crate and renew COMPANION_LICENSES.`);
  const version = `1.0.${product[1]}.${product[2]}`;
  const loader = join(crate.dir, 'x64', 'WebView2Loader.dll');
  if (!existsSync(loader) || !readFileSync(loader).includes(Buffer.from(`\0${version}\0`, 'utf16le'))) {
    fail(`${crate.name} ${crate.version}: its bindings name WebView2 SDK ${version}, but x64/WebView2Loader.dll does not carry that version.`);
  }
  return version;
}

/**
 * A licence text committed under scripts/licenses with a first line "<package> <version>, <file> ..." that names where it
 * was taken from; the rest is the text as the package ships it, byte for byte. Its SHA-256 is of those bytes.
 */
function committedLicense(file, packageId, version, crate) {
  const path = join(licenseDir, file);
  if (!existsSync(path)) fail(`scripts/licenses/${file} is missing (the licence text for ${crate.name}).`);
  const bytes = readFileSync(path);
  const newline = bytes.indexOf(0x0a);
  const first = bytes.subarray(0, newline < 0 ? bytes.length : newline).toString('utf8').replace(/\r$/, '');
  const named = new RegExp(`^${packageId.replace(/\./g, '\\.')} (\\S+), (\\S+) `).exec(first);
  if (!named) fail(`scripts/licenses/${file}: the first line must name ${packageId}, its version and the file the text was taken from.`);
  if (named[1] !== version) {
    fail(
      `${crate.name} ${crate.version} is built from ${packageId} ${version}, but scripts/licenses/${file} holds the text of ` +
        `${named[1]}: take LICENSE.txt from ${packageId} ${version} on nuget.org and renew the file and the accepted identity.`,
    );
  }
  const body = bytes.subarray(newline + 1);
  return {
    title: `Licence: the WebView2 SDK (${packageId} ${version}, ${named[2]})`,
    from: `${packageId} ${version}, ${named[2]}`,
    text: body.toString('utf8').replace(/\r\n?/g, '\n').trimEnd(),
    sha256: createHash('sha256').update(body).digest('hex'),
  };
}

// Licence texts from outside a crate that the crate's distributed material needs, by crate name.
const COMPANION_LICENSES = new Map([
  ['webview2-com-sys', (crate) => committedLicense('Microsoft.Web.WebView2-LICENSE.txt', 'Microsoft.Web.WebView2', webview2SdkVersion(crate), crate)],
]);

// ---------------------------------------------------------------------------------------------------------------------
// Licences

/** The licence a package is used under when its expression is plainly permissive; undefined otherwise. */
function permissiveChoice(expression) {
  const text = expression.replace(/^\((.*)\)$/, '$1').trim();
  if (/\bWITH\b/.test(text) || /[()]/.test(text)) return undefined;
  if (/\bAND\b/.test(text)) {
    const parts = text.split(/\s+AND\s+/);
    return parts.every((part) => PERMISSIVE.has(part)) ? text : undefined;
  }
  return text.split(/\s+OR\s+/).find((part) => PERMISSIVE.has(part));
}

const MIT_TEXT = `Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
documentation files (the "Software"), to deal in the Software without restriction, including without limitation the
rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit
persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the
Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE
WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.`;

const BSD3_TEXT = `Redistribution and use in source and binary forms, with or without modification, are permitted provided that the
following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this list of conditions and the following
   disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice, this list of conditions and the following
   disclaimer in the documentation and/or other materials provided with the distribution.

3. Neither the name of the copyright holder nor the names of its contributors may be used to endorse or promote products
   derived from this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES,
INCLUDING, BUT NOT LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL,
SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN
CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.`;

/**
 * The text a package's licence asks to be reproduced. The package's own licence file when it has one; for a NuGet
 * package that declares only an SPDX expression, the standard text with the copyright line of its nuspec (the package
 * carries no file). undefined when neither exists: the package is reported.
 */
function licenseTextOf(pkg, used) {
  if (pkg.licenseText) return { text: pkg.licenseText, own: true };
  if (!used) return undefined;
  const holder = pkg.copyright ? (/^(copyright|©|\(c\))/i.test(pkg.copyright) ? pkg.copyright : `Copyright (c) ${pkg.copyright}`) : undefined;
  const standard = (id) => {
    if (id === 'MIT') return `MIT License\n\n${holder ?? 'Copyright holder: not named in the package.'}\n\n${MIT_TEXT}`;
    if (id === 'BSD-3-Clause') return `BSD 3-Clause License\n\n${holder ?? 'Copyright holder: not named in the package.'}\n\n${BSD3_TEXT}`;
    if (id === 'Apache-2.0') return readText(join(licenseDir, 'Apache-2.0.txt'));
    return undefined;
  };
  const texts = used.split(/\s+AND\s+/).map(standard);
  if (texts.some((text) => text === undefined)) return undefined;
  // A NuGet package that declares an SPDX expression carries no file by design: its nuspec names the holder. An npm
  // package without a licence file is named in the report.
  return { text: texts.join('\n\n'), holder, own: pkg.ecosystem === 'nuget' && (holder !== undefined || used === 'Apache-2.0') };
}

// ---------------------------------------------------------------------------------------------------------------------
// The owner's decisions

const sameList = (a, b) => Array.isArray(a) && Array.isArray(b) && a.length === b.length && a.every((item, i) => item === b[i]);

/**
 * Whether the owner's decision covers a pending package: { entry, accepted, why }. `entry` is the list's entry for the
 * exact ecosystem and name (undefined when there is none); `accepted` is true only when every field of the recorded
 * identity equals what the package ships and every cause that made the package pending is one the decision named;
 * `why` says what differs.
 */
export function ownerAcceptance(pkg, accepted = ACCEPTED_BY_OWNER) {
  const entry = accepted.find((item) => item.ecosystem === pkg.ecosystem && item.name === pkg.name);
  if (!entry) return { entry, accepted: false, why: 'not in the owner\'s accepted list' };
  const id = entry.identity;
  const no = (why) => ({ entry, accepted: false, why });
  if (pkg.ecosystem === 'nuget') {
    if (!id.licenseFile || pkg.licenseFile !== id.licenseFile) return no(`its licence file is ${pkg.licenseFile ?? 'none'}, the decision names ${id.licenseFile}`);
    if (!id.sha256 || pkg.licenseSha256 !== id.sha256) return no(`its ${id.licenseFile} has SHA-256 ${pkg.licenseSha256 ?? 'none'}, the decision names ${id.sha256}`);
    if (!sameList(pkg.natives ?? [], id.natives ?? [])) return no(`its native files are [${(pkg.natives ?? []).join(', ')}], the decision names [${(id.natives ?? []).join(', ')}]`);
    return { entry, accepted: true };
  }
  if (pkg.ecosystem === 'npm') {
    if (!id.expression || pkg.license !== id.expression) return no(`its licence is '${pkg.license}', the decision names '${id.expression}'`);
    return { entry, accepted: true };
  }
  if (pkg.ecosystem === 'cargo') {
    if (!id.expression || pkg.expression !== id.expression) return no(`its licence is '${pkg.expression ?? 'none'}', the decision names '${id.expression}'`);
    for (const cause of pkg.causes ?? []) {
      if (cause.kind === 'licence') continue; // the expression, compared above
      const named = (id.material ?? []).some(
        (item) =>
          cause.read === true &&
          item.kind === cause.kind &&
          (cause.kind === 'bundled' ? sameList(cause.files, item.files) : cause.path === item.path && sameList(cause.ids, item.ids)),
      );
      if (!named) return no(`it is pending for material the decision does not name (${cause.kind}${cause.read ? '' : ', not read yet'})`);
    }
    if ((id.companionSha256 ?? undefined) !== (pkg.companion?.sha256 ?? undefined)) {
      return no(`the licence text reproduced for its material has SHA-256 ${pkg.companion?.sha256 ?? 'none'}, the decision names ${id.companionSha256 ?? 'none'}`);
    }
    return { entry, accepted: true };
  }
  return no(`unknown ecosystem ${pkg.ecosystem}`);
}

/** A pending package the owner's decision covers is no longer pending; it carries the decision instead. */
export function settle(pkg, accepted = ACCEPTED_BY_OWNER) {
  if (!pkg.pending) return pkg;
  const decision = ownerAcceptance(pkg, accepted);
  return decision.accepted ? { ...pkg, pending: false, accepted: decision.entry } : { ...pkg, acceptance: decision };
}

/** The exit code of a generation: 2 while a distributed package is pending, 0 otherwise. */
export function exitCodeFor(packages) {
  return packages.some((pkg) => pkg.pending) ? 2 : 0;
}

/** Where the source code of exactly this crate version can be obtained, from its own metadata. */
function sourcePointer(crate) {
  if (crate.source !== 'registry+https://github.com/rust-lang/crates.io-index') {
    fail(`${crate.name} ${crate.version} does not come from crates.io (${crate.source}); its source pointer cannot be produced.`);
  }
  if (!/^[0-9a-f]{64}$/.test(crate.checksum ?? '')) fail(`${crate.name} ${crate.version} has no checksum in Cargo.lock.`);
  const parts = [
    `the crate's page for this version, https://crates.io/crates/${crate.name}/${crate.version}`,
    `its source archive https://static.crates.io/crates/${crate.name}/${crate.name}-${crate.version}.crate (SHA-256 ${crate.checksum}, as Cargo.lock records)`,
  ];
  const vcsPath = crate.dir && join(crate.dir, '.cargo_vcs_info.json');
  const vcs = vcsPath && existsSync(vcsPath) ? JSON.parse(readFileSync(vcsPath, 'utf8')) : undefined;
  if (crate.repository && /^[0-9a-f]{40}$/.test(vcs?.git?.sha1 ?? '')) {
    parts.push(`the repository its manifest names, ${crate.repository}, at commit ${vcs.git.sha1}${vcs.path_in_vcs ? `, folder ${vcs.path_in_vcs}` : ''}`);
  }
  return parts.join('; ');
}

function acceptedLine(pkg) {
  const decision = pkg.accepted;
  const licence = pkg.ecosystem === 'nuget' ? `${pkg.license} (SHA-256 ${pkg.licenseSha256})` : pkg.license;
  const source = decision.sourcePointer ? `. Source of exactly this version: ${sourcePointer(pkg)}` : '';
  const companion = pkg.companion ? ` (${pkg.companion.from}; SHA-256 ${pkg.companion.sha256})` : '';
  return `- \`${pkg.name}\` ${pkg.version} (${decision.where}): ${licence}; accepted ${decision.decided}; ${decision.condition}${companion}${source}.`;
}

// ---------------------------------------------------------------------------------------------------------------------
// The file

function fence(text) {
  const longest = Math.max(2, ...[...text.matchAll(/`+/g)].map((match) => match[0].length));
  return '`'.repeat(longest + 1);
}

function table(packages) {
  const rows = packages.map((pkg) => `| \`${pkg.name}\` | ${pkg.version} | ${pkg.license.replace(/\|/g, '\\|')} |`);
  return ['| Package | Version | Licence |', '|---|---|---|', ...rows].join('\n');
}

function desktopTable(crates) {
  const cell = (value) => value.replace(/\|/g, '\\|');
  const taken = (crate) =>
    crate.used ?? (crate.accepted ? `${crate.license}, by the owner's decision` : crate.pending ? 'decision pending' : 'none needed: not distributed');
  const rows = crates.map((crate) => `| \`${crate.name}\` | ${crate.version} | ${cell(crate.license)} | ${cell(taken(crate))} | ${crate.use} |`);
  return ['| Crate | Version | Licence | Taken under | Use |', '|---|---|---|---|---|', ...rows].join('\n');
}

function render(server, web, desktop, runtime) {
  const all = [...server, ...web, ...desktop.crates];
  const lines = [MARKER, ''];
  lines.push(SERVER_HEADING, '');
  lines.push(
    `yanki.exe is published self-contained: it carries the .NET ${runtime.version} runtime (${runtime.frameworks.join(', ')};`,
    'win-x64), under the MIT licence with the third-party notices of the runtime packs, reproduced in the texts below.',
    'The runtime\'s exact patch level is the one `yanki version` prints. The packages:',
    '',
    table(server),
    '',
  );
  lines.push(WEB_HEADING, '');
  lines.push(
    'The published web application (`clients/apps/web`, served by yanki.exe from the folder `web`) bundles the production',
    'dependencies of `@yanki/web` and of the workspace packages it uses, as `clients/pnpm-lock.yaml` resolves them, and the',
    `build tools whose own code the build writes into it (${BUILD_INJECTED.map(({ name }) => `\`${name}\``).join(', ')}). Type`,
    'declarations (`@types/*`) are compile-time only and not listed. The packages:',
    '',
    table(web),
    '',
  );
  lines.push(DESKTOP_HEADING, '');
  lines.push(
    'The Windows desktop application (`clients/apps/desktop`, the executable `yanki-desktop.exe`) is built for',
    `\`${DESKTOP_TARGET}\` from \`clients/apps/desktop/src-tauri/Cargo.lock\`. Every crate Cargo's resolver names for that`,
    'target is listed. "Compiled in": its code is linked into the executable. "Build time": a build script, a procedural',
    'macro or one of their dependencies; it runs while the executable is built and can write code or data into it.',
    '"Not built": the features in use do not build it; listed so that a feature change cannot bring in an unlisted crate.',
    'Where a crate offers a choice, "Taken under" is the licence the project uses: the first plainly permissive one in the',
    'crate\'s own order whose text the crate carries. The Rust standard library and the C runtime in the executable are',
    'described in the hand-written part above.',
    `${FINGERPRINT_LABEL} (SHA-256 of the lock file's entries with their dependency lists and of the manifest's text):`,
    `\`${desktop.fingerprint}\`. The crates:`,
    '',
    desktopTable(desktop.crates),
    '',
  );
  lines.push(DESKTOP_OTHER_HEADING, '');
  lines.push(
    `\`Cargo.lock\` also names these crates. Cargo compiles none of them for \`${DESKTOP_TARGET}\` (they serve other`,
    'operating systems), so nothing of them is distributed; they are listed so that the check can account for every entry',
    'of the lock file without building the shell.',
    '',
    ['| Crate | Version |', '|---|---|', ...desktop.other.map((crate) => `| \`${crate.name}\` | ${crate.version} |`)].join('\n'),
    '',
  );

  const pending = all.filter((pkg) => pkg.pending);
  if (pending.length > 0) {
    lines.push(PENDING_HEADING, '');
    lines.push(
      'These packages are distributed (in yanki.exe or next to it, in the published web application, or compiled into the',
      'desktop executable), and either their licence is not one of the plainly permissive ones the generator accepts, or',
      'they bring material or binaries under other or unstated terms into the distributed program (for a crate the reason',
      'follows its licence). Each one waits for the owner\'s decision before a release: replace, remove or accept with its',
      'conditions. Their texts are reproduced below so that the file stays complete. A package that only lacks a licence',
      'text gets the standard text and is not listed here, nor is a crate that is used only at build time or not built.',
      '',
    );
    for (const pkg of pending) {
      const lapsed = pkg.acceptance?.entry ? `; the owner's acceptance of ${pkg.acceptance.entry.decided} does not cover it: ${pkg.acceptance.why}` : '';
      if (pkg.ecosystem === 'cargo') {
        lines.push(`- \`${pkg.name}\` ${pkg.version} (desktop application, ${pkg.use}): ${pkg.license}; ${pkg.reasons.join('; ')}${lapsed}`);
      } else {
        lines.push(`- \`${pkg.name}\` ${pkg.version} (${pkg.ecosystem === 'nuget' ? 'yanki.exe' : 'web application'}): ${pkg.license}${lapsed}`);
      }
    }
    lines.push('');
  }

  const accepted = all.filter((pkg) => pkg.accepted);
  if (accepted.length > 0) {
    lines.push("## Accepted by the owner's decision", '');
    lines.push(
      'These packages are distributed and the rule above would hold them pending: their licence is not one of the plainly',
      'permissive ones, or they bring material under other terms into the distributed program. The owner accepted each one',
      'on the date given, with the condition the project observes for it. The acceptance is for the licence as recorded in',
      'the generator (`ACCEPTED_BY_OWNER` in `scripts/gen-third-party-notices.mjs`: the licence expression, or the SHA-256 of',
      'the licence file the package ships, and the material that made it pending), not for a version: a later version under',
      'the same licence stays accepted, while a changed licence expression or text or new material under other terms makes',
      'the package pending again. Their texts are reproduced below.',
      '',
      ...accepted.map(acceptedLine),
      '',
    );
  }

  // Texts: each distinct text once, with the packages it applies to.
  const groups = new Map();
  const add = (title, text, pkg) => {
    const key = `${title}\n${text}`;
    const group = groups.get(key) ?? { title, text, packages: [] };
    group.packages.push(pkg);
    groups.set(key, group);
  };
  for (const text of runtime.texts) add('.NET runtime', text.text, { name: text.from, version: runtime.version });
  for (const pkg of all) {
    if (pkg.text) add(`Licence: ${pkg.used ?? pkg.license}`, pkg.text, pkg);
    for (const notice of pkg.notices ?? []) add('Notice', notice, pkg);
    if (pkg.companion) add(pkg.companion.title, pkg.companion.text, pkg);
  }
  lines.push(TEXTS_HEADING, '');
  const ordered = [...groups.values()].sort(
    (a, b) => compareOrdinal(a.title, b.title) || compareOrdinal(a.packages[0].name, b.packages[0].name),
  );
  for (const group of ordered) {
    const names = group.packages.map((pkg) => `\`${pkg.name}\` ${pkg.version}`).join(', ');
    const marks = fence(group.text);
    lines.push(`### ${group.title}`, '', `Applies to: ${names}.`, '', `${marks}text`, group.text, marks, '');
  }
  return lines.join('\n');
}

/** Package rows (name@version) of one table of the file, by its heading. */
function tableRows(text, heading) {
  const start = text.indexOf(`\n${heading}\n`);
  if (start < 0) return [];
  const end = text.indexOf('\n## ', start + heading.length + 2);
  const body = text.slice(start, end < 0 ? undefined : end);
  return [...body.matchAll(/^\| `([^`]+)` \| ([^ |]+) \|/gm)].map((match) => `${match[1]}@${match[2]}`);
}

function difference(expected, actual) {
  const want = new Set(expected);
  const have = new Set(actual);
  return {
    missing: expected.filter((id) => !have.has(id)),
    extra: actual.filter((id) => !want.has(id)),
  };
}

// ---------------------------------------------------------------------------------------------------------------------

/** The fingerprint the file records for Cargo.lock and Cargo.toml, or undefined. */
function recordedFingerprint(text) {
  const start = text.indexOf(`\n${DESKTOP_HEADING}\n`);
  if (start < 0) return undefined;
  const escaped = FINGERPRINT_LABEL.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  return new RegExp(`${escaped} \\([^)]*\\):\\s+\`([0-9a-f]{64})\``).exec(text.slice(start))?.[1];
}

/**
 * The release gate's reading of the committed file's generated part (from the marker on): the packages it lists as
 * pending. Only what the generator itself writes counts, and only above the licence texts (whose quoted contents are
 * not the generator's): a line that is exactly the "Decision pending" heading, with the package lines under it, and a
 * crate row whose "Taken under" cell says "decision pending". Either one stops a release: the heading without a package
 * line is still a pending section, and a crate marked pending in its table stops it even without the heading. The
 * hand-written part above the marker is not read at all.
 */
export function releaseGate(generated) {
  const textsAt = generated.indexOf(`\n${TEXTS_HEADING}\n`);
  const lines = (textsAt < 0 ? generated : generated.slice(0, textsAt)).split('\n');
  const pending = [];
  let heading = false;
  let inSection = false;
  for (const line of lines) {
    if (line.startsWith('## ')) {
      inSection = line.trimEnd() === PENDING_HEADING;
      heading ||= inSection;
      continue;
    }
    const listed = inSection ? /^- `([^`]+)` (\S+)/.exec(line) : undefined;
    if (listed) pending.push(`${listed[1]} ${listed[2]}`);
    const row = /^\| `([^`]+)` \| ([^ |]+) \|.*\| decision pending \| [^|]*\|$/.exec(line);
    if (row) pending.push(`${row[1]} ${row[2]}`);
  }
  const unique = [...new Set(pending)];
  return { heading, pending: unique, stops: heading || unique.length > 0 };
}

/**
 * The exit code of a --check whose package lists are up to date: 0, and under --release 2 when the committed file lists
 * a pending package. Plain --check never looks at pending packages.
 */
export function checkExitCode(generated, { release: gate = false } = {}) {
  return gate && releaseGate(generated).stops ? 2 : 0;
}

function main() {
  // The gate is a form of the check only: it never runs without what --check verifies first.
  if (release && !check) fail('--release is the release gate of --check: run node scripts/gen-third-party-notices.mjs --check --release.');
  const server = readServerPackages();
  const webPackages = readWebPackages(!check);
  const cargoLock = readCargoLock();
  const current = existsSync(noticesPath) ? readFileSync(noticesPath, 'utf8').replace(/\r\n?/g, '\n') : '';

  if (check) {
    const at = current.indexOf(MARKER);
    if (at < 0) fail('THIRD-PARTY-NOTICES.md has no generated part: run node scripts/gen-third-party-notices.mjs.');
    const generated = current.slice(at);
    let stale = false;
    for (const [heading, packages] of [
      [SERVER_HEADING, server.packages],
      [WEB_HEADING, webPackages],
    ]) {
      const { missing, extra } = difference(
        packages.map((pkg) => `${pkg.name}@${pkg.version}`),
        tableRows(generated, heading),
      );
      for (const id of missing) console.error(`missing under "${heading}": ${id}`);
      for (const id of extra) console.error(`no longer distributed, still under "${heading}": ${id}`);
      stale ||= missing.length > 0 || extra.length > 0;
    }
    // The crates: every lock entry is in one of the two desktop tables, once; and the lock file is the one the tables were
    // generated from (its fingerprint covers what the rows do not show: sources, checksums, dependency edges, and the
    // manifest's features).
    const compiled = tableRows(generated, DESKTOP_HEADING);
    const otherTargets = tableRows(generated, DESKTOP_OTHER_HEADING);
    const listed = [...compiled, ...otherTargets];
    const { missing, extra } = difference(
      cargoLock.crates.map((crate) => `${crate.name}@${crate.version}`),
      listed,
    );
    for (const id of missing) console.error(`missing under "${DESKTOP_HEADING}" (or "${DESKTOP_OTHER_HEADING}"): ${id}`);
    for (const id of extra) console.error(`no longer in Cargo.lock, still under "${DESKTOP_HEADING}" or "${DESKTOP_OTHER_HEADING}": ${id}`);
    const twice = compiled.filter((id) => otherTargets.includes(id));
    for (const id of twice) console.error(`listed under both desktop tables: ${id}`);
    const recorded = recordedFingerprint(generated);
    const moved = missing.length === 0 && extra.length === 0 && recorded !== cargoLock.fingerprint;
    if (moved) console.error(`Cargo.lock or Cargo.toml changed (fingerprint ${cargoLock.fingerprint}, the file records ${recorded ?? 'none'})`);
    stale ||= missing.length > 0 || extra.length > 0 || twice.length > 0 || recorded !== cargoLock.fingerprint;
    if (stale) fail('THIRD-PARTY-NOTICES.md is behind the lock files: run node scripts/gen-third-party-notices.mjs and commit.');
    console.log(
      `THIRD-PARTY-NOTICES.md is up to date (${server.packages.length} NuGet, ${webPackages.length} npm packages, ` +
        `${compiled.length} crates for ${DESKTOP_TARGET} and ${otherTargets.length} of other targets).`,
    );
    const code = checkExitCode(generated, { release });
    if (code !== 0) {
      const { pending } = releaseGate(generated);
      console.error(`Release stopped: THIRD-PARTY-NOTICES.md lists packages under "Decision pending"; the owner must decide on each first.`);
      for (const id of pending) console.error(`  pending: ${id}`);
      if (pending.length === 0) console.error('  (the "Decision pending" heading is there without a package line)');
    } else if (release) {
      console.log('Release gate: no package is listed as pending.');
    }
    process.exit(code);
  }

  const report = [];
  const classify = (pkg, where) => {
    const used = permissiveChoice(pkg.license);
    const found = licenseTextOf(pkg, used);
    const text =
      found && !found.own
        ? `(The package carries no licence file; the standard ${used} text follows${holderNote(used.split(/\s+AND\s+/), found.holder, 'author')}.)\n\n${found.text}`
        : found?.text;
    if (pkg.problem) report.push(`${pkg.name} ${pkg.version} (${where}): ${pkg.problem}`);
    if (!used) report.push(`${pkg.name} ${pkg.version} (${where}): licence '${pkg.license}' is not plainly permissive`);
    else if (!found) report.push(`${pkg.name} ${pkg.version} (${where}): no licence text in the package and no standard ${used} text in the generator`);
    else if (!found.own) report.push(`${pkg.name} ${pkg.version} (${where}): no licence file in the package; the standard ${used} text is reproduced`);
    if (pkg.natives?.length) report.push(`${pkg.name} ${pkg.version} (${where}): native files ${pkg.natives.join(', ')}`);
    // The one rule: every NuGet and npm package listed is distributed, and its native files come under its own licence,
    // so it is pending exactly when that licence is not plainly permissive. A missing text is only reported.
    return { ...pkg, used, text, pending: !used };
  };
  const serverDescribed = server.packages.map((pkg) => settle(classify(describeNugetPackage(pkg), 'yanki.exe')));
  const webDescribed = webPackages.map((pkg) => settle(classify(describeNpmPackage(pkg), 'web application')));
  const desktopCrates = readDesktopCrates(cargoLock.crates);
  const desktopDescribed = desktopCrates.crates.map((crate) => settle(describeCrate(crate)));
  for (const crate of desktopDescribed) {
    const where = `desktop application, ${crate.use}`;
    const tail = crate.pending || crate.accepted ? '' : ' (not distributed, so no decision is needed)';
    for (const reason of crate.reasons) report.push(`${crate.name} ${crate.version} (${where}): ${reason}${tail}`);
    for (const look of crate.looks) report.push(`${crate.name} ${crate.version} (${where}): ${look}`);
  }
  const all = [...serverDescribed, ...webDescribed, ...desktopDescribed];
  for (const pkg of all) {
    if (pkg.accepted) report.push(`${pkg.name} ${pkg.version}: accepted by the owner's decision of ${pkg.accepted.decided}`);
    else if (pkg.acceptance?.entry) report.push(`${pkg.name} ${pkg.version}: in the owner's accepted list, but pending again: ${pkg.acceptance.why}`);
  }
  // An entry of the list that matched nothing pending: the package left, or no longer needs a decision. Reported only.
  for (const entry of ACCEPTED_BY_OWNER) {
    if (!all.some((pkg) => pkg.ecosystem === entry.ecosystem && pkg.name === entry.name && (pkg.accepted || pkg.acceptance))) {
      report.push(`${entry.name} (${entry.where}): in the owner's accepted list, but nothing distributed under that name needs the decision`);
    }
  }

  // The runtime packs' licence and notices: the newest pack of the target's major.minor in the package folder.
  const runtimeTexts = [];
  for (const framework of server.frameworks) {
    const id = `${framework}.Runtime.win-x64`;
    const pack = newestVersionDir(join(nugetRoot(), id.toLowerCase()), `${server.tfmVersion}.`);
    const files = pack ? packageFiles(pack) : [];
    if (files.length === 0) report.push(`${id} ${server.tfmVersion}: no runtime pack with licence files in ${nugetRoot()} (restore with -r win-x64)`);
    for (const file of files) runtimeTexts.push({ from: id, text: readText(file.path) });
  }

  const head = current.includes(MARKER) ? current.slice(0, current.indexOf(MARKER)).trimEnd() : current.trimEnd();
  const desktop = { crates: desktopDescribed, other: desktopCrates.other, fingerprint: cargoLock.fingerprint };
  const output = `${head}\n\n${render(serverDescribed, webDescribed, desktop, { version: server.tfmVersion, frameworks: server.frameworks, texts: runtimeTexts })}`;
  writeFileSync(noticesPath, output.endsWith('\n') ? output : `${output}\n`);
  console.log(
    `THIRD-PARTY-NOTICES.md written: ${serverDescribed.length} NuGet, ${webDescribed.length} npm packages, ` +
      `${desktopDescribed.length} crates for ${DESKTOP_TARGET} (${desktopCrates.other.length} of other targets).`,
  );
  if (report.length > 0) {
    console.error('Reported (each line deserves a look):');
    for (const line of report) console.error(`  ${line}`);
  }
  const pending = all.filter((pkg) => pkg.pending);
  if (pending.length > 0) {
    console.error(`Pending, the owner must decide before a release: ${pending.map((pkg) => `${pkg.name} ${pkg.version}`).join(', ')}`);
  }
  process.exit(exitCodeFor(all));
}

// Run when started as a script; a test imports the decision functions without running anything.
if (process.argv[1] && resolve(process.argv[1]).toLowerCase() === fileURLToPath(import.meta.url).toLowerCase()) main();
