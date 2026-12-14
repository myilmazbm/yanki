import { fromJson } from '@bufbuild/protobuf';
import type { JsonValue } from '@bufbuild/protobuf';
import { timestampMs } from '@bufbuild/protobuf/wkt';
import type { ChatMessage } from '@yanki/protocol/v1';
import {
  AttachmentState,
  ChatMessageSchema,
  MessageKind,
  MessageKindSchema,
} from '@yanki/protocol/v1';
import type { StoredAttachment } from '../storage/Storage.js';
import type { ChatMessageRecord } from './types.js';

/**
 * `kind` of a message whose JSON named a `MessageKind` this client does not know (a newer
 * server). JSON carries the enum's NAME, so the number is lost; this value is no `MessageKind`
 * and not the text kind, so the message shows as "unsupported" ("Mesaj nesnesinin M3 alanları")
 * and keeps its place. WebSocket frames are proto3 JSON too: `decodeServerFrame` maps an unknown
 * name to this value the same way. Only a numeric `kind` the client does not know keeps its number.
 */
export const UNKNOWN_MESSAGE_KIND = -1;

const KNOWN_KIND_NAMES: ReadonlySet<string> = new Set(
  MessageKindSchema.values.map((value) => value.name),
);

/**
 * The parsed form of a `yanki.v1.ChatMessage`, whether it came over the WebSocket or in an HTTP
 * page (the HTTP message object is the same proto3 JSON): the stored fields plus the root's
 * `thread` (see {@link ChatMessageRecord}).
 *
 * The M3 fields ("Mesaj nesnesinin M3 alanları") follow "absent = default": `parentId` only on a
 * reply, `kind` only when not the text kind, `editedAt` only once edited, `mentions` only when it
 * lists someone or everyone, `reactions` only when not empty, `deletedByModerator` only when
 * `true`; M4's `attachments` only when the message has files; M5's `call` only when the source
 * carried a card. `thread` is set exactly when the source carried a summary (`{}` on the wire is
 * `{replyCount: 0, lastReplySeq: 0n}`); absent means "not carried", never "no replies". Every id
 * is lowercased.
 */
export function messageFromProto(message: ChatMessage): ChatMessageRecord {
  const stored: ChatMessageRecord = {
    id: message.id.toLowerCase(),
    conversationId: message.conversationId.toLowerCase(),
    seq: message.seq,
    rev: message.rev,
    senderId: message.senderId.toLowerCase(),
    clientMsgId: message.clientMsgId.toLowerCase(),
    body: message.body,
    metadata: message.metadata,
    createdAt: message.createdAt === undefined ? 0 : timestampMs(message.createdAt),
  };
  if (message.deletedAt !== undefined) stored.deletedAt = timestampMs(message.deletedAt);
  if (message.parentId !== '') stored.parentId = message.parentId.toLowerCase();
  if (message.kind !== MessageKind.UNSPECIFIED) stored.kind = message.kind;
  if (message.editedAt !== undefined) stored.editedAt = timestampMs(message.editedAt);
  const mentions = message.mentions;
  if (mentions !== undefined && (mentions.userIds.length > 0 || mentions.everyone)) {
    stored.mentions = {
      userIds: mentions.userIds.map((id) => id.toLowerCase()),
      everyone: mentions.everyone,
    };
  }
  if (message.reactions.length > 0) {
    stored.reactions = message.reactions.map((group) => ({
      emoji: group.emoji,
      count: group.count,
      userIds: group.userIds.map((id) => id.toLowerCase()),
    }));
  }
  if (message.deletedByModerator) stored.deletedByModerator = true;
  // M4 ("Dosya mesajı (T10)"): absent = default for every optional field of an attachment.
  if (message.attachments.length > 0) {
    stored.attachments = message.attachments.map((a) => {
      const file: StoredAttachment = {
        id: a.id.toLowerCase(),
        name: a.name,
        mediaType: a.mediaType,
        size: Number(a.size),
      };
      if (a.width > 0) file.width = a.width;
      if (a.height > 0) file.height = a.height;
      if (a.placeholder !== '') file.placeholder = a.placeholder;
      if (a.state !== AttachmentState.UNSPECIFIED) file.state = a.state;
      if (a.hasPreview) file.hasPreview = true;
      return file;
    });
  }
  // M5 (T10): the call card, as the wire carries it; a deleted card arrives without it.
  const card = message.call;
  if (card !== undefined) {
    stored.call = {
      callId: card.callId.toLowerCase(),
      kind: card.kind,
      outcome: card.outcome,
      startedAt: card.startedAt === undefined ? 0 : timestampMs(card.startedAt),
    };
    if (card.durationSeconds > 0) stored.call.durationSeconds = card.durationSeconds;
  }
  const thread = message.thread;
  if (thread !== undefined) {
    stored.thread = { replyCount: thread.replyCount, lastReplySeq: thread.lastReplySeq };
    if (thread.lastReplyAt !== undefined)
      stored.thread.lastReplyAt = timestampMs(thread.lastReplyAt);
  }
  return stored;
}

/**
 * Parse the proto3 JSON of a `ChatMessage`; unknown fields are ignored (forward compatibility). A
 * `kind` name this client does not know becomes {@link UNKNOWN_MESSAGE_KIND}.
 */
export function messageFromJson(json: unknown): ChatMessageRecord {
  const record = messageFromProto(
    fromJson(ChatMessageSchema, json as JsonValue, { ignoreUnknownFields: true }),
  );
  if (
    typeof json === 'object' &&
    json !== null &&
    'kind' in json &&
    typeof json.kind === 'string' &&
    !KNOWN_KIND_NAMES.has(json.kind)
  ) {
    record.kind = UNKNOWN_MESSAGE_KIND;
  }
  return record;
}
