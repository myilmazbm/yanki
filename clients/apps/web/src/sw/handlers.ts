// The service worker's two events (docs/m5-plan.md T15 d; docs/protocol.md "Bildirimin içeriği"):
// a push and a click on a notification. Plain functions over the few browser calls they need, so
// the rule is testable without a worker; `worker.ts` binds them to the worker's globals.
//
// A push carries ids only ({kind, conversationId, messageId | callId}). The worker asks its own
// server what the notification may say, with the browser's session cookie and a bounded wait, and
// words it in the person's language by the person's choice; whatever fails, it shows the general
// sentence. Every push shows exactly one notification (browsers require it): there is no path
// that shows none.
import { createTranslator } from '@yanki/i18n';
import type { Translate } from '@yanki/i18n';
import { brand } from '@yanki/tokens';
import { textMessages } from '../text/messages.ts';
import { plainText, shownName } from '../text/plainText.ts';
import type workerCatalog from './i18n.tr.ts';
import { workerMessages } from './messages.ts';
import type { WorkerLocale, WorkerPrefs } from './prefs.ts';
import { closeStaleRings, idOf, messageOptions, OPEN_MESSAGE } from './shared.ts';

export type PushKind = 'message' | 'missed_call' | 'incoming_call';

/** A push's payload as the protocol defines it, checked. */
export type PushPayload =
  | {
      readonly kind: 'message';
      readonly conversationId: string;
      readonly messageId: string;
      readonly callId?: undefined;
    }
  | {
      readonly kind: 'missed_call' | 'incoming_call';
      readonly conversationId: string;
      readonly messageId?: string;
      readonly callId: string;
    };

/** `POST /api/v1/push/notification`'s answer (docs/protocol.md; every field but the type optional). */
export interface PushContent {
  readonly conversationType: 'dm' | 'group' | 'channel';
  readonly conversationTitle?: string;
  readonly senderName?: string;
  readonly text?: string;
  readonly attachmentCount?: number;
  /**
   * The stored mentions the text shows, id to display name (P38 b, P44; no name when the directory
   * has none); absent when the answer lists none.
   */
  readonly mentionNames?: ReadonlyMap<string, string | undefined>;
  /** The stored list calls everyone (P44); absent otherwise. */
  readonly mentionsEveryone?: true;
}

/** What a notification of ours carries for its click (never content). */
export interface NotificationData {
  readonly kind: PushKind;
  readonly conversationId: string;
  /** A message's: what it announced, so that the same message does not alert twice. */
  readonly messageId?: string;
  readonly callId?: string;
  /** A ring a page showed: the latest moment it can still ring (epoch ms; `closeStaleRings`). */
  readonly ringEndsAt?: number;
  /** A ring a page showed: when it was shown (epoch ms; `closeStaleRings`). */
  readonly shownAt?: number;
}

export interface ShownNotification {
  readonly tag: string;
  readonly data: unknown;
  close(): void;
}

export interface WindowClientLike {
  readonly focused: boolean;
  readonly visibilityState: string;
  focus(): Promise<unknown>;
  postMessage(message: unknown): void;
}

export interface WorkerDeps {
  /** The page's record (`prefs.ts`), `null` when there is none. */
  readonly readPrefs: () => Promise<WorkerPrefs | null>;
  /** The POST to our own origin, with the browser's cookie; rejects on a network error. */
  readonly post: (
    path: string,
    body: string,
    signal: AbortSignal,
  ) => Promise<{ readonly status: number; json(): Promise<unknown> }>;
  readonly show: (title: string, options: NotificationOptions) => Promise<void>;
  /** The registration's open notifications with this tag (`''`: all of them, as the browser's). */
  readonly notifications: (tag: string) => Promise<readonly ShownNotification[]>;
  readonly windows: () => Promise<readonly WindowClientLike[]>;
  readonly openWindow: (url: string) => Promise<unknown>;
  /** The browser's languages, for the general sentence when no record names one. */
  readonly languages: readonly string[];
  /** Waits `ms` (an incoming call's notification lives for the ring). */
  readonly sleep: (ms: number) => Promise<void>;
  /** How long the content is waited for. Default 4 s. */
  readonly contentTimeoutMs?: number;
  /** The time (epoch ms). Default `Date.now`. */
  readonly now?: () => number;
}

/** The content request's bound: past it the general sentence is shown. */
const CONTENT_TIMEOUT_MS = 4_000;
/** Code points of message text a notification carries at most (as the page's, `notifications.tsx`). */
const MAX_BODY = 120;
const KINDS: readonly string[] = ['message', 'missed_call', 'incoming_call'] satisfies PushKind[];

type T = Translate<typeof workerCatalog>;

/** The payload as the protocol defines it, or `null` (a malformed push still shows a notification). */
export function parsePayload(value: unknown): PushPayload | null {
  if (typeof value !== 'object' || value === null) return null;
  const record = value as Record<string, unknown>;
  const conversationId = idOf(record.conversationId);
  if (typeof record.kind !== 'string' || !KINDS.includes(record.kind)) return null;
  if (conversationId === undefined) return null;
  const kind = record.kind as PushKind;
  if (kind === 'message') {
    const messageId = idOf(record.messageId);
    return messageId === undefined ? null : { kind, conversationId, messageId };
  }
  const callId = idOf(record.callId);
  if (callId === undefined) return null;
  const messageId = idOf(record.messageId);
  return messageId === undefined
    ? { kind, conversationId, callId }
    : { kind, conversationId, callId, messageId };
}

function parseContent(value: unknown): PushContent | null {
  if (typeof value !== 'object' || value === null) return null;
  const record = value as Record<string, unknown>;
  const type = record.conversationType;
  if (type !== 'dm' && type !== 'group' && type !== 'channel') return null;
  const text = (key: string): string | undefined => {
    const field = record[key];
    return typeof field === 'string' && field !== '' ? field : undefined;
  };
  const count = record.attachmentCount;
  const conversationTitle = text('conversationTitle');
  const senderName = text('senderName');
  const body = text('text');
  const mentionNames = namesOf(record.mentionNames);
  return {
    conversationType: type,
    ...(conversationTitle === undefined ? {} : { conversationTitle }),
    ...(senderName === undefined ? {} : { senderName }),
    ...(body === undefined ? {} : { text: body }),
    ...(typeof count === 'number' && Number.isInteger(count) && count > 0
      ? { attachmentCount: count }
      : {}),
    ...(mentionNames.size === 0 ? {} : { mentionNames }),
    ...(record.mentionsEveryone === true ? { mentionsEveryone: true } : {}),
  };
}

/**
 * The answer's `mentionNames` as id to name: an entry without a valid id is skipped (its token
 * stays source text); one without a usable name keeps the generic word.
 */
function namesOf(value: unknown): ReadonlyMap<string, string | undefined> {
  const names = new Map<string, string | undefined>();
  if (!Array.isArray(value)) return names;
  for (const entry of value as unknown[]) {
    const item = entry as { id?: unknown; displayName?: unknown } | null;
    const id = idOf(item?.id);
    const name = item?.displayName;
    if (id !== undefined) names.set(id, typeof name === 'string' && name !== '' ? name : undefined);
  }
  return names;
}

/** The language of the general sentence when the page left no record: the browser's. */
export function browserLocale(languages: readonly string[]): WorkerLocale {
  for (const tag of languages) {
    const primary = tag.split('-').at(0);
    if (primary === 'tr' || primary === 'en') return primary;
  }
  return 'tr';
}

/** The general sentence of a kind (no content, or the content could not be read). */
function general(kind: PushKind, t: T, hidden: boolean): string {
  if (kind === 'missed_call') return t('missedCall');
  if (kind === 'incoming_call') return t('incomingCall');
  return hidden ? t('newMessageHidden') : t('newMessage');
}

/** One line of a message's text: the format's markers dropped by the one parser of the format. */
function line(text: string, content: PushContent, t: T, locale: WorkerLocale): string {
  // Drawn by K12 as the application draws it: the answer gives the message's typed list as far as
  // the text shows it (P44). A listed person reads "@" and the name (direction marks made
  // visible), or "@" and the general word for a person when the directory has no name; the
  // everyone token reads as the shared word only when the stored list calls everyone; every other
  // token stays its source text.
  const names = content.mentionNames;
  const words = createTranslator(textMessages, locale);
  return plainText(
    text,
    { userIds: [...(names?.keys() ?? [])], everyone: content.mentionsEveryone === true },
    {
      user: (userId) => {
        const name = names?.get(userId);
        return name === undefined ? t('user') : shownName(name);
      },
      everyone: words('everyone'),
    },
    MAX_BODY,
  );
}

/**
 * Title and body by the person's choice; never more than the choice allows. `content` is `null`
 * when it was not asked for (choice "hidden", no record) or could not be read.
 */
export function compose(
  payload: PushPayload | null,
  content: PushContent | null,
  prefs: WorkerPrefs | null,
  locale: WorkerLocale,
): { title: string; body: string } {
  const t = createTranslator(workerMessages, locale);
  const kind = payload?.kind ?? 'message';
  const choice = prefs?.content ?? 'hidden';
  if (content === null || choice === 'hidden') {
    return { title: brand.name, body: general(kind, t, choice === 'hidden') };
  }
  const dm = content.conversationType === 'dm';
  // Names a person gave are shown with their direction marks made visible (`shownName`).
  const sender = content.senderName === undefined ? undefined : shownName(content.senderName);
  const name = sender ?? t('user');
  const conversation = dm
    ? (sender ?? brand.name)
    : content.conversationTitle !== undefined
      ? shownName(content.conversationTitle)
      : t(content.conversationType === 'channel' ? 'general' : 'group');
  if (choice === 'sender') return { title: conversation, body: general(kind, t, false) };
  if (kind === 'incoming_call')
    return { title: conversation, body: dm ? t('incomingCall') : t('calling', { name }) };
  if (kind === 'missed_call')
    return { title: conversation, body: dm ? t('missedCall') : t('missedFrom', { name }) };
  const caption = content.text === undefined ? '' : line(content.text, content, t, locale);
  const count = content.attachmentCount ?? 0;
  const files = count > 0 ? t('files', { count }) : '';
  const text =
    files === ''
      ? caption || t('newMessage')
      : caption === ''
        ? files
        : t('filesCaption', { files, text: caption });
  return { title: conversation, body: dm ? text : t('sender', { name, text }) };
}

async function readContent(payload: PushPayload, deps: WorkerDeps): Promise<PushContent | null> {
  const controller = new AbortController();
  const timeout = deps.sleep(deps.contentTimeoutMs ?? CONTENT_TIMEOUT_MS).then(() => {
    controller.abort();
    return null;
  });
  const request = (async () => {
    try {
      const response = await deps.post(
        '/api/v1/push/notification',
        JSON.stringify(payload),
        controller.signal,
      );
      // 401 (no session), 404 (not visible), anything else: the general sentence.
      if (response.status !== 200) return null;
      return parseContent(await response.json());
    } catch {
      return null;
    }
  })();
  return Promise.race([request, timeout]);
}

/**
 * A push: one notification, always, with the page's tags (the conversation for a message, the call
 * for a call). The same tag replaces only a notification shown through this worker's registration
 * (Chromium keys a page's own `new Notification` apart): the page's message notifications and its
 * call notices (`features/calls/ring/notices.ts`) go through it while push is on. `data` is the
 * payload as the browser decrypted it (already JSON-parsed, `undefined` when it was not JSON).
 */
export async function handlePush(data: unknown, deps: WorkerDeps): Promise<void> {
  // A ring a page showed whose tab went away before the ring ended goes at the next push (P38 c).
  try {
    closeStaleRings(await deps.notifications(''), deps.now?.() ?? Date.now());
  } catch {
    // The push's own notification still goes out.
  }
  const payload = parsePayload(data);
  let prefs: WorkerPrefs | null = null;
  try {
    prefs = await deps.readPrefs();
  } catch {
    prefs = null;
  }
  const locale = prefs?.locale ?? browserLocale(deps.languages);
  const content =
    payload !== null && prefs !== null && prefs.content !== 'hidden'
      ? await readContent(payload, deps)
      : null;
  let words: { title: string; body: string };
  try {
    words = compose(payload, content, prefs, locale);
  } catch {
    // Whatever went wrong in the wording, the general sentence still goes out.
    words = compose(payload, null, null, locale);
  }
  const { title, body } = words;
  if (payload === null) {
    await deps.show(title, { body });
    return;
  }
  if (payload.kind === 'message') {
    const { conversationId, messageId } = payload;
    const open = await deps.notifications(conversationId).catch(() => []);
    await deps.show(title, messageOptions(conversationId, messageId, body, open));
    return;
  }
  const tag = payload.callId;
  const notificationData: NotificationData = {
    kind: payload.kind,
    conversationId: payload.conversationId,
    callId: payload.callId,
  };
  await deps.show(title, { body, tag, data: notificationData });
  if (payload.kind !== 'incoming_call') return;
  // A ring ends: the missed call's notification (same tag) replaces this one when there is one;
  // otherwise it is closed when the longest ring is over, while the worker still runs.
  await deps.sleep((prefs?.ringSeconds ?? 60) * 1000);
  for (const shown of await deps.notifications(tag)) {
    if ((shown.data as Partial<NotificationData> | null)?.kind === 'incoming_call') shown.close();
  }
}

/**
 * A click on one of our notifications (a push's, or a message notification the page showed
 * through the registration): an open tab of the application comes forward and opens the
 * conversation; with none, a new one opens on it. It never answers a call.
 */
export async function handleClick(
  notification: { readonly data: unknown; close(): void },
  deps: Pick<WorkerDeps, 'windows' | 'openWindow'>,
): Promise<void> {
  notification.close();
  const data = notification.data as Partial<NotificationData> | null | undefined;
  const conversationId = idOf(data?.conversationId);
  const windows = await deps.windows();
  const target =
    windows.find((client) => client.focused) ??
    windows.find((client) => client.visibilityState === 'visible') ??
    windows.at(0);
  if (target === undefined) {
    await deps.openWindow(conversationId === undefined ? '/' : `/chat/${conversationId}`);
    return;
  }
  await target.focus().catch(() => undefined);
  if (conversationId !== undefined) target.postMessage({ type: OPEN_MESSAGE, conversationId });
}
