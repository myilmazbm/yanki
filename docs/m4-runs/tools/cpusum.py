# Committed by m4-audit2-validity (2026-12-13) as it ran on 2026-12-09 (m4-measure part C, scratch copy); the logic is
# unchanged. Section 7's validity of the first set (m01-m03) was read from it: no process at >= 0.5 logical processors
# (its default threshold; ours are not told apart) in the samples STAMPED inside the openings window (HH:MM:SS from/to,
# inclusive), and the busy ranges of processors 0-23 the record quotes. The foreign maxima the record quotes are what it
# prints with the threshold 0.2 (validity.py prints the same). A 5 s line whose busiest list is empty is skipped, busy
# sum included. Its input is not in the repository: tools/README.md names the files. Its output names other software;
# it is not committed.
#   python cpusum.py <run folder> <from HH:MM:SS> <to HH:MM:SS> [threshold]
# Summarizes a run's cpu.jsonl: per 5 s line the processes at >= 0.5 logical processors (name, lp, mine?), and the
# processor-0..23 busy sum. "mine" = names of the run (the sampler's -Names), which also catch the owner's own Edge etc.
import json,sys
TH=float(sys.argv[4]) if len(sys.argv)>4 else 0.5
fr=sys.argv[2] if len(sys.argv)>2 else ''
to=sys.argv[3] if len(sys.argv)>3 else 'Z'
mx={}
for l in open(sys.argv[1]+'/cpu.jsonl',encoding='utf-8'):
    o=json.loads(l)
    t=o['t'][11:19]
    if t<fr or t>to: continue
    if 'top' not in o or not o['top']: continue
    b=sum(o['busy'][:24])/100
    f=[(p['name'],round(p['lp'],2)) for p in o['top'] if p["lp"]>=TH and p['name']!='Idle']
    for n,lp in f: mx[n]=max(mx.get(n,0),lp)
    print(t,'busy0-23 %.1f lp'%b,f)
print('max per name (>=0.5 lp):',sorted(mx.items(),key=lambda x:-x[1]))
