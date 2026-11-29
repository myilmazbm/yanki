import { describe, expect, it } from 'vitest';
import { probeVersion } from '../src/probe.js';

describe('chat-probe skeleton', () => {
  it('has a report format version', () => {
    expect(probeVersion).toBe('0');
  });
});
