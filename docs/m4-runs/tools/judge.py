"""Re-derives the validity verdicts of M4's line-8 and line-7 runs from the committed window summaries alone.

Reads docs/m4-runs/line8/<run>-cpu.json, docs/m4-runs/desktop/<run>-cpu.json and tools/runs.json; checks every
summary's window times against the committed tool reports (line8/<run>-load.json, desktop/<run>-budgets.json where the
run has one); applies the foreign-process rule again to the samples >= 1 the summaries list (docs/m3-measurements.md
4.2; docs/m4-measurements.md section 2, 3.4 and 7; tools/README.md); compares with each summary's own verdict; and
prints, per set, the first three valid samples in the order the runs were made. Exit code 1 when a summary disagrees
with the rule or with a committed report, 0 otherwise.

usage (from the repository root): python -I docs/m4-runs/tools/judge.py
"""
import datetime as dt
import json
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
RUNS = os.path.dirname(HERE)
OWNER_RULE = ('vmmem', 'SearchIndexer')
problems = []


def load(*parts):
    with open(os.path.join(RUNS, *parts), encoding='utf-8-sig') as f:
        return json.load(f)


def ts(x):
    x = x.replace('Z', '')
    if '.' in x:
        a, b = x.split('.', 1)
        x = a + '.' + b[:6]
    return dt.datetime.fromisoformat(x)


def near(a, b, ms=1.5):
    return abs((ts(a) - ts(b)).total_seconds()) * 1000 <= ms


def base(process):
    return process.split(' #')[0].replace(" (not the run's)", '')


def rule(window, engine_exempt):
    """The window's verdict from the samples >= 1 it lists."""
    why = []
    for e in window['foreignAtLeast1']:
        name = base(e['process'])
        if name == 'System' or (engine_exempt and name == 'MsMpEng'):
            problems.append('%s lists %s among the foreign processes' % (window.get('_id'), e['process']))
            continue
        samples = [(ts(s['t']), s['lp']) for s in e['samplesAtLeast1']]
        if any(lp < 1.0 for _, lp in samples):
            problems.append('%s: %s lists a sample under 1' % (window.get('_id'), e['process']))
        if name in OWNER_RULE:
            two = any(abs((a[0] - b[0]).total_seconds()) <= 6 for i, a in enumerate(samples) for b in samples[i + 1:])
            if two or any(lp >= 2.0 for _, lp in samples):
                why.append(e['process'])
        elif samples:
            why.append(e['process'])
    return ('discarded' if why else 'valid'), why


def check(window, ident, engine_exempt):
    window['_id'] = ident
    verdict, why = rule(window, engine_exempt)
    del window['_id']
    if verdict != window['verdict']:
        problems.append('%s: the rule gives %s, the summary says %s' % (ident, verdict, window['verdict']))
    return verdict, why


def line8(order):
    print('Line 8 (docs/m4-measurements.md 3.4): per phase, by the foreign-process rule; the engine is listed apart')
    print('%-4s %-9s %-44s %-44s %s' % ('run', 'recorded', 'upload phase', 'rest of the steady window',
                                       'engine >= 1 (upload / rest)'))
    first = {'uploadPhase': [], 'restOfWindow': []}
    strict_upload = []
    for meta in order:
        run = meta['run']
        s = load('line8', run + '-cpu.json')
        g = load('line8', run + '-load.json')['generator']
        t0 = ts(g['trafficStartUtc'])
        s0 = t0 + dt.timedelta(seconds=g['config']['warmupSeconds'])
        s1 = s0 + dt.timedelta(seconds=g['steadySeconds'])
        u0, u1 = g['files']['uploadPhase']['nominalFromUtc'], g['files']['uploadPhase']['phaseToUtc']
        expect = {'uploadPhase': [(u0, u1)],
                  'restOfWindow': [(s0.isoformat(), u0), (u1, s1.isoformat())]}
        cells = []
        for phase in ('uploadPhase', 'restOfWindow'):
            w = s['windows'][phase]
            got = [tuple(x) for x in w['intervals']]
            if len(got) != len(expect[phase]) or not all(near(a, c) and near(b, d) for (a, b), (c, d) in
                                                         zip(got, expect[phase])):
                problems.append('%s %s: intervals differ from %s-load.json' % (run, phase, run))
            verdict, why = check(w, '%s %s' % (run, phase), True)
            cell = verdict + (' (' + ', '.join(sorted({base(x) for x in why})) + ')' if why else '')
            if meta.get('recordJudged') is False:
                cell = 'not judged by the record; rule: ' + cell
            cells.append(cell)
            if verdict == 'valid' and meta['recorded'] and len(first[phase]) < 3:
                first[phase].append(run)
        eng = [len((s['windows'][p].get('antimalwareEngine') or {}).get('samplesAtLeast1', []))
               for p in ('uploadPhase', 'restOfWindow')]
        if meta['run'] != 'L0':
            strict_upload.append(eng[0] > 0)
        print('%-4s %-9s %-44s %-44s %d / %d' % (run, 'yes' if meta['recorded'] else 'no', cells[0], cells[1], *eng))
    print('first three valid recorded samples: upload phase %s; rest of the window %s'
          % (', '.join(first['uploadPhase']), ', '.join(first['restOfWindow'])))
    print('upload phases with the engine >= 1 in some sample (corrected set, nine runs): %d of %d'
          % (sum(strict_upload), len(strict_upload)))
    print()


def desktop(order):
    print('Line 7 (docs/m4-measurements.md 7): the five warm openings of each run, by the foreign-process rule')
    print('%-4s %-9s %-11s %-30s %-10s %-12s %s' % ('run', 'recorded', 'start (ms)', 'openings', 'memory MB',
                                                    'memory win.', 'samples >= 1 in the openings'))
    readings = []
    sets = {}
    for meta in order:
        run = meta['run']
        s = load('desktop', run + '-cpu.json')
        if 'windows' not in s:
            print('%-4s %-9s %s' % (run, 'no', s.get('outcome', 'no report')))
            continue
        if meta['recorded']:
            rep = load('desktop', run + '-budgets.json')
            at = {x['phase']: x['at'] for x in rep['samples']}
            w = s['windows']['warmOpenings']
            if not (near(w['from'], at['startup-warm-0:before']) and near(w['to'], at['startup-warm-4:after'])):
                problems.append('%s: the openings window differs from %s-budgets.json' % (run, run))
            if rep['verdict']['memoryPrivateWorkingSetMB'] != s['tool']['memory']['privateWorkingSetMB']:
                problems.append('%s: memory differs from %s-budgets.json' % (run, run))
            if rep['verdict']['startMedianMs'] != s['tool']['warmMedianMs']:
                problems.append('%s: start median differs from %s-budgets.json' % (run, run))
        verdict, why = check(s['windows']['warmOpenings'], run + ' openings', False)
        mem_rule, _ = rule(s['windows']['memory'], False)
        if mem_rule.replace('discarded', 'discards').replace('valid', 'keeps') != s['windows']['memory']['ruleWouldSay']:
            problems.append('%s memory window: the rule differs from the summary' % run)
        hits = ['%s %s' % (e['process'], '/'.join('%.2f' % x['lp'] for x in e['samplesAtLeast1']))
                for e in s['windows']['warmOpenings']['foreignAtLeast1']]
        mb = s['tool']['memory']['privateWorkingSetMB']
        readings.append((mb, run))
        print('%-4s %-9s %-11s %-30s %-10s %-12s %s' % (
            run, 'yes' if meta['recorded'] else 'no', s['tool']['warmMedianMs'],
            verdict + (' (' + ', '.join(sorted({base(x) for x in why})) + ')' if why else ''), mb,
            'would ' + ('keep' if mem_rule == 'valid' else 'discard'), '; '.join(hits) or '-'))
        if meta['recorded']:
            sets.setdefault(meta['set'], []).append((run, verdict, s['tool']['warmMedianMs'], mb))
    for name, runs in sets.items():
        valid = [r for r in runs if r[1] == 'valid'][:3]
        print('%s: first three valid %s; worst start %s ms, largest memory %s MB' % (
            name, ', '.join(r[0] for r in valid), max(r[2] for r in valid), max(r[3] for r in valid)))
    top = max(readings)
    print('largest memory reading of all runs above (recorded or not): %s MB (%s)' % top)
    print()


def main():
    runs = load('tools', 'runs.json')
    line8(runs['line8'])
    desktop(runs['desktop'])
    if problems:
        print('DIFFERENCES:')
        for p in problems:
            print(' ', p)
        sys.exit(1)
    print('every summary agrees with the rule and with the committed reports')


if __name__ == '__main__':
    main()
