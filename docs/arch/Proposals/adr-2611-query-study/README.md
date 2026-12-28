# Patient-centric vs generic sharding: query study and decision analysis

**Question.** Should the sharded FHIR store place data by patient (PC, ADR 2611) or spread every resource evenly by hash of (type, id) (G)? The deciding factor is assumed to be how often FHIR traffic is patient-centric.

**Short answer.** Choose **patient-centric sharding, together with the mitigations listed in §6 ("PC-opt")**. How often queries are patient-centric turns out to be the wrong deciding factor:

- Most non-patient-centric traffic costs the same under both strategies.
- What actually decides the outcome:
  - **Single-patient bundles and transactions** are about 45% of all server time. PC wins them: one shard, local commit.
  - **The locator hop on reads and writes by id** is 45% of requests. G wins them.
- With the PC-opt mitigations, PC has the lower p50, p99 and compute on every traffic mix, at every non-patient share and every shard count modeled.
- G wins only hedged p99.

## 1. Sources

> This public copy reports only percentages and ratios. Production telemetry and customer workload data are internal. The full study, including absolute volumes, per-pattern detail and the telemetry queries, is in the internal Health wiki: *Health.wiki › FHIR Sharding › ADR 2611 Query Study*.

| Source | What it measured | Weighting | Folder |
|---|---|---|---|
| Telemetry | 28 days of production inbound request logs across the managed service fleet | Measured request count and duration | Internal only |
| Customer documents | Two internal customer workload documents: one large-scale requirements document and one multi-customer performance spec (anonymized) | Stated search volumes; searches only | Internal only |
| Web: clinical | EHR and SMART apps, CDS Hooks, boards, schedules, IGs (US Core, IPS, IPA) | Pattern counts, plus a modeled 300-bed hospital day | `web-clinical\` |
| Web: payer | CMS-0057 / Da Vinci APIs, PDex, Plan-Net, Bulk, member match | Pattern counts, plus a qualitative traffic view | `web-payer\` |
| Web: analytics | Quality measures, registries, research platforms, population health, `$export` | Pattern counts, plus routing estimates | `web-analytics\` |
| Cost model | Monte Carlo of request plans for 5 strategies at N=10/50/200, calibrated to the spike at N=10 | Multiples of a single database | `cost-model\` |

## 2. Query categories

| Bucket | Category | What it is | Examples |
|---|---|---|---|
| **PC** | PC-SEARCH | Search anchored on one patient | `Observation?patient=X&code=…`, `Condition?subject=X` |
| | PC-ENCOUNTER | Search anchored on one encounter | `Observation?encounter=E` |
| | PC-INCLUDE | Patient search with `_include`/`_revinclude` | `MedicationRequest?patient=X&_include=…:medication` |
| | PC-EVERYTHING | Whole chart | `Patient/X/$everything` |
| | PC-WRITE-BUNDLE | Batch/transaction about one patient | Lab result bundle, admission bundle |
| **Neutral** | ID-READ / ID-WRITE | Read, vread, update or delete by id | `GET Observation/123`, `PUT Patient/9` |
| **NPC** | NPC-IDENT | Lookup or dedup by business identifier | `Patient?identifier=MRN|…`, conditional create/update |
| | NPC-REF | Directory and reference data | `Practitioner?name=…`, `Organization?…`, `Location?…` |
| | NPC-ENTITY | Lists anchored on a non-patient entity | `Slot?schedule.actor=Practitioner/P&start=…`, `Appointment?practitioner=…&date=today`, `Patient?organization=O`, ED board |
| | NPC-COHORT | Population filter across patients | `Condition?code=E11`, `Observation?code=A1c&value-quantity=gt9` |
| | NPC-SYNC | Change feeds | `_lastUpdated=gt…`, `_history` |
| | NPC-SCAN | Unanchored lists or counts | `Observation?_count=…`, `_summary=count` |
| | NPC-BULK | Bulk export and import | `$export`, `$import` |
| | NPC-MULTI-WRITE | Bundle touching many patients | Claims batch, roster load |

The full taxonomy is in `taxonomy.md`.

## 3. How often is traffic patient-centric?

| Source | PC | Neutral (by id) | NPC | Notes |
|---|---|---|---|---|
| Telemetry, by request | 9% | 45% | 46% | NPC is mostly identifier lookups, the Slot board pattern and a `_history` sweep |
| **Telemetry, by duration** | **48%** | 3% | **50%** | Bundles are 6.5% of requests but 86% of time |
| Telemetry, searches only | 15% | 23% (`_id`) | 62% | |
| Customer documents (searches only) | 0.3% | 6% | 93% | The 93% NPC is NPC-IDENT 67% (`Patient?identifier`, where the patient id isn't known yet), NPC-SCAN 18.5%, NPC-REF 6.1% and NPC-ENTITY 1.4%. Single-patient bundle volume is not counted here |
| Web clinical, modeled hospital day | ~77% | — | ~23% | Chart open, CDS prefetch, portals |
| Web payer, patterns | 33% | 11% | 57% | Pattern counts; traffic is dominated by member-scoped Patient Access |
| Web analytics | — | — | — | 70–85% of population analytics runs off the API (`$export`, change feed, offline SQL) |

**What the numbers say:**

1. **Population (cohort) queries are rare on the live API.** They are 0.5% of telemetry requests and under 5% in every source. The "all patients with a disease or lab result" query exists, but it mostly runs in `$export` and analytics stores.
2. **Most non-patient-centric traffic is lookups, not analytics:**
   - Identifier lookups and dedup before upsert: `Patient?identifier` is the most widespread NPC pattern across tenants, and identifier-checked upserts on other types are about three times its volume.
   - Directory and reference data.
   - A few very hot, entity-anchored polls from a small number of tenants: the `Slot?schedule.actor` pattern alone is 70% of non-bundle NPC time.
3. **By time spent, the split is about 50/50.** Patient-centric work is a small share of requests but most of the expensive work, because single-patient bundles carry it.
4. **Within-tenant shares are bimodal** (median NPC 27%). A per-account pattern does not change the strategy choice, but it does mean a few tenants dominate NPC load.

## 4. How each category performs

This table shows the cost model at N=50, as multiples of a single database (p50 / p99 / compute; lower is better). **PC** is ADR 2611 as currently built, with parallel include completion. **PC-opt** adds the mitigations in §6.

| Category | PC | PC-opt | G | Winner and why |
|---|---|---|---|---|
| PC-SEARCH | 1.34 / 1.22 / 1.4 | **1.02 / 1.04 / 1.05** | 1.61 / 1.74 / 24 | **PC.** One shard, flat in N; G broadcasts and grows with N (2.73 at N=200) |
| PC-INCLUDE | 1.30 / 1.50 / 1.9 | **1.03 / 1.37 / 1.6** | 2.24 / 1.86 / 28 | **PC.** Includes are co-located |
| PC-EVERYTHING | 1.55 / 1.64 / 3.0 | **1.25 / 1.12 / 1.4** | 2.50 / 2.23 / 30 | **PC** |
| PC-WRITE-BUNDLE | 1.26 / 1.10 / 3.4 | **1.15 / 1.05 / 1.8** | 1.43 / 1.62 / 8.1 | **PC.** Transactions commit locally; G needs elastic two-phase commit across about 13 shards |
| ID-READ | 1.44 / 1.51 / 1.7 | 1.18 / 1.32 / 1.3 | **1.00** | **G.** PC needs a locator hop for about 67% of reads |
| ID-WRITE | 1.31 / 1.74 / 5.5 | 1.14 / 1.48 / 3.3 | **1.01 / 1.28 / 3.1** | **G.** The locator row is written first; reference types replicate |
| NPC-IDENT | 1.94 / 2.50 / 37 | **1.43 / 1.35 / 1.9** | 1.94 / 2.50 / 37 | **Tie** once either strategy adds a global identifier index |
| NPC-REF | 1.00, but on shard 0 (hot spot) | **1.00, local replica** | 1.61 / 1.74 / 24 | **PC-opt.** Replicated reference data answers on any shard |
| NPC-COHORT / SCAN / SYNC / ENTITY | parity | parity | parity | **Tie.** Every strategy broadcasts |
| NPC-ENTITY + `_include` | 3.67 | 2.35 | **2.03** | **G**, slightly |
| NPC-ENTITY + `_revinclude` | 4.46 | 4.46 | **2.59** | **G** |
| NPC-ENTITY + chain (Slot pattern) | **2.17** | **2.17** | 3.98 | **PC.** The chain target is replicated, so there is no second broadcast |
| NPC-MULTI-WRITE | 2PC | 2PC | 2PC | Tie (G slightly better) |
| NPC-BULK | parallel | parallel | parallel | Tie; faster than a single database |

**Weighted by real traffic** (request-weighted p50, N=50 / N=200):

| Mix | PC | PC-opt | G | G+ (G plus async patient index) |
|---|---|---|---|---|
| Telemetry, by request | 2.08 / 2.57 | **1.79 / 2.06** | 1.94 / 2.52 | 1.88 / 2.24 |
| Telemetry, by duration | 1.64 / 1.92 | **1.49 / 1.67** | 1.63 / 1.94 | 1.63 / 1.91 |
| Web clinical | 2.33 / 3.22 | **1.77 / 2.39** | 2.02 / 3.15 | 2.08 / 2.91 |
| Web payer | 1.80 / 2.40 | **1.62 / 2.07** | 2.03 / 3.11 | 2.04 / 2.65 |
| Web analytics | 1.99 / 2.45 | **1.78 / 2.18** | 2.22 / 3.21 | 2.25 / 2.74 |
| Customer documents | 2.21 / 3.70 | **1.80 / 2.45** | 2.19 / 3.74 | 1.85 / 2.58 |

Compute on telemetry is PC-opt 8.9 vs G 13.0 at N=50, and 17 vs 29 at N=200.

## 5. Break-even

- **PC as built vs G:** a tie on telemetry. Duration-weighted, G wins p50 above 45% NPC share of time at N=50 and above 57% at N=200; telemetry sits at 50%. Request-weighted, G wins p50 because of the locator tax on the 45% of by-id operations.
- **Remove the by-id operations** (patient work vs non-patient work only): PC beats G on p50 at **every** NPC share. NPC categories cost about the same under both, so the PC/NPC ratio barely matters.
- **PC-opt vs G: no break-even** on p50, p99 or compute at any NPC share or N. G keeps only hedged p99 (telemetry, N=50: 1.22 vs 1.39).
- **The advantage grows with N.** PC-bucket costs stay flat as shards are added, while G's broadcast tail grows with every shard.

**So the answer to "how patient-centric is FHIR?" barely matters.** The answer depends on (a) whether bundles are single-patient (they are, for about 45% of time) and (b) how cheaply PC can resolve an id to its shard.

## 6. Recommendation: PC-opt

Build patient-centric placement with these items. Each trades compute for latency, which matches the stated priority.

| # | Item | Why | Applies to G too? |
|---|---|---|---|
| 1 | **Parallel include completion** (done, 2423b5844) | Sequential completion was 50–200x on off-shard includes. **Do not ship without it** | n/a |
| 2 | **Bucket-prefixed server ids plus an id→shard cache, and a speculative pointer read in parallel with the locator** | Halves the locator tax: ID-READ 1.44 → 1.18, ID-WRITE 1.31 → 1.14. This is the single item that flips the decision | n/a |
| 3 | **Strongly consistent global identifier index on all types** (the ADR proposes Patient only, which covers 23% of identifier lookups) | NPC-IDENT 1.94 → 1.43, compute 37 → 1.9. Required for conditional create/update and dedup, which are 76% of NPC-IDENT | **Yes.** Needed under either strategy |
| 4 | **Serve NPC-REF from the local reference replica** | Removes the shard-0 hot spot. Peak/mean load is 1.33 → 1.00 on telemetry and up to 2.85 → 1.00 on the payer mix | n/a |
| 5 | **Route Encounter to the patient's shard** | PC-ENCOUNTER+INC 3.66 → 0.92 | n/a |
| 6 | **Secondary index (or materialized view) for hot entity-anchored polls**: Slot/Schedule, Appointment-by-practitioner, ED and bed boards | The Slot pattern alone is 70% of non-bundle NPC time. It broadcasts under every strategy | **Yes** |
| 7 | **Hedged reads to readable secondaries** | p99 drops to 1.2–1.45x for every strategy. It closes most of G's hedged-p99 lead | Yes |
| 8 | **Keep N modest (≤ 50 shards of about 20 TB)** and provision 3–4x baseline vCores | Broadcast tails grow with N; the spike showed 0.26–0.38x throughput at equal vCores | Yes |
| 9 | **A re-home path for linkage, merge and late-arriving patients** | Some workloads continuously re-point patient references through linkage updates. Each is a cross-shard move under PC | No (G never moves data) |
| 10 | **Placement rules for Task, Device, Binary and Coverage** (subscriber vs beneficiary) | These are ambiguous compartment members. Wrong placement turns patient searches into pointer chases, which the model already underestimates (23x measured vs 3–8x modeled) | No |

**When G would be the better choice:**

- The deployment hedges every read **and** p99 is the only SLO.
- Workloads are dominated by by-id operations and entity-anchored `_revinclude`.
- Patient re-homing is so frequent that the move cost dominates.

None of these describes the telemetry, customer or web mixes.

**Why not G+** (generic plus an async patient index)? It beats G on patient searches, but:

- Its index lags, so it **cannot serve conditional writes or dedup**.
- It **breaks read-your-writes** for "create an Observation, then search by patient".
- It moves the hot patient onto a single index partition.
- It still loses p50 and compute to PC-opt on every mix.

## 7. Risks specific to PC

| Risk | Size | Mitigation |
|---|---|---|
| Hot patient (ICU, 1M+ Observations) | Storage is negligible (about 2 GB on a 20 TB shard). Request rate scales as 1 + s·N, where s is the patient's share of traffic: s=0.1% at N=200 gives 1.2x | Shard headroom; hedged reads to secondaries; jumbo shard if needed |
| Out-of-order data (Observation before Patient) | Covered in earlier ADR notes: placement keys on the reference, not on Patient existence | None needed |
| Identifier-only references | Resources spread across shards when only an identifier links them | Resolve identifiers to ids at write time, **in addition to** keeping the identifier (ADR note 5bf6907b3) |
| Linkage, merge and re-pointing | Continuous in some workloads | Item 9 |
| Model optimism on pointer chasing | Measured 23x, 14x and 11x vs 3–8x modeled | Item 10; re-measure (ADR next step 10) |

## 8. Proposed ADR 2611 updates (not yet applied)

1. Answer **open question Q5** (single- vs cross-patient fraction) with §3 and §5 of this study.
2. Promote items 2, 3, 4, 5 and 6 from open questions to the design.
3. Add Task/Device/Binary/Coverage placement rules and the linkage re-home path.
4. Add a re-measure of the locator tax with id prefixes and a cache to the next steps.

## 9. Caveats

- The cost model is calibrated at N=10 only. N=50 and 200 are extrapolated, and a higher real cross-shard latency correlation would favor G.
- The weighted values are means of per-category ratios, not mixture percentiles. Use them to rank strategies, not as SLOs.
- The model **understates** PC pointer-chase costs and **overstates** single-shard work under concurrency for every sharded strategy.
- Telemetry parameter values are redacted. Bundle patient membership is inferred from Patient entries, and the bundle mix comes from 7 days.
- The web-source mixes in the cost model use pattern counts, not traffic. The clinical hospital-day weighting is modeled, not measured.
- No current tenant is near petabyte scale. The study projects today's query shapes onto a future scale.

## 10. Files in this folder

- `taxonomy.md`: the category definitions and classification rules.
- `web-clinical\`, `web-payer\`, `web-analytics\`: patterns from public sources (IGs, vendor and regulatory documentation), with `patterns.csv` per source.
- `cost-model\`: the Monte Carlo model (`cost_model.py`, `compare.py`), per-category results (`model.csv`, `model_long.csv`), calibration against the spike (`validation.csv`), the telemetry category shares used as input (`shares.csv`), and the web-mix comparisons (`compare_*.txt`). Run `python cost_model.py` to regenerate the results.
