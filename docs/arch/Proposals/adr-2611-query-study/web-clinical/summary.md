# Clinical / provider-side FHIR query patterns (source = web-clinical)

`patterns.csv` has 164 rows across 35 scenarios. Each row cites the IG page or spec section it comes from. Coverage:
- US Core STU6.1/7/8.0.1 (profile Quick Starts and the server CapabilityStatement), IPA STU1.1
- SMART App Launch 2.2, SMART Scheduling Links
- CDS Hooks 2.0: patient-view, order-select, order-sign, encounter-start, encounter-discharge, appointment-book
- IPS STU2 `$summary`, R4 `$everything`
- Argonaut Scheduling, Questionnaire and Patient Lists; SDC adaptive forms
- Subscriptions R5 Backport STU1.1
- IHE PDQm, PIXm, MHD (ITI-65 to ITI-68), mCSD (ITI-90/91), QEDm (PCC-44)
- mCODE STU3
- The ONC 2024 hospital API data brief
- Public EHR vendor API docs and app galleries, cited generically

Classification follows `taxonomy.md`. For example, when a scenario first identifies a patient and then fetches that patient's data, the identify step is NPC-IDENT and each fetch is a separate PC row. The share of real traffic below is an **estimate**. No production telemetry is behind it.

## 1. Share by bucket

### Steps (rows)

| Bucket | Rows | Share | Interactive rows |
|---|---|---|---|
| PC | 70 | 43% | 61 |
| NPC | 71 | 43% | 59 |
| NEUTRAL | 23 | 14% | 18 |

Rows by category:

| Category | Rows |
|---|---|
| PC-SEARCH | 50 |
| NPC-ENTITY | 33 |
| ID-READ | 15 |
| NPC-REF | 14 |
| NPC-IDENT | 13 |
| PC-INCLUDE | 8 |
| ID-WRITE | 8 |
| NPC-COHORT | 6 |
| PC-WRITE-BUNDLE | 5 |
| PC-ENCOUNTER | 4 |
| PC-EVERYTHING | 3 |
| NPC-SYNC | 3 |
| NPC-BULK | 1 |
| NPC-SCAN | 1 |

### Scenarios (35)

| Scenario bucket | Count | Scenarios |
|---|---|---|
| PC only | 9 | MHD consumer, QEDm, patient app/portal (IPA), CDS order-select/sign, CDS encounter-start/discharge/appointment-book, IPS `$summary`, `$everything` for transitions of care, critical-lab Subscription, encounter documentation |
| Mixed (NPC entry → PC fan-out) | 16 | chart open, patient picker/registration, PDQm/PIXm, CDS patient-view, pre-visit planning, booking, unit census, ED board, care-team lists, nursing tasks, eMAR, bedside devices, in-basket, admission Subscription, mCODE registry, PRO questionnaires |
| NPC only | 10 | practitioner schedule, clinic check-in board, SMART Scheduling Links, bed board, tumor-board list, care-manager disease worklist, infection-control surveillance, referral queue, provider directory, terminology pickers |

The typical clinical workflow has this shape:
1. One **NPC "list" query**, anchored on a location, practitioner, owner or identifier, that finds which patients matter.
2. **N patient-scoped fetches**, one or more for each patient on the list.

Seventy-four percent of scenarios (26 of 35) contain at least one NPC step. Seventy-one percent (25 of 35) contain at least one PC step.

## 2. Weighting by real traffic

Counting rows over-weights NPC, because every board, worklist and directory pattern gets its own row even when it runs rarely. To weight honestly, I built an illustrative model of one day of requests at a 300-bed hospital with an ED and 60 ambulatory providers. The model assumes all of these workflows run on the FHIR service. The rates come from the spec guidance where one exists:
- SMART Scheduling Links polls every 1–5 minutes.
- The CDS Hooks prefetch templates are fixed per hook.

The remaining rates are typical vendor-documented polling intervals or my judgment.

| Request class | Est. requests/day | Share |
|---|---|---|
| PC (chart-open searches, CDS prefetch, portal/aggregator apps, eMAR, device data, per-row decorations on boards) | ~433k | **~77%** |
| NEUTRAL (reads and single writes by id) | ~38k | ~7% |
| NPC-ENTITY (boards, worklists, in-basket, schedules) | ~53k | ~9.5% |
| NPC-REF (`ValueSet/$expand` type-ahead, PractitionerRole prefetch, directory lookups, metadata) | ~30k | ~5% |
| NPC-IDENT (pickers, wristband scans, `$match`) | ~7k | ~1.2% |
| NPC-COHORT / SCAN / BULK (care-manager worklists, surveillance, registry) | <1k | ~0% |

**Sensitivity check.** Two items in the PC share are the least certain:
- About 80k requests per day of background resyncs from third-party aggregator and PHR apps that patients have linked to the service
- The per-row decorations on boards

If both are dropped from the model, the split becomes about 64% PC, 11% NEUTRAL and **26% NPC**.

**Conclusion for clinical traffic:** by request volume, patient-centric traffic dominates, roughly 2/3 to 3/4 of requests. The single largest driver is opening charts, at about 12–25 patient-scoped searches per open, together with the CDS Hooks prefetch fired on that open. Patient access apps add a large tail; the ONC brief reports about 9 in 10 hospitals enable patient API access. The NPC share is still not small, at about 15–25% of requests. Almost all of it is **interactive and repetitive**: always-on boards and worklists that poll every 30 seconds to 5 minutes.

NPC-COHORT, the category most often cited as the reason to avoid patient sharding, is negligible in provider-side clinical traffic. It belongs to analytics and population health.

## 3. Interactive NPC scenarios (these are the ones patient-centric sharding hurts)

The list is ordered by expected impact (frequency × fan-out). Under ADR 2611, each of these queries is a broadcast. Most also pull in cross-patient includes, which fetch Patient resources from many shards.

| # | Scenario | Query (template) | Freq | Cross-patient include |
|---|---|---|---|---|
| 1 | ED tracking board | `Encounter?class=EMER&status=…&location={ed}&_include=Encounter:patient` | poll 30–60 s, always on | yes |
| 2 | Inpatient unit census / ward list | `Encounter?location={unit}&status=in-progress&_include=Encounter:patient`; Argonaut `Group?characteristic-value=location$…&_include=Group:member` | poll 1–5 min per unit display | yes |
| 3 | Nursing / clinician task worklist | `Task?owner={nurse|role|careteam}&status=…&_include=Task:patient` | poll 1–5 min per nurse | yes |
| 4 | In-basket / results inbox | `Communication?recipient={pid}&_include=Communication:subject`; `Task?owner={pid}&code=review` | poll 1–5 min per clinician | yes |
| 5 | Practitioner daily schedule | `Appointment?practitioner={pid}&date={today}&_include=Appointment:patient` | several times a day per clinician | yes |
| 6 | Clinic check-in board | `Appointment?location={lid}&date={today}&_include=Appointment:patient` | poll 1–5 min | yes |
| 7 | Patient picker / registration / PDQm | `Patient?name=…`, `Patient?family=…&birthdate=…`, `Patient?identifier=MRN`, `$match` | per registration or chart search | no (Patient is the target) |
| 8 | eMAR wristband scan and unit meds-due list | `Patient?identifier={wristband}`; `MedicationRequest?encounter.location={unit}` (chain) | per med pass (~12 a day per bed) | chain |
| 9 | Care-team / rounding lists | `CareTeam?participant={pid}&_include=CareTeam:patient`, `Encounter?participant=…`, `Patient?general-practitioner=…`, `Group`/`List` members | per shift | yes |
| 10 | Referral queue | `ServiceRequest?performer={org}&_include=…:subject`, `Task?owner={org}` | poll 1–5 min | yes |
| 11 | Bed / capacity board | `Encounter?status=planned&class=IMP&_include=Encounter:patient`, `_summary=count` | poll 1–5 min | yes |
| 12 | Booking: `$find`, `$match`, Slot by schedule | `Appointment/$find?provider=…`, `Slot?schedule=…&status=free` | per booking | no |
| 13 | Order-entry pickers, provider directory, CDS `PractitionerRole` prefetch | `ValueSet/$expand?filter=`, `Practitioner?name=`, `PractitionerRole?_id={user}` | per order / per chart open | no |

Items 12 and 13 read only non-patient data, which can live on a replicated or reference tier. So they don't hurt under patient-centric sharding, provided ADR 2611 places that data off the patient shards.

Items 1–11 are the real cost of ADR 2611 in clinical workloads. Under generic sharding, each of them is also a broadcast, unless the shard key matches the query (location, owner or practitioner). The difference is in what follows:
- Under ADR 2611, the per-patient fetches that come next are single-shard each.
- Under generic sharding, every one of those fetches is a broadcast as well.

## 4. Design implications and gaps found

1. **The compartment gaps are real.** Under ADR 2611 as written, these patient-scoped searches broadcast:
   - **Task** and **Device** are not in the R4 Patient compartment, so `Task?patient=` and the US Core `Device?patient=` (implantable devices) broadcast. Both are classified NPC per rule 1.
   - **Binary** is not co-located with its DocumentReference. This makes an MHD ITI-65 provide bundle and an ITI-68 retrieve cross-shard.

   Recommendation: extend placement to put Task (via `for`/`patient`), Device (via `patient`) and Binary (via the owning DocumentReference/Media) on the patient's shard.
2. **A global identifier index is required.** Several common entry points are identifier-anchored and become broadcasts without one:
   - `Patient?identifier` for MRNs and wristbands
   - `$ihe-pix`
   - IPS type-level `$summary?identifier=`
   - MHD `DocumentReference?patient.identifier=`

   Patient demographics search (name, birthdate) needs the same kind of global secondary index for the picker. These are usually latency budgets under 1 s.
3. **Use entity-scoped secondary indexes or materialized views for boards.** Items 1–6 and 9–11 are a small set of shapes:
   - Encounter by location and status
   - Task by owner and status
   - Appointment by practitioner or location and date
   - Communication by recipient
   - CareTeam by participant

   Each returns at most hundreds of rows. A global secondary index keyed by location, owner or practitioner, maintained asynchronously, fixes the read side. Resolving the `_include=…:patient` then becomes a batched fan-out of reads by id. This targets the NPC traffic that actually hurts, without changing the sharding strategy.
4. **Patient-centric sharding is clearly better for these patterns:**
   - The PC fan-out after every list. Pre-visit planning, board decorations and rounding-list `$lastn` each send N queries that are single-shard under patient-centric sharding, and every one of them is a broadcast under generic sharding.
   - CDS Hooks prefetch. The spec restricts prefetch tokens to the patient, encounter and user context, and the hook has a ~500 ms budget.
   - Single-shard commits for encounter documentation transactions.
   - `$everything` and IPS `$summary`.
5. **`$book` is cross-shard under both strategies.** It updates the Appointment (patient shard) and the Slot (non-patient) together. Treat it as needing a cross-shard commit regardless of strategy.
6. **Multi-patient resources need extra placement handling:**
   - Group (via `member`) and List (via `subject`) used as patient lists are in the compartment but refer to many patients.
   - CareTeam and Communication can be in several patients' compartments.

   These need the ADR's secondary-pointer handling, and `Group?member=` and `Patient?_has:Group:member` will broadcast.
7. **Subscriptions.** Topic evaluation for admission and lab-result topics happens at write time, on the shard that holds the resource. The id-only notification fetches are by id (NEUTRAL). The `$events` catch-up is NPC-SYNC, but it is per subscription and low-volume.

## 5. Caveats

- The traffic weights are a modeled estimate for one reference site, not measured telemetry. The telemetry and customer-document streams of this study should calibrate them. The largest uncertainties are:
  - The volume of resyncs from third-party aggregator and PHR apps linked by patients
  - Whether boards and worklists are served by the FHIR service at all; many sites serve them from the EHR's native database
- Vendor public docs are cited generically (no names), as the brief requires.
- I did not confirm that US Core defines an `Encounter?location` search parameter. The census and ED board rows rely on the FHIR R4 base parameter.
- Argonaut Patient Lists is a draft and was not widely adopted. Vendors expose lists through proprietary List/Group endpoints instead.
- This stream does not include analytics, payer and population-health workloads (Bulk `$export`, quality measures, registries beyond mCODE). Those workloads raise the NPC-COHORT and NPC-BULK shares considerably.
