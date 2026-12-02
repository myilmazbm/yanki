"""Refit of the filter-form selection rule (record 7.4): walks (event 3503) of two forced passes matched to the client's
requests by time; per form a two-term least-squares fit through the origin (negative coefficients clamped to 0 and the
other refit alone); then the check on (user, query) pairs measured in both forms."""
import json, sys, os, re, glob
from datetime import datetime, timedelta

def walks(logdir):
    out = []
    for f in glob.glob(os.path.join(logdir, '*.log')):
        for line in open(f, encoding='utf-8', errors='replace'):
            if '"Id":3503' not in line: continue
            d = json.loads(line)
            out.append((datetime.fromisoformat(d['@t'].replace('Z', '')[:26]), d))
    return sorted(out, key=lambda x: x[0])

def requests(folder):
    rep = json.load(open(os.path.join(folder, 'report.json'), encoding='utf-8-sig'))
    t0 = datetime.fromisoformat(rep['startedUtc'][:26])
    rows, chain = [], {}
    seq = 0
    for line in open(os.path.join(folder, 'raw.tsv'), encoding='utf-8'):
        c = line.rstrip('\n').split('\t')
        if len(c) != 9 or c[0] == 'at_s': continue
        at, q, page, user, mem, st, ms = float(c[0]), c[1], int(c[2]), int(c[3]), int(c[4]), int(c[5]), float(c[6])
        key = (at, user, q)
        start = t0 + timedelta(seconds=at) if page == 1 else chain[key]
        end = start + timedelta(milliseconds=ms)
        chain[key] = end
        if page == 1: seq += 1
        rows.append(dict(seq=seq, q=q, page=page, user=user, mem=mem, status=st, ms=ms, start=start, end=end, walks=[]))
    return rows

def match(rows, ws):
    i = 0
    for t, d in ws:
        while i < len(rows) and rows[i]['end'] < t - timedelta(milliseconds=5): i += 1
        for r in rows[i:i + 3]:
            if r['start'] - timedelta(milliseconds=5) <= t <= r['end'] + timedelta(milliseconds=5):
                r['walks'].append(d); break

def lsq(xs1, xs2, ys):
    a11 = sum(x * x for x in xs1); a22 = sum(x * x for x in xs2); a12 = sum(x * y for x, y in zip(xs1, xs2))
    b1 = sum(x * y for x, y in zip(xs1, ys)); b2 = sum(x * y for x, y in zip(xs2, ys))
    det = a11 * a22 - a12 * a12
    c1 = (b1 * a22 - b2 * a12) / det if det else 0; c2 = (a11 * b2 - a12 * b1) / det if det else 0
    if c1 < 0: c1, c2 = 0, b2 / a22
    if c2 < 0: c1, c2 = b1 / a11, 0
    res = sum((y - c1 * x1 - c2 * x2) ** 2 for x1, x2, y in zip(xs1, xs2, ys)) ** 0.5
    norm = sum(y * y for y in ys) ** 0.5
    return c1, c2, res / norm if norm else 0

term_dir, conv_dir, term_log, conv_log = sys.argv[1:5]
T = requests(term_dir); C = requests(conv_dir)
match(T, walks(term_log)); match(C, walks(conv_log))
fits = {}
for name, rows, key_a, key_b in (('term', T, 'scopes', 'Postings'), ('conversation', C, 'Seeks', 'Postings')):
    xa, xb, y = [], [], []
    for r in rows:
        if r['status'] != 200 or len(r['walks']) != 1: continue
        w = r['walks'][0]
        xa.append(r['mem'] if key_a == 'scopes' else w[key_a]); xb.append(w[key_b]); y.append(w['ElapsedMs'] * 1000)
    c1, c2, rel = lsq(xa, xb, y)
    fits[name] = dict(samples=len(y), a=round(c1, 4), b=round(c2, 4), relResidual=round(rel, 3))
# check: same (seq,page) in both passes
old = dict(scope=0.025, posting=0.254, seek=0.425, visible=0.206)
new = dict(scope=fits['term']['a'], posting=fits['term']['b'], seek=fits['conversation']['a'], visible=fits['conversation']['b'])
def est(w, mem, k):
    # both estimates recomputed from the logged work: term = scope*scopes + posting*postings(term walk);
    # conversation = seek*seeks + visible*postings(conversation walk)
    return w
pairs = []
cm = {(r['seq'], r['page']): r for r in C if r['status'] == 200 and len(r['walks']) == 1}
for r in T:
    if r['status'] != 200 or len(r['walks']) != 1: continue
    o = cm.get((r['seq'], r['page']))
    if not o or o['user'] != r['user']: continue
    tw, cw = r['walks'][0], o['walks'][0]
    pairs.append((r['mem'], tw, cw, tw['ElapsedMs'], cw['ElapsedMs']))
def check(k):
    right, lost = 0, []
    for mem, tw, cw, tms, cms in pairs:
        te = k['scope'] * mem + k['posting'] * tw['Postings']
        ce = k['seek'] * cw['Seeks'] + k['visible'] * cw['Postings']
        pick_t = te <= ce
        best = min(tms, cms); got = tms if pick_t else cms
        right += got == best; lost.append(got - best)
    lost.sort()
    return dict(pairs=len(pairs), rightShare=round(right / max(1, len(pairs)), 3), lostP99Ms=round(lost[int(0.99 * (len(lost) - 1))], 2) if lost else None, lostMaxMs=round(lost[-1], 2) if lost else None)
print(json.dumps(dict(fits=fits, newConstants=new, checkNew=check(new), checkOld=check(old)), indent=1))
