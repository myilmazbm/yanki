/** With `u`, a surrogate pair is one code point outside this range: only an unpaired half matches. */
const UNPAIRED = /[\ud800-\udfff]/gu;

/**
 * The text with each unpaired UTF-16 surrogate (half an emoji, from text cut in the middle of one)
 * replaced by `replacement`; the length in UTF-16 units stays. The server cannot parse a frame that
 * holds one and ends the connection for good (docs/protocol.md "Kodlama").
 */
export function wellFormed(text: string, replacement = '\ufffd'): string {
  return text.replace(UNPAIRED, replacement);
}
