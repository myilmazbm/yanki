# Section 7's validity for a budgets run (m4-measure part C's rule): during the five warm openings no process that is not
# the run's used >= 1 logical processor in a 5 s sample of the sampler; vmmem and SearchIndexer: two consecutive samples
# >= 1 or one >= 2 void the run. Foreign = a name outside the run's names, or the owner's Edge / another app's WebView2
# (names of the run but on all processors, 0xFFFFFFFF; the run's own are on 0xFFFFFF).
#   python validity.py <run folder> ...   (the folder holds cpu.jsonl and measure/*.json)
# Committed by m4-audit2-validity (2026-12-13) from m4-desktop-budgets-history's scratch copy; only the input
# changed (a run folder in place of <script folder>/runs/<label>), the rule is as it ran on 2026-12-09.
import json, glob, os, sys
OURS = {'yanki-desktop', 'msedgewebview2', 'yanki-testnode', 'yanki', 'yanki-seed', 'sqlservr', 'node', 'msedge', 'Idle', 'powershell', 'pwsh', 'WmiPrvSE'}
def tr(x): return f'{x:.2f}'.replace('.', ',')
for folder in sys.argv[1:]:
    label = os.path.basename(os.path.normpath(folder))
    rep = json.load(open(glob.glob(f'{folder}/measure/*.json')[0], encoding='utf-8'))
    at = {s['phase']: s['at'] for s in rep['samples']}
    fr, to = at['startup-warm-0:before'], at['startup-warm-4:after']
    mx, prev, void = {}, {}, []
    for line in open(f'{folder}/cpu.jsonl', encoding='utf-8'):
        o = json.loads(line)
        if 'top' not in o: continue
        if not (fr <= o['t'] <= to): continue
        seen = {}
        for p in o['top'] + o.get('procs', []):
            n = p['name']
            foreign = n not in OURS or (n in ('msedge', 'msedgewebview2') and p['mask'] == '0xFFFFFFFF')
            if not foreign: continue
            seen[n] = max(seen.get(n, 0), p['lp'])
        for n, lp in seen.items():
            mx[n] = max(mx.get(n, 0), lp)
            if n in ('vmmem', 'SearchIndexer'):
                if lp >= 2 or (lp >= 1 and prev.get(n, 0) >= 1): void.append((o['t'], n, lp))
            elif lp >= 1: void.append((o['t'], n, lp))
        prev = seen
    w = rep['result']['memory']['window']['state']
    ok = rep['conditions']['recorded'] and w == 'shown off-screen without focus' and len(rep['result']['warm']) == 5 and not void
    top = ', '.join(f'{k} {tr(v)}' for k, v in sorted(mx.items(), key=lambda x: -x[1])[:4])
    print(f"{label}: warm {fr[11:19]}-{to[11:19]}Z, recorded {rep['conditions']['recorded']}, window {w}, foreign max: {top or '-'}, void: {void or 'none'} -> {'valid' if ok else 'NOT valid (or diagnostic)'}")
