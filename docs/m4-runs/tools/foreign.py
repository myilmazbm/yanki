# Committed by m4-audit2-validity (2026-12-13) as it ran on 2026-12-09 (m4-measure part C, scratch copy); the logic is
# unchanged. Section 6's column "yanında en yüksek yabancı yük" of the twelve cut runs comes from it: over the WHOLE run,
# the maximum of four names only (vmmem, svchost, MsMpEng, SearchIndexer) on all processors (mask 0xFFFFFFFF), printed at
# >= 0.2. It judges nothing. Its input is not in the repository: tools/README.md names the files.
#   python foreign.py <label> ...   (run from a folder that holds runs/<label>/cpu.jsonl)
import json,sys
def tr(x): return f'{x:.2f}'.replace('.',',')
def foreign(r):
    mx={}
    for l in open(f'runs/{r}/cpu.jsonl',encoding='utf-8'):
        o=json.loads(l)
        for p in o.get('top',[]):
            if p['mask']=='0xFFFFFFFF' and p['name'] in ('vmmem','svchost','MsMpEng','SearchIndexer'):
                mx[p['name']]=max(mx.get(p['name'],0),p['lp'])
    return ', '.join(f'`{k}` {tr(v)}' for k,v in sorted(mx.items(),key=lambda x:-x[1]) if v>=0.2)
for r in sys.argv[1:]: print(r, foreign(r))
