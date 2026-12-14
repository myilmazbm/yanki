// The page's ring sound (features/calls/ring/tone.ts): a page the person never clicked may not play
// (docs/spike-media.md): the tone tries, never throws, and starts at the first click while the ring
// lasts. No real audio: the context is a fake.
import { describe, expect, test } from 'vitest';
import { RingTone } from '../../src/features/calls/ring/tone.ts';
import type { AudioContextLike } from '../../src/features/calls/ring/tone.ts';

class FakeContext implements AudioContextLike {
  state = 'suspended';
  currentTime = 0;
  destination = {};
  /** The browser lets it run only after a click. */
  activated = false;
  notes = 0;
  resume(): Promise<void> {
    if (this.activated) this.state = 'running';
    return Promise.resolve();
  }
  suspend(): Promise<void> {
    this.state = 'suspended';
    return Promise.resolve();
  }
  createOscillator() {
    this.notes += 1;
    return {
      type: '',
      frequency: { value: 0 },
      connect: (node: unknown) => node,
      start: () => undefined,
      stop: () => undefined,
    };
  }
  createGain() {
    return {
      gain: { setValueAtTime: () => undefined, linearRampToValueAtTime: () => undefined },
      connect: (node: unknown) => node,
    };
  }
}

const flush = async (): Promise<void> => {
  for (let i = 0; i < 3; i += 1) await Promise.resolve();
};

describe('the ring tone', () => {
  test('refused by the browser: no throw, no sound; it starts at the first click while it rings', async () => {
    const context = new FakeContext();
    const page = new EventTarget();
    const tone = new RingTone({
      createContext: () => context,
      target: page,
      setInterval: () => () => undefined,
    });
    expect(() => {
      tone.start();
    }).not.toThrow();
    await flush();
    expect(tone.playing).toBe(false);
    expect(context.notes).toBe(0);
    context.activated = true;
    page.dispatchEvent(new Event('pointerdown'));
    await flush();
    expect(tone.playing).toBe(true);
    expect(context.notes).toBe(2);
    tone.stop();
    expect(tone.playing).toBe(false);
    expect(context.state).toBe('suspended');
    // A click after the ring ended plays nothing.
    page.dispatchEvent(new Event('pointerdown'));
    await flush();
    expect(context.notes).toBe(2);
  });

  test("a press on the ring's box or the key to it does not start it (it answers or declines)", async () => {
    const context = new FakeContext();
    const page = document.createElement('div');
    const box = document.createElement('div');
    box.setAttribute('data-incoming-call', '');
    const answer = document.createElement('button');
    box.append(answer);
    page.append(box);
    const elsewhere = document.createElement('button');
    page.append(elsewhere);
    const tone = new RingTone({
      createContext: () => context,
      target: page,
      setInterval: () => () => undefined,
    });
    tone.start();
    await flush();
    // The browser would allow it from now on.
    context.activated = true;
    answer.dispatchEvent(new Event('pointerdown', { bubbles: true }));
    page.dispatchEvent(
      new KeyboardEvent('keydown', { code: 'Space', ctrlKey: true, shiftKey: true }),
    );
    await flush();
    expect(context.notes).toBe(0);
    elsewhere.dispatchEvent(new Event('pointerdown', { bubbles: true }));
    await flush();
    expect(context.notes).toBe(2);
    tone.stop();
  });

  test('a browser without Web Audio, or one that throws, rings silently', () => {
    const none = new RingTone({ createContext: () => null, target: new EventTarget() });
    const broken = new RingTone({
      createContext: () => {
        throw new Error('not allowed');
      },
      target: new EventTarget(),
    });
    expect(() => {
      none.start();
      broken.start();
      none.stop();
      broken.stop();
    }).not.toThrow();
  });
});
