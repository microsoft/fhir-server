---------------------------- MODULE PatientEverythingCursor ----------------------------
(***************************************************************************)
(* Bounded model of the Patient $everything multi-phase paging state       *)
(* machine in microsoft/fhir-server at origin/main ea384eeb8.              *)
(*                                                                         *)
(* SVC == src/Microsoft.Health.Fhir.Shared.Core/Features/Operations/       *)
(*        Everything/PatientEverythingService.cs                           *)
(* TOK == .../Everything/EverythingOperationContinuationToken.cs           *)
(* HND == .../Everything/EverythingOperationHandler.cs                     *)
(* SQL == src/Microsoft.Health.Fhir.SqlServer/Features/Search/             *)
(*        SqlServerSearchService.cs                                        *)
(*                                                                         *)
(* One client pages through $everything.  Each HTTP request is the C#      *)
(* method SearchAsync (SVC:92-213), split into micro-steps, one per        *)
(* switch case (SVC:123-180) plus the post-processing block                *)
(* (SVC:182-212).  The backend is the SQL search service.  It sorts by     *)
(* (ResourceTypeId, ResourceSurrogateId) ascending (SQL:1782-1800).  It    *)
(* returns a cursor = the key of the last returned match iff more than     *)
(* MaxItemCount matches remain (SQL:735-740, :764-767, :836-845).  A       *)
(* resumed query adds "PrimaryKey > cursor" with no check of which query   *)
(* produced the cursor (SQL:2009-2058).  Each resource is abstracted to a  *)
(* unique integer key in that global order.                                *)
(*                                                                         *)
(* Ghost fields record each cursor's provenance (shape, phase, patient);   *)
(* the C# string carries only [typeId, surrogateId].                       *)
(***************************************************************************)
EXTENDS Naturals, FiniteSets, Sequences, TLC

CONSTANTS
    Null,             \* model value standing for C# null
    RootKeys,         \* key slots (global PK order) of the root patient's data
    LinkKeys,         \* key slots of each seealso-linked patient's data
    NumLinksChoices,  \* subset of 0..Len(Links): how many seealso links the root has
    PageSize,         \* SQL MaxItemCount (DefaultItemCountPerSearch, SearchOptionsFactory.cs:388)
    IncChoices,       \* subset of BOOLEAN: may phase 0 be non-empty after _type/_since filtering
    RangeChoices,     \* subset of BOOLEAN: start/end supplied (phase 1 enabled, SVC:140)
    R5Choices,        \* subset of BOOLEAN: FHIR R5 (no phase 3, SVC:163, :190, :440)
    FixPersistPhase,  \* proposed fix F1: SVC:186 also persists token.Phase = phase
    FixClearCursor,   \* proposed fix F2: clear the incoming cursor at every in-request "goto case"
    Mutation,         \* fault injection: "none" | "noSeeAlsoReset" | "noAdvanceCursorClear" | "phase0Cursor" | "dropCursor"
    MaxEnv,           \* bound on concurrent data changes between pages
    AllowDelete,      \* env may delete / update-out-of-filter a resource
    AllowInsert,      \* env may insert / update-into-filter a resource
    AllowPhase0Flip   \* env may change whether phase 0 is non-empty (patient created/updated into _since)

ASSUME PageSize \in Nat \ {0}
ASSUME Mutation \in {"none", "noSeeAlsoReset", "noAdvanceCursorClear", "phase0Cursor", "dropCursor"}

\* Sorted seealso link ids of the pinned parent version (SVC:363-398).  The root uses the
\* first NumLinks of them.  This is fixed in the spec because TLC .cfg files cannot hold tuples.
Links   == <<"l1", "l2">>
Root    == "root"
Pats    == {Root} \cup {Links[i] : i \in 1..Len(Links)}
KeysOf(p) == IF p = Root THEN RootKeys ELSE LinkKeys
\* "date"   : clinical-date type in [start,end] (phase 1 shape, SVC:476-479)
\* "nodate" : compartment type that is not a clinical-date type (phase 2 with range, SVC:528-533)
\* "dev"    : Device with patient=<id> (phase 3, SVC:446-449; part of the compartment in R5)
Classes == {"none", "date", "nodate", "dev"}
Shapes  == {"inc", "date", "nodate", "comp", "dev"}
\* Key 0 stands for the phase-0 bundle (Patient + _include'd resources, SVC:227-237).
Items   == UNION {{<<p, k>> : k \in {0} \cup KeysOf(p)} : p \in Pats}
MaxKey  == LET all == RootKeys \cup LinkKeys IN CHOOSE m \in all : \A x \in all : x <= m
LinkIndex(p) == CHOOSE i \in 1..Len(Links) : Links[i] = p

Cursor   == [key : 0..MaxKey, shape : Shapes, phase : 0..3, pat : Pats]
Token    == [phase : 0..3, ict : Cursor \cup {Null}, link : Pats \cup {Null}]
NoResult == [res |-> {}, ct |-> Null]

VARIABLES
    data,       \* [Pats -> [Keys -> Classes]]   backend contents (after _type/_since filters)
    inc,        \* [Pats -> BOOLEAN]             phase-0 page non-empty after SVC:256-266 filters
    numLinks,   \* number of seealso links on the pinned parent version (SVC:339, :363-394)
    hasRange,   \* start /= null \/ end /= null  (SVC:140, :157)
    isR5,       \* _modelInfoProvider.Version >= R5
    clientTok,  \* decoded `ct` of the last bundle's next link (Null before the first request)
    pc,         \* "idle" | "case0".."case3" | "post" | "done"
    tok,        \* request-local EverythingOperationContinuationToken (SVC:101-103)
    phase,      \* request-local `phase` (SVC:122)
    enc,        \* request-local encodedInternalContinuationToken (SVC:111-113)
    sr,         \* request-local searchResult
    returned,   \* [Items -> 0..2] times each item reached the client (history)
    unstable,   \* items touched by a concurrent change (exempt from completeness)
    envCount,   \* number of concurrent changes so far
    foreignFed, \* history: some backend search got a cursor produced by another query shape
    hopBad      \* history: a seealso hop produced a token with Phase /= 0 or a cursor

vars == <<data, inc, numLinks, hasRange, isR5, clientTok, pc, tok, phase, enc, sr,
          returned, unstable, envCount, foreignFed, hopBad>>

Visited == {Root} \cup {Links[i] : i \in 1..numLinks}

(* @link {"bind":[{"id":"pe::isProcessingSeeAlsoLink","source":{
  "symbol":"P:Microsoft.Health.Fhir.Core.Features.Operations.Everything.EverythingOperationContinuationToken.IsProcessingSeeAlsoLink"}}]} *)
\* SVC:117-120 resourceId = token.IsProcessingSeeAlsoLink ? token.CurrentSeeAlsoLinkId : resourceId (TOK:37-43)
CurPat(t) == IF t.link = Null THEN Root ELSE t.link

(* @link {"bind":[{"id":"pe::newToken","source":{
  "symbol":"M:Microsoft.Health.Fhir.Core.Features.Operations.Everything.EverythingOperationContinuationToken.#ctor"}}]} *)
\* TOK:19-23  Phase = 0, InternalContinuationToken = null; CurrentSeeAlsoLinkId defaults to null
NewToken == [phase |-> 0, ict |-> Null, link |-> Null]

CaseLabel(ph) == CASE ph = 0 -> "case0" [] ph = 1 -> "case1" [] ph = 2 -> "case2" [] ph = 3 -> "case3"

----------------------------------------------------------------------------------------
(* Backend: SqlServerSearchService semantics for the queries built in SVC. *)

InShape(c, s) ==
    CASE s = "date"   -> c = "date"
      [] s = "nodate" -> c = "nodate" \/ (isR5 /\ c = "dev")
      [] s = "comp"   -> c \in {"date", "nodate"} \/ (isR5 /\ c = "dev")
      [] s = "dev"    -> ~isR5 /\ c = "dev"
      [] OTHER        -> FALSE

Max(S) == CHOOSE x \in S : \A y \in S : y <= x

\* SQL:2053-2058: PrimaryKey > cursor.  The SQL code never checks which query issued the cursor.
Matches(p, s, cur) == {k \in KeysOf(p) : InShape(data[p][k], s) /\ (cur = Null \/ k > cur.key)}
PageOf(M) == {k \in M : Cardinality({j \in M : j < k}) < PageSize}

(* @link {"bind":[{"id":"pe::sqlSearch","source":{
  "symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.SqlServerSearchService.SearchAsync(Microsoft.Health.Fhir.Core.Features.Search.SearchOptions,System.Threading.CancellationToken)"}}]} *)
\* SQL:735-740 moreResults; SQL:836-845 cursor = key of last returned match
Search(p, s, ph, cur) ==
    LET M == Matches(p, s, cur)
        P == PageOf(M)
    IN [res |-> {<<p, k>> : k \in P},
        ct  |-> IF Cardinality(M) > PageSize
                  THEN [key |-> Max(P), shape |-> s, phase |-> ph, pat |-> p]
                  ELSE Null]

IsForeign(cur, s, p) == cur # Null /\ (cur.shape # s \/ cur.pat # p)

\* Cursor passed to the next phase after an in-request "goto case" (SVC:132, :143, :150, :168).
FallEnc == IF FixClearCursor THEN Null ELSE enc

----------------------------------------------------------------------------------------

Init ==
    /\ numLinks \in NumLinksChoices
    /\ hasRange \in RangeChoices
    /\ isR5 \in R5Choices
    /\ \E r \in [RootKeys -> Classes], ls \in [1..Len(Links) -> [LinkKeys -> Classes]] :
          /\ \A i \in 1..Len(Links) : i > numLinks => ls[i] = [k \in LinkKeys |-> "none"]
          /\ data = [p \in Pats |-> IF p = Root THEN r ELSE ls[LinkIndex(p)]]
    /\ inc \in {f \in [Pats -> BOOLEAN] :
                  \A p \in Pats : IF p \in Visited THEN f[p] \in IncChoices ELSE f[p] = FALSE}
    /\ clientTok = Null
    /\ pc = "idle"
    /\ tok = Null
    /\ phase = 0
    /\ enc = Null
    /\ sr = NoResult
    /\ returned = [i \in Items |-> 0]
    /\ unstable = {}
    /\ envCount = 0
    /\ foreignFed = FALSE
    /\ hopBad = FALSE

\* Start of SearchAsync for token t: SVC:101-122 (also the recursive call at SVC:208).
Begin(t) ==
    /\ tok' = t
    /\ enc' = t.ict                 \* SVC:111-113 computed ONCE per invocation
    /\ phase' = t.phase             \* SVC:122
    /\ pc' = CaseLabel(t.phase)     \* SVC:123 switch (phase); SVC:105 bounds 0..3 hold by TypeOK
    /\ sr' = NoResult

\* Return a page to the client and build the next link (SVC:212, HND:54-67, BundleFactory.cs:125-133).
\* HND:63 post-filters entries but keeps the continuation token; modeled as part of `data`.
Return(t) ==
    /\ returned' = [i \in Items |-> IF i \in sr.res
                                      THEN IF returned[i] < 2 THEN returned[i] + 1 ELSE 2
                                      ELSE returned[i]]
    /\ clientTok' = t
    /\ pc' = IF t = Null THEN "done" ELSE "idle"
    /\ tok' = Null /\ phase' = 0 /\ enc' = Null /\ sr' = NoResult

(* @link {"bind":[{"id":"pe::request","source":{
  "symbol":"M:Microsoft.Health.Fhir.Core.Features.Operations.Everything.EverythingOperationHandler.HandleAsync(Microsoft.Health.Fhir.Core.Messages.Everything.EverythingOperationRequest,System.Threading.CancellationToken)"}}]} *)
\* HND:43-61 -> SVC:101-103: decode `ct`, or create a new token when ct is empty.  SVC:105-108 phase range check.
ClientRequest ==
    /\ pc = "idle"
    /\ Begin(IF clientTok = Null THEN NewToken ELSE clientTok)
    /\ UNCHANGED <<data, inc, numLinks, hasRange, isR5, clientTok, returned, unstable,
                   envCount, foreignFed, hopBad>>

(* @link {"bind":[{"id":"pe::case0","source":{
  "symbol":"M:Microsoft.Health.Fhir.Core.Features.Operations.Everything.PatientEverythingService.SearchIncludes(System.String,System.String,Microsoft.Health.Fhir.Core.Models.PartialDateTime,System.Collections.Generic.IReadOnlyList{System.String},Microsoft.Health.Fhir.Core.Features.Operations.Everything.EverythingOperationContinuationToken,System.Threading.CancellationToken)"}}]} *)
\* SVC:126-135.  SearchIncludes (SVC:215-269) never passes the incoming cursor (SVC:227-236)
\* but returns the backend cursor (SVC:268).  SQL returns no cursor for an `_id=` search
\* (at most one match; SQL:735-740).  Mutation "phase0Cursor" models a backend that does (H4).
Case0 ==
    /\ pc = "case0"
    /\ LET p == CurPat(tok)
           r == [res |-> IF inc[p] THEN {<<p, 0>>} ELSE {},
                 ct  |-> IF Mutation = "phase0Cursor"
                           THEN [key |-> 0, shape |-> "inc", phase |-> 0, pat |-> p]
                           ELSE Null]
       IN /\ sr' = r
          /\ IF r.res = {} /\ r.ct = Null
               THEN /\ phase' = 1 /\ pc' = "case1" /\ enc' = FallEnc     \* SVC:129-133
               ELSE /\ pc' = "post" /\ UNCHANGED <<phase, enc>>          \* SVC:135
    /\ UNCHANGED <<data, inc, numLinks, hasRange, isR5, clientTok, tok, returned, unstable,
                   envCount, foreignFed, hopBad>>

(* @link {"bind":[{"id":"pe::case1","source":{
  "symbol":"M:Microsoft.Health.Fhir.Core.Features.Operations.Everything.PatientEverythingService.SearchCompartmentWithDate(System.String,Microsoft.Health.Fhir.Core.Models.PartialDateTime,Microsoft.Health.Fhir.Core.Models.PartialDateTime,Microsoft.Health.Fhir.Core.Models.PartialDateTime,System.Collections.Generic.IReadOnlyList{System.String},System.String,System.Threading.CancellationToken)"}}]} *)
\* SVC:138-153
Case1 ==
    /\ pc = "case1"
    /\ IF ~hasRange
         THEN /\ phase' = 2 /\ pc' = "case2" /\ enc' = FallEnc               \* SVC:140-144
              /\ UNCHANGED <<sr, foreignFed>>
         ELSE LET p == CurPat(tok)
                  r == Search(p, "date", 1, enc)                             \* SVC:146, :506-513
              IN /\ sr' = r
                 /\ foreignFed' = (foreignFed \/ IsForeign(enc, "date", p))
                 /\ IF r.res = {} /\ r.ct = Null
                      THEN /\ phase' = 2 /\ pc' = "case2" /\ enc' = FallEnc  \* SVC:147-151
                      ELSE /\ pc' = "post" /\ UNCHANGED <<phase, enc>>       \* SVC:153
    /\ UNCHANGED <<data, inc, numLinks, hasRange, isR5, clientTok, tok, returned, unstable,
                   envCount, hopBad>>

(* @link {"bind":[{"id":"pe::case2","source":{
  "symbol":"M:Microsoft.Health.Fhir.Core.Features.Operations.Everything.PatientEverythingService.SearchCompartmentWithoutDate(System.String,System.String,Microsoft.Health.Fhir.Core.Models.PartialDateTime,System.Collections.Generic.IReadOnlyList{System.String},System.String,Microsoft.Health.Fhir.Core.Features.Operations.Everything.EverythingOperationContinuationToken,System.Threading.CancellationToken)"}},
  {"id":"pe::case2nr","source":{
  "symbol":"M:Microsoft.Health.Fhir.Core.Features.Operations.Everything.PatientEverythingService.SearchCompartment(System.String,System.String,Microsoft.Health.Fhir.Core.Models.PartialDateTime,System.Collections.Generic.IReadOnlyList{System.String},System.String,Microsoft.Health.Fhir.Core.Features.Operations.Everything.EverythingOperationContinuationToken,System.Threading.CancellationToken)"}}]} *)
\* SVC:156-172.  Without a range: SearchCompartment (SVC:562-599).
\* With a range: SearchCompartmentWithoutDate (SVC:516-560).
Case2 ==
    /\ pc = "case2"
    /\ LET p == CurPat(tok)
           s == IF hasRange THEN "nodate" ELSE "comp"
           r == Search(p, s, 2, enc)
       IN /\ sr' = r
          /\ foreignFed' = (foreignFed \/ IsForeign(enc, s, p))
          /\ IF ~isR5 /\ r.res = {} /\ r.ct = Null
               THEN /\ phase' = 3 /\ pc' = "case3" /\ enc' = FallEnc         \* SVC:163-170
               ELSE /\ pc' = "post" /\ UNCHANGED <<phase, enc>>              \* SVC:172
    /\ UNCHANGED <<data, inc, numLinks, hasRange, isR5, clientTok, tok, returned, unstable,
                   envCount, hopBad>>

(* @link {"bind":[{"id":"pe::case3","source":{
  "symbol":"M:Microsoft.Health.Fhir.Core.Features.Operations.Everything.PatientEverythingService.SearchRevinclude(System.String,Microsoft.Health.Fhir.Core.Models.PartialDateTime,System.Collections.Generic.IReadOnlyList{System.String},System.String,System.Threading.CancellationToken)"}}]} *)
\* SVC:175-177.  SearchRevinclude returns an empty result for R5 (SVC:440-444).
Case3 ==
    /\ pc = "case3"
    /\ LET p == CurPat(tok)
           r == Search(p, "dev", 3, enc)
       IN /\ sr' = r
          /\ foreignFed' = (foreignFed \/ (~isR5 /\ IsForeign(enc, "dev", p)))
          /\ pc' = "post"
    /\ UNCHANGED <<data, inc, numLinks, hasRange, isR5, clientTok, tok, phase, enc, returned,
                   unstable, envCount, hopBad>>

(* @link {"bind":[{"id":"pe::nextSeeAlso","source":{
  "symbol":"M:Microsoft.Health.Fhir.Core.Features.Operations.Everything.PatientEverythingService.CheckForNextSeeAlsoLinkAndSetToken(System.String,Microsoft.Health.Fhir.Core.Features.Operations.Everything.EverythingOperationContinuationToken,System.Threading.CancellationToken)"}}]} *)
\* SVC:329-429, with the link list pinned to ParentPatientVersionId (SVC:339).
\* Returns the hopped token, or Null when no next link exists.
NextLinkIdx(t) ==
    IF t.link = Null THEN 1                     \* SVC:401-405
    ELSE LinkIndex(t.link) + 1                  \* SVC:409-411
HopToken(t) ==
    LET i == NextLinkIdx(t) IN
    IF i > numLinks THEN Null                   \* SVC:390-394 / :416-420
    ELSE IF Mutation = "noSeeAlsoReset"
           THEN [t EXCEPT !.link = Links[i]]                                  \* fault: drop SVC:425-426
           ELSE [t EXCEPT !.link = Links[i], !.phase = 0, !.ict = Null]       \* SVC:414, :425-426

(* @link {"bind":[{"id":"pe::post","source":{
  "symbol":"M:Microsoft.Health.Fhir.Core.Features.Operations.Everything.PatientEverythingService.SearchAsync(System.String,Microsoft.Health.Fhir.Core.Models.PartialDateTime,Microsoft.Health.Fhir.Core.Models.PartialDateTime,Microsoft.Health.Fhir.Core.Models.PartialDateTime,System.String,System.String,System.Threading.CancellationToken)",
  "syntax":"IfStatement","tokens":"if (searchResult.ContinuationToken != null)"}}]} *)
\* SVC:182-212
Post ==
    /\ pc = "post"
    /\ IF sr.ct # Null
         THEN \* SVC:183-189: only InternalContinuationToken is written; token.Phase is NOT (H1/H2).
              /\ Return(IF Mutation = "dropCursor"
                          THEN [tok EXCEPT !.phase = IF FixPersistPhase THEN phase ELSE @]
                          ELSE [tok EXCEPT !.ict = sr.ct,
                                           !.phase = IF FixPersistPhase THEN phase ELSE @])
              /\ UNCHANGED hopBad
       ELSE IF phase < 2 \/ (~isR5 /\ phase = 2)
         THEN \* SVC:190-199
              /\ Return([tok EXCEPT !.phase = phase + 1,
                                    !.ict = IF Mutation = "noAdvanceCursorClear" THEN @ ELSE Null])
              /\ UNCHANGED hopBad
         ELSE \* SVC:200-210
              LET next == HopToken(tok)
              IN /\ hopBad' = (hopBad \/ (next # Null /\ (next.phase # 0 \/ next.ict # Null)))
                 /\ IF sr.res = {} /\ next # Null
                      THEN /\ Begin(next)                       \* SVC:205-209 recursive SearchAsync
                           /\ UNCHANGED <<returned, clientTok>>
                      ELSE Return(next)
    /\ UNCHANGED <<data, inc, numLinks, hasRange, isR5, unstable, envCount, foreignFed>>

----------------------------------------------------------------------------------------
(* Environment: concurrent writers between two page requests (no snapshot isolation    *)
(* across pages).  A change is a delete, an insert, or an update that moves a resource  *)
(* in or out of the filtered set.  The changed item is marked unstable.                  *)

EnvGuard == pc = "idle" /\ clientTok # Null /\ envCount < MaxEnv

EnvDelete ==
    /\ EnvGuard /\ AllowDelete
    /\ \E p \in Visited, k \in RootKeys \cup LinkKeys :
          /\ k \in KeysOf(p) /\ data[p][k] # "none" /\ <<p, k>> \notin unstable
          /\ data' = [data EXCEPT ![p][k] = "none"]
          /\ unstable' = unstable \cup {<<p, k>>}
    /\ envCount' = envCount + 1
    /\ UNCHANGED <<inc, numLinks, hasRange, isR5, clientTok, pc, tok, phase, enc, sr, returned,
                   foreignFed, hopBad>>

\* A new SQL surrogate id is larger than all existing ones, but the global key is
\* (ResourceTypeId, surrogateId).  So a new resource of another type can sort anywhere
\* relative to the existing keys of other types.
EnvInsert ==
    /\ EnvGuard /\ AllowInsert
    /\ \E p \in Visited, k \in RootKeys \cup LinkKeys, c \in {"date", "nodate", "dev"} :
          /\ k \in KeysOf(p) /\ data[p][k] = "none" /\ <<p, k>> \notin unstable
          /\ data' = [data EXCEPT ![p][k] = c]
          /\ unstable' = unstable \cup {<<p, k>>}
    /\ envCount' = envCount + 1
    /\ UNCHANGED <<inc, numLinks, hasRange, isR5, clientTok, pc, tok, phase, enc, sr, returned,
                   foreignFed, hopBad>>

EnvPhase0Flip ==
    /\ EnvGuard /\ AllowPhase0Flip
    /\ \E p \in Visited :
          /\ inc' = [inc EXCEPT ![p] = ~@]
          /\ unstable' = unstable \cup {<<p, 0>>}
    /\ envCount' = envCount + 1
    /\ UNCHANGED <<data, numLinks, hasRange, isR5, clientTok, pc, tok, phase, enc, sr, returned,
                   foreignFed, hopBad>>

Finished == pc = "done" /\ UNCHANGED vars

Service == ClientRequest \/ Case0 \/ Case1 \/ Case2 \/ Case3 \/ Post

Next == Service \/ EnvDelete \/ EnvInsert \/ EnvPhase0Flip \/ Finished

Spec == Init /\ [][Next]_vars /\ WF_vars(Service)

----------------------------------------------------------------------------------------
(* Properties *)

TypeOK ==
    /\ clientTok \in Token \cup {Null}
    /\ tok \in Token \cup {Null}
    /\ pc \in {"idle", "case0", "case1", "case2", "case3", "post", "done"}
    /\ phase \in 0..3
    /\ enc \in Cursor \cup {Null}
    /\ sr.ct \in Cursor \cup {Null}
    /\ returned \in [Items -> 0..2]
    /\ unstable \subseteq Items
    /\ envCount \in 0..MaxEnv

\* TOK:26, :29 -- a stored InternalContinuationToken was produced by the phase recorded in
\* token.Phase, for the patient the token is processing.
CursorPhaseProvenance ==
    (pc = "idle" /\ clientTok # Null /\ clientTok.ict # Null) =>
        /\ clientTok.ict.phase = clientTok.phase
        /\ clientTok.ict.pat = CurPat(clientTok)

\* Every backend search receives either null or a cursor produced by the same query shape.
NoForeignCursor == ~foreignFed

NoDuplicate == \A i \in Items : returned[i] <= 1

Expected ==
    {<<p, 0>> : p \in {q \in Visited : inc[q]}}
      \cup {<<p, k>> \in Items : p \in Visited /\ k # 0 /\ data[p][k] # "none"}

\* Once paging ends (null next link), every item that existed the whole time was returned once.
Complete == pc = "done" => \A i \in Expected \ unstable : returned[i] = 1

ExactlyOnce == NoDuplicate /\ Complete

\* SVC:423-428 -- a hop to a seealso patient yields Phase = 0 and a null cursor.
SeeAlsoReset == ~hopBad

\* Under fairness of the service and the client, paging eventually returns a null next link.
Termination == <>(pc = "done")

=========================================================================================
