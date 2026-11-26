// Deterministic synthetic conversation for the Spike C harness. Everything is derived from a
// seed with a small PRNG, so two runs (and two machines) render exactly the same rows.

export interface Sender {
  readonly id: number;
  readonly name: string;
  readonly initials: string;
  /** Avatar background, an HSL hue. */
  readonly hue: number;
}

export interface ImageMeta {
  /** Known size from the (future) server preview metadata, in CSS pixels. */
  readonly width: number;
  readonly height: number;
}

export interface DayItem {
  readonly kind: 'day';
  readonly id: string;
  readonly label: string;
}

export interface MessageItem {
  readonly kind: 'msg';
  readonly id: string;
  readonly seq: number;
  readonly senderId: number;
  /** "HH:MM", UTC. Pre-formatted so rows do no date work while scrolling. */
  readonly time: string;
  readonly text: string;
  readonly image: ImageMeta | null;
  /** Same sender within five minutes of the previous message: no avatar/name header. */
  readonly continuation: boolean;
}

export type Item = DayItem | MessageItem;

export interface Conversation {
  readonly senders: readonly Sender[];
  /** Chronological, oldest first; day separators interleaved. */
  readonly items: readonly Item[];
  readonly messageCount: number;
}

/** mulberry32: tiny, fast, good enough for test data. */
export function createRandom(seed: number): () => number {
  let state = seed >>> 0;
  return () => {
    state = (state + 0x6d2b79f5) >>> 0;
    let t = state;
    t = Math.imul(t ^ (t >>> 15), t | 1);
    t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}

const FIRST_NAMES = [
  'Ayse',
  'Mehmet',
  'Zeynep',
  'Can',
  'Elif',
  'Burak',
  'Selin',
  'Emre',
  'Deniz',
  'Ozan',
  'Ece',
  'Kerem',
  'Irem',
  'Mert',
  'Gizem',
  'Tolga',
  'Derya',
  'Umut',
  'Pinar',
  'Kaan',
];
const LAST_NAMES = ['Kaya', 'Demir', 'Sahin', 'Celik', 'Yildiz', 'Aydin', 'Arslan', 'Dogan'];

// Mixed Turkish and English vocabulary (with diacritics) so text shaping is exercised.
const WORDS = [
  'toplantı',
  'rapor',
  'sunucu',
  'yarın',
  'bugün',
  'öğleden',
  'sonra',
  'müşteri',
  'sürüm',
  'güncelleme',
  'deploy',
  'review',
  'merge',
  'branch',
  'ticket',
  'test',
  'ortam',
  'staging',
  'üretim',
  'log',
  'hata',
  'düzeltme',
  'kontrol',
  'ediyorum',
  'bakabilir',
  'misin',
  'tamam',
  'teşekkürler',
  'harika',
  'şimdi',
  'biraz',
  'gecikme',
  'var',
  'ağ',
  'bağlantı',
  'dosya',
  'paylaştım',
  'onay',
  'bekliyor',
  'plan',
  'değişti',
  'the',
  'build',
  'is',
  'green',
  'again',
  'please',
  'check',
  'latency',
  'dashboard',
  'numbers',
  'look',
  'fine',
  'to',
  'me',
  'and',
  'we',
  'should',
  'ship',
  'it',
  'after',
  'lunch',
  'çalışıyor',
  'mu',
  'evet',
  'hayır',
  'belki',
];

const IMAGE_SIZES: readonly ImageMeta[] = [
  { width: 320, height: 180 },
  { width: 320, height: 240 },
  { width: 240, height: 320 },
];

const START_UTC_MS = Date.UTC(2025, 0, 6, 8, 0, 0);
const CONTINUATION_WINDOW_MS = 5 * 60_000;

function pick<T>(random: () => number, list: readonly T[]): T {
  const value = list[Math.floor(random() * list.length)];
  if (value === undefined) throw new Error('empty list');
  return value;
}

function sentence(random: () => number, words: number): string {
  const parts: string[] = [];
  for (let i = 0; i < words; i++) parts.push(pick(random, WORDS));
  const text = parts.join(' ');
  return text.charAt(0).toLocaleUpperCase('tr') + text.slice(1) + '.';
}

function pad2(value: number): string {
  return value < 10 ? `0${String(value)}` : String(value);
}

function dayLabel(date: Date): string {
  return `${String(date.getUTCFullYear())}-${pad2(date.getUTCMonth() + 1)}-${pad2(date.getUTCDate())}`;
}

/** Message body mix: one-liners, medium, long wrapped text, images with a caption. */
function body(random: () => number): { text: string; image: ImageMeta | null } {
  const roll = random();
  if (roll < 0.55) return { text: sentence(random, 2 + Math.floor(random() * 10)), image: null };
  if (roll < 0.85) return { text: sentence(random, 15 + Math.floor(random() * 30)), image: null };
  if (roll < 0.95) {
    const paragraphs = 1 + Math.floor(random() * 3);
    const text: string[] = [];
    for (let i = 0; i < paragraphs; i++)
      text.push(sentence(random, 40 + Math.floor(random() * 80)));
    return { text: text.join('\n\n'), image: null };
  }
  return { text: sentence(random, 1 + Math.floor(random() * 6)), image: pick(random, IMAGE_SIZES) };
}

export function createSenders(count: number): Sender[] {
  const senders: Sender[] = [];
  for (let i = 0; i < count; i++) {
    const first = FIRST_NAMES[i % FIRST_NAMES.length] ?? 'User';
    const last = LAST_NAMES[Math.floor(i / FIRST_NAMES.length) % LAST_NAMES.length] ?? 'User';
    senders.push({
      id: i,
      name: `${first} ${last}`,
      initials: first.charAt(0) + last.charAt(0),
      hue: (i * 47) % 360,
    });
  }
  return senders;
}

/**
 * Generate `messageCount` messages, oldest first, with a day separator wherever the UTC day
 * changes. Message gaps average about three minutes, so 100k messages span roughly 200 days.
 */
export function generateConversation(seed: number, messageCount: number): Conversation {
  const random = createRandom(seed);
  const senders = createSenders(24);
  const items: Item[] = [];
  let time = START_UTC_MS;
  let previousSender = -1;
  let previousTime = 0;
  let previousDay = '';
  for (let seq = 1; seq <= messageCount; seq++) {
    // Exponential gaps: bursts of quick replies and occasional long silences.
    time += Math.round(-Math.log(1 - random()) * 180_000);
    const date = new Date(time);
    const day = dayLabel(date);
    if (day !== previousDay) {
      items.push({ kind: 'day', id: `d-${day}`, label: day });
      previousDay = day;
      previousSender = -1;
    }
    const senderId =
      previousSender >= 0 && random() < 0.4
        ? previousSender
        : Math.floor(random() * senders.length);
    const { text, image } = body(random);
    items.push({
      kind: 'msg',
      id: `m-${String(seq)}`,
      seq,
      senderId,
      time: `${pad2(date.getUTCHours())}:${pad2(date.getUTCMinutes())}`,
      text,
      image,
      continuation: senderId === previousSender && time - previousTime < CONTINUATION_WINDOW_MS,
    });
    previousSender = senderId;
    previousTime = time;
  }
  return { senders, items, messageCount };
}

/**
 * Index into `items` at which exactly `loaded` messages remain to the end. Everything before
 * it is "older history" that the harness prepends page by page.
 */
export function splitForLoaded(items: readonly Item[], loaded: number): number {
  let remaining = loaded;
  for (let i = items.length - 1; i >= 0; i--) {
    if (items[i]?.kind === 'msg') {
      remaining--;
      if (remaining === 0) {
        // Keep the day separator that heads this message, if there is one.
        return i > 0 && items[i - 1]?.kind === 'day' ? i - 1 : i;
      }
    }
  }
  return 0;
}

/** A fresh message for the "new message arrives" scenario, continuing after `last`. */
export function nextMessage(
  random: () => number,
  last: MessageItem,
  senderCount: number,
): MessageItem {
  const { text } = body(random);
  return {
    kind: 'msg',
    id: `m-${String(last.seq + 1)}`,
    seq: last.seq + 1,
    senderId: Math.floor(random() * senderCount),
    time: last.time,
    text,
    image: null,
    continuation: false,
  };
}
