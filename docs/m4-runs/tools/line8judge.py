"""m4-measure part B: M3's foreign-process rule (docs/m3-measurements.md 4.2, applied per phase as 8.1 says) over a
line-8 run's cpu.jsonl (sample-cpu.ps1's 5 s 'top' lists of foreign processes). Adapted from the M3 retake's cpujudge.py.
Ours = the pids in pids.txt and samplers.txt (SQL, search processes, the driver, the load and all its descendants,
the samplers). Phases (from the run's load-report.json):
- 'upload phase'   = [generator.files.uploadPhase.nominalFromUtc, phaseToUtc)
- 'rest of steady' = [steady start, nominalFromUtc) + [phaseToUtc, steady end), steady start = trafficStartUtc + warm-up,
                     steady end = steady start + steadySeconds.
Per phase:
- vmmem / SearchIndexer: the phase is dropped when such a process has >= 1 logical processor in two consecutive 5 s
  samples or >= 2 in one; a single sample in [1, 2) keeps the phase and is listed with its value;
- System: listed, never drops;
- MsMpEng (the antimalware engine): part of the measured path, not foreign. Line 8 scans every file of the run through
  the real provider (docs/m4-measurements.md 3.1, decision 9) and the engine's real-time protection reads what the run
  writes to the share; its load follows the run's file load (M0-M6: mean 0.06-0.10 lp in the minute before the traffic, 0.49-0.62
  in the rest of the steady window at 5 file messages/s, 0.79-0.87 in the upload phase at 1 Gbit/s, max 1.25). Listed per phase with its
  samples >= 1, mean and max; never drops. The strict reading (as any foreign process) is printed beside it;
- every other foreign process: one sample >= 1 drops the phase (strict rule).
A 5 s sample stamped t covers (t-5 s, t]; it belongs to a phase when it overlaps one of the phase's intervals.
usage: python -I line8judge.py <run folder>"""
# Committed by m4-audit2-validity (2026-12-13) as it ran on 2026-12-09 (m4-measure part B, scratch copy); the logic
# is unchanged. Its input is not in the repository: see README.md. Its output names process ids and the names of
# other software; it is not committed either.
# The docstring's engine figure for "the minute before the traffic" (0.06-0.10) is the record's first writing and
# could not be re-derived; since 2026-12-13 the record (3.4) quotes the committed summaries' minuteBeforeTraffic
# instead (0.11-0.18, unlisted samples as zero): see README.md, "Yazılı yargıyla ayrıldığı yerler".

import json, os, sys, datetime as dt

run = sys.argv[1]


def ts(x):
    x = x.strip().replace('Z', '')
    if '+' in x[19:]:
        x = x[:19 + x[19:].index('+')]
    if '.' in x:
        a, b = x.split('.', 1)
        x = a + '.' + b[:6]
    return dt.datetime.fromisoformat(x)


ours = set()
for f in ('pids.txt', 'samplers.txt'):
    p = os.path.join(run, f)
    if os.path.exists(p):
        for l in open(p, encoding='utf-8-sig'):
            l = l.strip()
            if l.isdigit():
                ours.add(int(l))
g = json.load(open(os.path.join(run, 'load-report.json'), encoding='utf-8-sig'))['generator']
steady0 = ts(g['trafficStartUtc']) + dt.timedelta(seconds=g['config']['warmupSeconds'])
steady1 = steady0 + dt.timedelta(seconds=g['steadySeconds'])
up = g['files']['uploadPhase']
u0, u1 = ts(up['nominalFromUtc']), ts(up['phaseToUtc'])
wins = {'upload phase': [(u0, u1)], 'rest of steady': [(steady0, u0), (u1, steady1)]}
print('steady %s .. %s; upload phase %s .. %s' % (steady0.strftime('%H:%M:%S'), steady1.strftime('%H:%M:%S'),
                                                  u0.strftime('%H:%M:%S'), u1.strftime('%H:%M:%S')))
rows = []
for l in open(os.path.join(run, 'cpu.jsonl'), encoding='utf-8-sig'):
    try:
        o = json.loads(l)
    except Exception:
        continue
    if 'top' in o:
        rows.append((ts(o['t']), o['top'] or []))
verdicts = {}
for name, ws in wins.items():
    sel = [(t, top) for t, top in rows if any(t - dt.timedelta(seconds=5) < z and t > a for a, z in ws)]
    owner, strict, system, engine, engine_all = {}, [], [], [], []
    for t, top in sel:
        for p in top:
            if p.get('pid') in ours or p['name'] == 'Idle':
                continue
            if p['name'] in ('vmmem', 'SearchIndexer'):
                owner.setdefault((p['name'], p.get('pid')), []).append((t, p['lp']))
            elif p['name'] == 'MsMpEng':
                engine_all.append(p['lp'])
                if p['lp'] >= 1.0:
                    engine.append('%.2f at %s' % (p['lp'], t.strftime('%H:%M:%S')))
            elif p['name'] == 'System':
                if p['lp'] >= 1.0:
                    system.append('%s %.2f' % (t.strftime('%H:%M:%S'), p['lp']))
            elif p['lp'] >= 1.0:
                strict.append('%s(%s) %.2f at %s' % (p['name'], p.get('pid'), p['lp'], t.strftime('%H:%M:%S')))
    drop, listed = [], []
    for (nm, pid), seq in owner.items():
        seq.sort()
        for i, (t, lp) in enumerate(seq):
            s = '%s(%s) %.2f at %s' % (nm, pid, lp, t.strftime('%H:%M:%S'))
            if lp >= 2.0:
                drop.append(s)
            elif lp >= 1.0:
                nb = [seq[j] for j in (i - 1, i + 1) if 0 <= j < len(seq)]
                (drop if any(x[1] >= 1.0 and abs((x[0] - t).total_seconds()) <= 6 for x in nb) else listed).append(s)
    verdict = 'DROP' if (drop or strict) else 'keep'
    verdicts[name] = verdict
    print('%-15s %s | samples %d (%s .. %s) | owner rule drop: %s | owner single samples kept: %s | strict >= 1: %s | System >= 1 (listed): %s' % (
        name, verdict, len(sel), sel[0][0].strftime('%H:%M:%S') if sel else '-', sel[-1][0].strftime('%H:%M:%S') if sel else '-',
        drop or '-', listed or '-', strict or '-', system or '-'))
    print('%-15s MsMpEng (listed, measured path): samples %d mean %.2f max %.2f, >= 1: %s; strict reading as foreign: %s' % (
        '', len(engine_all), sum(engine_all) / max(1, len(engine_all)), max(engine_all or [0]), engine or '-',
        'DROP' if (drop or strict or engine) else 'keep'))
print('RUN', 'valid by the foreign-process rule' if all(v == 'keep' for v in verdicts.values()) else 'INVALID by the foreign-process rule')
