"""Tables of docs/m3-measurements.md section 2 from the committed result files (results/*.tsv).

Usage: python analyze.py <results dir> <command>
Commands: check (fingerprints across forms and passes; cold copies and simulated-deletion passes against the
reference of the index they come from), fit <index> [form] [passes] (selection rule constants from the fitting
index, optionally from some passes only), rule (rule picks vs. best form per cell), spread <index> (repeatability
between passes a and b), gaps <index> <index-gapX> [queries] (conversation form with simulated deletions), matrix,
growth, forms, cold, live, load, best, table (the tables of the record).
Standard library only.
"""
import collections
import csv
import glob
import math
import os
import sys

FORMS = ["dv", "dvn", "bitset", "conv"]



def rows(directory, pattern="q-*.tsv"):
    out = []
    for path in sorted(glob.glob(os.path.join(directory, pattern))):
        header = None
        with open(path, encoding="utf-8") as f:
            for line in f:
                line = line.rstrip("\n")
                if line.startswith("#") or not line:
                    continue
                parts = line.split("\t")
                if parts[0] == "index":
                    header = parts
                    continue
                r = dict(zip(header, parts))
                for key in ["scopes", "visible", "df", "n", "p50_us", "p90_us", "p99_us", "max_us", "leaves", "windows", "seeks", "postings", "accepted"]:
                    r[key] = int(r[key])
                r["file"] = os.path.basename(path)
                out.append(r)
    return out


def worst(rs):
    """Per (index, profile, query, form): the worse p50 and p99 of the passes, counters of the first pass."""
    cells = collections.OrderedDict()
    for r in rs:
        key = (r["index"], r["profile"], r["query"], r["form"])
        c = cells.get(key)
        if c is None:
            cells[key] = dict(r, passes=[r["pass"]], p50s=[r["p50_us"]], p99s=[r["p99_us"]], postings_all={r["postings"]})
        else:
            c["passes"].append(r["pass"])
            c["p50s"].append(r["p50_us"])
            c["p99s"].append(r["p99_us"])
            c["postings_all"].add(r["postings"])
            c["p50_us"] = max(c["p50_us"], r["p50_us"])
            c["p99_us"] = max(c["p99_us"], r["p99_us"])
    return cells


def ms(us):
    v = us / 1000.0
    s = f"{v:.1f}" if v < 100 else f"{v:.0f}"
    return s.replace(".", ",")


def num(n):
    return f"{n:,}".replace(",", ".")


def base(index):
    """The index whose reference a row is checked against: a cold copy (f500m-cold) or a pass with simulated
    deletions (f500m-gap0.005) answers the same queries as the index it was made from (f500m)."""
    return index.split("-")[0]


def check(rs):
    sig = {}
    bad = 0
    total = 0
    for r in rs:
        key = (r["index"], r["profile"], r["query"])
        if r["form"] == "ref":
            sig.setdefault(key, r["result"])
    against = collections.Counter()
    for r in rs:
        key = (base(r["index"]), r["profile"], r["query"])
        total += 1
        if r["check"] != "ok" or (key in sig and r["result"] != sig[key]):
            bad += 1
            print("MISMATCH", r["file"], key, r["form"], r["result"], sig.get(key))
        elif r["form"] != "ref":
            against[r["index"] + (" (compared with the reference)" if key in sig else " (in-run check only: no reference)")] += 1
    for name, count in sorted(against.items()):
        print(f"  {name}: {count} rows")
    moved = sum(1 for c in worst(rs).values() if len(c["postings_all"]) > 1)
    print(f"rows {total}, mismatches {bad}, cells whose postings differ between passes {moved}")


def spread(rs, index, budget=60000):
    """
    Between the two passes of one index: the ratio (slower / faster) of p50 and of p99 per cell at the 50th, 80th
    and 90th percentile of cells, the samples per cell, and the cells whose passes lie on both sides of the budget.
    With at most 100 samples per cell, a cell's p99 is the slowest of its n samples.
    """
    by = collections.defaultdict(dict)
    for r in rs:
        if r["index"] == index and r["form"] in FORMS and r["pass"] in ("a", "b"):
            by[(r["profile"], r["query"], r["form"])][r["pass"]] = r
    pairs = [v for v in by.values() if len(v) == 2]

    def ratios(field):
        out = sorted(max(v["a"][field], v["b"][field]) / max(1, min(v["a"][field], v["b"][field])) for v in pairs)
        return [out[min(len(out) - 1, int(q * len(out)))] for q in (0.5, 0.8, 0.9)]

    ns = sorted(min(v["a"]["n"], v["b"]["n"]) for v in pairs)
    straddle = [k for k, v in by.items() if len(v) == 2 and min(v["a"]["p99_us"], v["b"]["p99_us"]) <= budget < max(v["a"]["p99_us"], v["b"]["p99_us"])]
    print(f"{index}: {len(pairs)} cells with both passes; p50 ratio median / 80th / 90th percentile "
          + " / ".join(f"{x:.2f}" for x in ratios("p50_us")) + "; p99 ratio " + " / ".join(f"{x:.2f}" for x in ratios("p99_us")))
    print(f"  samples per cell (fewer of the two passes): median {ns[len(ns) // 2]}, cells with 1: {sum(1 for n in ns if n == 1)}, with 3: {sum(1 for n in ns if n == 3)}, under 10: {sum(1 for n in ns if n < 10)}")
    print(f"  cells whose two passes lie on both sides of {budget // 1000} ms at p99: {len(straddle)}")
    for k in sorted(straddle):
        v = by[k]
        print("   ", *k, ms(v["a"]["p99_us"]), ms(v["b"]["p99_us"]), f"n {v['a']['n']}/{v['b']['n']}")
    return {k for k in straddle}


def segments(directory):
    """Per index: segment count and documents; per (index, profile): spread; per (index, query): typo df."""
    seg = {}
    for path in glob.glob(os.path.join(directory, "*.tsv")):
        with open(path, encoding="utf-8") as f:
            first = f.readline()
            if " index " not in first:
                continue
            name = first.split(" index ")[1].split(":")[0]
            seg[name] = int(first.split(" segments")[0].split(", ")[-1])
            seg[name + ":docs"] = int(first.split(": ")[1].split(" docs")[0].replace(",", ""))
            for line in f:
                if line.startswith("# profile ") and "spread " in line:
                    profile = line.split()[2].rstrip(":")
                    seg[(name, profile)] = int(line.split("spread ")[1].split(";")[0].replace(",", ""))
                elif line.startswith("# typo "):
                    query = line.split()[2].rstrip(":")
                    seg[(name, "typo", query)] = int(line.split(" df ")[1].split(":")[0])
                elif not line.startswith("#"):
                    break
    return seg


def features(c, seg):
    """What the rule knows before the query: documents, segments, df (typo: the expansions'), estimates."""
    n = seg[c["index"] + ":docs"]
    s = seg[c["index"]]
    df = seg.get((c["index"], "typo", c["query"]), c["df"]) if c["kind"] == "typo" else c["df"]
    visible = max(1, c["visible"])
    est_postings = min(df, 50.0 * n / visible)
    reads = min(visible, 50.0 * n / max(1, df))
    spread = seg.get((c["index"], c["profile"]), c["scopes"] * s)
    seeks = max(c["scopes"], spread * reads / visible)
    return n, s, est_postings, reads, seeks


def lsq(xs, ys):
    """Least squares without intercept for two columns, weighted by 1/y (relative error matters, not absolute)."""
    w = [1.0 / max(y, 200.0) for y in ys]
    a11 = sum(wi * x[0] * x[0] for wi, x in zip(w, xs)); a12 = sum(wi * x[0] * x[1] for wi, x in zip(w, xs)); a22 = sum(wi * x[1] * x[1] for wi, x in zip(w, xs))
    b1 = sum(wi * x[0] * y for wi, x, y in zip(w, xs, ys)); b2 = sum(wi * x[1] * y for wi, x, y in zip(w, xs, ys))
    det = a11 * a22 - a12 * a12
    return (b1 * a22 - b2 * a12) / det, (a11 * b2 - a12 * b1) / det


def fit(rs, directory, index, term_form="dv", passes=None):
    """
    Unit costs of the selection rule from one index's single-term cells, fitted on the exact work counters:
    term form: time ~ c1 * scopes + c2 * postings read; conv: time ~ c1 * seeks + c2 * documents read. The rule
    then applies them to what it can estimate before the query (see features()).
    """
    if passes:
        rs = [r for r in rs if r["pass"] in passes]
    cells = [c for c in worst(rs).values() if c["index"] == index and c["kind"] in ("term", "stem")]
    out = {}
    for form in (term_form, "conv"):
        xs, ys = [], []
        for c in cells:
            if c["form"] != form:
                continue
            xs.append([c["scopes"] if form != "conv" else c["seeks"], c["postings"]])
            ys.append(c["p50_us"])
        k1, k2 = lsq(xs, ys)
        out[form] = (k1, k2)
        print(f"{form}{' (passes ' + ','.join(passes) + ')' if passes else ''}: p50_us ~ {k1:.4f} * {'scopes' if form != 'conv' else 'seeks'} + {k2:.4f} * {'postings' if form != 'conv' else 'documents read'} (cells {len(xs)})")
    return out


def rule(rs, directory, index, constants, term_form="dv", kinds=None, verbose=True):
    """The rule's pick per cell against the fastest of (term form, conv); misses listed with their times."""
    seg = segments(directory)
    cells = worst(rs)
    groups = collections.defaultdict(dict)
    for c in cells.values():
        if c["index"] == index and c["form"] in FORMS and (kinds is None or c["kind"] in kinds):
            groups[(c["profile"], c["query"])][c["form"]] = c
    hit = near = miss = 0
    over_rule = over_best = 0
    worse = []
    lost = []
    for (profile, query), forms in groups.items():
        any_c = next(iter(forms.values()))
        n, s, est_p, est_v, est_seeks = features(any_c, seg)
        t = constants[term_form][0] * any_c["scopes"] + constants[term_form][1] * est_p
        v = constants["conv"][0] * est_seeks + constants["conv"][1] * est_v
        pick = "conv" if v < t else term_form
        cand = {f: forms[f] for f in (term_form, "conv") if f in forms}
        best = min(cand, key=lambda f: cand[f]["p50_us"])
        got, top = cand[pick], cand[best]
        over_rule += got["p99_us"] > 60000
        over_best += top["p99_us"] > 60000
        other = cand["conv" if pick == term_form else term_form] if len(cand) == 2 else got
        if got["p99_us"] > 60000 and other["p99_us"] <= 60000:
            lost.append((profile, query, pick, ms(got["p99_us"]), "other", ms(other["p99_us"])))
        if pick == best:
            hit += 1
        elif got["p50_us"] <= top["p50_us"] * 1.5 or got["p50_us"] - top["p50_us"] < 2000:
            near += 1
        else:
            miss += 1
            worse.append((profile, query, pick, ms(got["p50_us"]), ms(got["p99_us"]), best, ms(top["p50_us"]), ms(top["p99_us"])))
    print(f"{index}: picks the faster form in {hit}, within 1.5x or 2 ms in {near}, slower in {miss} of {hit + near + miss} cells; p99 over 60 ms: {over_rule} with the pick, {over_best} with the faster form")
    if verbose:
        for w in worse:
            print("   ", *w)
        print(f"  the pick's p99 over 60 ms while the other form's is not: {len(lost)} cells")
        for w in lost:
            print("   ", *w)


PROFILES = ["member-100", "member-1000", "heavy-1000", "quiet-1000", "member-20000", "member-100000", "quiet-20000", "quiet-100000", "thin-20000", "thin-100000"]
SHORT = {"dv": "d", "dvn": "n", "bitset": "b", "conv": "c"}


def straddling(rs, index, budget=60000):
    """Cells (profile, query, form) whose passes a and b lie on both sides of the budget at p99."""
    by = collections.defaultdict(dict)
    for r in rs:
        if r["index"] == index and r["pass"] in ("a", "b"):
            by[(r["profile"], r["query"], r["form"])][r["pass"]] = r["p99_us"]
    return {k for k, v in by.items() if len(v) == 2 and min(v.values()) <= budget < max(v.values())}


def matrix(rs, index, queries=None):
    """
    Queries x profiles: the fastest form (by p50, worse pass) and its p50 / p99 in ms. Bold: p99 over 60 ms in both
    passes; '?': one pass over, the other not (undecided against the budget).
    """
    cells = worst(rs)
    undecided = straddling(rs, index)
    g = collections.defaultdict(dict)
    order = []
    for c in cells.values():
        if c["index"] == index and c["form"] in FORMS:
            g[(c["query"], c["profile"])][c["form"]] = c
            if c["query"] not in order:
                order.append(c["query"])
    print("| Sorgu | " + " | ".join(f"`{p}`" for p in PROFILES) + " |")
    print("|---|" + "---|" * len(PROFILES))
    for q in queries or order:
        row = []
        for p in PROFILES:
            f = g[(q, p)]
            b = min(f, key=lambda x: f[x]["p50_us"])
            unsure = (p, q, b) in undecided
            mark = "**" if f[b]["p99_us"] > 60000 and not unsure else ""
            row.append(f"{mark}{SHORT[b]} {ms(f[b]['p50_us'])} / {ms(f[b]['p99_us'])}{' ?' if unsure else ''}{mark}")
        print(f"| `{q}` | " + " | ".join(row) + " |")


def growth(rs, queries, form="dv"):
    """Per profile and query: p50 / p99 at 500M and postings 100M -> 500M of one form."""
    cells = worst(rs)
    print("| Profil | " + " | ".join(f"`{q}`" for q in queries) + " |")
    print("|---|" + "---|" * len(queries))
    for p in PROFILES:
        row = []
        for q in queries:
            a = cells[("f100m", p, q, form)]
            b = cells[("f500m", p, q, form)]
            row.append(f"{ms(b['p50_us'])} / {ms(b['p99_us'])} ({num(a['postings'])} → {num(b['postings'])})")
        print(f"| `{p}` | " + " | ".join(row) + " |")


def forms(rs, index, profiles, queries):
    """Per profile and query: p50 / p99 of every form."""
    cells = worst(rs)
    print("| Profil | Sorgu | " + " | ".join(f"`{f}`" for f in FORMS) + " |")
    print("|---|---|" + "---|" * len(FORMS))
    for p in profiles:
        for q in queries:
            row = []
            for f in FORMS:
                c = cells[(index, p, q, f)]
                row.append(f"{ms(c['p50_us'])} / {ms(c['p99_us'])} ({num(c['postings'])}; {num(c['seeks'])})")
            print(f"| `{p}` | `{q}` | " + " | ".join(row) + " |")


def cold(rs, warm_index="f500m"):
    """First and second run after the cold copy (each cold pass), against the warm p50 of the same cell."""
    cells = worst(rs)
    runs = collections.defaultdict(dict)
    passes = sorted({r["pass"].split("-")[0] for r in rs if r["pass"].startswith("cold")})
    for r in rs:
        if r["pass"].startswith("cold"):
            runs[(r["profile"], r["query"], r["form"])][r["pass"]] = r["p50_us"]
    print("| Profil | Sorgu | Biçim | " + " | ".join(f"{p}: 1. / 2. koşu" for p in passes) + " | Sıcak p50 |")
    print("|---|---|---|" + "---|" * len(passes) + "---|")
    for (profile, query, form), v in runs.items():
        warm = cells.get((warm_index, profile, query, form))
        cols = [f"{ms(v[p + '-1'])} / {ms(v[p + '-2'])}" if p + "-1" in v else "-" for p in passes]
        print(f"| `{profile}` | `{query}` | `{form}` | " + " | ".join(cols) + f" | {ms(warm['p50_us']) if warm else '-'} |")


def gaps(rs, index, gapped, queries=None, budget=60000):
    """
    The conversation form with simulated deletions (index name <index>-gap<share>) against the same form without
    them and against the faster term form (dv, dvn), per cell (worse of the passes): p50 / p99 and documents read.
    Then: of the cells where conv was the fastest form, how many it still wins, and how many go over the budget.
    """
    cells = worst(rs)
    print("| Profil | Sorgu | `conv` | `conv`, silinmiş mesajla | Terim biçimi (`dv`/`dvn`) |")
    print("|---|---|---|---|---|")
    won = kept = over = 0
    for p in PROFILES:
        for q in queries or [c["query"] for c in cells.values() if c["index"] == gapped and c["profile"] == p]:
            g = cells.get((gapped, p, q, "conv"))
            c = cells.get((index, p, q, "conv"))
            if g is None or c is None:
                continue
            terms = [cells[(index, p, q, f)] for f in ("dv", "dvn") if (index, p, q, f) in cells]
            t = min(terms, key=lambda x: x["p50_us"])
            others = [cells[(index, p, q, "bitset")]] if (index, p, q, "bitset") in cells else []
            fastest = min([c, *terms, *others], key=lambda x: x["p50_us"])
            if fastest is c:
                won += 1
                kept += g["p50_us"] < t["p50_us"]
                over += g["p99_us"] > budget
            print(f"| `{p}` | `{q}` | {ms(c['p50_us'])} / {ms(c['p99_us'])} ({num(c['postings'])}) | {ms(g['p50_us'])} / {ms(g['p99_us'])} ({num(g['postings'])}) | `{t['form']}` {ms(t['p50_us'])} / {ms(t['p99_us'])} |")
    print(f"conv fastest without deletions: {won} cells; with them still faster than the term form: {kept}; p99 over {budget // 1000} ms: {over}")


def best(rs, index, budget=60000):
    cells = worst(rs)
    g = collections.defaultdict(dict)
    for c in cells.values():
        if c["index"] == index and c["form"] in FORMS:
            g[(c["profile"], c["query"])][c["form"]] = c
    wins = collections.Counter()
    for (profile, query), forms in sorted(g.items()):
        b = min(forms, key=lambda f: forms[f]["p50_us"])
        wins[b] += 1
        if forms[b]["p99_us"] > budget:
            print(f"| `{profile}` | `{query}` | `{b}` {ms(forms[b]['p50_us'])} / {ms(forms[b]['p99_us'])} | " + ", ".join(f"`{f}` {ms(forms[f]['p50_us'])}" for f in FORMS if f in forms) + " |")
    print(dict(wins))


def table(rs, index, queries, forms, profiles=None):
    cells = worst(rs)
    print("| Profil | Sorgu | " + " | ".join(f"`{f}`" for f in forms) + " |")
    print("|---|---|" + "---|" * len(forms))
    seen = []
    for c in cells.values():
        if c["index"] != index or c["query"] not in queries:
            continue
        key = (c["profile"], c["query"])
        if key in seen or (profiles and c["profile"] not in profiles):
            continue
        seen.append(key)
    seen.sort(key=lambda k: (k[0], queries.index(k[1])))
    for profile, query in seen:
        out = []
        for f in forms:
            c = cells.get((index, profile, query, f))
            out.append("-" if c is None else f"{ms(c['p50_us'])} / {ms(c['p99_us'])} ({num(c['postings'])})")
        print(f"| `{profile}` | `{query}` | " + " | ".join(out) + " |")


def load_summary(load_csv, logs_dir, out_path):
    """Per run (a pinned log: first line start, last line exit): load of the machine while it ran."""
    import datetime as dt
    samples = []
    with open(load_csv, encoding="ascii") as f:
        for r in csv.DictReader(f):
            samples.append((dt.datetime.strptime(r["utc"], "%Y-%m-%dT%H:%M:%SZ"), r))
    lines = ["run\tstart_utc\tend_utc\tsamples\tset_cpu_median\tothers_cpu_median\tothers_cpu_max\tbuild_test_median\tbuild_test_max\trest_median\tfree_gb_min"]
    for path in sorted(glob.glob(os.path.join(logs_dir, "*.log"))):
        with open(path, encoding="utf-8-sig") as f:
            text = f.read().splitlines()
        if not text or "affinity" not in text[0] or not text[-1].startswith("# exit"):
            continue
        start = dt.datetime.fromisoformat(text[0].split()[1][:19])
        end = dt.datetime.fromisoformat(text[-1].split(" at ")[1][:19])
        inside = [r for t, r in samples if start <= t <= end]
        if not inside:
            continue

        def col(name):
            return sorted(min(100.0, float(r[name])) for r in inside)  # single samples of the process counter can exceed the machine

        def med(v):
            return v[len(v) // 2]

        lines.append("\t".join([os.path.basename(path)[:-4], start.isoformat(), end.isoformat(), str(len(inside)),
                                f"{med(col('set')):.0f}", f"{med(col('others_set')):.0f}", f"{max(col('others_set')):.0f}",
                                f"{med(col('build_test')):.1f}", f"{max(col('build_test')):.1f}", f"{med(col('rest')):.1f}", f"{min(col('free_gb')):.1f}"]))
    with open(out_path, "w", encoding="utf-8") as f:
        f.write("# machine load per run (scripts/sample-load.ps1, every 15 s): CPU % of the measurement's set (20-31), of the other\n")
        f.write("# processors, and the machine share of other work's build/test processes and of everything else; minimum free memory\n")
        f.write("\n".join(lines) + "\n")
    print("\n".join(lines))


def live(path):
    """Latency per phase (all queries; and split by whether a merge of 50 MB or more ran when the query started)."""
    recs = []
    with open(path, encoding="utf-8") as f:
        header = None
        for line in f:
            if line.startswith("#"):
                continue
            parts = line.rstrip("\n").split("\t")
            if header is None:
                header = parts
                continue
            recs.append(dict(zip(header, parts)))

    def pct(v, q):
        v = sorted(v)
        return v[min(len(v) - 1, max(0, math.ceil(q * len(v)) - 1))]

    print("| Faz | Sorgu | p50 | p99 | en kötü | > 60 ms |")
    print("|---|---|---|---|---|---|")
    warm = [float(r["latency_us"]) for r in recs if float(r["due_s"]) < 20]
    print(f"| ilk 20 sn (ısınma) | {len(warm)} | {ms(pct(warm, 0.5))} | {ms(pct(warm, 0.99))} | {ms(max(warm))} | {sum(1 for x in warm if x > 60000)} |")
    recs = [r for r in recs if float(r["due_s"]) >= 20]
    for phase in ["quiet", "feed", "burst", "feed2"]:
        for label, sel in [("hepsi", lambda r: True), ("50 MB+ birleştirme sürerken", lambda r: float(r["merging_mb"]) >= 50)]:
            v = [float(r["latency_us"]) for r in recs if r["phase"] == phase and sel(r)]
            if not v:
                continue
            over = sum(1 for x in v if x > 60000)
            print(f"| {phase} | {label}: {len(v)} | {ms(pct(v, 0.5))} | {ms(pct(v, 0.99))} | {ms(max(v))} | {over} |")


if __name__ == "__main__":
    d, cmd = sys.argv[1], sys.argv[2]
    data = rows(d)
    if cmd == "check":
        check(data)
    elif cmd == "fit":
        # fit <index> [term form] [passes, e.g. a or a,b; default all]
        fit(data, d, sys.argv[3], sys.argv[4] if len(sys.argv) > 4 else "dv", sys.argv[5].split(",") if len(sys.argv) > 5 else None)
    elif cmd == "rule":
        form = sys.argv[5] if len(sys.argv) > 5 else "dv"
        constants = fit(data, d, sys.argv[3], form)
        if len(sys.argv) > 9:
            constants = {form: (float(sys.argv[6]), float(sys.argv[7])), "conv": (float(sys.argv[8]), float(sys.argv[9]))}
            print("using the given constants", constants)
        rule(data, d, sys.argv[4], constants, form, None)
        rule(data, d, sys.argv[4], constants, form, ("term", "stem"), False)
    elif cmd == "load":
        load_summary(sys.argv[3], sys.argv[4], sys.argv[5])
    elif cmd == "matrix":
        matrix(data, sys.argv[3])
    elif cmd == "growth":
        growth(data, sys.argv[3].split(","), sys.argv[4] if len(sys.argv) > 4 else "dv")
    elif cmd == "forms":
        forms(data, sys.argv[3], sys.argv[4].split(","), sys.argv[5].split(","))
    elif cmd == "live":
        live(sys.argv[3])
    elif cmd == "cold":
        cold(data)
    elif cmd == "spread":
        spread(data, sys.argv[3])
    elif cmd == "gaps":
        gaps(data, sys.argv[3], sys.argv[4], sys.argv[5].split(",") if len(sys.argv) > 5 else None)
    elif cmd == "best":
        best(data, sys.argv[3])
    elif cmd == "table":
        table(data, sys.argv[3], sys.argv[4].split(","), sys.argv[5].split(","), sys.argv[6].split(",") if len(sys.argv) > 6 else None)
