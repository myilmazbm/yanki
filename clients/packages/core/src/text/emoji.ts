import { STANDARD_EMOJI } from '@yanki/protocol';

export { STANDARD_EMOJI };

let standardSet: ReadonlySet<string> | undefined;

/**
 * Whether `emoji` is exactly one member of the standard reaction set (K8, P11; docs/protocol.md
 * "Reaksiyon (T3)"), compared code unit for code unit with nothing normalized: the client's twin of
 * the server's `EmojiSet.Contains`. The set is generated with `api/emoji/emoji-15.1.txt` from one
 * list (`@yanki/protocol`'s `pnpm gen`), so both sides hold the same sequences. The engine checks a
 * reaction with it (`invalid-emoji`); the reaction picker lists {@link STANDARD_EMOJI}.
 */
export function isStandardEmoji(emoji: string): boolean {
  standardSet ??= new Set(STANDARD_EMOJI);
  return standardSet.has(emoji);
}
