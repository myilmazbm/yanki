// The file policy screen's two guards (m4-admin-files): a policy another administrator saved after
// this screen loaded is never overwritten silently (the route replaces the whole object), also
// when it was saved while the confirmation was open, and turning "downloadable without a scan" on
// writes nothing until the consequence is confirmed.
import { cleanup, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import type { HttpRequestInitLike } from '@yanki/core';
import { ChatClientProvider, DirectoryProvider } from '@yanki/hooks';
import { createTranslator } from '@yanki/i18n';
import { afterEach, beforeEach, expect, test } from 'vitest';
import { AdminPanel } from '../../src/admin/AdminPanel.tsx';
import { adminMessages } from '../../src/admin/messages.ts';
import { createAppServices, ServicesProvider } from '../../src/platform/services.tsx';
import { UiProvider } from '../../src/ui/index.ts';
import { fakeNode, respond } from '../harness.tsx';
import { FakeChat } from '../nav/fake-chat.ts';

const t = createTranslator(adminMessages, 'tr');
const POLICY = {
  maxFileBytes: '104857600',
  blockedExtensions: ['exe'],
  unscannedDownloadAllowed: false,
};

beforeEach(() => {
  window.scrollTo = () => undefined;
});
afterEach(cleanup);

function renderPanel(routes: Parameters<typeof fakeNode>[0]) {
  const node = fakeNode({
    'GET /api/v1/admin/nodes': [() => respond(200, { nodes: [] })],
    'GET /api/v1/admin/files?state=not-scanned&limit=100': [() => respond(200, { files: [] })],
    'GET /api/v1/admin/files?state=failed&limit=100': [() => respond(200, { files: [] })],
    'GET /api/v1/admin/files?state=harmful&limit=100': [() => respond(200, { files: [] })],
    ...routes,
  });
  const chat = new FakeChat();
  render(
    <UiProvider>
      <ServicesProvider
        services={createAppServices({ origin: 'http://localhost', fetch: node.fetch })}
      >
        <ChatClientProvider client={chat.client}>
          <DirectoryProvider cache={chat.directory}>
            <AdminPanel />
          </DirectoryProvider>
        </ChatClientProvider>
      </ServicesProvider>
    </UiProvider>,
  );
  return node;
}

test('a policy changed by another administrator since the screen loaded is not overwritten', async () => {
  const user = userEvent.setup();
  const theirs = { ...POLICY, maxFileBytes: '52428800' };
  const node = renderPanel({
    'GET /api/v1/admin/files/policy': [() => respond(200, POLICY), () => respond(200, theirs)],
  });

  await user.click(screen.getByRole('button', { name: t('screen_files') }));
  const size = await screen.findByLabelText(t('policySizeAmount'));
  await user.clear(size);
  await user.type(size, '20');
  await user.click(screen.getByRole('button', { name: t('policySave') }));

  expect(await screen.findByText(t('policyConflictTitle'))).toBeTruthy();
  expect(node.calls.filter((call) => call.startsWith('PUT '))).toEqual([]);
});

test('turning downloads without a scan on writes only after the confirmation', async () => {
  const user = userEvent.setup();
  const written: unknown[] = [];
  const node = renderPanel({
    'GET /api/v1/admin/files/policy': [() => respond(200, POLICY)],
    'PUT /api/v1/admin/files/policy': [
      (init: HttpRequestInitLike) => {
        written.push(JSON.parse(init.body ?? 'null'));
        return respond(200, { ...POLICY, unscannedDownloadAllowed: true });
      },
    ],
  });

  await user.click(screen.getByRole('button', { name: t('screen_files') }));
  await user.click(await screen.findByRole('switch', { name: t('policyUnscannedLabel') }));
  await user.click(screen.getByRole('button', { name: t('policySave') }));
  const dialog = await screen.findByRole('dialog', { name: t('policyUnscannedConfirmTitle') });
  expect(dialog).toBeTruthy();
  expect(node.calls.filter((call) => call.startsWith('PUT '))).toEqual([]);

  await user.click(screen.getByRole('button', { name: t('policyUnscannedConfirm') }));
  expect(await screen.findByText(t('policySaved'))).toBeTruthy();
  expect(written).toEqual([{ ...POLICY, unscannedDownloadAllowed: true }]);
});

test('changing the unit keeps the size instead of reading the number in the new unit', async () => {
  const user = userEvent.setup();
  renderPanel({ 'GET /api/v1/admin/files/policy': [() => respond(200, POLICY)] });

  await user.click(screen.getByRole('button', { name: t('screen_files') }));
  const size = await screen.findByLabelText(t('policySizeAmount'));
  await user.selectOptions(screen.getByLabelText(t('policySizeUnit')), 'B');

  expect((size as HTMLInputElement).value).toBe('104857600');
  expect(screen.getByRole('button', { name: t('policySave') })).toHaveProperty('disabled', true);
});

test('a policy changed while the confirmation was open is not overwritten', async () => {
  const user = userEvent.setup();
  const theirs = { ...POLICY, blockedExtensions: ['exe', 'js'] };
  const node = renderPanel({
    // The screen's load, the save's re-read, then the confirmation's re-read sees the other write.
    'GET /api/v1/admin/files/policy': [
      () => respond(200, POLICY),
      () => respond(200, POLICY),
      () => respond(200, theirs),
    ],
  });

  await user.click(screen.getByRole('button', { name: t('screen_files') }));
  await user.click(await screen.findByRole('switch', { name: t('policyUnscannedLabel') }));
  await user.click(screen.getByRole('button', { name: t('policySave') }));
  await screen.findByRole('dialog', { name: t('policyUnscannedConfirmTitle') });
  await user.click(screen.getByRole('button', { name: t('policyUnscannedConfirm') }));

  expect(await screen.findByText(t('policyConflictTitle'))).toBeTruthy();
  expect(node.calls.filter((call) => call.startsWith('PUT '))).toEqual([]);
});
