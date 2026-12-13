# Fixer's check: the strict rule (and vmmem/SearchIndexer rule) over the whole of each line-2 cut run, every process
# not on the harness mask 0xFFFFFF, sqlservr/Idle/System excluded. Prints the samples >= 1.
import json, sys, datetime as dt
def ts(x):
    x=x.replace('Z','');a,b=x.split('.',1) if '.' in x else (x,'0');return dt.datetime.fromisoformat(a+'.'+b[:6])
for r in sys.argv[2:]:
    hits={}
    for l in open(f'{sys.argv[1]}/{r}/cpu.jsonl',encoding='utf-8-sig'):
        try:o=json.loads(l)
        except ValueError:continue
        for p in o.get('top') or []:
            if p['mask']=='0xFFFFFF' or p['name'] in ('Idle','System','sqlservr'):continue
            if p['lp']>=1: hits.setdefault(p['name'],[]).append((ts(o['t']),p['lp']))
    out=[]
    for n,s in hits.items():
        if n in ('vmmem','SearchIndexer'):
            bad=[h for h in s if h[1]>=2 or any(o is not h and abs((o[0]-h[0]).total_seconds())<=6 for o in s)]
            out.append(f"{n} {'discards' if bad else 'keeps'} {[round(x[1],2) for x in s]}")
        else: out.append(f"{n} discards(strict) {[round(x[1],2) for x in s]}")
    print(r, '; '.join(out) or 'none >= 1')
