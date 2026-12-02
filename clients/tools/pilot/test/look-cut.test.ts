// What `look` keeps of a screen longer than its limit (P20 (gy) 6): the third agent session's
// seats read the activity view as empty because the cut kept only `main` and dropped the list
// pane beside it.
import { describe, expect, it } from 'vitest';
import { cutScreen, shares } from '../src/screen.ts';

const CHATS = ['Sohbetler', 'Chats'];

function items(label: string, count: number): string {
  const lines = [`- region "${label}":`, '  - list:'];
  for (let index = 1; index <= count; index += 1)
    lines.push(
      `    - listitem:`,
      `      - link "Cem Pilotoğlu sizden bahsetti, item ${String(index)} ${'x'.repeat(60)}":`,
      `        - /url: /chat/0190-${String(index)}?seq=${String(index)}`,
    );
  return lines.join('\n');
}

const banner =
  '- link "İçeriğe atla":\n  - /url: "#main"\n- banner:\n  - status: Bağlantı yok\n  - button "Hesap: Cem"';
const rail = [
  '- navigation "Ana gezinme":',
  ...['Sohbet', 'Takımlar', 'Etkinlik', 'Arama', 'Ayarlar'].map((name) => `  - link "${name}"`),
].join('\n');

describe('a cut screen', () => {
  it('keeps a short main pane whole and the long list pane beside it, cut at its end', () => {
    const tree = [
      banner,
      rail,
      items('Etkinlik', 400),
      '- main:\n  - paragraph: Bir öğe seçin; mesaj kendi sohbetinde açılır.',
    ].join('\n');
    const { text, cut } = cutScreen(tree, 16_000, CHATS);
    expect(cut).toBe(true);
    expect(text.length).toBeLessThanOrEqual(16_000);
    expect(text).toContain('Bir öğe seçin');
    // The list is there from its start and says where and by how much it was cut.
    expect(text).toContain('item 1 ');
    expect(text).toContain('item 50 ');
    expect(text).not.toContain('item 400 ');
    expect(text).toMatch(/region "Etkinlik" cut here: [\d,]+ more characters not shown/);
    expect(text.split('\n')[0]).toMatch(/cut at its end: region "Etkinlik" \([\d,]+ of [\d,]+/);
    // The app's own connection state in the banner is short and kept whole.
    expect(text).toContain('- status: Bağlantı yok');
    // The rail goes before the list pane is cut, and the answer says so.
    expect(text).toMatch(/left out: .*navigation "Ana gezinme"/);
  });

  it('cuts the chat list and the rail first, and keeps the thread panel inside main', () => {
    const timeline = [
      '- main:',
      '  - heading "Genel · Operasyon O1" [level=2]',
      '  - feed "Mesajlar":',
      ...Array.from(
        { length: 200 },
        (_, index) => `    - article "Nil Pilotoğlu, 10:${String(index)}": mesaj ${String(index)}`,
      ),
      '  - complementary "Yanıt dizisi":',
      '    - heading "Yanıt dizisi"',
      ...Array.from(
        { length: 200 },
        (_, index) => `    - article "Arda, 11:00": yanıt ${String(index)}`,
      ),
    ].join('\n');
    const chats = items('Sohbetler', 300);
    const tree = [banner, rail, chats, timeline].join('\n');
    const { text } = cutScreen(tree, 16_000, CHATS);
    expect(text.length).toBeLessThanOrEqual(16_000);
    expect(text).toContain('mesaj 0');
    expect(text).toContain('- complementary "Yanıt dizisi":');
    expect(text).toContain('yanıt 0');
    expect(text).toMatch(/left out: .*region "Sohbetler"/);
    expect(text).toContain('- (region "Sohbetler" left out:');
  });

  it('keeps a dialog over a long page whole, and the page under it from its start', () => {
    const dialog = [
      '- dialog "Takıma kişi ekle: Operasyon O3":',
      '  - combobox "Kişi bul"',
      '  - button "Ekle" [disabled]',
    ].join('\n');
    const tree = [
      banner,
      rail,
      items('Takımlar ve kanallar', 300),
      '- main:',
      ...Array.from(
        { length: 300 },
        (_, index) => `  - row "kanal ${String(index)} ${'y'.repeat(50)}"`,
      ),
      dialog,
    ].join('\n');
    const { text } = cutScreen(tree, 16_000, CHATS);
    expect(text.length).toBeLessThanOrEqual(16_000);
    expect(text).toContain(dialog);
    expect(text).toContain('kanal 0 ');
    expect(text).toContain('item 1 ');
  });

  it('prints a screen that fits as it is', () => {
    const tree = [banner, rail, '- main:\n  - paragraph: kısa'].join('\n');
    expect(cutScreen(tree, 16_000, CHATS)).toEqual({ text: tree, cut: false });
  });
});

describe('the shares', () => {
  it('give the kept parts the budget before the rail and the chat list, none dropped', () => {
    const parts = [
      { kind: 'rail', size: 500 },
      { kind: 'chats', size: 30_000 },
      { kind: 'pane', size: 40_000 },
      { kind: 'main', size: 300 },
      { kind: 'aside', size: 9_000 },
    ] as const;
    const given = shares(parts, 10_000);
    expect(given.reduce((sum, share) => sum + share, 0)).toBe(10_000);
    expect(given[3]).toBe(300);
    expect(given[0]).toBe(0);
    expect(given[1]).toBe(0);
    // The list pane and the panel share what main leaves, evenly.
    expect(given[2]).toBe(4_850);
    expect(given[4]).toBe(4_850);
  });

  it('keep a short banner whole first, and a long one only with what is left', () => {
    const given = shares(
      [
        { kind: 'banner', size: 120 },
        { kind: 'pane', size: 40_000 },
        { kind: 'main', size: 40_000 },
      ],
      10_000,
    );
    expect(given).toEqual([120, 4_940, 4_940]);
    const long = shares(
      [
        { kind: 'banner', size: 2_000 },
        { kind: 'main', size: 40_000 },
      ],
      10_000,
    );
    expect(long).toEqual([0, 10_000]);
  });
});
