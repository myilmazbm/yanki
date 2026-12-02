import { parseBody } from './format.ts';
import type { Block, Inline, MentionList } from './format.ts';

/**
 * One line of plain text from a message body (docs/protocol.md "Mesaj gövdesinin biçimi (K12)"),
 * for the places that show a message as a string: the conversation list's last line and the
 * browser notification. It is derived from the nodes of the one parser of the format
 * (`format.ts`, the timeline draws the same nodes), so a mention token is read by exactly one rule
 * everywhere (K12, P20 (bl)): only a canonical token, outside code, not escaped, and named by the
 * message's typed list becomes a name; every other token stays its source text, so a body cannot
 * imitate an everyone mention. The markers of the format are dropped, a link keeps its text, code
 * keeps its text, whitespace collapses, the result is cut. Never HTML: callers print it as a
 * string.
 */

/**
 * The names a mention is shown with. A person mention is shown as "@" and `user`'s name (the name
 * without its "@"); a mention of everyone as `everyone` exactly, which is the shared word of
 * `textMessages` ("@kanal" / "@channel") and so carries its own "@": nothing is put before it.
 */
export interface MentionNames {
  readonly user: (userId: string) => string;
  readonly everyone: string;
}

export function plainText(
  body: string,
  mentions: MentionList | undefined,
  names: MentionNames,
  maxCodePoints: number,
): string {
  const parts: string[] = [];
  const inline = (nodes: readonly Inline[]): void => {
    for (const node of nodes) {
      switch (node.t) {
        case 'text':
        case 'code':
          parts.push(node.v);
          break;
        case 'br':
          parts.push(' ');
          break;
        case 'em':
        case 'strong':
        case 'del':
        case 'link':
          inline(node.c);
          break;
        case 'mention':
          parts.push(`@${names.user(node.userId)}`);
          break;
        case 'everyone':
          parts.push(names.everyone);
          break;
      }
    }
  };
  const blocks = (list: readonly Block[]): void => {
    for (const block of list) {
      switch (block.t) {
        case 'p':
          inline(block.c);
          break;
        case 'pre':
          parts.push(block.v);
          break;
        case 'quote':
          blocks(block.c);
          break;
        case 'list':
          for (const item of block.items) {
            blocks(item);
            parts.push(' ');
          }
          break;
      }
      parts.push(' ');
    }
  };
  blocks(parseBody(body, mentions));
  const text = parts.join('').replace(/\s+/g, ' ').trim();
  const codePoints = Array.from(text);
  return codePoints.length > maxCodePoints
    ? `${codePoints.slice(0, maxCodePoints).join('').trimEnd()}…`
    : text;
}
