// What the page says it is (src/platform/webPlatform.ts): one answer for `Hello` and for the HTTP API's reports,
// in a browser tab and inside the desktop shell.
import { afterEach, expect, it } from 'vitest';
import { browserDeps } from '../src/features/settings/push/webPush.ts';
import { clientDescriptor, reportedPlatform } from '../src/platform/webPlatform.ts';

const shell = window as unknown as { __TAURI_INTERNALS__?: object };

afterEach(() => {
  delete shell.__TAURI_INTERNALS__;
});

const said = () => ({
  hello: clientDescriptor('tr').platform,
  reports: reportedPlatform(),
  device: browserDeps(() => 'device-1').device().platform,
});

it('says web in a browser tab, and the desktop application inside the shell', () => {
  expect(said()).toEqual({ hello: 'web', reports: 'web', device: 'web' });
  shell.__TAURI_INTERNALS__ = {};
  expect(said()).toEqual({ hello: 'desktop', reports: 'windows', device: 'windows' });
});
