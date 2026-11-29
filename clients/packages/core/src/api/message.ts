import { fromJson } from '@bufbuild/protobuf';
import type { JsonValue } from '@bufbuild/protobuf';
import { timestampMs } from '@bufbuild/protobuf/wkt';
import type { ChatMessage } from '@yanki/protocol/v1';
import { ChatMessageSchema } from '@yanki/protocol/v1';
import type { StoredMessage } from '../storage/Storage.js';

/**
 * The stored form of a `yanki.v1.ChatMessage`, whether it came over the WebSocket or in an HTTP
 * page (the HTTP message object is the same proto3 JSON).
 */
export function messageFromProto(message: ChatMessage): StoredMessage {
  const stored: StoredMessage = {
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
export function messageFromJson(json: unknown): StoredMessage {
  return messageFromProto(
    fromJson(ChatMessageSchema, json as JsonValue, { ignoreUnknownFields: true }),
  );
}
