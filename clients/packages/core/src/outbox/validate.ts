/** Why a message was refused locally, before anything was queued. */
export type YankiSendErrorReason =
  'empty-body' | 'body-too-long' | 'metadata-not-object' | 'metadata-too-large';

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

/** UTF-8 length of a string without `TextEncoder` (not in the platform-free lib). */
export function utf8Length(text: string): number {
  let bytes = 0;
  for (const char of text) {
    const code = char.codePointAt(0) ?? 0;
    bytes += code < 0x80 ? 1 : code < 0x800 ? 2 : code < 0x10000 ? 3 : 4;
  }
  return bytes;
}

/** Throws a {@link YankiSendError} when the server would reject this send permanently. */
export function validateSend(body: string, metadata: string, limits: SendLimits): void {
  if (body === '') throw new YankiSendError('empty-body', 'the body is empty');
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
