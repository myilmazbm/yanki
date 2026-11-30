import { fromJson } from '@bufbuild/protobuf';
import type { JsonValue } from '@bufbuild/protobuf';
import { timestampMs } from '@bufbuild/protobuf/wkt';
import type { ChatMessage } from '@yanki/protocol/v1';
import { ChatMessageSchema } from '@yanki/protocol/v1';
import type { ChatMessageRecord } from './types.js';

/**
 * The parsed form of a `yanki.v1.ChatMessage`, whether it came over the WebSocket or in an HTTP
 * page (the HTTP message object is the same proto3 JSON): the stored fields plus the root's
 * `thread` (see {@link ChatMessageRecord}). The M3 fields are mapped by `m3-client-model`.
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
  return stored;
}

/** Parse the proto3 JSON of a `ChatMessage`; unknown fields are ignored (forward compatibility). */
export function messageFromJson(json: unknown): ChatMessageRecord {
  return messageFromProto(
    fromJson(ChatMessageSchema, json as JsonValue, { ignoreUnknownFields: true }),
  );
}
