import { fromJson } from '@bufbuild/protobuf';
import type { JsonValue } from '@bufbuild/protobuf';
import { ClientFrameSchema, ServerFrameSchema } from '@yanki/protocol/v1';
import { describe, expect, it } from 'vitest';
import {
  ClientFlowValues,
  DEFAULT_CLOCK_START_MS,
  clientFlowGate,
  clientFlowSteps,
  findFixturesRoot,
  loadFlowFixtures,
  seedClientFlow,
} from '../src/index.js';

/**
 * The harness side of the client runner is ready for every flow a client actor replays (M2 and
 * M3, client-only ones included): every step of the client actor materializes, every frame the
 * runner plays is a ServerFrame (except in a `serverReplay: false` flow, which may emulate frames
 * the schema does not know), every frame the client must produce and every client action is a
 * ClientFrame, and every `messages` step expands into frames from the seeded state. What remains
 * for the client runner is the client: app actions and its view (`m3-client-engine`).
 */
const flows = loadFlowFixtures(findFixturesRoot()).filter(
  (flow) => flow.format === 2 && flow.clientActor !== undefined,
);

type Json = Record<string, unknown>;

function asServerFrame(frame: Json, where: string): void {
  try {
    fromJson(ServerFrameSchema, frame as JsonValue, { ignoreUnknownFields: false });
  } catch (error) {
    throw new Error(`${where}: not a ServerFrame: ${String(error)}\n  ${JSON.stringify(frame)}`);
  }
}

function asClientFrame(frame: Json, where: string): void {
  try {
    fromJson(ClientFrameSchema, frame as JsonValue, { ignoreUnknownFields: false });
  } catch (error) {
    throw new Error(`${where}: not a ClientFrame: ${String(error)}\n  ${JSON.stringify(frame)}`);
  }
}

describe('client flow harness', () => {
  it('finds the client-actor flows of both milestones', () => {
    expect(flows.filter((flow) => flow.featureLevel >= 3).length).toBeGreaterThanOrEqual(20);
    expect(flows.filter((flow) => !flow.serverReplay).length).toBeGreaterThanOrEqual(5);
    const m3 = flows.find((flow) => flow.featureLevel >= 3);
    expect(m3 === undefined ? undefined : clientFlowGate(m3, 2)).toEqual({
      run: false,
      reason: 'waiting for m3-client-engine',
    });
  });

  for (const flow of flows) {
    it(`materializes ${flow.name}`, () => {
      const seed = seedClientFlow(flow);
      const values = new ClientFlowValues(flow, seed.values, () => DEFAULT_CLOCK_START_MS);
      const steps = clientFlowSteps(flow);
      expect(steps.length).toBeGreaterThan(0);
      for (const [index, step] of steps.entries()) {
        const where = `${flow.name} [${index.toString()}] ${step.dir}`;
        switch (step.dir) {
          case 'c2s':
            asClientFrame(values.materialize(step.json) as Json, where);
            break;
          case 'client-action':
            asClientFrame({ rid: 'r', ...(values.materialize(step.json) as Json) }, where);
            break;
          case 's2c': {
            const frames: Json[] = [];
            if (step.json !== undefined) frames.push(values.materialize(step.json) as Json);
            for (const item of step.unordered ?? []) frames.push(values.materialize(item) as Json);
            if (step.messages !== undefined) frames.push(...seed.messageFrames(step.messages));
            for (const frame of frames) {
              if (flow.serverReplay) asServerFrame(frame, where);
              else expect(typeof JSON.stringify(frame)).toBe('string');
            }
            break;
          }
          case 'http':
            expect(typeof values.materialize(step.request.path)).toBe('string');
            values.materialize(step.request.json ?? {});
            values.materialize(step.response.json ?? {});
            break;
          case 'client-expect':
          case 'drop':
            break;
        }
      }
    });
  }

  it('expands a messages step into the seeded state, M3 fields included', () => {
    const flow = loadFlowFixtures(findFixturesRoot()).find((f) => f.name === 'resume_since_rev');
    if (flow === undefined) throw new Error('resume_since_rev is missing');
    const seed = seedClientFlow(flow);
    const step = clientFlowSteps(flow).find((s) => s.dir === 's2c' && s.messages !== undefined);
    if (step?.dir !== 's2c' || step.messages === undefined) throw new Error('no messages step');
    const frames = seed.messageFrames(step.messages);
    const first = (frames[0]?.[step.messages.event] as Json | undefined)?.message as Json;
    // A root read from the store carries its thread summary ("Thread (T1)", P8).
    expect(first).toMatchObject({ seq: step.messages.fromSeq.toString(), thread: {} });
    // A partial page message gets its identity from the seed, never its state.
    const conversationId = seed.values.conversations.get(step.messages.conversation) ?? '';
    const completed = seed.complete(conversationId, { seq: '1', body: 'x' });
    expect(Object.keys(completed).sort()).toEqual([
      'body',
      'clientMsgId',
      'conversationId',
      'createdAt',
      'id',
      'senderId',
      'seq',
    ]);
    expect(completed.id).toBe(seed.values.messages.get(`${step.messages.conversation}:1`));
  });
});
