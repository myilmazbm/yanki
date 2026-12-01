// Seeds the local store of the measured app (bundled for the browser by measure.mjs with esbuild,
// run once in a page of the app's origin): the IndexedDB database the web app opens for the
// signed-in user, written through `@yanki/storage-idb` like the engine writes it. Deterministic:
// the same seed gives the same rows on every machine.
import type {
  ReactionGroup,
  StoredConversation,
  StoredMessage,
  StoredMessageLocal,
} from '@yanki/core';
import { IdbStorage } from '@yanki/storage-idb';

export interface SeedSpec {
  readonly databaseName: string;
  readonly userId: string;
  /** Conversations of `messagesEach` messages (the plan's local store: 500 × 200). */
  readonly conversations: number;
  readonly messagesEach: number;
  /** One more conversation of this many messages (Spike C's frame measurement: 100k). */
  readonly bigMessages: number;
  /**
   * One more conversation of this many messages whose read cursor is far behind
   * (`unreadFrom` − 1): opening it opens at its first unread message.
   */
  readonly unreadMessages: number;
  readonly unreadFrom: number;
}

export interface SeedResult {
  readonly conversationIds: readonly string[];
  readonly bigId: string;
  readonly unreadId: string;
  readonly messages: number;
  readonly ms: number;
}

const WORDS = (
  'toplantı rapor proje sunucu müşteri bütçe takvim plan öneri sürüm güncelleme hata düzeltme ' +
  'görüşme yarın bugün hafta ay belge onay inceleme deploy release meeting review budget ' +
  'schedule customer server update issue fix draft ticket sprint çalışma ekip öğle şimdi ' +
  'ağ güvenlik yedek kurulum lisans dosya bağlantı ölçüm performans sonuç değerlendirme'
).split(' ');

/** mulberry32: a small seeded generator, like Spike C's. */
function random(seed: number): () => number {
  let state = seed >>> 0;
  return () => {
    state = (state + 0x6d2b79f5) >>> 0;
    let t = state;
    t = Math.imul(t ^ (t >>> 15), t | 1);
    t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}

function id(kind: number, conversation: number, seq: number): string {
  const hex = (value: number, width: number) => value.toString(16).padStart(width, '0');
  return `0193a2b4-${hex(kind, 4)}-7${hex(conversation % 0x1000, 3)}-8000-${hex(seq, 12)}`;
}

function sentence(next: () => number, words: number): string {
  const out: string[] = [];
  for (let index = 0; index < words; index += 1)
    out.push(WORDS[Math.floor(next() * WORDS.length)] ?? 'x');
  return out.join(' ');
}

/** Spike C's mix: 55 % one line, 30 % one to three lines, 10 % long, 5 % formatted. */
function body(next: () => number): string {
  const roll = next();
  if (roll < 0.55) return sentence(next, 2 + Math.floor(next() * 10));
  if (roll < 0.85) return sentence(next, 15 + Math.floor(next() * 30));
  if (roll < 0.95)
    return [1, 2, 3]
      .slice(0, 1 + Math.floor(next() * 3))
      .map(() => sentence(next, 40 + Math.floor(next() * 80)))
      .join('\n\n');
  return `**${sentence(next, 2)}** ${sentence(next, 4)}\n- ${sentence(next, 3)}\n- \`${sentence(next, 1)}\` https://corp.example/${sentence(next, 1)}`;
}

/** A few common emoji of the standard set (K8): the reaction summaries of the rows. */
const EMOJI = ['👍', '❤️', '😂', '🎉', '👀', '🙏', '✅', '🔥'];

/**
 * Reactions on many rows (the lead's condition for the frame measurement of m3-web-features): two
 * messages in five carry a summary of one to three emoji, counts up to 12, ids by the server's
 * rule (at most 5 per entry and 20 in all, here fewer).
 */
function reactionsOf(next: () => number, people: readonly string[]): ReactionGroup[] | undefined {
  if (next() >= 0.4) return undefined;
  const groups: ReactionGroup[] = [];
  const kinds = 1 + Math.floor(next() * 3);
  const first = Math.floor(next() * EMOJI.length);
  for (let index = 0; index < kinds; index += 1) {
    const emoji = EMOJI[(first + index) % EMOJI.length] ?? '👍';
    const count = 1 + Math.floor(next() * 12);
    const userIds = people.slice(index * 5, index * 5 + Math.min(count, 5));
    groups.push({ emoji, count, userIds });
  }
  return groups;
}

function messagesOf(
  conversation: number,
  conversationId: string,
  count: number,
  userId: string,
  people: readonly string[],
  next: () => number,
  start: number,
): StoredMessage[] {
  const messages: StoredMessage[] = [];
  let at = start;
  let sender = people[0] ?? userId;
  for (let seq = 1; seq <= count; seq += 1) {
    // Bursts of one sender, minutes to hours apart: groups and day separators.
    if (next() < 0.35)
      sender = next() < 0.1 ? userId : (people[Math.floor(next() * people.length)] ?? userId);
    at += next() < 0.1 ? 3_600_000 * (1 + next() * 20) : 5_000 + next() * 120_000;
    const message: StoredMessage = {
      id: id(1, conversation, seq),
      conversationId,
      seq: BigInt(seq),
      rev: 0n,
      senderId: sender,
      clientMsgId: id(2, conversation, seq),
      body: body(next),
      metadata: '',
      createdAt: Math.round(at),
    };
    // A third of the messages are thread replies (section 6) to a recent root.
    const root = messages.at(-1 - Math.floor(next() * 5));
    if (seq % 3 === 0 && root !== undefined && root.parentId === undefined)
      message.parentId = root.id;
    const reactions = reactionsOf(next, people);
    if (reactions !== undefined) message.reactions = reactions;
    messages.push(message);
  }
  return messages;
}

function conversationRow(
  conversationId: string,
  title: string,
  count: number,
  lastMessageAt: number,
  lastReadSeq = count,
): StoredConversation {
  const last = BigInt(count);
  return {
    id: conversationId,
    synced: true,
    type: 'group',
    role: 'member',
    title,
    lastSeq: last,
    lastRev: 0n,
    lastReadSeq: BigInt(lastReadSeq),
    visibleFromSeq: 1n,
    membersRev: 1n,
    lastMessageAt,
    historyFrontier: 0n,
    seqWatermark: last,
    revWatermark: 0n,
    seqApplied: [],
    revApplied: [],
    membersStale: false,
  };
}

async function seed(spec: SeedSpec): Promise<SeedResult> {
  const started = performance.now();
  const storage = new IdbStorage({ name: spec.databaseName, onBlocked: () => undefined });
  await storage.open();
  // The engine's owner record: the store is this user's (no clear at start).
  await storage.kv.set('yanki.sync.owner', spec.userId);
  const next = random(20261201);
  const people = Array.from({ length: 50 }, (_, index) => id(9, 0, index + 1));
  const conversationIds: string[] = [];
  let total = 0;
  const now = Date.now();
  const write = async (conversation: number, title: string, count: number, lastRead = count) => {
    const conversationId = id(3, conversation, conversation);
    const start = now - count * 400_000;
    const messages = messagesOf(
      conversation,
      conversationId,
      count,
      spec.userId,
      people,
      next,
      start,
    );
    // Every root has a thread base (what the engine keeps for a root it stored live), so the rows
    // show the summary derived from the replies held here ("Thread (T1)" rule 3).
    for (let from = 0; from < messages.length; from += 5_000) {
      const slice = messages.slice(from, from + 5_000);
      const locals: StoredMessageLocal[] = slice
        .filter((message) => message.parentId === undefined)
        .map((message) => ({
          id: message.id,
          conversationId,
          threadBase: { replyCount: 0, lastReplySeq: 0n },
        }));
      await storage.write({ putMessages: slice, putMessageLocals: locals });
    }
    await storage.write({
      putConversations: [
        conversationRow(conversationId, title, count, messages.at(-1)?.createdAt ?? now, lastRead),
      ],
    });
    total += messages.length;
    return conversationId;
  };
  for (let conversation = 1; conversation <= spec.conversations; conversation += 1)
    conversationIds.push(
      await write(conversation, `Konuşma ${String(conversation)}`, spec.messagesEach),
    );
  const bigId = await write(spec.conversations + 1, 'Büyük kanal', spec.bigMessages);
  const unreadId = await write(
    spec.conversations + 2,
    'Okunmamış kanal',
    spec.unreadMessages,
    spec.unreadFrom - 1,
  );
  await storage.close();
  return { conversationIds, bigId, unreadId, messages: total, ms: performance.now() - started };
}

/** Drops the queued sends a run left (no node answers them), so the next run starts alike. */
async function clearOutbox(databaseName: string): Promise<number> {
  const storage = new IdbStorage({ name: databaseName, onBlocked: () => undefined });
  await storage.open();
  const queued = await storage.listOutbox();
  if (queued.length > 0)
    await storage.write({ deleteOutbox: queued.map((entry) => entry.clientMsgId) });
  await storage.close();
  return queued.length;
}

Object.assign(window, { __yankiSeed: seed, __yankiClearOutbox: clearOutbox });
