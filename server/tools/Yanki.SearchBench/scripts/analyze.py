"""Tables of docs/m3-measurements.md section 2 from the committed result files (results/*.tsv).

Usage: python analyze.py <results dir> <command>
Commands: cells (worst of passes per cell), check (fingerprints across forms and passes), fit (selection rule
constants from the fitting index), rule (rule picks vs. best form per cell), live (latency per phase).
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


def check(rs):
    sig = {}
    bad = 0
    total = 0
    for r in rs:
        key = (r["index"], r["profile"], r["query"])
        if r["form"] == "ref":
            sig.setdefault(key, r["result"])
    for r in rs:
        key = (r["index"], r["profile"], r["query"])
        total += 1
        if r["check"] != "ok" or (key in sig and r["result"] != sig[key]):
            bad += 1
            print("MISMATCH", r["file"], key, r["form"], r["result"], sig.get(key))
    moved = sum(1 for c in worst(rs).values() if len(c["postings_all"]) > 1)
    print(f"rows {total}, mismatches {bad}, cells whose postings differ between passes {moved}")


def segments(directory):
    seg = {}
    for path in glob.glob(os.path.join(directory, "q-*.tsv")):
        with open(path, encoding="utf-8") as f:
            first = f.readline()
        # "# <utc> index <name>: <docs> docs (...), <n> segments; ..."
        name = first.split(" index ")[1].split(":")[0]
        seg[name] = int(first.split(" segments")[0].split(", ")[-1])
        docs = int(first.split(": ")[1].split(" docs")[0].replace(",", ""))
        seg[name + ":docs"] = docs
    return seg


def features(c, seg):
    n = seg[c["index"] + ":docs"]
    s = seg[c["index"]]
    est_postings = min(c["df"], 50.0 * n / max(1, c["visible"]))
    return n, s, est_postings


def fit(rs, directory, index):
    """Least squares (no intercept) of p50 on the work estimates the rule can know before the query."""
    seg = segments(directory)
    cells = [c for c in worst(rs).values() if c["index"] == index and c["kind"] in ("term", "stem")]
    for form, cols in [("dvn", ["scopes", "est"]), ("dv", ["scopes", "est"]), ("conv", ["seekest", "visible"])]:
        xs, ys = [], []
        for c in cells:
            if c["form"] != form:
                continue
            n, s, est = features(c, seg)
            vec = {"scopes": c["scopes"], "est": est, "seekest": c["scopes"] * s, "visible": c["visible"]}
            xs.append([vec[k] for k in cols])
            ys.append(c["p50_us"])
        # normal equations for two columns
        a11 = sum(x[0] * x[0] for x in xs); a12 = sum(x[0] * x[1] for x in xs); a22 = sum(x[1] * x[1] for x in xs)
        b1 = sum(x[0] * y for x, y in zip(xs, ys)); b2 = sum(x[1] * y for x, y in zip(xs, ys))
        det = a11 * a22 - a12 * a12
        k1 = (b1 * a22 - b2 * a12) / det
        k2 = (a11 * b2 - a12 * b1) / det
        print(f"{form}: p50_us ~ {k1:.4f} * {cols[0]} + {k2:.4f} * {cols[1]} (cells {len(xs)})")


def rule(rs, directory, index, c_scope, c_post, c_seek, c_vis, term_form="dvn"):
    seg = segments(directory)
    cells = worst(rs)
    groups = collections.defaultdict(dict)
    for c in cells.values():
        if c["index"] == index and c["form"] in FORMS:
            groups[(c["profile"], c["query"])][c["form"]] = c
    hit = near = miss = 0
    worse = []
    for (profile, query), forms in groups.items():
        any_c = next(iter(forms.values()))
        n, s, est = features(any_c, seg)
        term = c_scope * any_c["scopes"] + c_post * est
        conv = c_seek * any_c["scopes"] * s + c_vis * any_c["visible"]
        pick = "conv" if conv < term else term_form
        cand = {f: forms[f]["p50_us"] for f in (term_form, "conv", "bitset") if f in forms}
        best = min(cand, key=cand.get)
        got = cand[pick]
        if pick == best:
            hit += 1
        elif got <= cand[best] * 1.5 or got - cand[best] < 2000:
            near += 1
        else:
            miss += 1
            worse.append((profile, query, pick, ms(got), best, ms(cand[best])))
    print(f"{index}: rule picks the fastest in {hit}, within 1.5x or 2 ms in {near}, worse in {miss} of {hit + near + miss} cells")
    for w in worse:
        print("  ", *w)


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


if __name__ == "__main__":
    d, cmd = sys.argv[1], sys.argv[2]
    data = rows(d)
    if cmd == "check":
        check(data)
    elif cmd == "fit":
        fit(data, d, sys.argv[3])
    elif cmd == "rule":
        rule(data, d, sys.argv[3], *map(float, sys.argv[4:8]))
    elif cmd == "table":
        table(data, sys.argv[3], sys.argv[4].split(","), sys.argv[5].split(","), sys.argv[6].split(",") if len(sys.argv) > 6 else None)
