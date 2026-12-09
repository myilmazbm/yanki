// The long histories of the desktop memory budget (m4-desktop-budgets-history; docs/m4-plan.md, "Liderin ölçüm
// kararları" 6): the measured person's five conversations get 2,000 more messages each, written through the product's
// own send path (the realtime protocol's SendMessage over a WebSocket of each seeded sender, docs/protocol.md
// "Gönderim"), so the node stores and numbers them as it does any message. The rest of the rig's seed is left as it is.
//
// Senders: the conversation's other member writes nine messages of ten, the measured person the tenth, and the person
// writes each conversation's last message, so that every conversation opens at its newest message with nothing unread
// (the person's own send moves their read cursor). Each sender keeps to the node's per-user send budget (10 a second,
// burst 30): a RATE_LIMITED answer is waited out by its retryAfterMs and the same clientMsgId is sent again.
// The bodies are short to long Turkish sentences from a fixed generator (the same text every run).
import { randomBytes } from 'node:crypto';
import { setTimeout as sleep } from 'node:timers/promises';
import { Failure } from './lib.ts';
import type { Rig } from './rig.ts';

/** Messages added to each long conversation, and how many of them come after the pictures. */
export const ADDED = 2000;
export const ADDED_LATE = 200;

export interface SyncConversation {
  readonly id: string;
  readonly type: string;
  readonly dmPeerId?: string;
  readonly lastSeq: string;
  readonly lastReadSeq: string;
  readonly visibleFromSeq: string;
}

/** User `ordinal`'s memberships as `/api/v1/sync` lists them, in its order. */
export async function syncOf(rig: Rig, ordinal: number): Promise<SyncConversation[]> {
  const r = await rig.api(ordinal, '/api/v1/sync');
  if (r.status !== 200) throw new Failure(`sync of user ${String(ordinal)}: ${String(r.status)}`);
  return (r.body as { conversations: SyncConversation[] }).conversations;
}

/** The seeded user ordinal of every user id (`/api/v1/auth/session` of each seeded session). */
export async function ordinals(rig: Rig, users: number): Promise<Map<string, number>> {
  const map = new Map<string, number>();
  for (let ordinal = 0; ordinal < users; ordinal++) {
    const r = await rig.api(ordinal, '/api/v1/auth/session');
    const id = (r.body as { userId?: string }).userId;
    if (r.status === 200 && id !== undefined) map.set(id, ordinal);
  }
  return map;
}

const PHRASES = [
  'Tamam, bakıyorum.',
  'Toplantı saat üçte, gündem ekte.',
  'Raporun son hâlini akşama kadar gönderirim.',
  'Müşteriyle görüştüm; teslim tarihini bir hafta ileri almamızı istiyorlar, bunu ekiple konuşmamız gerekecek.',
  'Teşekkürler!',
  'Sunucu bakımı cumartesi gece yapılacak, o sırada erişim olmayacak.',
  'Bütçe tablosundaki ikinci sekmeye bakabilir misin? Toplamlar tutmuyor gibi.',
  'Evet, uygun.',
  'Yarın sabah ofiste olacağım, öğleden sonra müşteri ziyaretim var.',
  'Dünkü sunumda sorulan sorulara yanıtları derledim; eksik kalan iki madde için finans ekibinden bilgi bekliyorum.',
  'Olur, öyle yapalım.',
  'Test ortamında hata tekrar etmedi, üretimde loglara bakmak lazım.',
  'Sözleşmenin üçüncü maddesinde değişiklik önerdiler, hukuk biriminin görüşünü alalım.',
  'Kahve molasında konuşalım mı?',
  'Yeni sürüm notlarını okudum, geçiş adımları açık ama geri dönüş planı eksik.',
  'Bu hafta izindeyim, acil bir şey olursa ekipten biri ilgilenecek.',
];

/** A deterministic body generator (mulberry32 over a fixed seed): one to six phrases, now and then a long paragraph. */
function bodies(seed: number): () => string {
  let a = seed >>> 0;
  const next = () => {
    a = (a + 0x6d2b79f5) >>> 0;
    let t = a;
    t = Math.imul(t ^ (t >>> 15), t | 1);
    t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
  return () => {
    const r = next();
    const count = r < 0.55 ? 1 : r < 0.85 ? 2 : r < 0.97 ? 3 : 6;
    const parts: string[] = [];
    for (let i = 0; i < count; i++) parts.push(PHRASES[Math.floor(next() * PHRASES.length)] ?? '');
    return parts.join(' ');
  };
}

/**
 * A UUIDv7 for the frames' `rid`, `clientMsgId` and `deviceId` (docs/protocol.md: every client frame that awaits an
 * answer carries a unique rid as a UUIDv7): 48 bits of Unix milliseconds, then a 12-bit counter in rand_a that keeps
 * the ids of one millisecond in order (and moves to the next millisecond when it runs out), then random bits.
 */
let lastMs = 0;
let counter = 0;
function uuidv7(): string {
  let ms = Date.now();
  if (ms > lastMs) counter = 0;
  else {
    ms = lastMs;
    counter++;
    if (counter > 0xfff) {
      ms++;
      counter = 0;
    }
  }
  lastMs = ms;
  const b = randomBytes(16);
  b.writeUIntBE(ms, 0, 6);
  b[6] = 0x70 | (counter >> 8);
  b[7] = counter & 0xff;
  b[8] = 0x80 | ((b[8] ?? 0) & 0x3f);
  const h = b.toString('hex');
  return `${h.slice(0, 8)}-${h.slice(8, 12)}-${h.slice(12, 16)}-${h.slice(16, 20)}-${h.slice(20)}`;
}

/**
 * One device id per seeded user and rig: the two `addMessages` calls of a run (before and after the pictures) open
 * their senders again, and a new id each time would leave one more device on the account per Hello.
 */
const devices = new WeakMap<Rig, Map<number, string>>();
function deviceOf(rig: Rig, ordinal: number): string {
  let map = devices.get(rig);
  if (map === undefined) {
    map = new Map();
    devices.set(rig, map);
  }
  let id = map.get(ordinal);
  if (id === undefined) {
    id = uuidv7();
    map.set(ordinal, id);
  }
  return id;
}

interface Pending {
  readonly resolve: (frame: Record<string, unknown>) => void;
}

/** One seeded user's WebSocket to the node (Bearer token in Hello, docs/protocol.md "El sıkışma"). */
class Sender {
  private readonly ws: WebSocket;
  private readonly pending = new Map<string, Pending>();
  /** The answer to Hello: Welcome, or an Error that names no request (docs/protocol.md "El sıkışma"). */
  private hello: Pending | null = null;
  private closed = false;

  private constructor(ws: WebSocket) {
    this.ws = ws;
    ws.onmessage = (m) => {
      if (typeof m.data !== 'string') return;
      const frame = JSON.parse(m.data) as Record<string, unknown>;
      const rid = (frame.rid ?? (frame.ack as { rid?: string } | undefined)?.rid) as
        string | undefined;
      const errorRid = (frame.error as { rid?: string } | undefined)?.rid;
      const key = rid ?? errorRid;
      if (key === undefined || key === '') {
        if (this.hello !== null && (frame.welcome !== undefined || frame.error !== undefined)) {
          this.hello.resolve(frame);
          this.hello = null;
        }
        return;
      }
      const waiting = this.pending.get(key);
      if (waiting === undefined) return;
      this.pending.delete(key);
      waiting.resolve(frame);
    };
    ws.onclose = () => {
      this.closed = true;
      for (const p of this.pending.values()) p.resolve({ closed: true });
      this.pending.clear();
      this.hello?.resolve({ closed: true });
      this.hello = null;
    };
  }

  static async open(rig: Rig, ordinal: number): Promise<Sender> {
    const ws = new WebSocket(`${rig.nodeUrl.replace(/^http/, 'ws')}/ws`);
    await new Promise((ok, fail) => {
      ws.onopen = ok;
      ws.onerror = () => {
        fail(new Failure(`user ${String(ordinal)}: the WebSocket did not open`));
      };
    });
    const sender = new Sender(ws);
    const welcome = await new Promise<Record<string, unknown>>((resolve) => {
      sender.hello = { resolve };
      ws.send(
        JSON.stringify({
          rid: uuidv7(),
          hello: {
            protoVersion: 1,
            token: rig.token(ordinal),
            deviceId: deviceOf(rig, ordinal),
            client: { platform: 'web', appVersion: 'desktop-harness', os: 'windows', locale: 'tr' },
          },
        }),
      );
    });
    if (welcome.welcome === undefined)
      throw new Failure(`user ${String(ordinal)}: no Welcome (${JSON.stringify(welcome)})`);
    return sender;
  }

  private request(body: Record<string, unknown>): Promise<Record<string, unknown>> {
    if (this.closed) return Promise.resolve({ closed: true });
    const rid = uuidv7();
    return new Promise((resolve) => {
      this.pending.set(rid, { resolve });
      this.ws.send(JSON.stringify({ rid, ...body }));
    });
  }

  /** Sends one message; waits out RATE_LIMITED and UNAVAILABLE with the same clientMsgId. Returns its seq. */
  async send(conversationId: string, body: string): Promise<number> {
    const clientMsgId = uuidv7();
    for (let attempt = 0; attempt < 200; attempt++) {
      const answer = await this.request({ sendMessage: { conversationId, clientMsgId, body } });
      const ack = answer.ack as { seq?: string } | undefined;
      if (ack !== undefined) return Number(ack.seq ?? 0);
      const error = answer.error as { code?: string; retryAfterMs?: number } | undefined;
      if (
        error !== undefined &&
        (error.code === 'ERROR_CODE_RATE_LIMITED' || error.code === 'ERROR_CODE_UNAVAILABLE')
      ) {
        await sleep(Math.max(50, error.retryAfterMs ?? 200));
        continue;
      }
      throw new Failure(`send refused: ${JSON.stringify(answer)}`);
    }
    throw new Failure('send: still rate limited after 200 attempts');
  }

  close(): void {
    this.ws.close();
  }
}

export interface LongConversation {
  readonly id: string;
  /** The other member's seeded ordinal. */
  readonly peer: number;
}

/**
 * Adds `count` messages to each of `conversations` (the person `ordinal` and each one's peer write them, see above),
 * the person's message last in each. Each sender sends its own messages in order, at most four waiting for their Ack.
 */
export async function addMessages(
  rig: Rig,
  ordinal: number,
  conversations: readonly LongConversation[],
  count: number,
  seed: number,
  log: (line: string) => void,
): Promise<void> {
  const started = Date.now();
  const next = bodies(seed);
  // Work per sender: [conversation, body][]
  const work = new Map<number, [string, string][]>();
  const add = (who: number, id: string) => {
    const list = work.get(who) ?? [];
    list.push([id, next()]);
    work.set(who, list);
  };
  for (const c of conversations)
    for (let i = 0; i < count - 1; i++) add(i % 10 === 9 ? ordinal : c.peer, c.id);
  const senders = new Map<number, Sender>();
  try {
    for (const who of work.keys()) senders.set(who, await Sender.open(rig, who));
    await Promise.all(
      [...work.entries()].map(async ([who, items]) => {
        const sender = senders.get(who);
        if (sender === undefined) return;
        let index = 0;
        const lane = async () => {
          for (;;) {
            const item = items[index++];
            if (item === undefined) return;
            await sender.send(item[0], item[1]);
          }
        };
        await Promise.all([lane(), lane(), lane(), lane()]);
      }),
    );
    // The person's own last message in each conversation: nothing is unread when it opens.
    const own = senders.get(ordinal) ?? (await Sender.open(rig, ordinal));
    senders.set(ordinal, own);
    for (const c of conversations) await own.send(c.id, next());
  } finally {
    for (const s of senders.values()) s.close();
  }
  log(
    `[history] ${String(count)} messages added to each of ${String(conversations.length)} conversations in ${String(Math.round((Date.now() - started) / 1000))} s`,
  );
}
