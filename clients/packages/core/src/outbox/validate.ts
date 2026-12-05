/**
 * Why a message or an operation was refused locally, before anything was queued. M3 adds the
 * mention, reply and emoji checks of "Gönderim (M3)", "Düzenleme" and "Reaksiyon" (step 1 and 2:
 * the server would answer `INVALID_FRAME` or `LIMIT_EXCEEDED`).
 */
export type YankiSendErrorReason =
  | 'empty-body'
  | 'body-too-long'
  | 'metadata-not-object'
  | 'metadata-too-large'
  | 'too-many-mentions'
  | 'invalid-mention'
  | 'invalid-parent'
  | 'invalid-emoji'
  | 'invalid-attachments';

/**
 * A send the server would reject permanently (`INVALID_FRAME`, `LIMIT_EXCEEDED`), refused
 * before it entered the outbox. Branch on `reason`; the message is diagnostics only.
 */
export class YankiSendError extends Error {
  override readonly name = 'YankiSendError';
  constructor(
    readonly reason: YankiSendErrorReason,
    message: string,
  ) {
    super(message);
  }
}

export function isYankiSendError(value: unknown): value is YankiSendError {
  return value instanceof YankiSendError;
}

/** The limits a send is checked against: `Welcome.limits`, or the protocol defaults. */
export interface SendLimits {
  /** UTF-16 code units. */
  maxBodyLength: number;
  /** UTF-8 bytes. */
  maxMetadataBytes: number;
}

export const DEFAULT_SEND_LIMITS: Readonly<SendLimits> = {
  maxBodyLength: 4_000,
  maxMetadataBytes: 4_096,
};

/**
 * The M3 limits of `Welcome.limits` (docs/protocol.md "Sınırlar ve hız (M3)"); a node of feature
 * level 3 fills all of them. `editWindowSeconds` 0 means no limit (not "not announced").
 * `reactionsPerSecond` is the announced rate rounded up: an upper bound for the client's own pace;
 * the server's `RATE_LIMITED` and `retryAfterMs` are what binds.
 */
export interface MessageLimits extends SendLimits {
  maxMentionsPerMessage: number;
  maxReactionsPerMessage: number;
  editWindowSeconds: number;
  everyoneMaxMembers: number;
  reactionsPerSecond: number;
  reactionBurst: number;
  /**
   * Not a limit: the node runs the loss audit and expects this client to audit (T12; docs/protocol.md
   * "Kayıp denetimi özeti (T12)"). `false` until the first `Welcome` of this client's lifetime and
   * whenever the latest one did not carry it; never remembered across page loads. While `false`,
   * `ChatClient.runLossAudit` sends nothing.
   */
  lossAuditEnabled: boolean;
  /**
   * M4 (K7): the largest file the node accepts, in bytes (`ServerLimits.maxFileBytes`; 100 MiB when
   * not announced). The upload module refuses a larger file before it opens anything.
   */
  maxFileBytes: number;
  /**
   * M4 (K5), not a limit: a file in the "not scanned" state may be downloaded from this node. Only
   * lets the app show or hide the action; the download route's answer is the truth.
   */
  unscannedDownloadAllowed: boolean;
}

/** The protocol's defaults of {@link MessageLimits}. */
export const DEFAULT_MESSAGE_LIMITS: Readonly<MessageLimits> = {
  ...DEFAULT_SEND_LIMITS,
  maxMentionsPerMessage: 20,
  maxReactionsPerMessage: 20,
  editWindowSeconds: 0,
  everyoneMaxMembers: 100,
  reactionsPerSecond: 5,
  reactionBurst: 20,
  lossAuditEnabled: false,
  maxFileBytes: 104_857_600,
  unscannedDownloadAllowed: false,
};

/**
 * The one mapping of `Welcome.limits` (`yanki.v1.ServerLimits`, whose field names these are) to
 * {@link MessageLimits}: a value of 0 means "not announced" and takes the default, except
 * `editWindowSeconds`, where 0 means no limit (proto), and `lossAuditEnabled` and
 * `unscannedDownloadAllowed`, which are `true` only when announced. `undefined` (no `limits`) gives the defaults. The send check, the engine's
 * checks and `ChatState.limits` all read its result.
 */
export function messageLimitsFrom(
  announced: Readonly<Partial<MessageLimits>> | undefined,
): Readonly<MessageLimits> {
  const pick = (
    key: Exclude<
      keyof MessageLimits,
      'editWindowSeconds' | 'lossAuditEnabled' | 'unscannedDownloadAllowed'
    >,
  ): number => {
    const value = announced?.[key];
    return value !== undefined && value > 0 ? value : DEFAULT_MESSAGE_LIMITS[key];
  };
  return {
    maxBodyLength: pick('maxBodyLength'),
    maxMetadataBytes: pick('maxMetadataBytes'),
    maxMentionsPerMessage: pick('maxMentionsPerMessage'),
    maxReactionsPerMessage: pick('maxReactionsPerMessage'),
    editWindowSeconds: announced?.editWindowSeconds ?? DEFAULT_MESSAGE_LIMITS.editWindowSeconds,
    everyoneMaxMembers: pick('everyoneMaxMembers'),
    reactionsPerSecond: pick('reactionsPerSecond'),
    reactionBurst: pick('reactionBurst'),
    lossAuditEnabled: announced?.lossAuditEnabled === true,
    maxFileBytes: pick('maxFileBytes'),
    unscannedDownloadAllowed: announced?.unscannedDownloadAllowed === true,
  };
}

/** UTF-8 length of a string without `TextEncoder` (not in the platform-free lib). */
export function utf8Length(text: string): number {
  let bytes = 0;
  for (const char of text) {
    const code = char.codePointAt(0) ?? 0;
    bytes += code < 0x80 ? 1 : code < 0x800 ? 2 : code < 0x10000 ? 3 : 4;
  }
  return bytes;
}

const CANONICAL_UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
const ZERO_UUID = '00000000-0000-0000-0000-000000000000';

function isId(value: string): boolean {
  return CANONICAL_UUID.test(value) && value !== ZERO_UUID;
}

/**
 * Throws a {@link YankiSendError} when the server would refuse this mention list or reply root
 * ("Gönderim (M3)" steps 1 and 2; ids are compared in canonical form, so pass them lowercased).
 */
export function validateExtras(
  mentions: { userIds: readonly string[] } | undefined,
  parentId: string | undefined,
  limits: { maxMentionsPerMessage: number },
): void {
  if (parentId !== undefined && !isId(parentId)) {
    throw new YankiSendError('invalid-parent', 'parentId is not a message id');
  }
  if (mentions === undefined) return;
  if (new Set(mentions.userIds).size !== mentions.userIds.length || !mentions.userIds.every(isId)) {
    throw new YankiSendError('invalid-mention', 'the mention list holds a bad or repeated id');
  }
  if (mentions.userIds.length > limits.maxMentionsPerMessage) {
    throw new YankiSendError('too-many-mentions', 'the mention list exceeds maxMentionsPerMessage');
  }
}

/** The most files one message carries (K7; a contract bound, not announced). */
export const MAX_ATTACHMENTS = 10;

/**
 * Throws a {@link YankiSendError} when the server would refuse this attachment list in step 1 of
 * "Gönderim (M4)": at most {@link MAX_ATTACHMENTS}, each a canonical id, none twice.
 */
export function validateAttachments(ids: readonly string[]): void {
  if (ids.length > MAX_ATTACHMENTS || new Set(ids).size !== ids.length || !ids.every(isId)) {
    throw new YankiSendError('invalid-attachments', 'the attachment list is not acceptable');
  }
}

/**
 * Throws a {@link YankiSendError} when the server would reject this send permanently. `fileMessage`:
 * the message carries files (M4), so its body is an optional caption and may be empty.
 */
export function validateSend(
  body: string,
  metadata: string,
  limits: SendLimits,
  fileMessage = false,
): void {
  if (body === '' && !fileMessage) throw new YankiSendError('empty-body', 'the body is empty');
  if (body.length > limits.maxBodyLength) {
    throw new YankiSendError('body-too-long', 'the body exceeds maxBodyLength');
  }
  if (metadata !== '') {
    let parsed: unknown;
    try {
      parsed = JSON.parse(metadata);
    } catch {
      parsed = undefined;
    }
    if (typeof parsed !== 'object' || parsed === null || Array.isArray(parsed)) {
      throw new YankiSendError('metadata-not-object', 'metadata must be a JSON object');
    }
    if (utf8Length(metadata) > limits.maxMetadataBytes) {
      throw new YankiSendError('metadata-too-large', 'metadata exceeds maxMetadataBytes');
    }
  }
}
