# Web research: analytics, population health, quality, public health, research, and AI query patterns

**Source tag:** `web-analytics`. **Rows:** 113 in `patterns.csv`. Every row cites an IG, spec, vendor doc, or paper in `source_ref`.

## Scope and method

Web research covered these areas:
- HL7 IGs: Bulk Data v3, DEQM STU5, Using CQL with FHIR v3 (FHIR Query Patterns), CRMI, QI-Core, eCR, MedMorph, ImmDS, Helios PH Bulk Data, Da Vinci ATR and RA, FHIR to OMOP, SQL on FHIR v2.
- Public-health and federal programs: NHSN dQM / NHSNLink, eCR Now, NSSP, CMS DPC and BCDA.
- Research platforms: MII/CODEX FLARE feasibility, i2b2, TriNetX, Pathling.
- Cloud-vendor analytics docs (Azure Health Data Services / Fabric, Google Cloud Healthcare API, AWS HealthLake).
- AI/LLM papers and tools: LLMonFHIR, semantic QA over FHIR, FHIRPath-QA, MedAgentBench, FHIR MCP servers, text-to-SQL on OMOP.

The `notes` field starts with a **path tag** that answers "does this hit the sharded store?":

| Tag | Meaning |
|---|---|
| `[API]` | FHIR REST search, read, or operation on the operational store |
| `[API-research-copy]` | FHIR search, but against a research FHIR repository loaded by ETL, not the operational EHR store |
| `[API/BULK]`, `[API/FEED]` | Can be done either way; in practice usually the second |
| `[BULK]` | Asynchronous `$export` (or vendor export) |
| `[FEED]` | Change stream or HL7 v2 feed; no FHIR search load |
| `[OFFLINE]` | Runs in a lake, warehouse, or OMOP store; **zero** load on the FHIR server |

Query templates use placeholders. The only literal code is LOINC 4548-4 (A1c), taken from the user's example.

## Bucket shares

These shares count distinct patterns. They are **not** weighted by request volume; see the volume discussion below.

| Slice | Rows | PC | NEUTRAL | NPC |
|---|---|---|---|---|
| All rows | 113 | 33 (29%) | 4 (4%) | 76 (67%) |
| FHIR-API rows only (`[API*]`, excluding BULK, FEED, OFFLINE) | 79 | 32 (41%) | 4 (5%) | 43 (54%) |
| Interactive FHIR-API rows | 30 | 15 (50%) | 1 (3%) | 14 (47%) |

```chart
{
  "data": { "values": [
    { "slice": "All patterns", "bucket": "PC", "rows": 33 },
    { "slice": "All patterns", "bucket": "NEUTRAL", "rows": 4 },
    { "slice": "All patterns", "bucket": "NPC", "rows": 76 },
    { "slice": "FHIR-API only", "bucket": "PC", "rows": 32 },
    { "slice": "FHIR-API only", "bucket": "NEUTRAL", "rows": 4 },
    { "slice": "FHIR-API only", "bucket": "NPC", "rows": 43 },
    { "slice": "Interactive FHIR-API", "bucket": "PC", "rows": 15 },
    { "slice": "Interactive FHIR-API", "bucket": "NEUTRAL", "rows": 1 },
    { "slice": "Interactive FHIR-API", "bucket": "NPC", "rows": 14 }
  ] },
  "semantic_types": { "slice": "Category", "bucket": "Category", "rows": "Count" },
  "chart_spec": {
    "chartType": "Stacked Bar Chart",
    "title": "Analytic patterns look NPC, but the FHIR-API slice is roughly even",
    "subtitle": "Distinct query patterns by bucket (not volume-weighted)",
    "encodings": { "x": "slice", "y": "rows", "color": "bucket" }
  }
}
```

**Category counts (all rows):**
- NPC-BULK 23
- NPC-COHORT 23
- PC-SEARCH 20
- NPC-ENTITY 14
- NPC-SYNC 8
- PC-EVERYTHING 8
- PC-WRITE-BUNDLE 4
- ID-READ 3
- NPC-MULTI-WRITE 3
- NPC-IDENT 2
- NPC-REF 2
- ID-WRITE 1
- NPC-SCAN 1
- PC-INCLUDE 1

**Where the 23 NPC-COHORT patterns are served:**

| Served by | Rows |
|---|---|
| Interactive on the operational FHIR API | 4 |
| Batch on the operational FHIR API | 3 |
| "API or bulk", usually bulk | 4 |
| Research FHIR copy | 5 |
| Offline warehouse | 6 |
| Bulk Cohort Group creation (async) | 1 |

The 4 interactive operational-API cohort rows are:
- the `_has` single-query cohort
- a practitioner's diabetic panel
- a high-risk worklist from stored RiskAssessment scores
- an LLM agent's population count

## Key findings by area

1. **Bulk Data is the standard population access path.** The Bulk Data IG's rationale is that "existing FHIR APIs work well for accessing small amounts of data, but large exports can require hundreds of thousands of requests". Its motivating cases are population health, ACO quality, and research databases.
   - CMS programs (BCDA, DPC), Da Vinci ATR, Helios PH Bulk, i2b2/OMOP ETL, and all three cloud vendors use `$export` (system, Patient, or Group, with `_since` and `_typeFilter`) to feed lakes.
   - `Group/{id}/$export` is a set of per-member compartment reads. Under PC each read is local to one shard, and the work spreads across shards.
2. **Quality measurement (CQL, DEQM) is patient-centric at the query level, even for population measures.** The CQL IG's *FHIR Query Patterns* always include a subject context, e.g. `{Type}?subject=Patient/{{context.patientId}}&code:in={vs}`. Compartment search `Patient/{id}/{Type}` is the preferred form. `$data-requirements` publishes these patterns.
   - `$evaluate-measure` and `$care-gaps` at population, organization, practitioner, or Group level are NPC only in the first step, which enumerates patients. They then fan out to N patients × M data requirements PC-SEARCH queries.
   - Under G each of those queries is a broadcast. Under PC each one hits a single shard.
3. **Public health on the FHIR API is per-patient.**
   - eCR Now uses an NPC trigger (encounter or lab event), then patient-scoped "Trigger Queries" and "Loading Queries".
   - NHSN dQM (NHSNLink) reads a census or patients-of-interest list, then runs daily per-patient queries across about 10 resource types. That is likely the largest recurring public-health load on a hospital FHIR API, and it is ~100% PC-SEARCH after the census step.
   - Immunization forecasting (`$immds-forecast`) is per-patient.
   - Syndromic surveillance (NSSP) is an HL7 v2 ADT feed, not FHIR search. Population immunization sharing uses Group `$export`.
4. **Research cohort discovery is NPC-COHORT, but mostly runs off the operational store.**
   - FLARE (German MII, 33+ university hospitals) translates criteria into FHIR search such as `Condition?code=…`, `Observation?code=…&value-quantity=gt…`, and `_has`. It runs against a separate research FHIR repository loaded by ETL.
   - i2b2 and TriNetX query their own star schema or network store. OMOP consumers query OMOP.
   - Temporal and negation criteria ("within 6 months of", "cannot have") are not expressible in FHIR search, so warehouses are required anyway.
5. **Registries and care-management worklists are the main operational-store NPC-COHORT and NPC-ENTITY load.** Examples:
   - `Observation?code=http://loinc.org|4548-4&value-quantity=gt9&date=ge{d}&_include=Observation:subject`
   - `Patient?general-practitioner={P}&_has:Condition:patient:code:in={vs}`
   - `Task?owner={P}&_include=Task:patient`
   - `RiskAssessment?probability=gt{p}`

   The user's example, "A1c > 9 and not seen in 6 months", **cannot be expressed as one FHIR search**: there is no "most recent value" semantics and no anti-join. It becomes either:
   - (a) a cohort search, then per-patient `_sort=-date&_count=1` and `Encounter?patient&_summary=count` checks (PC), or
   - (b) CMS122-style CQL via `$evaluate-measure?reportType=subject-list` (PC fan-out), or
   - (c) warehouse SQL.

   These worklists usually run nightly and are displayed from a cache, so they are batch, not interactive.
6. **Cloud vendors all steer analytics away from FHIR search:**
   - Azure: `$export` to ADLS (including de-identified export), a FHIR-to-Parquet sync agent, and Fabric healthcare data solutions (bronze, silver, OMOP).
   - Google: streaming of every FHIR change into BigQuery (Analytics V2 schema), plus `fhirStores.export` for backfill.
   - AWS: HealthLake `$export` to S3, with Athena "querying HealthLake tables in place with standard SQL".

   In each case population SQL runs on a separate analytic copy.
7. **AI/LLM traffic against FHIR is overwhelmingly patient-scoped.** Examples:
   - LLMonFHIR makes per-type function calls for one patient.
   - RAG over a record uses `$everything`, `DocumentReference?patient`, or `$summary`.
   - FHIRPath-QA asks patient-specific questions.
   - MedAgentBench tasks are a patient lookup (NPC-IDENT), then patient-scoped reads and writes.
   - Generic FHIR MCP servers are used in patient context.

   Population question answering in the literature is text-to-SQL on OMOP or a warehouse. The one emerging exception is an agent issuing an ad-hoc `Condition?code:in=…&_summary=count` against the live API. It is low volume but high latency, and it miscounts patients versus resources.

## Assessment: how much analytic load hits the FHIR API, and of what kind

These estimates are judgment from the sources, not measured telemetry.

- **Roughly 70–85% of population-scale analytic data volume (rows and bytes) leaves via bulk or change paths** (`$export`, `_since` increments, sync agents, CDC streaming). The analytic queries themselves then run **offline** with zero FHIR search load.
  - Basis: the Bulk IG rationale; CMS BCDA/DPC; Da Vinci ATR and RA (backend engines); FHIR to OMOP; i2b2 ETL; the three cloud vendors' documented architectures; SQL-on-FHIR's lake orientation.
  - These bulk and sync paths are NPC-BULK and NPC-SYNC. They are **shard-parallel scans in both strategies**. Patient-level and Group exports slightly favor PC, because compartment membership is local to a shard.
- **The analytic traffic that does hit the operational FHIR API is mostly patient-scoped (PC) by request count.** By volume, an estimated ~75–90% of these requests are PC-SEARCH or PC-EVERYTHING. The main sources:
  - CQL retrieves (N patients × M data requirements per measure run)
  - NHSNLink per-patient daily acquisition
  - eCR loading queries
  - `$care-gaps` and `$evaluate-measure` per subject
  - LLM and agent calls

  The NPC component is typically one enumeration query (census, panel, roster, or registry cohort) that precedes a PC fan-out.
- **Interactive NPC-COHORT on the operational store is rare.** Its sources:
  - registry and worklist builds (usually nightly, then cached)
  - `_has` semi-joins in care-management apps
  - emerging LLM population counts

  Interactive researcher cohort tools (FLARE, i2b2, TriNetX, BigQuery, Athena, OMOP) run on research replicas or warehouses. **NPC-COHORT is about 20% of patterns, but probably under 5% of analytic requests on the operational FHIR API.** It is still a latency risk, because each query broadcasts to every shard under PC.
- **NPC-ENTITY** (practitioner panels and schedules, organization lists, attribution Groups, `$care-gaps?organization`, `Task?owner`) is the most common *interactive* NPC pattern on the API. It is the case where PC sharding needs a secondary index or broadcast. G sharding handles it no better, because entity-anchored queries scatter in both strategies.

## Implications for sharding

- Quality, public-health, and AI workloads add **per-patient fan-out** volume that patient-centric sharding serves with single-shard queries. Under generic sharding, every one of those queries broadcasts (N × M broadcasts per measure run).
- Population scans (bulk, sync, scan) cost the same in either strategy. Both distribute the work evenly.
- The true PC weak spots are cohort and entity *enumeration* queries:
  - `code` or `value` cohorts
  - `general-practitioner`, `owner`, `practitioner`, and `service-provider` lists
  - `_lastUpdated` windows

  Under PC these broadcast. PC does co-locate `_has` and `_include` subject joins, which G would need to perform across shards.
- **Recommendation signal from this slice:** analytic load favors **patient-centric** sharding, provided bulk and sync paths stay shard-parallel. PC also needs a plan for low-QPS broadcast cohort and entity queries, for example global secondary indexes on `subject` by `code` or on practitioner, or routing such queries to the analytic copy.

## Uncertainties

These items are inferred or unverified:
- the exact query issued by the Azure FHIR-to-Parquet sync agent (assumed `_lastUpdated` window paging)
- FLARE's use of `_elements`
- exact `$risk-gap` parameter names
- `$viewdefinition-export` parameters (v2.1 draft)
- the NHSN census as FHIR search (the source shows a List or CSV)
- population-mode CQL engine pre-filtering
- syndromic-surveillance polling and ADT-alert FHIR analogs

Pattern counts are unweighted. The load estimates above are qualitative and grounded in architecture docs, not production telemetry.

## Main sources
- Bulk Data IG v3: https://hl7.org/fhir/uv/bulkdata/en/ (export.html, group.html)
- Using CQL with FHIR, Query Patterns: https://build.fhir.org/ig/HL7/cql-ig/en/query-patterns.html
- DEQM STU5 operations: https://hl7.org/fhir/us/davinci-deqm/STU5/operations.html
- R4 `$evaluate-measure`: https://hl7.org/fhir/R4/measure-operation-evaluate-measure.html
- NHSN dQM spec: https://www.cdc.gov/nhsn/fhirportal/dqm/ig/1.0.0/specification.html
- NHSN optimizing reporting: https://www.cdc.gov/nhsn/pdfs/FHIR-Optimizing-Reporting.pdf
- eCR Now: https://github.com/CDCgov/eCR-FHIR-app-HCS
- eCR IG: https://hl7.org/fhir/us/ecr/
- ImmDS: https://build.fhir.org/ig/HL7/ImmunizationFHIRDS/en/
- PH Bulk: https://hl7.org/fhir/us/ph-bulk-data/2026May/en/
- NSSP: https://www.cdc.gov/nssp/php/onboarding-resources/implementation-guides.html
- FLARE: https://github.com/medizininformatik-initiative/flare
- CODEX feasibility: https://medinform.jmir.org/2022/5/e36709
- i2b2-etl: https://pmc.ncbi.nlm.nih.gov/articles/PMC9563689/
- FHIR to OMOP: https://hl7.org/fhir/uv/omop/INFORMATIVE1/en/
- SQL on FHIR: https://build.fhir.org/ig/FHIR/sql-on-fhir-v2/
- Pathling: https://pathling.csiro.au/docs
- Da Vinci ATR: https://hl7.org/fhir/us/davinci-atr/STU2/
- Da Vinci RA: https://hl7.org/fhir/us/davinci-ra/2023May/general-guidance.html
- CMS DPC: https://dpc.cms.gov/api-documentation/export-data.html
- CMS BCDA: https://bcda.cms.gov/api-documentation/access-claims-data.html
- Azure: https://learn.microsoft.com/en-us/azure/healthcare-apis/fhir/export-data and https://learn.microsoft.com/en-us/azure/healthcare-apis/fhir/copy-to-synapse
- Fabric OMOP: https://learn.microsoft.com/en-us/industry/healthcare/healthcare-data-solutions/omop-transformations
- Google: https://docs.cloud.google.com/healthcare-api/docs/how-tos/fhir-bigquery-streaming
- AWS: https://docs.aws.amazon.com/healthlake/latest/devguide/reference-fhir-operations-export.html and https://docs.aws.amazon.com/healthlake/latest/devguide/integrating-athena.html
- LLMonFHIR: https://pmc.ncbi.nlm.nih.gov/articles/PMC12144420/
- Semantic QA over FHIR: https://arxiv.org/abs/2501.13687
- FHIRPath-QA: https://arxiv.org/abs/2602.23479
- MedAgentBench: https://stanfordmlgroup.github.io/projects/medagentbench/
- FHIR MCP server: https://github.com/the-momentum/fhir-mcp-server
- Text-to-SQL on OMOP: https://arxiv.org/abs/2403.09226
