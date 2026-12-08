// The owner's decisions in the notices generator: what keeps a package accepted and what makes it pending again.
//   node --test scripts/gen-third-party-notices.test.mjs
import assert from 'node:assert/strict';
import { test } from 'node:test';

import { exitCodeFor, settle } from './gen-third-party-notices.mjs';

const LOADER = ['arm64/WebView2Loader.dll', 'arm64/WebView2Loader.dll.lib', 'arm64/WebView2LoaderStatic.lib', 'x64/WebView2Loader.dll', 'x64/WebView2Loader.dll.lib', 'x64/WebView2LoaderStatic.lib', 'x86/WebView2Loader.dll', 'x86/WebView2Loader.dll.lib', 'x86/WebView2LoaderStatic.lib'];

// The five packages as the generator describes them today (a later version: the version is not part of the identity).
const shipped = () => [
  {
    ecosystem: 'nuget',
    name: 'Microsoft.Data.SqlClient.SNI.runtime',
    version: '9.9.9',
    pending: true,
    licenseFile: 'LICENSE.txt',
    licenseSha256: '9335e8bad875dd7be4eebd55d2335eb6433d1cea61aadb3817af7807bef8932a',
    natives: ['Microsoft.Data.SqlClient.SNI.dll'],
  },
  {
    ecosystem: 'nuget',
    name: 'Microsoft.Identity.Client.NativeInterop',
    version: '9.9.9',
    pending: true,
    licenseFile: 'LICENSE',
    licenseSha256: '0fe665c2ada5962fd01190ab5b2947b9a9d2c625a9f8225577441eb3256e14e3',
    natives: ['msalruntime.dll'],
  },
  { ecosystem: 'npm', name: 'isbot', version: '9.9.9', pending: true, license: 'Unlicense' },
  { ecosystem: 'cargo', name: 'option-ext', version: '9.9.9', pending: true, expression: 'MPL-2.0', causes: [{ kind: 'licence' }] },
  {
    ecosystem: 'cargo',
    name: 'webview2-com-sys',
    version: '9.9.9',
    pending: true,
    expression: 'MIT',
    causes: [{ kind: 'bundled', files: LOADER, read: true }],
    companion: { sha256: '0af8f1b807512aae39c2ac1aa4d0cae65cabecb6fd554b8439a5162a0d6eca55' },
  },
];

test('the five accepted packages, as they ship, are accepted and the generation ends with 0', () => {
  const settled = shipped().map((pkg) => settle(pkg));
  assert.deepEqual(
    settled.map((pkg) => [pkg.name, pkg.pending, pkg.accepted?.decided]),
    shipped().map((pkg) => [pkg.name, false, '2026-12-08']),
  );
  assert.equal(exitCodeFor(settled), 0);
});

test('an accepted package whose licence identity or material changed is pending again', () => {
  const [sni, interop, isbot, optionExt, webview2] = shipped();
  const changed = [
    { ...sni, licenseSha256: '0'.repeat(64) }, // another licence text under the same file name
    { ...interop, natives: ['msalruntime.dll', 'msalruntime_arm64.dll'] }, // a new native file to lay down
    { ...isbot, license: 'Unlicense AND GPL-3.0-only' }, // another expression
    { ...optionExt, causes: [{ kind: 'licence' }, { kind: 'bundled', files: ['src/x.c'], read: false }] }, // new material
    { ...optionExt, expression: 'MPL-2.0 OR GPL-3.0-only' },
    { ...webview2, causes: [{ kind: 'bundled', files: [...LOADER, 'x64/Other.lib'], read: false }] }, // the loader files moved
    { ...webview2, companion: { sha256: 'f'.repeat(64) } }, // the SDK's licence text changed
  ];
  for (const pkg of changed) {
    const settled = settle(pkg);
    assert.equal(settled.pending, true, `${pkg.name} stays pending`);
    assert.equal(settled.accepted, undefined);
    assert.equal(settled.acceptance.entry.name, pkg.name);
  }
  assert.equal(exitCodeFor(changed.map((pkg) => settle(pkg))), 2);
});

test('a pending package that is not in the list stays pending, also under a similar name', () => {
  const others = [
    { ecosystem: 'npm', name: 'some-gpl-package', version: '1.0.0', pending: true, license: 'GPL-3.0-only' },
    { ecosystem: 'npm', name: 'isbot-fork', version: '1.0.0', pending: true, license: 'Unlicense' },
    { ecosystem: 'nuget', name: 'microsoft.data.sqlclient.sni.runtime', version: '1.0.0', pending: true, licenseFile: 'LICENSE.txt', licenseSha256: '9335e8bad875dd7be4eebd55d2335eb6433d1cea61aadb3817af7807bef8932a', natives: ['Microsoft.Data.SqlClient.SNI.dll'] },
    { ecosystem: 'cargo', name: 'isbot', version: '1.0.0', pending: true, expression: 'Unlicense', causes: [{ kind: 'licence' }] },
  ];
  for (const pkg of others) assert.equal(settle(pkg).pending, true, `${pkg.ecosystem} ${pkg.name} stays pending`);
  assert.equal(exitCodeFor([...shipped().map((pkg) => settle(pkg)), settle(others[0])]), 2);
});
