"""Weighted strategy comparison: expected cost = sum over categories of share(category) x cost(category, strategy).

Inputs (any of):
  --shares FILE        CSV with columns category,share[,duration_share]. category may carry modifiers, e.g.
                       NPC-ENTITY+INC+CHAIN. STATELESS = requests that touch no stored data ($versions, $validate,
                       /metadata): multiple 1.0 under every strategy.
  --patterns FILE ...  query-study patterns.csv files (category, modifiers, frequency_signal). Numeric frequency
                       signals are counts; text signals use the heuristic weights in TEXT_FREQ.
  --durations FILE     CSV of per-category total duration (category,duration columns), used for duration weighting.

Outputs, per strategy and shard count N, multiples of the single-database baseline:
  p50, p99, p99_hedged  request-weighted mean of the per-category multiples (a weighted average of per-category
                        percentiles, not a percentile of the mixture)
  *_dur                 the same weighted by baseline duration: the ratio of total request-time, i.e. what
                        happens to aggregate latency
  compute               shard work / baseline work, weighted by baseline work (duration if available)
  hot_shard             PC as built sends every reference-type search to shard 0: peak-shard load / mean-shard load
Then the break-even NPC share at which G (or G+) matches each PC variant, holding the neutral share fixed.
"""
from __future__ import annotations

import argparse
import csv
import os
import re
import sys
from collections import defaultdict

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import cost_model as cm  # noqa: E402

MOD_MAP = {"_include": "INC", "_revinclude": "REVINC", "chain": "CHAIN", "_has": "CHAIN", "_sort": "SORT",
           "_total": "TOTAL"}
# Categories whose plan ignores modifiers (the modifier is inherent or irrelevant).
NO_MODS = {"PC-INCLUDE", "PC-EVERYTHING", "ID-READ", "ID-WRITE", "PC-WRITE-BUNDLE", "NPC-MULTI-WRITE", "NPC-BULK"}
TEXT_FREQ = [  # (regex, weight) for non-numeric frequency signals; first match wins
    (r"poll|continuous", 100), (r"per-request", 50), (r"chart-open|per-app-session|per-member-session", 20),
    (r"encounter|order|med-pass|session|booking|claim|task|question|directory-search", 10),
    (r"per-day|shift|registration|new-member|per-provider", 3), (r"ad-hoc|nightly|batch|export", 1),
    (r"week", 0.5), (r"month", 0.1), (r"annual|year", 0.01),
]
METRICS = ["p50", "p99", "p99_hedged", "compute"]
SAMPLES_LIVE = 10000


def text_weight(sig: str) -> float:
    s = (sig or "").strip()
    try:
        return float(s)
    except ValueError:
        pass
    m = re.search(r"pct-of-calls\s*([\d.]+)%", s)
    if m:
        return float(m.group(1))
    for rx, w in TEXT_FREQ:
        if re.search(rx, s, re.I):
            return w
    return 2.0


def canon(cat: str, mods) -> str:
    cat = cat.strip()
    if cat in NO_MODS or cat == "STATELESS":
        return cat
    ms = sorted({m for m in mods if m}, key=cm.MODIFIERS.index)
    return cat + "".join("+" + m for m in ms)


def read_shares(path: str):
    req, dur = defaultdict(float), defaultdict(float)
    with open(path, encoding="utf-8") as f:
        for r in csv.DictReader(f):
            c, mods = cm.parse_category(r["category"])
            k = canon(c, mods)
            req[k] += float(r["share"])
            if r.get("duration_share"):
                dur[c if c in cm.BUCKET or c == "STATELESS" else k] += float(r["duration_share"])
    return req, dur


def read_patterns(paths):
    req = defaultdict(float)
    for p in paths:
        with open(p, encoding="utf-8") as f:
            for r in csv.DictReader(f):
                c = (r.get("category") or "").strip()
                if "stateless" in (r.get("notes") or "").lower() or r.get("interaction") == "stateless":
                    c = "STATELESS"
                elif c not in cm.BUCKET:
                    continue  # UNKNOWN, EXCLUDED
                mods = [MOD_MAP.get(m.strip()) for m in (r.get("modifiers") or "").split(";")]
                req[canon(c, mods)] += text_weight(r.get("frequency_signal"))
    return req


def read_durations(path: str):
    dur = defaultdict(float)
    with open(path, encoding="utf-8") as f:
        for r in csv.DictReader(f):
            c = r["category"].replace("(inferred)", "").strip()
            if r.get("family") == "stateless":
                c = "STATELESS"
            elif c not in cm.BUCKET:
                continue
            dur[c] += float(r["duration_ms"] or 0)
    return dur


# ----------------------------------------------------------------------------------------------------------------------
# Model lookup
# ----------------------------------------------------------------------------------------------------------------------
class Model:
    def __init__(self):
        self.rows = {}
        self.cache_path = os.path.join(HERE, "model_variants_cache.csv")
        for path in (os.path.join(HERE, "model_long.csv"), self.cache_path):
            if os.path.exists(path):
                with open(path, encoding="utf-8") as f:
                    for r in csv.DictReader(f):
                        self.rows[(r["category"], r["strategy"], int(r["N"]))] = r
        self.new = []

    def get(self, code: str, strategy: str, n: int) -> dict:
        if code == "STATELESS":
            return dict(p50=1.0, p99=1.0, p99_hedged=1.0, compute=1.0)
        k = (code, strategy, n)
        if k not in self.rows:
            cat, mods = cm.parse_category(code)
            cm.P["samples"] = SAMPLES_LIVE
            r = cm.model_row(cat, strategy, n, mods)
            self.rows[k] = {f: r[f] for f in cm.LONG_FIELDS}
            self.new.append(self.rows[k])
        r = self.rows[k]
        return {m: float(r[m]) for m in METRICS}

    def save(self):
        if not self.new:
            return
        exists = os.path.exists(self.cache_path)
        with open(self.cache_path, "a", newline="", encoding="utf-8") as f:
            w = csv.DictWriter(f, fieldnames=cm.LONG_FIELDS)
            if not exists:
                w.writeheader()
            w.writerows(self.new)


_BW = {}


def base_work(code: str) -> float:
    """Expected baseline work of one request (model units), used to weight compute when durations are absent."""
    if code == "STATELESS":
        return 0.0
    if code not in _BW:
        cat, mods = cm.parse_category(code)
        plan = cm.baseline_plan(cat, mods)
        _BW[code] = sum(p * sum(s.width * s.depth * (s.work if s.work is not None else s.cost) for s in st)
                        for p, st in plan.branches)
    return _BW[code]


def bucket_of(code: str) -> str:
    c = cm.parse_category(code)[0]
    return "NEUTRAL" if c == "STATELESS" else cm.BUCKET[c]


# ----------------------------------------------------------------------------------------------------------------------
# Aggregation
# ----------------------------------------------------------------------------------------------------------------------
def category_costs(model: Model, req: dict, strategy: str, n: int) -> dict:
    """Per base category: request-weighted mix of its variants. Returns {cat: {metric: value, 'bw': base work}}."""
    acc = defaultdict(lambda: defaultdict(float))
    for code, w in req.items():
        if w <= 0:
            continue
        cat = cm.parse_category(code)[0]
        r = model.get(code, strategy, n)
        bw = base_work(code)
        a = acc[cat]
        a["w"] += w
        for m in ("p50", "p99", "p99_hedged"):
            a[m] += w * r[m]
        a["bw"] += w * bw
        a["cw"] += w * bw * r["compute"]
    out = {}
    for cat, a in acc.items():
        out[cat] = {m: a[m] / a["w"] for m in ("p50", "p99", "p99_hedged")}
        out[cat]["compute"] = a["cw"] / a["bw"] if a["bw"] > 0 else 1.0
        out[cat]["bw"] = a["bw"] / a["w"]  # mean base work per request
    return out


def aggregate(cc: dict, req_by_cat: dict, dur_by_cat: dict | None, include_stateless: bool) -> dict:
    cats = [c for c in cc if include_stateless or c != "STATELESS"]
    wr = {c: req_by_cat.get(c, 0.0) for c in cats}
    tr = sum(wr.values())
    out = {}
    for m in ("p50", "p99", "p99_hedged"):
        out[m] = sum(wr[c] * cc[c][m] for c in cats) / tr
    if dur_by_cat:
        wd = {c: dur_by_cat.get(c, 0.0) for c in cats}
        td = sum(wd.values())
        for m in ("p50", "p99", "p99_hedged"):
            out[m + "_dur"] = sum(wd[c] * cc[c][m] for c in cats) / td
        out["compute"] = sum(wd[c] * cc[c]["compute"] for c in cats if c != "STATELESS") / \
            sum(wd[c] for c in cats if c != "STATELESS")
    else:
        bw = {c: wr[c] * cc[c]["bw"] for c in cats}
        out["compute"] = sum(bw[c] * cc[c]["compute"] for c in cats) / sum(bw.values())
    return out


def hot_shard(cc: dict, req_by_cat: dict, strategy: str, n: int) -> float:
    """PC/PC-seq: NPC-REF runs on catalog shard 0. Peak-shard load / mean-shard load."""
    if strategy not in ("PC", "PC-seq") or "NPC-REF" not in cc:
        return 1.0
    tot = sum(req_by_cat.get(c, 0) * cc[c]["bw"] * cc[c]["compute"] for c in cc if c != "STATELESS")
    ref = req_by_cat.get("NPC-REF", 0) * cc["NPC-REF"]["bw"] * cc["NPC-REF"]["compute"]
    f = ref / tot if tot else 0.0
    return f * n + (1 - f)


def break_even(cc_by_s: dict, req_by_cat: dict, dur_by_cat: dict | None, metric: str, a: str, b: str,
               n0: float, weight: str = "req") -> str:
    """NPC share x (of all non-stateless requests, neutral fixed at n0) where strategy b (G/G+) matches a (PC*).
    Bucket composition is taken from the mix. Returns a description."""
    def bucket_mix(cc):
        res = {}
        src = dur_by_cat if weight == "dur" else req_by_cat
        for bk in ("PC", "NEUTRAL", "NPC"):
            cats = [c for c in cc if c != "STATELESS" and cm.BUCKET[c] == bk and src.get(c, 0) > 0]
            if metric == "compute":
                if weight == "dur":
                    den = sum(src[c] for c in cats)
                    num = sum(src[c] * cc[c]["compute"] for c in cats)
                else:
                    den = sum(src[c] * cc[c]["bw"] for c in cats)
                    num = sum(src[c] * cc[c]["bw"] * cc[c]["compute"] for c in cats)
                res[bk] = (num, den, sum(src[c] for c in cats))
            else:
                w = sum(src[c] for c in cats)
                res[bk] = (sum(src[c] * cc[c][metric] for c in cats), w, w)
        return res

    ma, mb = bucket_mix(cc_by_s[a]), bucket_mix(cc_by_s[b])

    def cost(mix, x):
        shares = {"NEUTRAL": n0, "NPC": x, "PC": 1 - n0 - x}
        num = den = 0.0
        for bk, (s_num, s_den, s_w) in mix.items():
            if s_w <= 0:
                continue
            # per-request average within the bucket, scaled to the bucket's share
            num += shares[bk] * s_num / s_w
            den += shares[bk] * s_den / s_w
        return num / den

    xs = [i / 1000 * (1 - n0) for i in range(1001)]
    d = [cost(mb, x) - cost(ma, x) for x in xs]  # >0: b worse
    if all(v > 0 for v in d):
        return f"{a} better at every NPC share (gap {min(d):+.2f}..{max(d):+.2f})"
    if all(v <= 0 for v in d):
        return f"{b} no worse at every NPC share"
    for i in range(1, len(d)):
        if (d[i - 1] > 0) != (d[i] > 0):
            x = xs[i]
            who = b if d[i] <= 0 else a
            return f"{who} better above NPC share {x:.2f} (= {x / (1 - n0):.2f} of PC+NPC)"
    return "?"


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--shares")
    ap.add_argument("--patterns", nargs="*")
    ap.add_argument("--durations")
    ap.add_argument("--stateless", choices=["exclude", "include"], default="exclude")
    ap.add_argument("--n0", type=float, default=None, help="neutral share held fixed in break-even (default: mix's)")
    ap.add_argument("--strategies", default=",".join(cm.STRATEGIES))
    ap.add_argument("--ns", default=",".join(map(str, cm.NS)))
    ap.add_argument("--out", help="write the aggregate table to this CSV")
    args = ap.parse_args(argv)

    req, dur = defaultdict(float), {}
    if args.shares:
        r, d = read_shares(args.shares)
        for k, v in r.items():
            req[k] += v
        dur = d or {}
    if args.patterns:
        for k, v in read_patterns(args.patterns).items():
            req[k] += v
    if args.durations:
        dur = read_durations(args.durations)
    if not req:
        ap.error("give --shares and/or --patterns")
    inc_sl = args.stateless == "include"
    if not inc_sl:
        req.pop("STATELESS", None)
        dur.pop("STATELESS", None)
    tot = sum(req.values())
    req = {k: v / tot for k, v in req.items()}

    req_by_cat = defaultdict(float)
    for code, w in req.items():
        req_by_cat[cm.parse_category(code)[0]] += w
    bshare = defaultdict(float)
    for c, w in req_by_cat.items():
        bshare[bucket_of(c)] += w
    print("Mix (request share by bucket): " + ", ".join(f"{b} {bshare[b]:.3f}" for b in ("PC", "NEUTRAL", "NPC")))
    if dur:
        td = sum(dur.values())
        dshare = defaultdict(float)
        for c, v in dur.items():
            dshare[bucket_of(c)] += v / td
        print("Mix (duration share by bucket): " + ", ".join(f"{b} {dshare[b]:.3f}" for b in ("PC", "NEUTRAL", "NPC")))
    print("Top categories: " + ", ".join(f"{c} {w:.3f}" for c, w in sorted(req_by_cat.items(), key=lambda x: -x[1])[:8]))

    model = Model()
    strategies = args.strategies.split(",")
    ns = [int(x) for x in args.ns.split(",")]
    table = []
    ccs = {}
    for n in ns:
        for s in strategies:
            cc = category_costs(model, req, s, n)
            ccs[(s, n)] = cc
            agg = aggregate(cc, req_by_cat, dur or None, inc_sl)
            agg.update(strategy=s, N=n, hot_shard=round(hot_shard(cc, req_by_cat, s, n), 2))
            table.append(agg)
    model.save()

    cols = ["N", "strategy", "p50", "p99", "p99_hedged"] + (["p50_dur", "p99_dur", "p99_hedged_dur"] if dur else []) \
        + ["compute", "hot_shard"]
    print("\nWeighted multiples of the single-database baseline (lower is better)")
    print(" ".join(f"{c:>14s}" for c in cols))
    for r in table:
        print(" ".join(f"{r[c]:>14.2f}" if isinstance(r[c], float) else f"{str(r[c]):>14s}" for c in cols))
    if args.out:
        with open(args.out, "w", newline="", encoding="utf-8") as f:
            w = csv.DictWriter(f, fieldnames=cols)
            w.writeheader()
            for r in table:
                w.writerow({c: (round(r[c], 3) if isinstance(r[c], float) else r[c]) for c in cols})

    n0 = bshare["NEUTRAL"] if args.n0 is None else args.n0
    print(f"\nBreak-even NPC share (neutral held at {n0:.2f}; within-bucket mix as given; request-weighted)")
    pcs = [s for s in strategies if s.startswith("PC")]
    gs = [s for s in strategies if s.startswith("G")]
    for n in ns:
        cc_by_s = {s: ccs[(s, n)] for s in strategies}
        for a in pcs:
            for b in gs:
                for m in METRICS:
                    print(f"  N={n:<4d} {a:7s} vs {b:3s} {m:11s}: "
                          + break_even(cc_by_s, req_by_cat, dur, m, a, b, n0))
    if dur:
        n0d = dshare["NEUTRAL"] if args.n0 is None else args.n0
        print(f"\nBreak-even, duration-weighted (x = NPC share of baseline time; neutral held at {n0d:.2f})")
        for n in ns:
            cc_by_s = {s: ccs[(s, n)] for s in strategies}
            for a in pcs:
                for b in gs:
                    for m in METRICS:
                        print(f"  N={n:<4d} {a:7s} vs {b:3s} {m:11s}: "
                              + break_even(cc_by_s, req_by_cat, dur, m, a, b, n0d, weight="dur"))


if __name__ == "__main__":
    main()
