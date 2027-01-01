# web-payer: payer and regulatory FHIR query patterns

Source: `web-payer`. These rows come from the HL7 Da Vinci and CARIN implementation guides, CMS-0057-F and CMS-9115-F,
and the FHIR R4 Patient CompartmentDefinition. The file is `patterns.csv`, with 104 rows across 32 scenarios.

Counts are **pattern counts, not traffic-weighted**. Payer traffic is dominated by a small number of very high-volume
patterns (see "Traffic-weighted view").

## Bucket shares (by pattern)

| Bucket | Rows | Share |
|---|---|---|
| PC | 34 | 33% |
| NEUTRAL | 11 | 11% |
| NPC | 59 | 57% |

| Category | Rows | Share | Category | Rows | Share |
|---|---|---|---|---|---|
| PC-SEARCH | 21 | 20% | NPC-ENTITY | 15 | 14% |
| PC-INCLUDE | 5 | 5% | NPC-IDENT | 13 | 12% |
| PC-EVERYTHING | 4 | 4% | NPC-BULK | 10 | 10% |
| PC-WRITE-BUNDLE | 4 | 4% | NPC-REF | 10 | 10% |
| ID-WRITE | 7 | 7% | NPC-MULTI-WRITE | 4 | 4% |
| ID-READ | 4 | 4% | NPC-SYNC | 3 | 3% |
| | | | NPC-COHORT | 2 | 2% |
| | | | NPC-SCAN | 2 | 2% |

Pattern counts overstate how hard NPC traffic is. Of the 59 NPC rows:

- 10 are **NPC-REF** (Plan-Net directory, DTR questionnaire packages, CRD Practitioner prefetch). Under patient-centric
  sharding these are replicated, so any shard serves them locally. That leaves 49 rows (47%) that are truly cross-shard.
- 13 are **NPC-IDENT**: one identifier lookup that sits in front of PC work. Their cost is a global
  identifier index, not a broadcast, if that index exists.
- 16 are **Group-anchored** (NPC-ENTITY on Group, NPC-BULK via Group `$davinci-data-export` or `$care-gaps`). Inside a
  Group export, each member's slice is single-shard under PC sharding, so the work is a parallel scatter-gather rather
  than a join.
- Only 4 rows (NPC-COHORT plus NPC-SCAN) are true cross-patient clinical or financial criteria. Payers usually run
  these in a warehouse, not on the FHIR store.

## Traffic-weighted view (qualitative, from the regulations and IG cardinality)

| Driver | Volume signal | Dominant categories |
|---|---|---|
| Claims and adjudication ingestion (CMS: visible in Patient Access within 1 business day) | Every claim, continuously or nightly; the largest write load | NPC-MULTI-WRITE (batches); PC-WRITE-BUNDLE if converted per claim |
| Eligibility and Coverage checks, CRD order-sign | Every encounter and order | NPC-IDENT (`Coverage?identifier`), then PC-SEARCH (`Coverage?beneficiary`) |
| Patient Access member apps (CARIN BB) | Per member session; low per-member volume but many members | ID-READ / NPC-IDENT once, then PC-SEARCH and PC-INCLUDE on EOB |
| Prior authorization (PAS, DTR) | Per order requiring PA | PC-WRITE-BUNDLE (`Claim/$submit`), NPC-IDENT (`$inquire`), NPC-REF (DTR) |
| Provider Access, ATR, RA, DEQM Group exports | Per provider/contract per day or month; huge per call | NPC-BULK and NPC-ENTITY over Group |
| Payer-to-Payer | Per new member; peaks at open enrollment (January 1) | NPC-IDENT (`$member-match`, `$bulk-member-match`), then PC-EVERYTHING or NPC-BULK |
| Plan-Net directory | Public, unauthenticated, high read volume | NPC-REF (replicated) |

Net effect: member-facing and per-transaction APIs are overwhelmingly **"identify once, then patient-scoped"**. The
heavy NPC load is (a) **multi-member write batches** (claims, 834 rosters) and (b) **Group-scoped bulk exports**. Both
decompose cleanly by member, so patient-centric sharding can route sub-batches or members to their shards. Neither
needs cross-shard joins.

## NPC patterns that are interactive or under a regulatory time limit

| Pattern | Category | Time limit / latency | Notes |
|---|---|---|---|
| `Coverage?identifier={member-id}` (eligibility, CRD payer-side) | NPC-IDENT | CRD: 90% of calls in 5 s (10 s for appointment-book or delayed order-dispatch) | Highest-volume interactive NPC call. Needs a global identifier index. |
| `Patient/$member-match` (HRex; P2P, Provider Access) | NPC-IDENT | P2P: request within 1 week of coverage start; respond within 1 business day | Demographic plus coverage match; 422 on no match or multiple matches. |
| `Claim/$inquire` (PAS) | NPC-IDENT | Interactive; PA decisions in 72 h (expedited) or 7 days (standard) | Located by PA, member, and provider business identifiers. |
| `Claim/$submit` (PAS) | **PC-WRITE-BUNDLE** (not NPC) | 15 s synchronous target, otherwise pended | Single-member bundle; references replicated Practitioner and Organization. |
| Reviewer worklist `Claim?use=preauthorization&status=…&_sort=created`, `Task?status=…&owner=…` | NPC-COHORT / NPC-ENTITY | Interactive; driven by 72 h / 7 day decision deadlines | Task is never in the Patient compartment. Inferred workload, not IG-defined. |
| PAS pended-update subscriptions filtered by organization | NPC-ENTITY | Near-real-time | Topic evaluation spans members. |
| `CoverageEligibilityRequest/$submit` | NPC-IDENT | Interactive (front desk) | |
| `Patient?identifier=` at Patient Access login | NPC-IDENT | Interactive, once per session | Usually cached in the token. |
| `$submit-attachment` (CDex) | NPC-IDENT | Near-real-time; feeds PA and claim deadlines | Association by tracking number and member id. |
| `Group?characteristic-value=` / `Group?identifier=` (Provider Access, ATR discovery) | NPC-ENTITY | Near-real-time | Small result set (Group summaries). |
| `Group/{id}/$davinci-data-export` (Provider Access) | NPC-BULK | Data within 1 business day of request (CMS-0057-F, per secondary summaries of the final rule) | Async; per-member opt-out checked at runtime; Group rewritten with lastTransmitted metadata. |
| `$member-add` / `$member-remove` (ATR, Provider Access attribution) | NPC-ENTITY | Near-real-time | New Group version per change; hot single resource. |
| `Group?member=Patient/{id}` | NPC-ENTITY | Interactive | Broadcast unless there is a member-to-Group index. |
| Plan-Net searches (PractitionerRole by specialty, near, or network; Practitioner or Organization by name, etc.) | NPC-REF | Interactive; directory updated within 30 business days (CMS-9115-F) | Replicated under PC sharding. Under generic sharding each is a broadcast with `_include`/`_revinclude` fan-out. |
| DTR `$questionnaire-package`, `$next-question` | NPC-REF | Interactive, inside the clinician ordering flow | Conformance content; replicated. |

Other regulatory clocks that bound PC work: Patient Access prior-auth data within 1 business day of initiation or status
change (PDex Prior Authorization profile); Payer-to-Payer 5-year lookback; Provider Access data back to 2016-01-01.
The 1-business-day figures for Provider Access and Payer-to-Payer come from secondary summaries of the CMS-0057-F final
rule. They were not checked against the Federal Register text.

## Patient-compartment ambiguity for payer resources

Per the R4 Patient CompartmentDefinition. These affect which shard a resource lands on under patient-centric sharding.

| Resource | Compartment params | Ambiguity | Suggested placement |
|---|---|---|---|
| Coverage | policy-holder, subscriber, beneficiary, payor | Subscriber (for example a parent) and beneficiary (a dependent) are **different Patients**. One Coverage is in two or three compartments. `payor` is only a Patient for self-pay. | Co-locate by **beneficiary**. Keep a pointer or secondary index for subscriber/policy-holder, or co-locate the whole family by subscriber. |
| ExplanationOfBenefit | patient, payee | Payee can be the subscriber (Patient or RelatedPerson) rather than the patient. CARIN `_include=ExplanationOfBenefit:*` pulls payee and Coverage. | By `patient`. Payee is a pointer. |
| Claim | patient, payee | Same as EOB. PAS Claims also reference the requesting provider. | By `patient`. |
| ClaimResponse, CoverageEligibilityRequest/Response, Consent, MeasureReport, DetectedIssue | patient | Unambiguous. | By `patient`. |
| RelatedPerson (subscriber as RelatedPerson) | patient | A subscriber represented as a RelatedPerson of each dependent is duplicated per dependent. A subscriber who is also a member is a separate Patient. | By `patient`. |
| Group (ATR, Provider Access, P2P bulk results) | member | R4 lists Group in the compartment, but a contract Group has thousands of members across every shard. | Treat Group as a **non-compartment** type; hash by id; index members. |
| Task (CDex, PA workflows) | none (never in compartment) | `Task.for` is the patient, but Task hashes by (type, id), so per-patient Task queries broadcast. | Consider a custom compartment extension on `Task.for`. |
| Binary (attachments) | none | Attachment bytes are separated from the patient's DocumentReference. | Hash by id. Acceptable because access is by id. |
| AuditEvent | patient | Patient Access usage metrics are cross-patient aggregations over AuditEvent. | By `patient`. Metrics run offline. |
| Family view | — | A subscriber viewing dependents' EOBs means N single-shard queries on N shards (small fan-out, not a broadcast). | Keeping a family on one shard (by subscriber) makes it one shard, but breaks the "one patient = one shard" rule. |
| Versioned Coverage in EOB | — | CARIN references Coverage **as of date of service** (versioned refs), so includes are vreads of history. | Keep Coverage history on the same shard as current. |

## Implications for the sharding decision

1. **Payer read APIs favor patient-centric.** Patient Access, single-member Payer-to-Payer, CDex, PAS, CRD Coverage,
   RA single-patient, and DEQM patient care-gaps are all one NPC-IDENT step followed by PC-*. Under generic sharding,
   every one of those patient-scoped searches (plus CARIN's mandatory `_include:*`) is a broadcast.
2. **The identify step is the critical NPC dependency.** Eligibility checks, `$member-match`, `$inquire`, and
   `$submit-attachment` resolve by member, subscriber, or claim business identifier inside 5–15 s budgets. Either strategy needs a
   **global identifier index** (Patient/Coverage/Claim identifier → id/shard) to avoid a broadcast on the hottest
   interactive path.
3. **Group-scoped bulk (Provider Access, ATR, RA, DEQM, P2P bulk) is the biggest NPC read workload.** It is async and
   per-member decomposable, so under PC sharding it becomes a parallel per-shard export. The real hot spot is the
   **Group resource itself**: large member arrays, a new version on every `$member-add`, and a rewrite after every
   Provider Access export (lastTransmitted extensions). This is equally bad under both strategies.
4. **Writes:** claims and 834 roster loads are NPC-MULTI-WRITE but member-independent (batch, not transaction), so a
   router can split them per shard. Per-claim transaction bundles are PC-WRITE-BUNDLE, except for embedded
   Practitioner and Organization upserts. Those are replicated types, so they cause **write amplification** under PC sharding.
   Directory maintenance (Plan-Net) has the same amplification.
5. **Family/subscriber semantics** (Coverage, payee) are the main compartment ambiguity. Decide a placement rule
   (beneficiary-first with subscriber pointers is recommended) before committing to patient-centric sharding.
6. **Interactive true-cohort queries are rare in payer APIs.** The prior-auth reviewer worklist is the notable one. It
   is deadline-driven (72 h / 7 days) and should be served from a secondary index or projection under either strategy.

## Sources

- CARIN Blue Button STU2.1 CapabilityStatement: https://hl7.org/fhir/us/carin-bb/STU2.1/CapabilityStatement-c4bb.html
- PDex STU2.1: payertopayerexchange.html, payertopayerbulkexchange.html, provider-access-api.html,
  StructureDefinition-pdex-priorauthorization.html, CapabilityStatement-pdex-server.html under
  https://hl7.org/fhir/us/davinci-pdex/STU2.1/
- HRex `$member-match`: https://hl7.org/fhir/us/davinci-hrex/STU1.1/OperationDefinition-member-match.html
- CRD STU2.1 foundation (prefetch, performance) and hooks: https://hl7.org/fhir/us/davinci-crd/STU2.1/
- DTR STU2.1: https://hl7.org/fhir/us/davinci-dtr/STU2.1/specification.html
- PAS STU2.1: https://hl7.org/fhir/us/davinci-pas/STU2.1/specification.html
- Plan-Net 1.2.0: https://hl7.org/fhir/us/davinci-pdex-plan-net/implementation.html
- ATR STU2.1: https://hl7.org/fhir/us/davinci-atr/STU2.1/spec.html
- CDex STU2.1: direct-query.html, task-based-approach.html, sending-attachments.html under
  https://hl7.org/fhir/us/davinci-cdex/STU2.1/
- Risk Adjustment 2.1.0: https://hl7.org/fhir/us/davinci-ra/report-query.html, report-generation.html
- DEQM STU5 gaps in care: https://hl7.org/fhir/us/davinci-deqm/STU5/gaps-in-care-reporting.html
- CMS-0057-F fact sheet: https://www.cms.gov/newsroom/fact-sheets/cms-interoperability-prior-authorization-final-rule-cms-0057-f
- FHIR R4 Patient CompartmentDefinition: https://hl7.org/fhir/R4/compartmentdefinition-patient.html
- Bulk Data export: https://hl7.org/fhir/uv/bulkdata/STU2/export.html
