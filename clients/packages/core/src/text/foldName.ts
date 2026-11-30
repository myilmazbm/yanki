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

/** Nothing below U+0300 changes under NFC or composes with what precedes it. */
const MAY_NEED_NFC = /[\u0300-\uffff]/;

/**
 * The one folding of names the protocol defines (docs/protocol.md "Kullanıcı dizini", "Katlama"):
 * the text normalised to NFC (a name stored decomposed, `c` U+0327, folds as `ç` does), then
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
  // Text without a code unit from U+0300 up is NFC already: the common case skips normalize().
  const nfc = MAY_NEED_NFC.test(text) ? text.normalize('NFC') : text;
  let lower = '';
  for (const char of nfc) lower += char.toLowerCase();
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
