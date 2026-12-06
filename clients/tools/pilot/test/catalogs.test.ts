// A text the web moves to another catalog must stop the rig loudly: the rig runs without types,
// and a catalog answers a missing key with the key itself, a label no control carries.
import { describe, expect, it } from 'vitest';
import { CATALOGS } from '../src/person.ts';

describe("the rig's text catalogs", () => {
  it('name the catalog and the key of a lookup the catalog does not have', () => {
    for (const t of [CATALOGS.tr, CATALOGS.en])
      // What the rig did with the text after it moved to `composerParts`, types aside.
      expect(() => (t.composer as unknown as (key: string) => string)('editLabel')).toThrow(
        "the app's text catalog 'composer' has no key 'editLabel'",
      );
  });

  it('give an English text that equals its own key', () => {
    expect(CATALOGS.en.timeline('edited')).toBe('edited');
    expect(CATALOGS.tr.composerParts('editLabel')).not.toBe('editLabel');
  });
});
