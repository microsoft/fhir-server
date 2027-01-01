# FHIR query taxonomy for the sharding-strategy study

Purpose: decide between **patient-centric sharding** (ADR 2611) and **generic sharding** by measuring how much real and
expected FHIR traffic is anchored on one patient. Every source (telemetry, customer query documents, web/IG research)
classifies query patterns with the categories below and writes rows in the common CSV format at the end.

## The two strategies being compared

- **Patient-centric (PC):** a Patient and every resource in its compartment live on the patient's shard
  (hash(Patient.id) → bucket → shard). Reference types (Practitioner, Organization, Location, terminology, etc.) are
  replicated to every shard. Other resources hash by (type, id). Reads by id resolve through a locator (≤ 2 hops).
  Patient-scoped searches go to one shard (plus pointer shards for secondary patients). Everything else broadcasts.
- **Generic (G):** every resource hashes by (type, id), spread evenly. Reads by id go to one shard. Every search is a
  broadcast to all shards; includes, chains and `_has` cross shards; multi-resource transactions are almost always
  cross-shard.

## Buckets and categories

The anchor is what the query is scoped to. Decide the bucket from the anchor, not from the resource type returned.

### Bucket PC: patient-centric (anchored on one patient)

| Code | Category | Examples |
|---|---|---|
| PC-SEARCH | Search scoped to one patient | `Observation?patient=X&code=…`, `Condition?subject=Patient/X`, `Patient/X/MedicationRequest`, `Encounter?patient=X&date=ge…` |
| PC-ENCOUNTER | Search scoped to one encounter or episode (which belongs to one patient) | `Observation?encounter=E`, `Procedure?encounter=E` |
| PC-INCLUDE | Patient-scoped search with `_include`/`_revinclude`/chains | `MedicationRequest?patient=X&_include=MedicationRequest:medication`, `Encounter?patient=X&_revinclude=Provenance:target` |
| PC-EVERYTHING | Whole-record operations for one patient | `Patient/X/$everything`, `Patient/X/$summary` (IPS), patient-level `$export` |
| PC-WRITE-BUNDLE | Transaction/batch bundle whose entries belong to one patient | encounter documentation, lab result bundle, CCDA/HL7v2 conversion of one message |

### Bucket NEUTRAL: by id (single shard in both strategies)

| Code | Category | Examples |
|---|---|---|
| ID-READ | read, vread, instance `_history` by id | `GET Observation/123`, `GET Patient/X` |
| ID-WRITE | create, update, patch, delete of one resource | `PUT Observation/123`, `POST Condition` |

### Bucket NPC: non-patient-centric

| Code | Category | Examples |
|---|---|---|
| NPC-COHORT | Cross-patient clinical criteria: code, value, date, status | `Condition?code=E11`, `Observation?code=4548-4&value-quantity=gt9`, `Patient?_has:Condition:patient:code=…` |
| NPC-ENTITY | Anchored on a non-patient entity: practitioner, organization, location, care team, Group, payer | `Appointment?practitioner=P&date=today`, `Patient?organization=O`, `Encounter?location=L&status=in-progress`, `Patient?general-practitioner=P`, `Group?member=…` |
| NPC-IDENT | Find a resource by business identifier or demographics (often the step *before* patient-centric work) | `Patient?identifier=MRN`, `Patient?family=…&birthdate=…`, `Coverage?identifier=…`, `$match`, `$member-match` |
| NPC-REF | Reference, directory, terminology, conformance data | `Practitioner?name=…`, `Organization?…`, `Location?near=…`, `ValueSet/$expand`, `GET /metadata` |
| NPC-SYNC | Change feeds and polling across the data set | `Observation?_lastUpdated=gt…`, type/system `_history`, subscription catch-up |
| NPC-SCAN | Unfiltered or near-unfiltered type scans and paging | `GET /Observation`, `Patient?_count=1000` with no criteria, `_summary=count` totals |
| NPC-BULK | Bulk and async operations | system/type/Group `$export`, `$import`, bulk delete/update, `$reindex` |
| NPC-MULTI-WRITE | Bundles whose entries span many patients | claims batches, ADT feeds, roster/attribution loads |

Use `UNKNOWN` only when the pattern genuinely cannot be classified, and say why in `notes`.

### Classification rules

1. A query is patient-anchored if it has a parameter that is a **Patient compartment parameter for that resource type**
   (per the FHIR R4 Patient CompartmentDefinition: e.g. `patient`, `subject`, `beneficiary`, `performer` on some types)
   with a Patient target, or uses the compartment path `Patient/{id}/{type}`. `encounter`/`episode-of-care` anchors are
   PC-ENCOUNTER.
2. `subject` without a type is assumed to be a Patient for types whose subject is usually a patient; note it.
3. If a patient-anchored query also has `_include`, `_revinclude`, a chain or `_has`, use PC-INCLUDE.
4. Cross-patient queries that also carry modifiers keep their NPC category; record the modifiers in `modifiers`.
5. Interactive workflows often chain: identify the patient (NPC-IDENT) then fetch their data (PC-*). Record each step as
   its own row and link them with the same `scenario`.

## Output format

Each source writes `patterns.csv` (UTF-8, comma-separated, quoted where needed) and `summary.md` in its own folder
(`web-clinical\`, `web-payer\`, …). The telemetry and customer-docs folders are internal only.

CSV columns, in this order:

| Column | Meaning |
|---|---|
| source | `telemetry`, `customer-docs`, `web-clinical`, `web-payer`, `web-analytics` |
| source_ref | URL + section, IG name/version + page, or the KQL that produced the row |
| scenario | Short workflow name, e.g. "Clinician opens chart", "Daily practitioner schedule", "Diabetes registry refresh" |
| actor | clinician app, patient app, payer system, analytics/batch job, integration engine, public health, etc. |
| interaction | search, read, vread, history, create, update, patch, delete, transaction, batch, operation |
| query_template | FHIR query with values replaced by placeholders, e.g. `Observation?patient={id}&category=laboratory&_sort=-date` |
| category | One code from the tables above |
| bucket | `PC`, `NEUTRAL`, or `NPC` |
| anchor | patient, encounter, practitioner, organization, location, group, identifier, code, time, none, … |
| modifiers | Semicolon list: `_include`, `_revinclude`, `chain`, `_has`, `_sort`, `_total`, `_summary`, `_elements`, `_count`, `_lastUpdated`, `:iterate` |
| frequency_signal | Telemetry: request count over the window. Other sources: `per-chart-open`, `per-encounter`, `per-day`, `per-member-request`, `batch-nightly`, `ad-hoc`, … |
| latency_sensitivity | `interactive` (a person waits), `near-real-time` (system-to-system, seconds), `batch` (minutes+) |
| notes | Anything that affects classification or performance (expected result size, cross-patient includes, required consistency) |

Privacy: never record customer names, hostnames, subscription or tenant ids, or any query parameter values. Anonymize
customers as Customer A, B, …
