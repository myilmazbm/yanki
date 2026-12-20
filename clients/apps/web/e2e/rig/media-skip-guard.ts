// A reporter for the run of every flow (m5-ci-media; rig/flow-selection.ts): after the run, every test that skipped
// because the media server binary is missing must belong to a media flow file, the ones the media job selects. The
// static scan in flow-selection.ts reads only the flow files; this catches what it cannot see: a flow that skips
// through a helper (the marker is not in its own file) or on its own text that names the variable. Such a test would
// skip here and never be selected for the media job, so the run fails and names it.
import { basename } from 'node:path';
import type { FullResult, Reporter, TestCase, TestResult } from '@playwright/test/reporter';
import { LIVEKIT_VARIABLE } from './media.ts';

export interface MediaSkipGuardOptions {
  /** The media flow files (file names), as flow-selection.ts's mediaFlowFiles found them. */
  readonly mediaFlows: readonly string[];
}

export default class MediaSkipGuard implements Reporter {
  private readonly mediaFlows: ReadonlySet<string>;
  private readonly strays: string[] = [];

  constructor(options: MediaSkipGuardOptions) {
    this.mediaFlows = new Set(options.mediaFlows);
  }

  printsToStdio(): boolean {
    return false;
  }

  onTestEnd(test: TestCase, result: TestResult): void {
    if (result.status !== 'skipped') return;
    const onMedia = [...test.annotations, ...result.annotations].some(
      (a) => a.type === 'skip' && (a.description ?? '').includes(LIVEKIT_VARIABLE),
    );
    const file = basename(test.location.file);
    if (onMedia && !this.mediaFlows.has(file)) this.strays.push(`${file}: ${test.title}`);
  }

  onEnd(result: FullResult): Promise<{ status: FullResult['status'] } | undefined> {
    if (this.strays.length === 0) return Promise.resolve(undefined);
    console.error(
      `[e2e] tests skipped for want of the media server outside a media flow file (they skip on ${LIVEKIT_VARIABLE} but their file does not call mediaSkipReason(), so the media job does not select them; e2e/README.md, "Gerçek medya"):\n  ${this.strays.join('\n  ')}`,
    );
    return Promise.resolve({ status: result.status === 'passed' ? 'failed' : result.status });
  }
}
