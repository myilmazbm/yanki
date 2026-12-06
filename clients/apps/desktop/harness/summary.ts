// The CI job's evidence: a short Markdown summary of a harness run, appended to the job's summary page
// (GITHUB_STEP_SUMMARY) or printed. It reads only what the run wrote under DESKTOP_OUT: each scenario's result
// (name, passed or failed, seconds) and, for the real update round, its cases (`updatereal/cases.json`: versions,
// what was expected and what was observed). It writes no error text, path, name, address or key material: a
// failure's details stay in the job log.
//   DESKTOP_OUT=<folder> node harness/summary.ts "<title>"
import { appendFileSync, existsSync, readFileSync, readdirSync } from 'node:fs';
import { join } from 'node:path';
import { outRoot } from './lib.ts';

const out = outRoot();
const title = process.argv[2] ?? 'Desktop scenarios';
const lines: string[] = [`### ${title}`, ''];
const cell = (text: string) =>
  text
    .replace(/[A-Za-z]:\\[^\s;|,)]*/g, '<path>')
    .replace(/\|/g, '/')
    .replace(/\r?\n/g, ' ');

// Outcomes of the job's own steps around the harness (`DESKTOP_SUMMARY_STEPS`: one `description=outcome` per line;
// an outcome is GitHub's success, failure, cancelled or skipped, an empty one means the step did not run).
const steps = (process.env.DESKTOP_SUMMARY_STEPS ?? '')
  .split(/\r?\n/)
  .map((l) => l.trim())
  .filter((l) => l.includes('='));
if (steps.length > 0) {
  lines.push('| Step | Outcome |', '| --- | --- |');
  for (const l of steps) {
    const at = l.lastIndexOf('=');
    const outcome = l.slice(at + 1);
    lines.push(`| ${cell(l.slice(0, at))} | ${outcome === '' ? 'did not run' : cell(outcome)} |`);
  }
  lines.push('');
}

const resultsDir = join(out, 'results');
const results = existsSync(resultsDir)
  ? readdirSync(resultsDir)
      .filter((f) => f.endsWith('.json'))
      .map((f) => JSON.parse(readFileSync(join(resultsDir, f), 'utf8')) as Record<string, unknown>)
  : [];
if (results.length === 0) {
  lines.push(
    'No scenario result was written (the run did not reach its scenarios; see the job log).',
  );
} else {
  lines.push('| Scenario | Result | Seconds |', '| --- | --- | --- |');
  for (const r of results)
    lines.push(
      `| ${cell(String(r.scenario))} | ${r.ok === true ? 'passed' : 'FAILED'} | ${typeof r.seconds === 'number' ? r.seconds.toFixed(1) : '-'} |`,
    );
}

const casesFile = join(out, 'updatereal', 'cases.json');
if (existsSync(casesFile)) {
  const real = JSON.parse(readFileSync(casesFile, 'utf8')) as {
    versionA: string;
    versionB: string;
    cases: { name: string; expected: string; observed: string; ok: boolean }[];
  };
  lines.push(
    '',
    `Signed update round on this runner: version ${cell(real.versionA)} installed for the runner's user, version ${cell(real.versionB)} published on the run's node; certificates and update key made for this run only.`,
    '',
    '| Case | Expected | Observed | Result |',
    '| --- | --- | --- | --- |',
  );
  for (const c of real.cases)
    lines.push(
      `| ${cell(c.name)} | ${cell(c.expected)} | ${cell(c.observed)} | ${c.ok ? 'passed' : 'FAILED'} |`,
    );
  const expected = [
    'installed',
    'changedpackage',
    'unknownkey',
    'othersigner',
    'published',
    'installrefused',
    'positive',
    'olderversion',
    'uninstalled',
  ];
  lines.push(
    '',
    "Not shown on this runner: that a signed-in session is kept across the update (the installed product build is never signed in here; the positive case checks only the shell's own data: the pinned origin and the WebView2 profile folder).",
  );
  const missing = expected.filter((n) => !real.cases.some((c) => c.name === n));
  if (missing.length > 0) lines.push('', `Not reached: ${missing.join(', ')}.`);
}

const text = lines.join('\n') + '\n';
const summary = process.env.GITHUB_STEP_SUMMARY;
if (summary !== undefined && summary !== '') appendFileSync(summary, text);
else console.info(text);
