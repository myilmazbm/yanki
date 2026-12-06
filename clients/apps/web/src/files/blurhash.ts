// BlurHash (docs/protocol.md "Dosya mesajı (T10)": the placeholder is a blurhash in base83, 1–64
// characters, K12). The sender encodes it from its own thumbnail; every reader decodes it into a
// few pixels drawn on a canvas (the CSP allows no `data:` address). The algorithm is the published
// one (sRGB to linear light, a small cosine transform, base83); written here because the
// dependencies are frozen and it is a few lines.

const ALPHABET =
  '0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz#$%*+,-.:;=?@[]^_{|}~';

function encode83(value: number, length: number): string {
  let out = '';
  for (let i = 1; i <= length; i += 1)
    out += ALPHABET[Math.floor(value / 83 ** (length - i)) % 83] ?? '0';
  return out;
}

function decode83(text: string): number {
  let value = 0;
  for (const char of text) {
    const digit = ALPHABET.indexOf(char);
    if (digit < 0) return Number.NaN;
    value = value * 83 + digit;
  }
  return value;
}

const toLinear = (value: number): number => {
  const x = value / 255;
  return x <= 0.04045 ? x / 12.92 : ((x + 0.055) / 1.055) ** 2.4;
};

const toSrgb = (value: number): number => {
  const x = Math.min(1, Math.max(0, value));
  return Math.round((x <= 0.0031308 ? x * 12.92 : 1.055 * x ** (1 / 2.4) - 0.055) * 255);
};

const signPow = (value: number, exponent: number): number =>
  Math.sign(value) * Math.abs(value) ** exponent;

/** The blurhash of RGBA pixels (`width` × `height`), 4 × 3 components: 28 characters. */
export function encodeBlurhash(pixels: Uint8ClampedArray, width: number, height: number): string {
  const nx = 4;
  const ny = 3;
  const factors: [number, number, number][] = [];
  for (let y = 0; y < ny; y += 1)
    for (let x = 0; x < nx; x += 1) {
      const norm = x === 0 && y === 0 ? 1 : 2;
      let r = 0;
      let g = 0;
      let b = 0;
      for (let j = 0; j < height; j += 1)
        for (let i = 0; i < width; i += 1) {
          const basis =
            norm * Math.cos((Math.PI * x * i) / width) * Math.cos((Math.PI * y * j) / height);
          const at = 4 * (i + j * width);
          r += basis * toLinear(pixels[at] ?? 0);
          g += basis * toLinear(pixels[at + 1] ?? 0);
          b += basis * toLinear(pixels[at + 2] ?? 0);
        }
      const scale = 1 / (width * height);
      factors.push([r * scale, g * scale, b * scale]);
    }
  const [[dr, dg, db] = [0, 0, 0], ...ac] = factors;
  const max = Math.max(...ac.flat().map(Math.abs));
  const quantMax = Math.floor(Math.max(0, Math.min(82, Math.floor(max * 166 - 0.5))));
  const maxValue = (quantMax + 1) / 166;
  const quant = (v: number): number =>
    Math.floor(Math.max(0, Math.min(18, Math.floor(signPow(v / maxValue, 0.5) * 9 + 9.5))));
  return (
    encode83(nx - 1 + (ny - 1) * 9, 1) +
    encode83(quantMax, 1) +
    encode83((toSrgb(dr) << 16) + (toSrgb(dg) << 8) + toSrgb(db), 4) +
    ac.map(([r, g, b]) => encode83(quant(r) * 361 + quant(g) * 19 + quant(b), 2)).join('')
  );
}

/** RGBA pixels (`width` × `height`) of a blurhash; `undefined` when it is not one. */
export function decodeBlurhash(
  hash: string,
  width: number,
  height: number,
): Uint8ClampedArray<ArrayBuffer> | undefined {
  const size = decode83(hash.slice(0, 1));
  const nx = (size % 9) + 1;
  const ny = Math.floor(size / 9) + 1;
  if (Number.isNaN(size) || hash.length !== 4 + 2 * nx * ny) return undefined;
  const maxValue = (decode83(hash.slice(1, 2)) + 1) / 166;
  const dc = decode83(hash.slice(2, 6));
  const colors: [number, number, number][] = [
    [toLinear(dc >> 16), toLinear((dc >> 8) & 255), toLinear(dc & 255)],
  ];
  for (let i = 1; i < nx * ny; i += 1) {
    const v = decode83(hash.slice(4 + i * 2, 6 + i * 2));
    if (Number.isNaN(v)) return undefined;
    const q = (n: number): number => signPow((n - 9) / 9, 2) * maxValue;
    colors.push([q(Math.floor(v / 361)), q(Math.floor(v / 19) % 19), q(v % 19)]);
  }
  const out = new Uint8ClampedArray(width * height * 4);
  for (let y = 0; y < height; y += 1)
    for (let x = 0; x < width; x += 1) {
      let r = 0;
      let g = 0;
      let b = 0;
      for (let j = 0; j < ny; j += 1)
        for (let i = 0; i < nx; i += 1) {
          const basis = Math.cos((Math.PI * x * i) / width) * Math.cos((Math.PI * y * j) / height);
          const [cr, cg, cb] = colors[i + j * nx] ?? [0, 0, 0];
          r += cr * basis;
          g += cg * basis;
          b += cb * basis;
        }
      const at = 4 * (x + y * width);
      out[at] = toSrgb(r);
      out[at + 1] = toSrgb(g);
      out[at + 2] = toSrgb(b);
      out[at + 3] = 255;
    }
  return out;
}
