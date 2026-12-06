// The file screen's guards (m4-admin-files): a policy another administrator saved after this
// screen loaded is never overwritten silently (the screen's re-read, also while the confirmation
// was open, and the server's 409 on a write of an older revision), turning "downloadable without
// a scan" on writes nothing until the consequence is confirmed, and a worker node without a valid
// scanner proof is named in plain words.
import { cleanup, render, screen, within } from '@testing-library/react';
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
  revision: 'a'.repeat(32),
};
const NO_SCANNERS = { fileLimitBytes: '104857600', proofMaxAgeDays: 30, nodes: [] };

beforeEach(() => {
  window.scrollTo = () => undefined;
});
afterEach(cleanup);

function renderPanel(routes: Parameters<typeof fakeNode>[0]) {
  const node = fakeNode({
    'GET /api/v1/admin/nodes': [() => respond(200, { nodes: [] })],
    'GET /api/v1/admin/files/scanners': [() => respond(200, NO_SCANNERS)],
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
  const theirs = { ...POLICY, maxFileBytes: '52428800', revision: 'b'.repeat(32) };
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

test('the server refusing a write of an older revision shows the stored policy, not "saved"', async () => {
  const user = userEvent.setup();
  const theirs = { ...POLICY, maxFileBytes: '52428800', revision: 'b'.repeat(32) };
  const written: unknown[] = [];
  renderPanel({
    // The re-read still sees the old policy: the other write lands between it and this PUT.
    'GET /api/v1/admin/files/policy': [() => respond(200, POLICY)],
    'PUT /api/v1/admin/files/policy': [
      (init: HttpRequestInitLike) => {
        written.push(JSON.parse(init.body ?? 'null'));
        return respond(409, { title: 'Conflict', status: 409, detail: 'x', current: theirs });
      },
    ],
  });

  await user.click(screen.getByRole('button', { name: t('screen_files') }));
  const size = await screen.findByLabelText(t('policySizeAmount'));
  await user.clear(size);
  await user.type(size, '20');
  await user.click(screen.getByRole('button', { name: t('policySave') }));

  expect(await screen.findByText(t('policyConflictTitle'))).toBeTruthy();
  expect(screen.queryByText(t('policySaved'))).toBeNull();
  expect(written).toEqual([{ ...POLICY, maxFileBytes: String(20 * 1024 * 1024) }]);
});

test('turning downloads without a scan on writes only after the confirmation', async () => {
  const user = userEvent.setup();
  const written: unknown[] = [];
  const node = renderPanel({
    'GET /api/v1/admin/files/policy': [() => respond(200, POLICY)],
    'PUT /api/v1/admin/files/policy': [
      (init: HttpRequestInitLike) => {
        written.push(JSON.parse(init.body ?? 'null'));
        return respond(200, {
          ...POLICY,
          unscannedDownloadAllowed: true,
          revision: 'c'.repeat(32),
        });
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
  const theirs = { ...POLICY, blockedExtensions: ['exe', 'js'], revision: 'b'.repeat(32) };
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

test('the stalled upload parts series is offered and read under the name the server keeps', async () => {
  const user = userEvent.setup();
  const node = renderPanel({ 'GET /api/v1/admin/files/policy': [() => respond(200, POLICY)] });

  await user.click(screen.getByRole('button', { name: t('screen_files') }));
  await user.selectOptions(
    await screen.findByLabelText(t('series')),
    screen.getByRole('option', { name: t('seriesStalled') }),
  );

  expect(await screen.findByText(t('seriesStalledHint'))).toBeTruthy();
  expect(
    node.calls.some((call) =>
      call.startsWith('GET /api/v1/admin/metrics?name=files.upload_stalled_parts&'),
    ),
  ).toBe(true);
});

test('a worker node without a valid scanner proof is named in plain words', async () => {
  const user = userEvent.setup();
  renderPanel({
    'GET /api/v1/admin/files/policy': [() => respond(200, POLICY)],
    'GET /api/v1/admin/files/scanners': [
      () =>
        respond(200, {
          ...NO_SCANNERS,
          nodes: [
            {
              nodeId: 'worker-a',
              alive: true,
              lastSeenAt: '2026-12-06T10:00:00Z',
              proofHolds: true,
              proof: {
                detected: true,
                provider: 'Microsoft Defender Antivirus',
                providerVersion: '4.18.1',
                provenBytes: '134217728',
                checkedAt: '2026-12-01T10:00:00Z',
                expiresAt: '2026-12-31T10:00:00Z',
                expired: false,
                coversLimit: true,
              },
            },
            {
              nodeId: 'worker-b',
              alive: true,
              lastSeenAt: '2026-12-06T10:00:00Z',
              proofHolds: false,
            },
          ],
        }),
    ],
  });

  await user.click(screen.getByRole('button', { name: t('screen_files') }));

  expect(
    await screen.findByText(t('scannersFailingTitle', { count: 1, nodes: 'worker-b' })),
  ).toBeTruthy();
  expect(screen.getByText(t('proofNone'))).toBeTruthy();
});

test('a file that could not be scanned is listed with its reason and node, without a sender', async () => {
  const user = userEvent.setup();
  const node = renderPanel({
    'GET /api/v1/admin/files/policy': [() => respond(200, POLICY)],
    'GET /api/v1/admin/files?state=failed&limit=100': [
      () =>
        respond(200, {
          files: [
            {
              id: '0193a1b2-0000-7000-8000-000000000001',
              mediaType: 'application/pdf',
              size: '20000',
              state: 'failed',
              createdAt: '2026-12-06T09:00:00Z',
              scannedAt: '2026-12-06T10:00:00Z',
              detail: 'timed-out',
              node: 'worker-a',
            },
          ],
        }),
    ],
  });

  await user.click(screen.getByRole('button', { name: t('screen_files') }));
  // The option's name is its label and its hint.
  const failed = t('filesState_failed');
  await user.click(await screen.findByRole('radio', { name: (name) => name.startsWith(failed) }));

  const table = await screen.findByRole('table', { name: failed });
  const [header, row] = within(table).getAllByRole('row');
  expect(within(row ?? table).getByText(t('detail_timedOut'))).toBeTruthy();
  expect(within(row ?? table).getByText('worker-a')).toBeTruthy();
  expect(within(row ?? table).getByText('application/pdf')).toBeTruthy();
  expect(within(header ?? table).queryByText(t('colSender'))).toBeNull();
  expect(node.calls).toContain('GET /api/v1/admin/files?state=failed&limit=100');
});
