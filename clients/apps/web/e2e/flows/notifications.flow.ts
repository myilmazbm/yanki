// Flows 14 and 15 (flows.md): while a person is not reading a conversation, a new message raises
// the page title's counter and a browser notification (once turned on in the settings) that
// names the conversation and the sender; a muted conversation does neither.
import { expect, test } from './fixtures.ts';
import type { Person } from './fixtures.ts';
import { chatList, send, startDirectChat, textsOf } from './chat.ts';
import { PEOPLE } from './people.ts';
import { product } from './text.ts';

interface Shown {
  readonly title: string;
  readonly body: string;
}

/**
 * Grants the permission, records what the app shows (a wrapper of `Notification`), turns the
 * notifications on in the settings and goes back to the Chat section with nothing open.
 */
async function notificationsOn(person: Person, baseUrl: string): Promise<Shown[]> {
  const t = textsOf(person);
  const { page, context } = person;
  const shown: Shown[] = [];
  await context.exposeBinding('__yankiE2eNotification', (_source, title: string, body: string) => {
    shown.push({ title, body });
  });
  await context.addInitScript(() => {
    const Native = window.Notification;
    const record = (
      window as unknown as {
        __yankiE2eNotification: (title: string, body: string) => Promise<void>;
      }
    ).__yankiE2eNotification;
    class Recorded extends Native {
      constructor(title: string, options?: NotificationOptions) {
        super(title, options);
        void record(title, options?.body ?? '');
      }
    }
    window.Notification = Recorded;
  });
  await context.grantPermissions(['notifications'], { origin: baseUrl });
  await page.goto('/settings');
  const enable = page.getByRole('switch', { name: t.settingsPage('notifyEnable') });
  await enable.click();
  await expect(enable).toBeChecked();
  await page.getByRole('link', { name: t.shell('navChat') }).click();
  await expect(page).toHaveTitle(product.product);
  return shown;
}

test('title counter and notification; a muted conversation stays quiet', async ({ pair, rig }) => {
  const [ada, can] = await pair(PEOPLE.notifications);
  const t = textsOf(ada);
  const { page } = ada;
  const shown = await notificationsOn(ada, rig.baseUrl);

  // Can writes; Ada has no conversation open. (What the notification says: the next flow.)
  await startDirectChat(can.page, t, ada.displayName);
  await send(can.page, t, 'bildirim gelsin');
  await expect(page).toHaveTitle(`(1) ${product.product}`);
  await expect.poll(() => shown.length).toBe(1);
  const count = shown.length;

  // Muted: no counter, no notification for the next message.
  await page.getByRole('button', { name: t.sidebar('options', { name: can.displayName }) }).click();
  await page.getByRole('menuitemcheckbox', { name: t.sidebar('mute') }).click();
  await expect(page).toHaveTitle(product.product);
  await send(can.page, t, 'sessizde ikinci');
  const row = chatList(page, t).getByRole('link', { name: can.displayName });
  await expect(row).toContainText('sessizde ikinci');
  await expect(row).toContainText(t.sidebar('muted'));
  await expect(page).toHaveTitle(product.product);
  expect(shown).toHaveLength(count);

  // Web push (M5, P21): this node announces no key (push is off by default), so with
  // notifications on nothing of push enters the browser and the settings say so; the worker's
  // file is served at the root, revalidated, under the application's policy.
  await page.goto('/settings');
  await expect(page.getByText(t.settingsPage('pushNotOffered'))).toBeVisible();
  expect(
    await page.evaluate(async () => (await navigator.serviceWorker.getRegistrations()).length),
  ).toBe(0);
  const worker = await page.request.get('/sw.js');
  expect(worker.status()).toBe(200);
  expect(worker.headers()['content-type']).toContain('text/javascript');
  expect(worker.headers()['cache-control']).toBe('no-cache');
  expect(worker.headers()['content-security-policy']).toContain("worker-src 'self'");
});

test('the first message of a new conversation is notified with its names', async ({
  pair,
  rig,
}) => {
  const [ada, can] = await pair(PEOPLE.firstNotification);
  const t = textsOf(ada);
  const shown = await notificationsOn(ada, rig.baseUrl);
  await startDirectChat(can.page, t, ada.displayName);
  await send(can.page, t, 'yeni sohbetten ilk');
  await expect(ada.page).toHaveTitle(`(1) ${product.product}`);
  await expect.poll(() => shown).toEqual([{ title: can.displayName, body: 'yeni sohbetten ilk' }]);
});
