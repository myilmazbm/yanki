"""Refit pairing by the walk's own estimates (record 7.4, variant): the two forced passes ask the same (user, query) sequence;
each walk logs both estimates computed from the index before walking (old constants), which are the same in both passes for the
same (user, query, page) while the index does not change. Pairs walks across passes by those two numbers; fits each form on all
its walks (scope = TermCostMicros / 0.025 - postings term is not logged, so the term fit uses the logged Postings of the term walk
and the scope recovered from the estimate)."""
import json, sys, glob, os, collections
from datetime import datetime
def walks(logdir, a, b):
    out = []
    for f in glob.glob(os.path.join(logdir, '*.log')):
        for line in open(f, encoding='utf-8', errors='replace'):
            if '"Id":3503' not in line: continue
            d = json.loads(line); t = d['@t'][:19]
            if a <= t < b: out.append(d)
    return out
L = sys.argv[1]
T = walks(L, '2026-12-01T22:13:29', '2026-12-01T22:24:00'); C = walks(L, '2026-12-01T22:24:45', '2026-12-01T22:35:30')
key = lambda d: (round(d['TermCostMicros'], 1), round(d['ConversationCostMicros'], 1))
cm = collections.defaultdict(list)
for d in C: cm[key(d)].append(d['ElapsedMs'])
pairs = []
for d in T:
    k = key(d)
    if cm.get(k): pairs.append((d, cm[k].pop(0)))
def lsq(x1, x2, y):
    a11=sum(a*a for a in x1); a22=sum(b*b for b in x2); a12=sum(a*b for a,b in zip(x1,x2)); b1=sum(a*c for a,c in zip(x1,y)); b2=sum(b*c for b,c in zip(x2,y))
    det=a11*a22-a12*a12; c1=(b1*a22-b2*a12)/det; c2=(a11*b2-a12*b1)/det
    if c1<0: c1,c2=0,b2/a22
    if c2<0: c1,c2=b1/a11,0
    res=sum((c-c1*a-c2*b)**2 for a,b,c in zip(x1,x2,y))**.5/sum(c*c for c in y)**.5
    return round(c1,4),round(c2,4),round(res,3)
print('walks term', len(T), 'conversation', len(C), 'paired', len(pairs))
# term fit on term walks: y = a*scope + b*postings; scope recovered from the estimate's scope part is not separable -> use (TermCost - 0.254*Postings)/0.025? the estimate uses estimated postings, not walked ones. Fit on estimate inputs instead:
print('term fit (y ~ TermCostMicros as one regressor):', lsq([d['TermCostMicros'] for d in T],[0]*len(T) or [0],[d['ElapsedMs']*1000 for d in T]) if False else '')
right_old = 0; lost = []
for t, cms in pairs:
    pick_term = t['TermCostMicros'] <= t['ConversationCostMicros']
    tms = t['ElapsedMs']; best = min(tms, cms); got = tms if pick_term else cms
    right_old += got == best; lost.append(got - best)
lost.sort()
print('old rule on paired walks: right %.3f, lost p99 %.1f ms, max %.1f ms, sum lost %.0f ms' % (right_old/len(pairs), lost[int(.99*(len(lost)-1))], lost[-1], sum(lost)))
slow = sorted(((t['ElapsedMs'], c, t['TermCostMicros'], t['ConversationCostMicros']) for t, c in pairs), reverse=True)[:8]
print('slowest term walks (term ms, conv ms, est term us, est conv us):'); [print('  %.0f %.0f %.0f %.0f' % s) for s in slow]
# ratio actual/estimate per form
import statistics
rt = [t['ElapsedMs']*1000/t['TermCostMicros'] for t,_ in pairs if t['TermCostMicros']>50]
rc = [c*1000/t['ConversationCostMicros'] for t,c in pairs if t['ConversationCostMicros']>50]
q = lambda v: [round(statistics.quantiles(v, n=10)[i],2) for i in (0,4,8)]
print('actual/estimate term deciles 10/50/90:', q(rt), 'n', len(rt)); print('actual/estimate conversation:', q(rc), 'n', len(rc))
print('conversation estimate scaled by f (term unchanged): f right lostP99 lostMax sumLost')
for f in (0.5, 1, 2, 4, 9, 15, 30):
    r=0; ls=[]
    for t,c in pairs:
        pt = t['TermCostMicros'] <= f*t['ConversationCostMicros']; tm=t['ElapsedMs']; b=min(tm,c); g=tm if pt else c
        r+= g==b; ls.append(g-b)
    ls.sort(); print('  %s %.3f %.1f %.1f %.0f' % (f, r/len(pairs), ls[int(.99*(len(ls)-1))], ls[-1], sum(ls)))
