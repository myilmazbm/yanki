import { create, fromJson, toJsonString } from '@bufbuild/protobuf';
import type { JsonValue } from '@bufbuild/protobuf';
import type { ClientFrame, ServerFrame } from '@yanki/protocol/v1';
import { ClientFrameSchema, MessageKindSchema, ServerFrameSchema } from '@yanki/protocol/v1';
import { UNKNOWN_MESSAGE_KIND } from '../api/message.js';

/**
 * The populated half of `ClientFrame.body` — i.e. every `oneof` case except "no body set".
 *
 * ```ts
 * client.send({ case: 'ping', value: create(PingSchema, { ts: 1n }) });
 * ```
 */
export type ClientFrameBody = Extract<ClientFrame['body'], { case: string }>;

/** The populated half of `ServerFrame.body`. */
export type ServerFrameBody = Extract<ServerFrame['body'], { case: string }>;

/**
 * Unknown fields are ignored so that a newer server can add fields without breaking older
 * clients (`docs/protocol.md` → "Kodlama").
 */
const READ_OPTIONS = { ignoreUnknownFields: true } as const;

/** Wrap a body in a `ClientFrame`. `rid` is empty for fire-and-forget frames. */
export function clientFrame(body: ClientFrameBody, rid = ''): ClientFrame {
  return create(ClientFrameSchema, { rid, body });
}

/** Encode a `ClientFrame` as the proto3-JSON text carried by one WebSocket text frame. */
export function encodeClientFrame(frame: ClientFrame): string {
  return toJsonString(ClientFrameSchema, frame);
}

/**
 * Decode one WebSocket text frame into a `ServerFrame`.
 *
 * @throws when the payload is not valid proto3 JSON for `yanki.v1.ServerFrame`.
 */
export function decodeServerFrame(text: string): ServerFrame {
  const json = JSON.parse(text) as JsonValue;
  const frame = fromJson(ServerFrameSchema, json, READ_OPTIONS);
  markUnknownKind(frame, json);
  return frame;
}

const KNOWN_KIND_NAMES: ReadonlySet<string> = new Set(
  MessageKindSchema.values.map((value) => value.name),
);

/**
 * A message `kind` NAME this client does not know decodes to the text kind (0) under
 * `ignoreUnknownFields`; like the HTTP path (`messageFromJson`) it becomes
 * {@link UNKNOWN_MESSAGE_KIND}, so the message shows as "unsupported", not as text.
 */
function markUnknownKind(frame: ServerFrame, json: JsonValue): void {
  const body = frame.body;
  if (body.case !== 'messageAppended' && body.case !== 'messageChanged') return;
  const message = body.value.message;
  if (message === undefined || typeof json !== 'object' || json === null || Array.isArray(json)) {
    return;
  }
  const value = json[body.case];
  if (typeof value !== 'object' || value === null || Array.isArray(value)) return;
  const raw = value.message;
  if (typeof raw !== 'object' || raw === null || Array.isArray(raw)) return;
  const kind = raw.kind;
  if (typeof kind === 'string' && !KNOWN_KIND_NAMES.has(kind)) {
    (message as { kind: number }).kind = UNKNOWN_MESSAGE_KIND;
  }
}
