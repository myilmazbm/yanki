// Runs inside a real browser engine (Edge or Chrome), served and driven by ./run.ts. Not part of
// the adapter. Three phases, chosen by `?phase=`:
// - `suite`: the storage conformance suite on the browser's own IndexedDB, the v1 upgrade included;
// - `crash-write`: writes batches and kv values in a strict sequence and reports each resolved
//   call, until the driver kills the browser process tree;
// - `crash-check`: after a new browser process opened the same profile, reads what survived.
import type { Storage } from '@yanki/core';
import {
  conformanceConversation,
  conformanceMessage,
  runStorageConformance,
} from '@yanki/core/storage-conformance';
import { IdbStorage } from '../src/index.js';
import { v1Database, writeV1 } from '../test/v1-store.js';

interface BrandVersion {
  brand: string;
  version: string;
}

interface UserAgentData {
  getHighEntropyValues(hints: string[]): Promise<{ fullVersionList?: BrandVersion[] }>;
}

function post(path: string, body: unknown): Promise<Response> {
  return fetch(path, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  });
}

/** The engine's brands and full versions (no user agent string: it names the OS build). */
async function engine(): Promise<string> {
  const data = (navigator as Navigator & { userAgentData?: UserAgentData }).userAgentData;
  if (data === undefined) return 'unknown';
  const values = await data.getHighEntropyValues(['fullVersionList']);
  return (values.fullVersionList ?? [])
    .filter((b) => !/not.?a.?brand/i.test(b.brand))
    .map((b) => `${b.brand} ${b.version}`)
    .join(', ');
}

function deleteDatabase(name: string): Promise<void> {
  return new Promise((resolve, reject) => {
    const request = indexedDB.deleteDatabase(name);
    request.onsuccess = () => {
      resolve();
    };
    request.onerror = () => {
      reject(request.error ?? new Error('deleteDatabase failed'));
    };
  });
}

function message(error: unknown): string {
  return error instanceof Error ? `${error.name}: ${error.message}` : String(error);
}

async function suite(): Promise<void> {
  const tests: { name: string; body: () => Promise<void> }[] = [];
  const stack: string[] = [];
  const names = new WeakMap<Storage, string>();
  let next = 0;
  const open = (name: string): IdbStorage => {
    const storage = new IdbStorage({ name });
    names.set(storage, name);
    return storage;
  };
  runStorageConformance(
    {
      describe(name, body) {
        stack.push(name);
        body();
        stack.pop();
      },
      it(name, body) {
        tests.push({ name: [...stack, name].join(' > '), body });
      },
    },
    'IndexedDB (Dexie, real browser engine)',
    {
      create: () => Promise.resolve(open(`yanki-conformance-${(next++).toString()}`)),
      reopen: (storage) => Promise.resolve(open(names.get(storage) ?? '')),
      dispose: (storage) => deleteDatabase(names.get(storage) ?? ''),
      createV1: async (content) => {
        const name = `yanki-conformance-${(next++).toString()}`;
        await writeV1(v1Database(name), content);
        return open(name);
      },
    },
  );
  const results: { name: string; ok: boolean; error?: string }[] = [];
  for (const test of tests) {
    try {
      await test.body();
      results.push({ name: test.name, ok: true });
    } catch (error) {
      results.push({ name: test.name, ok: false, error: message(error) });
    }
  }
  await post('/result', { phase: 'suite', engine: await engine(), results });
}

const CRASH_DB = 'yanki-crash';
const PROGRESS_KEY = 'crash.progress';

/**
 * Call `2k - 1` is `write` of message `k` (and the conversation's watermark `k` in the same batch),
 * call `2k` is `kv.set(progress, k)`; each awaited before the next. A crash loses a suffix of this
 * sequence and nothing a resolved call wrote before it.
 */
async function crashWrite(): Promise<void> {
  const storage = new IdbStorage({ name: CRASH_DB });
  await storage.open();
  await post('/progress', { engine: await engine(), resolved: 0 });
  for (let k = 1; ; k++) {
    await storage.write({
      putConversations: [
        conformanceConversation('c1', { lastSeq: BigInt(k), seqWatermark: BigInt(k) }),
      ],
      putMessages: [conformanceMessage(`m${k.toString()}`, 'c1', BigInt(k))],
    });
    await storage.kv.set(PROGRESS_KEY, k.toString());
    // Reported after the kv call resolved: the driver's count is a lower bound of what resolved.
    if (k % 10 === 0) void post('/progress', { resolved: k }).catch(() => undefined);
  }
}

/** `--tamper`: removes one message row behind the adapter's back, so the check must fail. */
function tamper(): Promise<void> {
  return new Promise((resolve, reject) => {
    const request = indexedDB.open(CRASH_DB);
    request.onerror = () => {
      reject(request.error ?? new Error('open failed'));
    };
    request.onsuccess = () => {
      const db = request.result;
      const tx = db.transaction('messages', 'readwrite');
      tx.objectStore('messages').delete('m50');
      tx.oncomplete = () => {
        db.close();
        resolve();
      };
      tx.onerror = () => {
        reject(tx.error ?? new Error('delete failed'));
      };
    };
  });
}

async function crashCheck(): Promise<void> {
  if (new URLSearchParams(location.search).get('tamper') === '1') await tamper();
  const storage = new IdbStorage({ name: CRASH_DB });
  await storage.open();
  const conversation = await storage.getConversation('c1');
  const messages = await storage.listMessages('c1', { afterSeq: 0n, limit: 1_000_000 });
  const kv = await storage.kv.get(PROGRESS_KEY);
  let contiguous = true;
  for (const [i, m] of messages.entries()) {
    if (m.seq !== BigInt(i + 1) || m.id !== `m${(i + 1).toString()}`) contiguous = false;
  }
  await storage.close();
  await deleteDatabase(CRASH_DB);
  await post('/result', {
    phase: 'crash-check',
    engine: await engine(),
    messages: messages.length,
    contiguous,
    watermark: conversation === undefined ? null : conversation.seqWatermark.toString(),
    kv: kv === undefined ? null : Number(kv),
  });
}

const phase = new URLSearchParams(location.search).get('phase');
const run = phase === 'suite' ? suite : phase === 'crash-write' ? crashWrite : crashCheck;
run().catch((error: unknown) => {
  void post('/result', { phase, error: message(error) });
});
