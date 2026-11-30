/** Folds that map one code point (after lower-casing) to another ("Kullanıcı dizini", "Katlama"). */
const FOLDS: Readonly<Record<string, string>> = {
  ı: 'i',
  ç: 'c',
  ğ: 'g',
  ö: 'o',
  ş: 's',
  ü: 'u',
};

const COMBINING_DOT_ABOVE = '̇';

/**
 * The one folding of names the protocol defines (docs/protocol.md "Kullanıcı dizini", "Katlama"):
 * every character lower-cased without regard to locale or context, then `ı`, `i̇` (U+0069 U+0307)
 * → `i`, `ç` → `c`, `ğ` → `g`, `ö` → `o`, `ş` → `s`, `ü` → `u`; so "cagla" and "ÇAĞL" find "Çağla".
 * `İ` (U+0130) lower-cases to `i̇` and so folds to `i`.
 *
 * The client's twin of the server's `NameFolding.Fold`: the directory search matches and the
 * channel list orders by it (folded text compared ordinally, by UTF-16 code unit). Each code point
 * is lower-cased on its own, so no contextual rule (the final sigma) applies, as with the invariant
 * culture.
 */
export function foldName(text: string): string {
  let lower = '';
  for (const char of text) lower += char.toLowerCase();
  let out = '';
  for (let i = 0; i < lower.length; i += 1) {
    const unit = lower.charAt(i);
    if (unit === 'i' && lower.charAt(i + 1) === COMBINING_DOT_ABOVE) {
      out += 'i';
      i += 1;
      continue;
    }
    out += FOLDS[unit] ?? unit;
  }
  return out;
}
