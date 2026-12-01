import { createChatClient, FEATURE_LEVEL_M3, MemoryStorage, YankiApiError } from '@yanki/core';
import type { ChatClient, DirectoryUser } from '@yanki/core';
import { createFakeClock, flush, startFakeChatServer } from '@yanki/test-utils';
import type { FakeClock } from '@yanki/test-utils';
import { afterEach, describe, expect, test } from 'vitest';
import { DirectoryCache } from '../src/index.js';

async function advance(clock: FakeClock, ms: number): Promise<void> {
  await clock.advanceAsync(ms);
  for (let i = 0; i < 5; i++) await flush();
}

describe('directory cache', () => {
  let client: ChatClient | undefined;
  afterEach(() => {
    client?.stop();
    client = undefined;
  });

  test('against the fake server: waits for level 3, batches, never asks twice, asks again when stale', async () => {
    const clock = createFakeClock();
    const server = startFakeChatServer({ featureLevel: 3 });
    const self = server.addUser('self');
    const ayse = server.addUser('Ayşe');
    const ilker = server.addUser('İlker');
    const nobody = '0193a2b4-0000-7000-8000-0000000000ff';
    const chat = createChatClient({
      endpoints: ['ws://n1.corp.example/ws'],
      baseUrl: 'https://yanki.corp.example',
      fetch: (url, init) => server.fetch(url, init),
      getToken: () => Promise.resolve(server.token(self)),
      deviceId: '5a3c9e2b-1f44-4c8a-9d21-7e6b0f1a2c33',
      userId: self,
      client: { platform: 'web', appVersion: '0.1.0', os: 'test', locale: 'tr-TR' },
      storage: new MemoryStorage(),
      webSocketFactory: server.webSocketFactory,
      timers: clock,
      // The product's client supports level 2 until m3-client-engine: raised for this test.
      supportedFeatureLevel: FEATURE_LEVEL_M3,
    });
    client = chat;
    const calls: string[][] = [];
    const cache = new DirectoryCache({
      resolve: (ids) => {
        calls.push([...ids]);
        return chat.directoryApi.resolve(ids);
      },
      timers: clock,
    });
    const open = () => chat.store.getState().featureLevel >= FEATURE_LEVEL_M3;
    chat.store.subscribe(() => {
      cache.setEnabled(open());
    });

    // Asked before the first Welcome: nothing is sent while the directory is closed.
    cache.request([ayse, nobody]);
    cache.request([ayse, ilker]);
    await advance(clock, 100);
    expect(calls).toEqual([]);

    await chat.start();
    for (let i = 0; i < 40 && !open(); i++) await advance(clock, 250);
    expect(open()).toBe(true);
    await advance(clock, 20);
    expect(calls).toHaveLength(1);
    expect(new Set(calls[0])).toEqual(new Set([ayse, nobody, ilker]));
    expect(cache.get(ayse)?.displayName).toBe('Ayşe');
    expect(cache.get(ilker)?.displayName).toBe('İlker');
    expect(cache.get(nobody)).toBeNull();

    // Held fresh, including the id the server does not know: no second request.
    cache.request([ayse, nobody, ilker]);
    await advance(clock, 1_000);
    expect(calls).toHaveLength(1);

    // Stale after 30 minutes: asked again, the old answer shown meanwhile.
    await advance(clock, 30 * 60_000);
    cache.request([ayse]);
    expect(cache.get(ayse)?.displayName).toBe('Ayşe');
    await advance(clock, 20);
    expect(calls).toEqual([calls[0], [ayse]]);
    cache.dispose();
  });

  test('a failed request is retried after the pause the server asked for; listeners hear only their id', async () => {
    const clock = createFakeClock();
    const answers: (() => Promise<DirectoryUser[]>)[] = [
      () =>
        Promise.reject(
          new YankiApiError({
            reason: 'http',
            status: 429,
            message: 'rate limited',
            retryAfterMs: 5_000,
          }),
        ),
      () => Promise.resolve([{ id: 'u1', displayName: 'One', active: true }]),
    ];
    let asked = 0;
    const cache = new DirectoryCache({
      resolve: () => {
        const answer = answers[asked++];
        if (answer === undefined) throw new Error('asked too often');
        return answer();
      },
      timers: clock,
    });
    cache.setEnabled(true);
    const heard: string[] = [];
    cache.subscribe('u1', () => heard.push('u1'));
    cache.subscribe('u2', () => heard.push('u2'));
    cache.request(['u1']);
    await advance(clock, 20);
    expect(asked).toBe(1);
    expect(cache.get('u1')).toBeUndefined();
    await advance(clock, 4_000);
    expect(asked).toBe(1);
    await advance(clock, 1_100);
    expect(asked).toBe(2);
    expect(cache.get('u1')?.displayName).toBe('One');
    expect(heard).toEqual(['u1']);
    cache.dispose();
  });

  test('a wait after a request sent offline ends when the connection opens; a refusal keeps its pause', async () => {
    const clock = createFakeClock();
    const offline = () =>
      Promise.reject(new YankiApiError({ reason: 'transport', message: 'no network' }));
    const refused = () =>
      Promise.reject(new YankiApiError({ reason: 'http', status: 503, message: 'busy' }));
    const one = () => Promise.resolve([{ id: 'u1', displayName: 'One', active: true }]);
    const two = () => Promise.resolve([{ id: 'u2', displayName: 'Two', active: true }]);
    const answers: (() => Promise<DirectoryUser[]>)[] = [offline, one, refused, two];
    let asked = 0;
    const cache = new DirectoryCache({
      resolve: () => {
        const answer = answers[asked++];
        if (answer === undefined) throw new Error('asked too often');
        return answer();
      },
      timers: clock,
    });
    cache.setEnabled(true);

    // Offline: the 30 s pause ends with the connection, not with the clock.
    cache.request(['u1']);
    await advance(clock, 20);
    expect(asked).toBe(1);
    await advance(clock, 5_000);
    expect(asked).toBe(1);
    cache.connectionOpened();
    await advance(clock, 20);
    expect(asked).toBe(2);
    expect(cache.get('u1')?.displayName).toBe('One');

    // Refused by a server that is up: the connection opening does not shorten the pause.
    cache.request(['u2']);
    await advance(clock, 20);
    expect(asked).toBe(3);
    cache.connectionOpened();
    await advance(clock, 29_000);
    expect(asked).toBe(3);
    await advance(clock, 1_100);
    expect(asked).toBe(4);
    expect(cache.get('u2')?.displayName).toBe('Two');
    cache.dispose();
  });
});
