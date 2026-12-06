import type { StoredAttachment } from '@yanki/core';

/**
 * What the client asks of the server for a file, from the message alone (docs/protocol.md "İndirme
 * ve önizleme (T11)", docs/m4-plan.md "Bütünleştirme turu" (b)): the attachment's state and the
 * policy the node announced at connection (`unscannedDownloadAllowed`, K5). Nothing is asked that
 * the rule says the server refuses: a file's bytes only when it is clean, or not scanned while the
 * policy allows it; a preview only when the message says it has one and its file is in such a state.
 */

/** `AttachmentState` (absent: scanning). */
export const CLEAN = 1;
export const HARMFUL = 2;
export const FAILED = 3;
export const NOT_SCANNED = 4;

/** How a file is shown: each has its own words and look. */
export type ShownState =
  'scanning' | 'clean' | 'harmful' | 'failed' | 'not-scanned-blocked' | 'not-scanned-allowed';

export function shownState(attachment: StoredAttachment, unscannedAllowed: boolean): ShownState {
  switch (attachment.state) {
    case CLEAN:
      return 'clean';
    case HARMFUL:
      return 'harmful';
    case FAILED:
      return 'failed';
    case NOT_SCANNED:
      return unscannedAllowed ? 'not-scanned-allowed' : 'not-scanned-blocked';
    case undefined:
    default:
      return 'scanning';
  }
}

/** The file's bytes may be asked for (download, the viewer). */
export function canDownload(attachment: StoredAttachment, unscannedAllowed: boolean): boolean {
  const state = shownState(attachment, unscannedAllowed);
  return state === 'clean' || state === 'not-scanned-allowed';
}

/**
 * The preview may be asked for. "Has a preview" means a thumbnail that ended clean or not scanned;
 * the client cannot tell which, so it asks only where both are served: the file clean (a clean
 * thumbnail is served; a not-scanned one only on a node that lost its proof meanwhile, whose 404 is
 * then final for the view), or the file not scanned or still scanning while the policy allows
 * unscanned files. While the file is still scanning on a node that does not allow them, the preview
 * waits for the file's own verdict (a node without a proof would refuse a not-scanned thumbnail).
 */
export function asksPreview(attachment: StoredAttachment, unscannedAllowed: boolean): boolean {
  if (attachment.hasPreview !== true) return false;
  if (attachment.state === CLEAN) return true;
  return unscannedAllowed && (attachment.state === undefined || attachment.state === NOT_SCANNED);
}

/** The types the server serves with their own type (its allow-list) that a browser draws. */
const VIEWABLE: ReadonlySet<string> = new Set([
  'image/jpeg',
  'image/png',
  'image/gif',
  'image/webp',
]);

/** The picture viewer may open it: its bytes may be asked for and a browser draws them. */
export function canView(attachment: StoredAttachment, unscannedAllowed: boolean): boolean {
  return canDownload(attachment, unscannedAllowed) && VIEWABLE.has(attachment.mediaType);
}

const base = (conversationId: string, attachmentId: string): string =>
  `/api/v1/conversations/${encodeURIComponent(conversationId)}/attachments/${encodeURIComponent(attachmentId)}`;

/** The download address (same origin, the session's cookie). */
export function downloadUrl(conversationId: string, attachmentId: string): string {
  return base(conversationId, attachmentId);
}

export function previewUrl(conversationId: string, attachmentId: string): string {
  return `${base(conversationId, attachmentId)}/preview`;
}

/**
 * Previews answered 404 in this page, by attachment, state and policy: final for that view
 * (docs/protocol.md), asked again only when the message's state or the policy changes.
 */
const refused = new Set<string>();

export function previewKey(attachment: StoredAttachment, unscannedAllowed: boolean): string {
  return `${attachment.id}:${String(attachment.state ?? 0)}:${String(unscannedAllowed)}`;
}

export function previewRefused(key: string): boolean {
  return refused.has(key);
}

export function refusePreview(key: string): void {
  refused.add(key);
}
