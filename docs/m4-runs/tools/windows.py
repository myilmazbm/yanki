"""Window summaries of M4's line-8 and line-7 runs from the 5 s process samples of sample-cpu.ps1 (cpu.jsonl).

The samples are not committed (they carry process ids, the names of other software and, for line 8, command lines);
this script turns them into the summaries that are: docs/m4-runs/line8/<run>-cpu.json and
docs/m4-runs/desktop/<run>-cpu.json. It applies the record's foreign-process rule itself and writes the verdict into each
summary; judge.py applies the rule again to the committed summaries alone.

The rule (docs/m3-measurements.md 4.2, applied per phase as docs/m4-measurements.md section 2 says):
- a foreign process at >= 1 logical processor in one 5 s sample discards the window (strict rule);
- vmmem (the virtual machines' worker process) and SearchIndexer (Windows Search): two consecutive samples >= 1 or one
  sample >= 2 discard; a single sample in [1, 2) keeps the window and is listed with its value;
- System is listed and never discards;
- line 8 only: MsMpEng (the antimalware engine) is part of the measured path (lead's decision of 2026-12-09, record
  section 2); listed with its mean, maximum and samples >= 1, never discards. The verdict it would give as an ordinary
  foreign process is written beside it. On the desktop runs it is an ordinary foreign process (section 7 names no
  exception for it).
A 5 s sample stamped t covers (t - 5 s, t] and belongs to every window it overlaps (record 3.4). Two samples of one
process are consecutive when they are at most 6 s apart (the sampler writes every 5 s).

Ours: line 8 by process id (pids.txt and samplers.txt of the run: SQL Server, the two search processes, the driver, the
load command and all its descendants, the samplers). Desktop runs: the sampler went by name; here a process is the run's
when its name is one of the run's names (sample-cpu.ps1 -Names) or a helper the harness starts (powershell, pwsh, conhost,
cmd) AND its processor mask is the harness's (0xFFFFFF; the run was started on processors 0-23). SQL Server is the
exception: the harness's LocalDB instance ran unconfined (0xFFFFFFFF), so every sqlservr is counted as the run's and
listed apart (another instance on the machine cannot be told from it by name or mask).

Names: only Windows' own components and our own programs are written by name (WINDOWS and OURS below). Every other name
must have a class in the --classes file (kept outside the repository, because its keys are the names); a name with no
class stops the script. A process that has one of the run's names but is not the run's gets " (not the run's)". Several
processes of one published name are told apart by "#n" (numbered across all runs of one kind, in the order they were
first seen; the process id is not written).

usage: python -I windows.py <raw root> <docs/m4-runs folder> --classes <classes.json> [line8|desktop ...]
  <raw root>/line8/<run>/   cpu.jsonl, pids.txt, samplers.txt, load-report.json, driver.log
  <raw root>/desktop/<run>/ cpu.jsonl, measure/*.json (absent when the run wrote no report)
"""
import datetime as dt
import glob
import hashlib
import json
import os
import sys

WINDOWS = {'System', 'Registry', 'Memory Compression', 'vmmem', 'vmmemWSL', 'vmwp', 'vmcompute', 'SearchIndexer',
           'SearchProtocolHost', 'SearchFilterHost', 'MsMpEng', 'MpDefenderCoreService', 'NisSrv', 'mscorsvw', 'ngen',
           'ngentask', 'svchost', 'SrTasks', 'TiWorker', 'TrustedInstaller', 'WmiPrvSE', 'cleanmgr', 'taskhostw', 'csrss',
           'dwm', 'explorer', 'lsass', 'services', 'wininit', 'winlogon', 'smss', 'sihost', 'RuntimeBroker', 'dllhost',
           'audiodg', 'spoolsv', 'ctfmon', 'fontdrvhost', 'conhost', 'cmd', 'powershell', 'pwsh', 'MoUsoCoreWorker',
           'CompatTelRunner', 'msedge', 'msedgewebview2', 'backgroundTaskHost', 'SystemSettings', 'WUDFHost'}
OURS = {'yanki', 'yanki-testnode', 'yanki-wsload', 'yanki-cluster', 'yanki-desktop', 'yanki-seed', 'sqlservr'}
OWNER_RULE = ('vmmem', 'SearchIndexer')
ENGINE = 'MsMpEng'
DESKTOP_NAMES = {'yanki-desktop', 'msedgewebview2', 'yanki-testnode', 'yanki', 'yanki-seed', 'sqlservr', 'node', 'msedge'}
DESKTOP_HELPERS = {'powershell', 'pwsh', 'conhost', 'cmd'}
HARNESS_MASK = '0xFFFFFF'
LINE8_PROGRAMS = {'yanki-testnode': 'node', 'yanki-wsload': 'generator', 'sqlservr': 'SQL Server',
                  'yanki': 'search processes', 'yanki-cluster': 'load command', 'pwsh': 'driver and samplers',
                  'conhost': 'console host of the load command'}


def ts(x):
    x = x.strip().replace('Z', '')
    if '+' in x[19:]:
        x = x[:19 + x[19:].index('+')]
    if '.' in x:
        a, b = x.split('.', 1)
        x = a + '.' + b[:6]
    return dt.datetime.fromisoformat(x)


def iso(t):
    return t.strftime('%Y-%m-%dT%H:%M:%S.') + '%03dZ' % (t.microsecond // 1000)


def sha256(path):
    h = hashlib.sha256()
    with open(path, 'rb') as f:
        for block in iter(lambda: f.read(1 << 20), b''):
            h.update(block)
    return h.hexdigest()


def r2(x):
    return round(x + 0.0, 2)


class Names:
    """Published names: allowed names as they are, others by class, '#n' per process instance."""

    def __init__(self, classes):
        self.classes = classes
        self.instances = {}

    def base(self, name, not_ours_suffix=False):
        if name in WINDOWS or name in OURS:
            out = name
        elif name in self.classes:
            out = self.classes[name]
        else:
            raise SystemExit('no class for a process name; add it to the classes file: ' + name)
        return out + (" (not the run's)" if not_ours_suffix else '')

    def instance(self, published, pid):
        seen = self.instances.setdefault(published, {})
        if pid not in seen:
            seen[pid] = len(seen) + 1
        return '%s #%d' % (published, seen[pid])


def read_samples(path):
    rows = []
    for line in open(path, encoding='utf-8-sig'):
        try:
            o = json.loads(line)
        except ValueError:
            continue
        if 'top' in o:
            rows.append((ts(o['t']), o))
    return rows


def in_window(t, intervals):
    return any(t - dt.timedelta(seconds=5) < z and t > a for a, z in intervals)


def judge(foreign, engine_exempt):
    """foreign: {published instance: [(t, lp)]} of one window (samples >= 0.2). Returns verdict pieces."""
    listed, decides, system, engine = [], [], [], None
    for who, seq in sorted(foreign.items()):
        name = who.split(' #')[0]
        seq.sort()
        hits = [(t, lp) for t, lp in seq if lp >= 1.0]
        if name == 'System':
            if hits:
                system.append({'process': who, 'samplesAtLeast1': [{'t': iso(t), 'lp': lp} for t, lp in hits]})
            continue
        if engine_exempt and name == ENGINE:
            lps = [lp for _, lp in seq]
            engine = {'process': who, 'samples': len(seq), 'maxLp': max(lps or [0]),
                      'samplesAtLeast1': [{'t': iso(t), 'lp': lp} for t, lp in hits]}
            continue
        if not hits:
            continue
        entry = {'process': who, 'samplesAtLeast1': [{'t': iso(t), 'lp': lp} for t, lp in hits]}
        if name in OWNER_RULE:
            entry['rule'] = 'two consecutive samples >= 1 or one >= 2 discard; a single sample in [1, 2) keeps'
            def paired(h):
                return any(o is not h and abs((o[0] - h[0]).total_seconds()) <= 6 for o in hits)
            bad = [h for h in hits if h[1] >= 2.0 or paired(h)]
            if bad:
                why = []
                if any(paired(h) for h in bad):
                    why.append('consecutive samples >= 1')
                if any(lp >= 2.0 for _, lp in bad):
                    why.append('a sample >= 2')
                entry['decides'] = 'discards: ' + ' and '.join(why)
                decides.append('%s: %s (%s)' % (who, ' and '.join(why), ', '.join(
                    '%.2f at %s' % (lp, t.strftime('%H:%M:%S')) for t, lp in bad)))
            else:
                entry['decides'] = 'kept: single samples in [1, 2)'
        else:
            entry['rule'] = 'strict: one sample >= 1 discards'
            entry['decides'] = 'discards'
            decides.append('%s: %d sample(s) >= 1, largest %.2f' % (who, len(hits), max(lp for _, lp in hits)))
        listed.append(entry)
    return listed, decides, system, engine


def maxima(foreign, inside=None):
    out = []
    for who, seq in sorted(foreign.items(), key=lambda kv: (-max(lp for _, lp in kv[1]), kv[0])):
        e = {'process': who, 'maxLp': max(lp for _, lp in seq)}
        if inside:
            ins = [lp for t, lp in seq if inside[0] <= t <= inside[1]]
            e['maxLpStampedInside'] = max(ins) if ins else None
        out.append(e)
    return out


def stat(values):
    return {'meanLp': r2(sum(values) / len(values)) if values else None, 'maxLp': r2(max(values)) if values else None}


# ---------------------------------------------------------------- line 8

def line8(raw, label, names, meta):
    run = os.path.join(raw, 'line8', label)
    ours = set()
    for f in ('pids.txt', 'samplers.txt'):
        p = os.path.join(run, f)
        if os.path.exists(p):
            ours |= {int(x) for x in open(p, encoding='utf-8-sig').read().split() if x.isdigit()}
    g = json.load(open(os.path.join(run, 'load-report.json'), encoding='utf-8-sig'))['generator']
    traffic = ts(g['trafficStartUtc'])
    s0 = traffic + dt.timedelta(seconds=g['config']['warmupSeconds'])
    s1 = s0 + dt.timedelta(seconds=g['steadySeconds'])
    u0, u1 = ts(g['files']['uploadPhase']['nominalFromUtc']), ts(g['files']['uploadPhase']['phaseToUtc'])
    rows = read_samples(os.path.join(run, 'cpu.jsonl'))
    quiet = {}
    for line in open(os.path.join(run, 'driver.log'), encoding='utf-8-sig'):
        stamp, _, text = line.partition(' ')
        if text.rstrip().endswith('quiet minute'):
            quiet['from'] = ts(stamp)
        elif text.startswith('yanki-cluster load '):
            quiet['to'] = ts(stamp)
    # minuteBeforeTraffic comes last so that the '#n' numbers of the windows before it stay as first published.
    windows = {
        'quietMinute': ([(quiet['from'], quiet['to'])], False),
        'warmUp': ([(traffic, s0)], False),
        'uploadPhase': ([(u0, u1)], True),
        'restOfWindow': ([(s0, u0), (u1, s1)], True),
        'minuteBeforeTraffic': ([(traffic - dt.timedelta(seconds=60), traffic)], False),
    }
    out = {}
    full, eighth = 0, 0.0
    for wname, (intervals, judged) in windows.items():
        sel = [(t, o) for t, o in rows if in_window(t, intervals)]
        own, by_prog, foreign, engine_all, engine_inside = [], {}, {}, [], []
        for t, o in sel:
            mine = [p for p in o.get('procs', []) if p['pid'] in ours]
            own.append(sum(p['lp'] for p in mine))
            per = {}
            for p in mine:
                prog = LINE8_PROGRAMS.get(p['name'], 'other of ours')
                per[prog] = per.get(prog, 0) + p['lp']
            for prog, v in per.items():
                by_prog.setdefault(prog, []).append(v)
            if judged and len(o['top']) == 8:
                full += 1
                eighth = max(eighth, o['top'][-1]['lp'])
            for p in o['top']:
                if p['name'] == 'Idle' or p['pid'] in ours:
                    continue
                pub = names.base(p['name'], p['name'] in OURS)
                who = names.instance(pub, p['pid'])
                foreign.setdefault(who, []).append((t, p['lp']))
                if p['name'] == ENGINE:
                    engine_all.append(p['lp'])
                    if intervals[0][0] <= t <= intervals[-1][1]:
                        engine_inside.append(p['lp'])
        w = {'intervals': [[iso(a), iso(z)] for a, z in intervals], 'samples': len(sel),
             'firstSample': iso(sel[0][0]) if sel else None, 'lastSample': iso(sel[-1][0]) if sel else None,
             'ours': dict(stat(own), byProgram={k: stat(v) for k, v in sorted(by_prog.items())}),
             'antimalwareEngineLp': {
                 'samplesListed': len(engine_all),
                 'meanOfListedSamples': r2(sum(engine_all) / len(engine_all)) if engine_all else None,
                 'meanWithUnlistedAsZero': r2(sum(engine_all) / len(sel)) if sel else None,
                 'maxLp': r2(max(engine_all)) if engine_all else None,
                 'note': 'the sampler lists a process only at >= 0.2 logical processors; the first mean is the one '
                         'the record quotes for the judged windows'}}
        if wname == 'minuteBeforeTraffic':
            inside = sum(1 for t, _ in sel if intervals[0][0] <= t <= intervals[-1][1])
            w['samplesStampedInside'] = inside
            w['antimalwareEngineLpStampedInside'] = {
                'samplesListed': len(engine_inside),
                'meanOfListedSamples': r2(sum(engine_inside) / len(engine_inside)) if engine_inside else None,
                'meanWithUnlistedAsZero': r2(sum(engine_inside) / inside) if inside else None,
                'maxLp': r2(max(engine_inside)) if engine_inside else None,
                'note': 'the same figures over the samples stamped inside [trafficStartUtc - 60 s, trafficStartUtc)'}
        if not judged:
            w['judged'] = False
            w['why'] = {
                'quietMinute': 'the driver\'s quiet minute (samplers running, the load not yet started; times from the '
                               'run\'s driver.log, not committed); not judged. It is not the interval of the engine '
                               'figure docs/m4-measurements.md 3.4 quotes for "the minute before the traffic": that '
                               'interval is minuteBeforeTraffic',
                'minuteBeforeTraffic': '[trafficStartUtc - 60 s, trafficStartUtc) from the committed load report; not '
                                       'judged; the engine figure 3.4 quotes for "the minute before the traffic" '
                                       '(M0-M6) is antimalwareEngineLp.meanWithUnlistedAsZero here (corrected '
                                       '2026-12-13; the first writing\'s 0.06-0.10 could not be re-derived): '
                                       'tools/README.md, "Yazılı yargıyla ayrıldığı yerler"',
                'warmUp': 'the record judges two windows per run (upload phase, rest of the steady window); the '
                          'warm-up is not judged',
            }[wname]
            w['foreignMaxima'] = maxima(foreign)
            out[wname] = w
            continue
        listed, decides, system, engine = judge(foreign, True)
        w['foreignAtLeast1'] = listed
        w['system'] = system
        if engine:
            engine['rule'] = 'part of the measured path (lead, 2026-12-09); listed, never discards'
            engine['asOrdinaryForeign'] = 'discards' if engine['samplesAtLeast1'] else 'keeps'
        w['antimalwareEngine'] = engine
        w['foreignMaxima'] = maxima(foreign)
        w['verdict'] = 'discarded' if decides else 'valid'
        if decides:
            w['discardedBy'] = decides
        w['verdictIfEngineWereForeign'] = 'discarded' if decides or (engine and engine['samplesAtLeast1']) else 'valid'
        out[wname] = w
    cpu = os.path.join(run, 'cpu.jsonl')
    verdict = {'uploadPhase': out['uploadPhase']['verdict'], 'restOfWindow': out['restOfWindow']['verdict']}
    if meta.get('recordJudged') is False:
        # The record did not apply the rule to this run (L0, before the tool fix): the rule's result is written as this
        # script's, never as the record's verdict.
        for phase in ('uploadPhase', 'restOfWindow'):
            out[phase]['verdictNote'] = 'the rule applied by this script; the record did not apply it to this run'
            verdict[phase] = 'not judged by the record (the rule applied here: %s)' % verdict[phase]
    return {
        'run': label,
        'kind': 'line 8 (docs/m4-measurements.md 3.4)',
        'set': meta['set'],
        'recorded': meta['recorded'],
        **({'recordStatus': meta['recordStatus']} if 'recordStatus' in meta else {}),
        'source': {
            'samples': 'cpu.jsonl of server/tools/Yanki.Cluster/scripts/sample-cpu.ps1 (-PidFile, -Watch 0xFFFFFFFF, '
                       '-NameForeign): one line a second, every fifth with the run\'s processes and the 8 busiest '
                       'processes at >= 0.2 logical processors; not committed',
            'bytes': os.path.getsize(cpu), 'sha256': sha256(cpu), 'processLines': len(rows),
            'phaseTimes': 'docs/m4-runs/line8/%s-load.json: generator.trafficStartUtc, config.warmupSeconds, '
                          'steadySeconds, files.uploadPhase.nominalFromUtc and phaseToUtc' % label,
            'ours': 'by process id: SQL Server, the two search processes, the driver, the load command and all its '
                    'descendants (node, generator), the samplers',
        },
        'rule': 'docs/m3-measurements.md 4.2 per phase (docs/m4-measurements.md section 2 and 3.4); see tools/README.md',
        'busiestListLimit': {
            'entries': 8, 'floorLp': 0.2, 'fullListsInJudgedWindows': full, 'largestEighthEntryLp': eighth,
            'meaning': 'a foreign process at >= 1 is missing from a sample only when the list was full and its eighth '
                       'entry was >= 1'},
        'windows': {k: out[k] for k in ('quietMinute', 'minuteBeforeTraffic', 'warmUp', 'uploadPhase', 'restOfWindow')},
        'verdict': verdict,
    }


# ---------------------------------------------------------------- desktop

def desktop(raw, label, names, meta):
    run = os.path.join(raw, 'desktop', label)
    rows = read_samples(os.path.join(run, 'cpu.jsonl'))
    reps = glob.glob(os.path.join(run, 'measure', '*.json'))
    rep = json.load(open(reps[0], encoding='utf-8')) if reps else None

    def is_ours(p):
        if p['name'] == 'sqlservr':
            return True
        return (p['name'] in DESKTOP_NAMES or p['name'] in DESKTOP_HELPERS) and p['mask'] == HARNESS_MASK

    def summarize(intervals, judged, label_, opening=True):
        sel = [(t, o) for t, o in rows if in_window(t, intervals)]
        own, sql, busy, foreign = [], [], [], {}
        for t, o in sel:
            mine = [p for p in o.get('procs', []) if is_ours(p) and p['name'] != 'sqlservr']
            own.append(sum(p['lp'] for p in mine))
            sql.append(sum(p['lp'] for p in o.get('procs', []) if p['name'] == 'sqlservr'))
            busy.append(sum(o['busy'][:24]) / 100.0)
            for p in o['top']:
                if p['name'] == 'Idle' or is_ours(p):
                    continue
                pub = names.base(p['name'], p['name'] in DESKTOP_NAMES or p['name'] in DESKTOP_HELPERS)
                foreign.setdefault(names.instance(pub, p['pid']), []).append((t, p['lp']))
        a, z = intervals[0][0], intervals[-1][1]
        w = {'from': iso(a), 'to': iso(z), 'samples': len(sel),
             'samplesStampedInside': sum(1 for t, _ in sel if a <= t <= z),
             'ours': stat(own), 'sqlServerLp': stat(sql),
             'busy0to23Lp': {'min': r2(min(busy)) if busy else None, 'max': r2(max(busy)) if busy else None,
                             'note': 'sum of processors 0-23 in the 1 s reading of each 5 s line, ours included'},
             'foreignMaxima': maxima(foreign, (a, z)),
             'note': 'samples overlap the window (the record\'s 3.4 reading); the scripts behind section 7 took the samples '
                     'stamped inside it (samplesStampedInside, maxLpStampedInside)' + (
                         '. The shell of an opening lives a few seconds and the sampler measures a process only '
                         'between two of its 5 s lines, so the run\'s own load in the openings is mostly not seen '
                         '(ours); busy0to23Lp sees it' if opening else '')}
        listed, decides, system, _ = judge(foreign, False)
        w['foreignAtLeast1'] = listed
        w['system'] = system
        if judged:
            w['verdict'] = 'discarded' if decides else 'valid'
            if decides:
                w['discardedBy'] = decides
        else:
            w['judged'] = False
            w['why'] = label_
            w['ruleWouldSay'] = 'discards' if decides else 'keeps'
        return w

    out = {'run': label, 'kind': 'line 7, desktop budgets (docs/m4-measurements.md 7)', 'set': meta['set'],
           'recorded': meta['recorded']}
    if 'scratchFolderName' in meta:
        out['scratchFolderName'] = meta['scratchFolderName']
    cpu = os.path.join(run, 'cpu.jsonl')
    out['source'] = {
        'samples': 'cpu.jsonl of server/tools/Yanki.Cluster/scripts/sample-cpu.ps1 (5 s, -Watch 0xFFFFFF, -Names of the '
                   'run): one line a second, every fifth with the processes of the run\'s names and the 8 busiest '
                   'processes at >= 0.2 logical processors; not committed',
        'bytes': os.path.getsize(cpu), 'sha256': sha256(cpu), 'processLines': len(rows),
        'ours': 'a name of the run (yanki-desktop, msedgewebview2, yanki-testnode, yanki, yanki-seed, node, msedge) or a '
                'helper of the harness (powershell, pwsh, conhost, cmd) on the harness\'s processors (mask 0xFFFFFF); '
                'every sqlservr (the harness\'s LocalDB instance ran unconfined), listed apart',
    }
    if rep is None:
        out['outcome'] = meta.get('outcome', 'no report')
        out['source']['windowTimes'] = 'none: the run wrote no report'
        out['verdict'] = {'warmOpenings': 'not judged (no report, no reading)'}
        return out
    at = {s['phase']: ts(s['at']) for s in rep['samples']}
    r = rep['result']
    m = r['memory']
    pics = [h for h in m.get('history', []) if h.get('picturesOnServer')]
    out['tool'] = {
        'report': ('docs/m4-runs/desktop/%s-budgets.json' % label) if meta['recorded'] else 'not committed (diagnostic run)',
        'commit': rep['conditions']['commit'][:8],
        'warmSpawnToPaintMs': [w['spawnToPaintMs'] for w in r['warm']],
        'warmMedianMs': r['median']['warmSpawnToPaint'],
        'memory': {'privateWorkingSetMB': m['privateWorkingSetMB'], 'workingSetMB': m['workingSetMB'],
                   'privateBytesMB': m['privateBytesMB'], 'processes': m['processes'],
                   'windowState': m['window']['state']},
    }
    if pics:
        out['tool']['memory']['picturesDrawn'] = '%d of %d' % (pics[0]['picturesDrawn'], pics[0]['picturesOnServer'])
    out['source']['windowTimes'] = ('the report\'s samples[].at: startup-warm-<k>:before and :after for the openings; '
                                    'the memory window from startup-warm-4:after to "after the run"')
    win = {}
    win['warmOpenings'] = summarize([(at['startup-warm-0:before'], at['startup-warm-4:after'])], True, '')
    for k in range(5):
        win['warm%d' % (k + 1)] = summarize([(at['startup-warm-%d:before' % k], at['startup-warm-%d:after' % k])], False,
                                            'one opening; the rule is applied to the five openings together (warmOpenings)')
    win['memory'] = summarize([(at['startup-warm-4:after'], at['after the run'])], False,
                              'the record\'s rule covers the five warm openings only (section 7, its validity paragraph)', False)
    out['windows'] = win
    ok = (rep['conditions']['recorded'] == meta['recorded'] and len(r['warm']) == 5
          and m['window']['state'] == 'shown off-screen without focus')
    out['toolChecks'] = {'fiveWarmOpenings': len(r['warm']) == 5, 'memoryWindowState': m['window']['state'],
                         'recordedMode': rep['conditions']['recorded']}
    out['verdict'] = {'warmOpenings': win['warmOpenings']['verdict'],
                      'run': ('valid' if ok and win['warmOpenings']['verdict'] == 'valid' else 'invalid')
                      if meta['recorded'] else 'diagnostic (not recorded)'}
    return out


def main():
    args = sys.argv[1:]
    if len(args) < 4 or args[2] != '--classes':
        raise SystemExit(__doc__)
    raw, docs, classes = args[0], args[1], json.load(open(args[3], encoding='utf-8'))
    kinds = args[4:] or ['line8', 'desktop']
    runs = json.load(open(os.path.join(os.path.dirname(os.path.abspath(__file__)), 'runs.json'), encoding='utf-8'))
    for kind in kinds:
        names = Names(classes)
        for meta in runs[kind]:
            label = meta['run']
            s = line8(raw, label, names, meta) if kind == 'line8' else desktop(raw, label, names, meta)
            target = os.path.join(docs, 'line8' if kind == 'line8' else 'desktop', label + '-cpu.json')
            with open(target, 'w', encoding='utf-8', newline='\n') as f:
                f.write(json.dumps(s, indent=2, ensure_ascii=False) + '\n')
            print(label, json.dumps(s['verdict']))


if __name__ == '__main__':
    main()
