"""Per-category latency and compute model: patient-centric (ADR 2611) vs. generic sharding.

Every request is a plan of sequential *stages*. A stage sends `width` parallel shard calls, each `depth` calls deep
(sequential on that shard), and waits for the slowest. Latency of one call = cost x exp(sigma (sqrt(r) Z0 + sqrt(1-r) Zi)):
a lognormal with a per-request common factor Z0 (coordinator, network, shared load) and an independent per-shard factor.
So a stage's latency is a max of `width` draws, which is the F^N tail model of ADR 2611, damped by correlation r.

All latencies are reported as multiples of the single-database baseline for the same request (its own one-call plan),
at the same percentile. Compute is shard work per request divided by the baseline's work.

Run `python cost_model.py` to write model.csv (one row per category x strategy) and model_long.csv (every N, every
modifier variant). `compare.py` imports this module.
"""

from __future__ import annotations

import csv
import math
import os
from dataclasses import dataclass, field

import numpy as np

# ----------------------------------------------------------------------------------------------------------------------
# Parameters. Units: 1.0 = one indexed search call on the single database, about 20 ms. Stated assumptions; see ..\README.md.
# ----------------------------------------------------------------------------------------------------------------------
P = dict(
    sigma=0.6,           # lognormal sigma of one call; p99/p50 = exp(2.326 sigma) = 4.0x for one call
    corr=0.3,            # share of log-variance common to all calls of one request (damps the max-of-N tail)
    hop=0.10,            # per sequential round trip: network, dispatch, connection (about 2 ms)
    fix=0.25,            # per search call: parse, compile/plan lookup, connection (paid on every shard of a broadcast)
    work=0.75,           # per search call: index work to produce one page on the single database
    smin=0.30,           # floor on a shard's share of that work (an index seek costs something even with 0 rows)
    key=0.30,            # key operation: read by id, locator, compartment pointer, reference targets
    req=0.30,            # fixed per-request app time (HTTP, auth, MediatR, serialization); same for every strategy.
                         # Production reads by id spend most of their end-to-end time here, not in the SQL seek
    merge_per_krow=0.10, # coordinator cost per 1000 rows streamed in (over-fetch); 2 us/row
    c_base=80,           # vCores of the baseline database (HS_Gen5_80)
    c_shard=8,           # vCores per shard (HS_Gen5_8 in the spike)
    hedge_q=0.95,        # hedged requests: re-send a read call to a readable secondary after its own p95
    stall_p=0.01,        # per call: chance of a stall (GC, IO, log flush, recompile, failover blip)
    stall_mult=5.0,      # median extra latency of a stall, as a multiple of the call's cost (lognormal, sigma 0.5)
    wait=0.0,            # mean queue wait per shard call (exponential); 0 = provisioned for latency (latency-first)
    wait_base=0.0,       # mean queue wait per call on the single database
    hot_wait=0.0,        # mean queue wait on the hottest shard (skew); a stage touching w of N shards hits it w.p. w/N
    ptr_penalty=1.0,     # extra cost multiplier on secondary-patient pointer paths (1 = structural only; see ..\README.md)
    samples=40000,
    seed=2611,
)

REGIMES = {
    # Latency-first: every shard sized so the hottest runs well below saturation; queueing negligible. Default.
    "provisioned": dict(wait=0.0, wait_base=0.0, hot_wait=0.0, ptr_penalty=1.0),
    # 10-shard spike at c32, equal vCores: both systems queue; shards about 20% more than the baseline; no skew.
    "spike-c32": dict(wait=2.4, wait_base=2.0, hot_wait=0.0, ptr_penalty=1.0),
    # As spike-c32 plus the measured skew: hottest shard at 94-100% CPU (mean 59-96%).
    "spike-c32-skew": dict(wait=2.4, wait_base=2.0, hot_wait=12.0, ptr_penalty=1.0),
}

STRATEGIES = ["PC-seq", "PC", "PC-opt", "G", "G+"]
STRATEGY_NAMES = {
    "PC-seq": "Patient-centric as measured (5bf6907b3): sequential cross-shard include completion + probe",
    "PC": "Patient-centric as built (2423b5844): parallel include completion",
    "PC-opt": "PC + proposed, not built: speculative pointer read, encounter routing, identifier index, "
              "reference reads from the local replica, coordinator-parsed forward references",
    "G": "Generic hash by (type, id); no replication, no locator",
    "G+": "G + eventually consistent global secondary index (GSI) on patient references (+ identifier GSI)",
}
NS = [10, 50, 200]

CATEGORIES = [
    ("PC-SEARCH", "PC"), ("PC-ENCOUNTER", "PC"), ("PC-INCLUDE", "PC"), ("PC-EVERYTHING", "PC"),
    ("PC-WRITE-BUNDLE", "PC"), ("ID-READ", "NEUTRAL"), ("ID-WRITE", "NEUTRAL"), ("NPC-COHORT", "NPC"),
    ("NPC-ENTITY", "NPC"), ("NPC-IDENT", "NPC"), ("NPC-REF", "NPC"), ("NPC-SYNC", "NPC"), ("NPC-SCAN", "NPC"),
    ("NPC-BULK", "NPC"), ("NPC-MULTI-WRITE", "NPC"),
]
BUCKET = dict(CATEGORIES)
MODIFIERS = ["INC", "REVINC", "CHAIN", "SORT", "TOTAL"]

# Query shape per category: M = total matching rows, page = _count. Chosen as typical values; see ..\README.md.
SHAPE = {
    "PC-SEARCH": dict(M=100, page=50),
    "PC-ENCOUNTER": dict(M=50, page=50),
    "PC-INCLUDE": dict(M=30, page=50),
    "PC-EVERYTHING": dict(M=2000, page=100),
    "NPC-COHORT": dict(M=1e5, page=50),
    "NPC-ENTITY": dict(M=30, page=50),
    "NPC-IDENT": dict(M=1, page=50, work=0.15),  # single-DB identifier seek costs about the same as a read by id
    "NPC-REF": dict(M=20, page=50),
    "NPC-SYNC": dict(M=1e4, page=100),
    "NPC-SCAN": dict(M=1e9, page=100),
}

PTR_P = 0.05        # share of typed patient searches whose type has secondary-patient pointers (Coverage, RelatedPerson, ...)
PTR_K = 2           # extra pointer shards when it does
EV_PTR_P = 0.6      # $everything is untyped: share of patients with any pointer (pointer fan-out p50 = 5)
EV_PTR_K = 3
LOC_MISS = 0.67     # reads by id that need a locator hop under PC: telemetry share of ID-READ on compartment types
                    # (no locator cache in the coordinator as built)
LOC_WRITE = 0.82    # writes by id on compartment types (telemetry): locator read (update) or reservation (create)
PC_OPT_LOC = 0.5    # PC-opt: share of those still needing the locator after bucket-prefixed server-assigned ids
                    # (ADR 2611 optional optimization) and an id->shard cache fed by search results and writes
ENC_LOC_MISS = 0.5
REF_WRITE = 0.05    # share of single writes that are reference types (replicated to every shard under PC)
COND_WRITE = 0.10   # share of single writes that are conditional (search first; broadcasts unless patient-scoped)
BUNDLE_K = 13       # entries in a single-patient bundle (telemetry bundle_mix: request-weighted mean ~13)
BUNDLE_TXN = 0.14   # share of single-patient bundles that are transactions (telemetry: 86% are batches)
BUNDLE_COND_P = 0.3 # share of single-patient bundles with conditional entries (one extra search round)
MULTI_B = 50        # entries in a multi-patient bundle (telemetry: 11-50 and 51+ bands dominate)
MULTI_TXN = 0.3     # share of multi-patient bundles that are transactions (telemetry ~0.35)
ENLIST = 0.5        # per extra participant, sequential: open, enlist, promote (about 10 ms warm)
TWO_PC = 0.5        # per 2PC phase per participant
IDENT_INDEXED = 0.99  # share of NPC-IDENT an identifier index answers (telemetry: 99% are identifier=system|value)
IDENT_PATIENT = 0.23  # ... of which Patient?identifier (the only type ADR 2611's proposed index covers); rest is
                      # Claim/Procedure/EOB/... dedup-before-upsert lookups
INC_T = 50          # include targets per page
PROBE_P = 0.15      # parallel include: chance a probe round is still needed (capacity exactly filled)
CHAIN_LOCAL = 0.7   # PC: share of chains whose hop target is co-located or replicated (local join)
FWD_LOCATOR = 0.5   # share of forward-include targets that are compartment resources (need a locator under PC)
PC_INC_REV = 0.4    # share of PC-INCLUDE that are _revinclude (rest _include)
REV_TO_PATIENT = 0.7  # share of NPC _revinclude whose matches are Patients (routable through pointers / GSI)
GPLUS_REV_PATIENT = 0.5  # share of PC-INCLUDE reverse includes whose target is the patient itself (GSI-able)


def distinct(r: float, n: int) -> float:
    """Expected number of distinct shards holding r rows hashed uniformly over n shards."""
    if r <= 0:
        return 0.0
    return n * (1.0 - (1.0 - 1.0 / n) ** r)


@dataclass
class Stage:
    width: float = 1        # parallel shard calls; fractional widths are rounded per sample to keep the mean
    cost: float = 1.0       # median service time of one call
    depth: int = 1          # sequential calls on each shard (each pays a hop)
    rows: float = 0         # rows streamed to the coordinator (merge cost)
    kind: str = "read"      # read (hedgeable) or write
    sigma: float | None = None
    label: str = ""
    work: float | None = None  # shard work of one call when it differs from its service time (parallel scans)
    ptr: bool = False       # secondary-patient pointer path (scaled by ptr_penalty)


@dataclass
class Plan:
    branches: list = field(default_factory=list)  # [(probability, [Stage, ...]), ...]

    @staticmethod
    def of(*stages: Stage) -> "Plan":
        return Plan([(1.0, list(stages))])


def merge_plans(*weighted: tuple) -> Plan:
    """Mixture of plans: merge_plans((0.6, planA), (0.4, planB))."""
    out = []
    for w, plan in weighted:
        for p, stages in plan.branches:
            if w * p > 0:
                out.append((w * p, stages))
    return Plan(out)


def then(a: Plan, b: Plan) -> Plan:
    """Sequential composition of two plans (cross product of branches)."""
    return Plan([(pa * pb, sa + sb) for pa, sa in a.branches for pb, sb in b.branches])


# ----------------------------------------------------------------------------------------------------------------------
# Building blocks
# ----------------------------------------------------------------------------------------------------------------------
def search_cost(M: float, page: int, n_hold: float, fix: float | None = None, work: float | None = None) -> float:
    """Cost of one shard's search when the M matches are spread over n_hold shards."""
    fix = P["fix"] if fix is None else fix
    work = P["work"] if work is None else work
    base_rows = min(M, page)
    shard_rows = min(M / n_hold, page)
    return fix + work * max(P["smin"], shard_rows / base_rows)


def broadcast(M: float, page: int, n: int, fix=None, work=None, label="broadcast") -> Stage:
    return Stage(width=n, cost=search_cost(M, page, n, fix, work), rows=n * min(M / n, page), label=label)


def single(M: float, page: int, fix=None, work=None, width=1, label="search") -> Stage:
    return Stage(width=width, cost=search_cost(M, page, 1, fix, work), rows=min(M, page), label=label)


def key(width=1, depth=1, label="key", kind="read") -> Stage:
    return Stage(width=width, cost=P["key"], depth=depth, kind=kind, label=label)


def gsi_then_fetch(M: float, page: int, n: int, label="gsi", fix=None, work=None) -> list:
    """GSI lookup costs what the same search costs on one database (same index work, no broadcast); then fetch by key."""
    r = min(M, page)
    return [single(M, page, fix, work, label=label + " lookup"),
            Stage(width=distinct(r, n), cost=P["key"], rows=r, label=label + " fetch")]


# ----------------------------------------------------------------------------------------------------------------------
# Plans per category and strategy
# ----------------------------------------------------------------------------------------------------------------------
def baseline_plan(cat: str, mods: tuple = ()) -> Plan:
    s = SHAPE.get(cat)
    if cat == "ID-READ":
        return Plan.of(key(label="read"))
    if cat == "ID-WRITE":
        return merge_plans((1 - COND_WRITE, Plan.of(Stage(cost=1.0, kind="write"))),
                           (COND_WRITE, Plan.of(single(1, 50), Stage(cost=1.0, kind="write"))))
    if cat == "PC-WRITE-BUNDLE":
        body = Plan.of(Stage(cost=4.0, kind="write", label="bundle"))
        return merge_plans((1 - BUNDLE_COND_P, body),
                           (BUNDLE_COND_P, then(Plan.of(single(1, 50, label="conditional search")), body)))
    if cat == "NPC-MULTI-WRITE":
        return Plan.of(Stage(cost=8.0, kind="write", label="bundle"))
    if cat == "NPC-BULK":
        return Plan.of(Stage(cost=1.0, sigma=0.15, label="job"))
    work = s.get("work", P["work"]) * (1.5 if cat == "PC-INCLUDE" or "INC" in mods or "REVINC" in mods else 1.0)
    fix = P["fix"] * (2 if cat == "PC-EVERYTHING" else 1)
    if cat == "PC-EVERYTHING":
        work *= 2
    stages = [single(s["M"], s["page"], fix, work)]
    if "TOTAL" in mods:
        stages.append(Stage(cost=P["fix"] + P["work"], label="count"))
    return Plan([(1.0, stages)])


def _pc_patient_search(cat, n, strategy, M, page, ptr_p, ptr_k, fix=None, work=None) -> Plan:
    """Patient-routed search: read the patient's pointers, then search the home shard (+ pointer shards)."""
    k = min(ptr_k, n - 1)
    if strategy == "PC-opt":
        # Pointer read sent speculatively with the home-shard search; pointer shards follow only when pointers exist.
        no_ptr = Plan.of(single(M, page, fix, work, label="home search (pointer read overlapped)"))
        ptr = Plan.of(single(M, page, fix, work, label="home search (pointer read overlapped)"),
                      Stage(width=k, cost=P["fix"] + P["work"] * P["smin"], rows=page, ptr=True,
                            label="pointer-shard id search"))
    else:
        no_ptr = Plan.of(key(label="pointer read"), single(M, page, fix, work, label="home search"))
        ptr = Plan.of(key(label="pointer read"),
                      Stage(width=1 + k, cost=search_cost(M, page, 1, fix, work), rows=(1 + k) * min(M, page),
                            ptr=True, label="home + pointer shards"))
    return merge_plans((1 - ptr_p, no_ptr), (ptr_p, ptr))


def fwd_include(strategy: str, n: int, src_shards: float) -> Plan:
    """Cross-shard forward-include completion after a multi-shard page (full mode)."""
    T = INC_T
    fetch = Stage(width=distinct(T, n), cost=P["key"], rows=T, label="include fetch")
    if strategy == "PC-seq":
        s = max(1, round(src_shards))
        return merge_plans((1.0, Plan.of(key(depth=2 * s, label="sequential include completion"),
                                         key(depth=2 * s, label="probe re-enumeration"))))
    if strategy == "PC":
        main = Plan.of(key(width=src_shards, label="reference targets"),
                       key(width=distinct(T * FWD_LOCATOR, n), label="locator"), fetch)
        probe = Plan.of(key(width=src_shards, label="probe targets"))
        return then(main, merge_plans((1 - PROBE_P, Plan.of()), (PROBE_P, probe)))
    if strategy == "PC-opt":
        # Coordinator parses references from the returned resources; Patient and hashed targets are computable.
        return merge_plans((1 - FWD_LOCATOR, Plan.of(fetch)),
                           (FWD_LOCATOR, Plan.of(key(width=distinct(T * FWD_LOCATOR, n), label="locator"), fetch)))
    return Plan.of(fetch)  # G, G+: target shard = hash(type, id)


def rev_include(strategy: str, n: int, routed: float, to_patient: bool) -> Plan:
    """Cross-shard reverse-include completion after a multi-shard page (full mode)."""
    T = INC_T
    rows_per = T / max(routed, 1)
    if strategy in ("PC-seq", "PC", "PC-opt"):
        plan_rt = [key(width=min(8, T), depth=math.ceil(T / 8), label="pointer reads (8 at a time)")] if to_patient else []
        width = routed if to_patient else n
        if strategy == "PC-seq":
            s = max(1, round(width))
            return Plan.of(*plan_rt, Stage(width=1, cost=search_cost(T, T, 1), depth=2 * s, rows=T,
                                           label="sequential revinclude"),
                           Stage(width=1, cost=search_cost(T, T, 1), depth=2 * s, label="probe re-enumeration"))
        rnd = Stage(width=width, cost=search_cost(T, T, width), rows=width * min(T + 1, rows_per + 1),
                    label="parallel revinclude round")
        probe = Plan.of(Stage(width=width, cost=search_cost(1, 1, width), label="probe"))
        return then(Plan.of(*plan_rt, rnd), merge_plans((1 - PROBE_P, Plan.of()), (PROBE_P, probe)))
    if strategy == "G+" and to_patient:
        return Plan.of(Stage(width=distinct(T, n), cost=P["key"], label="GSI lookups"),
                       Stage(width=distinct(T, n), cost=P["key"], rows=T, label="GSI fetch"))
    return Plan.of(broadcast(T, T, n, label="revinclude broadcast"))


def chain(strategy: str, n: int) -> Plan:
    inner = broadcast(1e4, 1000, n, label="inner chain hop (ids)")
    if strategy.startswith("PC"):
        return merge_plans((CHAIN_LOCAL, Plan.of()), (1 - CHAIN_LOCAL, Plan.of(inner)))
    return Plan.of(inner)


def strategy_plan(cat: str, strategy: str, n: int, mods: tuple = ()) -> Plan:
    s = SHAPE.get(cat, {})
    M, page = s.get("M", 1), s.get("page", 50)
    pc = strategy.startswith("PC")

    if cat == "ID-READ":
        if pc:
            lm = LOC_MISS * (PC_OPT_LOC if strategy == "PC-opt" else 1.0)
            return merge_plans((1 - lm, Plan.of(key(label="read"))),
                               (lm, Plan.of(key(label="locator"), key(label="read"))))
        return Plan.of(key(label="read"))

    if cat == "ID-WRITE":
        write = Stage(cost=1.0, kind="write", label="write")
        cond = Plan.of(broadcast(1, 50, n, label="conditional search"))
        if strategy == "PC-opt":
            cond = merge_plans((IDENT_INDEXED, Plan.of(key(label="identifier index"))), (1 - IDENT_INDEXED, cond))
        if pc:
            lw = LOC_WRITE * (PC_OPT_LOC if strategy == "PC-opt" else 1.0)
            normal = merge_plans((lw, Plan.of(key(kind="write", label="locator read/reserve"), write)),
                                 (1 - lw, Plan.of(write)))
            ref = Plan.of(Stage(width=n, cost=1.0, kind="write", label="replicated reference-type write"))
            plain = merge_plans((1 - REF_WRITE, normal), (REF_WRITE, ref))
        else:
            plain = Plan.of(write)
        return merge_plans((1 - COND_WRITE, plain), (COND_WRITE, then(cond, plain)))

    if cat == "PC-WRITE-BUNDLE":
        k = BUNDLE_K
        # Conditional entries: one search round first. Broadcast unless an identifier index answers it (PC-opt).
        # G+ cannot use its async GSI here: a lagging index turns conditional create into a duplicate create.
        if strategy == "PC-opt":
            cond = merge_plans((IDENT_INDEXED, Plan.of(key(label="identifier index"))),
                               (1 - IDENT_INDEXED, Plan.of(broadcast(1, 50, n, label="conditional search"))))
        else:
            cond = Plan.of(broadcast(1, 50, n, label="conditional search"))
        if pc:
            body = Plan.of(key(width=distinct(k, n), kind="write", label="locator reserve"),
                           Stage(cost=4.0, kind="write", label="local merge (batch or transaction)"))
        else:
            w = distinct(k, n)
            batch = Plan.of(Stage(width=w, cost=4.0 * (0.5 + 0.5 / w), kind="write", label="merge per shard"))
            txn = Plan.of(Stage(width=1, cost=ENLIST, depth=max(1, round(w - 1)), kind="write",
                                label="enlist (sequential)"),
                          Stage(width=w, cost=4.0 * (0.5 + 0.5 / w), kind="write", label="merge per participant"),
                          Stage(width=w, cost=TWO_PC, depth=2, kind="write", label="2PC prepare+commit"))
            body = merge_plans((1 - BUNDLE_TXN, batch), (BUNDLE_TXN, txn))
        return merge_plans((1 - BUNDLE_COND_P, body), (BUNDLE_COND_P, then(cond, body)))

    if cat == "NPC-MULTI-WRITE":
        w = distinct(MULTI_B, n)
        merge = Stage(width=w, cost=8.0 * (0.3 + 0.7 / w), kind="write", label="merge per shard")
        txn = [Stage(width=1, cost=ENLIST, depth=max(1, round(w - 1)), kind="write", label="enlist (sequential)"),
               merge, Stage(width=w, cost=TWO_PC, depth=2, kind="write", label="2PC")]
        pre = [key(width=w, kind="write", label="locator reserve")] if pc else []
        return merge_plans((1 - MULTI_TXN, Plan.of(*pre, merge)), (MULTI_TXN, Plan.of(*pre, *txn)))

    if cat == "NPC-BULK":
        job = P["c_base"] / (n * P["c_shard"])
        return Plan.of(Stage(width=n, cost=job, work=1.0 / n, sigma=0.15, label="per-shard export"))

    if cat == "PC-EVERYTHING":
        fix, work = P["fix"] * 2, P["work"] * 2
        if pc:
            return _pc_patient_search(cat, n, strategy, M, page, EV_PTR_P, EV_PTR_K, fix, work)
        refs = key(width=distinct(20, n), label="fetch referenced non-compartment resources")
        if strategy == "G":
            return Plan.of(broadcast(M, page, n, fix, work), refs)
        return Plan.of(*gsi_then_fetch(M, page, n, fix=fix, work=work), refs)

    if cat == "PC-INCLUDE":
        if pc:
            # Home shard only: the shard runs its own includes (local). With pointer shards the search spans 1+k shards,
            # so the shards search without includes and the coordinator completes them across shards.
            no_ptr = _pc_patient_search(cat, n, strategy, M, page, 0.0, PTR_K, work=P["work"] * 1.5)
            k = min(PTR_K, n - 1)
            ptr = then(_pc_patient_search(cat, n, strategy, M, page, 1.0, PTR_K),
                       merge_plans((1 - PC_INC_REV, fwd_include(strategy, n, 1 + k)),
                                   (PC_INC_REV, rev_include(strategy, n, 1 + k, True))))
            return merge_plans((1 - PTR_P, no_ptr), (PTR_P, ptr))
        prim = Plan.of(broadcast(M, page, n)) if strategy == "G" else Plan.of(*gsi_then_fetch(M, page, n))
        inc = merge_plans((1 - PC_INC_REV, fwd_include(strategy, n, n)),
                          (PC_INC_REV, merge_plans((GPLUS_REV_PATIENT if strategy == "G+" else 0.0,
                                                    rev_include(strategy, n, n, True)),
                                                   (1 - (GPLUS_REV_PATIENT if strategy == "G+" else 0.0),
                                                    rev_include(strategy, n, n, False)))))
        return then(prim, inc)

    if cat == "PC-SEARCH":
        if pc:
            plan = _pc_patient_search(cat, n, strategy, M, page, PTR_P, PTR_K)
        elif strategy == "G":
            plan = Plan.of(broadcast(M, page, n))
        else:
            plan = Plan.of(*gsi_then_fetch(M, page, n))
        return _apply_mods(plan, cat, strategy, n, mods, multi=not pc)

    if cat == "PC-ENCOUNTER":
        if strategy == "PC-opt":
            plan = merge_plans((1 - ENC_LOC_MISS, Plan.of(single(M, page))),
                               (ENC_LOC_MISS, Plan.of(key(label="encounter locator"), single(M, page))))
            return _apply_mods(plan, cat, strategy, n, mods, multi=False)
        return _apply_mods(Plan.of(broadcast(M, page, n)), cat, strategy, n, mods, multi=True)

    if cat == "NPC-REF" and pc:
        if strategy == "PC-opt":
            return _apply_mods(Plan.of(single(M, page, label="local replica")), cat, strategy, n, mods, multi=False)
        return _apply_mods(Plan.of(single(M, page, label="catalog shard 0")), cat, strategy, n, mods, multi=False)

    if cat == "NPC-IDENT" and strategy in ("PC-opt", "G+"):
        idx = Plan.of(key(label="identifier index"), key(label="read resource"))
        plan = merge_plans((IDENT_INDEXED, idx), (1 - IDENT_INDEXED, Plan.of(broadcast(M, page, n, work=s.get("work")))))
        return _apply_mods(plan, cat, strategy, n, mods, multi=True)

    # Cross-patient searches: broadcast in every strategy.
    return _apply_mods(Plan.of(broadcast(M, page, n, work=s.get("work"))), cat, strategy, n, mods, multi=True)


def _apply_mods(plan: Plan, cat: str, strategy: str, n: int, mods: tuple, multi: bool) -> Plan:
    s = SHAPE.get(cat, {})
    M, page = s.get("M", 1), s.get("page", 50)
    if "CHAIN" in mods:
        plan = then(chain(strategy, n), plan)
    if "SORT" in mods and multi:
        plan = then(plan, Plan.of(Stage(cost=0.25, label="rank string sort values")))
    if "TOTAL" in mods:
        width = n if multi else 1
        cnt = Stage(width=width, cost=P["fix"] + P["work"] * max(P["smin"], 1.0 / width), label="count")
        plan = then(plan, Plan.of(cnt))
    if "INC" in mods:
        plan = then(plan, fwd_include(strategy, n, n if multi else 1) if multi else Plan.of())
    if "REVINC" in mods:
        if multi:
            plan = then(plan, merge_plans((REV_TO_PATIENT, rev_include(strategy, n, distinct(INC_T, n) + 1, True)),
                                          (1 - REV_TO_PATIENT, rev_include(strategy, n, n, False))))
    return plan


# ----------------------------------------------------------------------------------------------------------------------
# Monte Carlo evaluation
# ----------------------------------------------------------------------------------------------------------------------
def _ppf(q: float) -> float:
    from statistics import NormalDist
    return NormalDist().inv_cdf(q)


def _draw(rng, shape, cost: float, s_sig: float, common: np.ndarray, wait: float, stalls: bool) -> np.ndarray:
    """Latency of individual calls: cost x lognormal (correlated part `common`) + rare stall + queue wait."""
    x = np.exp(s_sig * math.sqrt(1 - P["corr"]) * rng.standard_normal(shape))
    if stalls and P["stall_p"] > 0:
        hit = rng.random(shape) < P["stall_p"]
        x = x + hit * P["stall_mult"] * np.exp(0.5 * rng.standard_normal(shape))
    lat = cost * x * common[:, None, None]
    if wait > 0:
        lat = lat + rng.exponential(wait, shape)
    return lat


def evaluate(plan: Plan, hedge: bool = False, rng=None, samples=None, wait: float | None = None,
             n: int | None = None, force_hot: bool = False) -> dict:
    """Monte Carlo over the plan. n enables hot-shard skew; force_hot makes every stage hit the hottest shard."""
    rng = rng or np.random.default_rng(P["seed"])
    S = samples or P["samples"]
    wait = P["wait"] if wait is None else wait
    hot_extra = max(0.0, P["hot_wait"] - wait) if n else 0.0
    z0 = rng.standard_normal(S)
    probs = np.array([b[0] for b in plan.branches], dtype=float)
    probs = probs / probs.sum()
    branch = rng.choice(len(plan.branches), size=S, p=probs)
    lat = np.zeros(S)
    calls = rts = work = rows = width_max = 0.0
    for bi, (_, stages) in enumerate(plan.branches):
        bp = probs[bi]
        idx = np.nonzero(branch == bi)[0]
        m = len(idx)
        b_calls = b_rts = b_work = b_rows = b_w = 0.0
        for st in stages:
            if st.width <= 0:
                continue
            s_sig = P["sigma"] if st.sigma is None else st.sigma
            cost = st.cost * (P["ptr_penalty"] if st.ptr else 1.0)
            unit_work = (st.work if st.work is not None else st.cost) * (P["ptr_penalty"] if st.ptr else 1.0)
            wf = st.width
            lo = int(math.floor(wf))
            frac = wf - lo
            wmax = max(1, int(math.ceil(wf)))
            hedged = hedge and st.kind == "read"
            extra = (1 - P["hedge_q"]) if hedged else 0.0
            b_calls += wf * st.depth * (1 + extra)
            b_work += wf * st.depth * unit_work * (1 + extra)
            b_rts += st.depth
            b_rows += st.rows
            b_w = max(b_w, wf)
            if m == 0:
                continue
            common = np.exp(s_sig * math.sqrt(P["corr"]) * z0[idx])
            shape = (m, wmax, st.depth)
            stalls = st.sigma is None
            calls_lat = _draw(rng, shape, cost, s_sig, common, wait, stalls)
            if hedged:
                # Re-send to a readable secondary once the call passes its own p95.
                t = np.percentile(calls_lat, P["hedge_q"] * 100)
                calls_lat = np.minimum(calls_lat, t + _draw(rng, shape, cost, s_sig, common, wait, stalls))
            per_shard = calls_lat.sum(axis=2)
            if frac > 0 and lo >= 1:
                # Fractional width: the last shard is present with probability `frac`.
                per_shard[:, -1] = np.where(rng.random(m) < frac, per_shard[:, -1], 0.0)
            if hot_extra > 0:
                # Skew: the stage includes the hottest shard w.p. width/N; its calls queue longer.
                ph = 1.0 if force_hot else min(1.0, wf / n)
                hit = rng.random(m) < ph
                extra = rng.exponential(hot_extra, (m, st.depth)).sum(axis=1)
                per_shard[:, 0] = per_shard[:, 0] + hit * extra
            lat[idx] += per_shard.max(axis=1) + P["hop"] * st.depth + P["merge_per_krow"] * st.rows / 1000.0
        calls += bp * b_calls
        rts += bp * b_rts
        work += bp * b_work
        rows += bp * b_rows
        width_max += bp * b_w
    lat += P["req"]
    return dict(p50=float(np.percentile(lat, 50)), p99=float(np.percentile(lat, 99)), mean=float(lat.mean()),
                calls=calls, rts=rts, work=work, rows=rows, width=width_max)


_CACHE: dict = {}


def model_row(cat: str, strategy: str, n: int, mods: tuple = ()) -> dict:
    keyc = (cat, strategy, n, mods, tuple(sorted(P.items())))
    if keyc in _CACHE:
        return _CACHE[keyc]
    rng = np.random.default_rng(P["seed"])
    base = evaluate(baseline_plan(cat, mods), rng=np.random.default_rng(P["seed"]), wait=P["wait_base"])
    plan = strategy_plan(cat, strategy, n, mods)
    res = evaluate(plan, rng=rng, n=n)
    hed = evaluate(plan, hedge=True, rng=np.random.default_rng(P["seed"] + 1), n=n)
    # Hedged multiples are against a single database that also hedges (both sides spend the same trick).
    base_h = evaluate(baseline_plan(cat, mods), hedge=True, rng=np.random.default_rng(P["seed"] + 1),
                      wait=P["wait_base"])
    out = dict(
        category=cat + "".join("+" + m for m in mods), bucket=BUCKET[cat], strategy=strategy, N=n,
        shards=round(res["width"], 1), shard_class=shard_class(res["width"], n),
        seq_rts=round(res["rts"], 2), shard_calls=round(res["calls"], 1),
        compute=round(res["work"] / base["work"], 2), compute_hedged=round(hed["work"] / base_h["work"], 2),
        coord_rows=round(res["rows"]),
        p50=round(res["p50"] / base["p50"], 2), p99=round(res["p99"] / base["p99"], 2),
        p50_hedged=round(hed["p50"] / base_h["p50"], 2), p99_hedged=round(hed["p99"] / base_h["p99"], 2),
    )
    out.update(describe(cat, strategy, mods))
    _CACHE[keyc] = out
    return out


def shard_class(width: float, n: int) -> str:
    if width <= 1.05:
        return "1"
    if width >= 0.9 * n:
        return "N"
    return "k"


# ----------------------------------------------------------------------------------------------------------------------
# Qualitative columns
# ----------------------------------------------------------------------------------------------------------------------
GPLUS_CONS = "GSI eventually consistent: no read-your-writes; deletes/re-links filtered at fetch"


def describe(cat: str, strategy: str, mods: tuple) -> dict:
    pc = strategy.startswith("PC")
    merge, txn, cons = "none", "n/a (read)", "strong"
    if cat in ("PC-SEARCH", "PC-INCLUDE", "PC-EVERYTHING"):
        if pc:
            merge = "none on home shard; k-way merge + per-shard cursor when pointer shards are hit"
        elif strategy == "G":
            merge = "k-way merge of N x _count rows; global cursor (default sort), per-shard cursor (_sort)"
        else:
            merge = "re-sort ids from GSI; fetch by key; cursor = GSI position"
            cons = GPLUS_CONS
    elif cat == "PC-ENCOUNTER":
        merge = ("none (routed to the encounter's home shard)" if strategy == "PC-opt"
                 else "k-way merge of N x _count rows (encounter is not a routable parameter as built)")
    elif cat == "ID-READ":
        merge = "none" + (("; locator hop for compartment types (67% of reads)" if strategy != "PC-opt" else
                           "; locator hop only for client-assigned ids not in the id->shard cache (~33%)") if pc
                          else "; shard computed from (type, id)")
    elif cat == "ID-WRITE":
        txn = "single shard" + ("; reference types written to every shard (repair queue on failure)" if pc else "")
        if strategy == "G+":
            cons = "data strong; GSI entry async"
    elif cat == "PC-WRITE-BUNDLE":
        txn = ("single shard: batch = one local merge; transaction = local transaction (atomic, no 2PC)" if pc else
               f"batch (86%): parallel per-shard merges, no atomicity needed; transaction (14%): elastic 2PC across "
               f"~min({BUNDLE_K}, N) participants, P(single shard) = (1/N)^{BUNDLE_K - 1}; locks held until commit")
        if strategy == "G+":
            cons = ("GSI async: bundle contents not visible to patient search until indexed; conditional entries "
                    "must broadcast (an async index would create duplicates)")
    elif cat == "NPC-MULTI-WRITE":
        txn = "batch: per-shard; transaction: elastic 2PC across min(entries, N) participants (limit ~100 DBs)"
        if pc:
            txn += "; + locator reservations"
    elif cat == "NPC-BULK":
        merge = "per-shard parallel export, no merge"
    elif cat == "NPC-REF":
        if pc:
            merge = ("none; local replica (stale until repaired)" if strategy == "PC-opt"
                     else "none; catalog shard 0 (single hot shard for all reference searches)")
        else:
            merge = "k-way merge of N x _count rows"
    elif cat == "NPC-IDENT" and strategy in ("PC-opt", "G+"):
        merge = "identifier index seek, then read by id; broadcast for unindexed systems"
        if strategy == "PC-opt":
            merge += " (index on every type's identifier; ADR 2611 proposes Patient only = 23% of lookups)"
        if strategy == "G+":
            cons = ("identifier GSI eventually consistent: 76% of lookups are dedup-before-upsert, so lag "
                    "means duplicate creates")
    else:
        merge = "k-way merge of N x _count rows; global cursor (default sort)"
    if "SORT" in mods and "merge" in merge:
        merge += "; +1 RT to rank string sort values"
    if "TOTAL" in mods:
        merge += "; counts summed across shards"
    cross_include = ("INC" in mods or "REVINC" in mods) or (cat == "PC-INCLUDE" and not pc)
    if cross_include:
        merge += "; cross-shard include completion"
    elif cat == "PC-INCLUDE":
        merge += "; includes local on the home shard (cross-shard only with pointer shards)"
    return dict(merge_cursor=merge, transactions=txn, consistency=cons)


# ----------------------------------------------------------------------------------------------------------------------
# Output
# ----------------------------------------------------------------------------------------------------------------------
LONG_FIELDS = ["category", "bucket", "strategy", "N", "shards", "shard_class", "seq_rts", "shard_calls", "compute",
               "compute_hedged", "coord_rows", "p50", "p99", "p50_hedged", "p99_hedged", "merge_cursor",
               "transactions", "consistency"]

VARIANTS = [(c, ()) for c, _ in CATEGORIES] + [
    ("PC-SEARCH", ("SORT",)), ("PC-SEARCH", ("TOTAL",)),
    ("NPC-COHORT", ("INC",)), ("NPC-COHORT", ("REVINC",)), ("NPC-COHORT", ("CHAIN",)),
    ("NPC-COHORT", ("SORT",)), ("NPC-COHORT", ("TOTAL",)),
    ("NPC-ENTITY", ("INC",)), ("NPC-ENTITY", ("REVINC",)), ("NPC-ENTITY", ("CHAIN",)), ("NPC-ENTITY", ("INC", "CHAIN")),
    ("PC-ENCOUNTER", ("INC",)), ("PC-ENCOUNTER", ("SORT",)),
    ("NPC-IDENT", ("INC",)), ("NPC-IDENT", ("REVINC",)),
    ("NPC-SCAN", ("TOTAL",)), ("NPC-SYNC", ("INC",)),
]


def parse_category(code: str) -> tuple:
    parts = code.strip().split("+")
    return parts[0], tuple(m for m in parts[1:] if m)


def all_rows(ns=NS, variants=VARIANTS, strategies=STRATEGIES) -> list:
    return [model_row(c, s, n, m) for c, m in variants for s in strategies for n in ns]


def write_outputs(folder: str) -> None:
    rows = all_rows()
    with open(os.path.join(folder, "model_long.csv"), "w", newline="", encoding="utf-8") as f:
        w = csv.DictWriter(f, fieldnames=LONG_FIELDS)
        w.writeheader()
        for r in rows:
            w.writerow({k: r[k] for k in LONG_FIELDS})

    # model.csv: one row per category x strategy; N-dependent numbers as columns.
    by = {(r["category"], r["strategy"], r["N"]): r for r in rows}
    wide_fields = ["category", "bucket", "strategy", "shards_touched", "seq_rts", "merge_cursor", "transactions",
                   "consistency"]
    for n in NS:
        wide_fields += [f"compute_N{n}", f"p50_N{n}", f"p99_N{n}", f"p99_hedged_N{n}"]
    with open(os.path.join(folder, "model.csv"), "w", newline="", encoding="utf-8") as f:
        w = csv.DictWriter(f, fieldnames=wide_fields)
        w.writeheader()
        for c, _ in CATEGORIES:
            for s in STRATEGIES:
                r10 = by[(c, s, NS[0])]
                classes = sorted({by[(c, s, n)]["shard_class"] for n in NS}, key="1kN".index)
                row = dict(category=c, bucket=BUCKET[c], strategy=s, shards_touched="/".join(classes),
                           seq_rts=r10["seq_rts"], merge_cursor=r10["merge_cursor"],
                           transactions=r10["transactions"], consistency=r10["consistency"])
                for n in NS:
                    rn = by[(c, s, n)]
                    row.update({f"compute_N{n}": rn["compute"], f"p50_N{n}": rn["p50"], f"p99_N{n}": rn["p99"],
                                f"p99_hedged_N{n}": rn["p99_hedged"]})
                w.writerow(row)


def set_regime(name: str) -> None:
    P.update(REGIMES[name])


# Measured 10-shard cases (ADR 2611 full-size results, p50 at c32 vs. one HS80) and the model row each one maps to.
# plan: (category, mods) or ("PTR", category) for the secondary-patient pointer branch alone.
VALIDATION = [
    ("Read by id", (0.9, 1.5), ("ID-READ", ())),
    ("Create/update", (0.9, 1.5), ("ID-WRITE", ())),
    ("Same-patient transaction bundle", (0.9, 0.9), ("TXN", "PC-WRITE-BUNDLE")),
    ("Compartment search", (2, 4), ("PC-SEARCH", ())),
    ("$everything", (2, 4), ("PC-EVERYTHING", ())),
    ("_sort (cross-patient)", (2, 4), ("NPC-COHORT", ("SORT",))),
    ("_total (cross-patient)", (2, 4), ("NPC-COHORT", ("TOTAL",))),
    ("Identifier lookup", (2, 4), ("NPC-IDENT", ())),
    ("_revinclude onto Coverage", (36, 36), ("NPC-IDENT", ("REVINC",))),
    ("Observation _include subject", (32, 32), ("NPC-COHORT", ("INC",))),
    ("Secondary-patient compartment", (23, 23), ("PTR", "PC-SEARCH")),
    ("Coverage by subscriber", (14, 14), ("PTR", "PC-SEARCH")),
    ("External reference", (11, 11), ("HOT", "NPC-REF")),
    ("Group?member", (8, 8), ("PTR", "PC-SEARCH")),
]


def validation(strategy="PC-seq", n=10) -> list:
    """Model p50 multiple for each measured case. Pointer-path and shard-0 cases are evaluated on the hottest shard:
    the harness's secondary-patient queries read a fixed set of 20 patients, and all reference searches go to shard 0."""
    out = []
    global BUNDLE_COND_P, BUNDLE_K, BUNDLE_TXN
    for name, meas, (a, b) in VALIDATION:
        if a == "TXN":
            # The spike harness sent 5-entry transaction bundles without conditional entries.
            saved = BUNDLE_COND_P, BUNDLE_K, BUNDLE_TXN
            BUNDLE_COND_P, BUNDLE_K, BUNDLE_TXN = 0.0, 5, 1.0
            base = evaluate(baseline_plan(b), rng=np.random.default_rng(P["seed"]), wait=P["wait_base"])
            res = evaluate(strategy_plan(b, strategy, n), rng=np.random.default_rng(P["seed"]), n=n)
            BUNDLE_COND_P, BUNDLE_K, BUNDLE_TXN = saved
            out.append((name, meas, round(res["p50"] / base["p50"], 2)))
        elif a in ("PTR", "HOT"):
            s = SHAPE[b]
            plan = (_pc_patient_search(b, n, strategy, s["M"], s["page"], 1.0, PTR_K) if a == "PTR"
                    else strategy_plan(b, strategy, n))
            base = evaluate(baseline_plan(b), rng=np.random.default_rng(P["seed"]), wait=P["wait_base"])
            res = evaluate(plan, rng=np.random.default_rng(P["seed"]), n=n, force_hot=True)
            out.append((name, meas, round(res["p50"] / base["p50"], 2)))
        else:
            out.append((name, meas, model_row(a, strategy, n, b)["p50"]))
    return out


if __name__ == "__main__":
    here = os.path.dirname(os.path.abspath(__file__))
    write_outputs(here)
    print("wrote model.csv and model_long.csv to", here)
    defaults = dict(P)
    vrows = {}
    for regime in ("spike-c32", "spike-c32-skew"):
        P.update(defaults)
        set_regime(regime)
        for name, meas, mod in validation():
            vrows.setdefault(name, dict(case=name, measured_lo=meas[0], measured_hi=meas[1]))[regime] = mod
    P.update(defaults)
    with open(os.path.join(here, "validation.csv"), "w", newline="", encoding="utf-8") as f:
        w = csv.DictWriter(f, fieldnames=["case", "measured_lo", "measured_hi", "spike-c32", "spike-c32-skew"])
        w.writeheader()
        w.writerows(vrows.values())
    print("wrote validation.csv")
