------------------------------- MODULE Model -------------------------------
(***************************************************************************)
(* Hard-delete "invisible" (RawResource = 0xF) row lifecycle vs           *)
(* precondition / AllowCreate checks, history paging, history counts and  *)
(* the InvisibleHistoryCleanupWatchdog watermark.                          *)
(*                                                                         *)
(* Source: microsoft/fhir-server origin/main ea384eeb8.                   *)
(* All paths below are relative to                                         *)
(* src/Microsoft.Health.Fhir.SqlServer/Features/ unless prefixed.          *)
(*   DS  = Storage/SqlServerFhirDataStore.cs                               *)
(*   SC  = Storage/SqlStoreClient.cs                                       *)
(*   SS  = Search/SqlServerSearchService.cs                                *)
(*   QG  = Search/Expressions/Visitors/QueryGenerators/SqlQueryGenerator.cs*)
(*   WD  = Watchdogs/InvisibleHistoryCleanupWatchdog.cs                    *)
(*   HDR = Schema/Sql/Sprocs/HardDeleteResource.sql                        *)
(*   MR  = Schema/Sql/Sprocs/MergeResources.sql                            *)
(*   MDI = Schema/Sql/Sprocs/MergeResourcesDeleteInvisibleHistory.sql      *)
(*   GT  = Schema/Sql/Sprocs/GetTransactions.sql                           *)
(*   RT  = Schema/Sql/Tables/Resource.sql                                  *)
(*   CSS = src/Microsoft.Health.Fhir.Core/Features/Search/SearchService.cs *)
(*                                                                         *)
(* A row is one dbo.Resource row. Model fields:                           *)
(*   rid  ResourceId            ver  Version        sid ResourceSurrogateId*)
(*   hist IsHistory             del  IsDeleted                             *)
(*   inv  RawResource = 0xF     htx  HistoryTransactionId (0 = NULL)       *)
(* ResourceSurrogateId = TransactionId + index (DS:450); every modelled   *)
(* transaction writes at most one row, so sid = transaction id.           *)
(***************************************************************************)
EXTENDS Integers, Sequences, FiniteSets, TLC

CONSTANTS
    ResIds,             \* resource ids of ONE resource type
    MaxTx,              \* bound on MergeResourcesBeginTransaction calls
    PageSize,           \* SearchOptions.MaxItemCount (_count)
    NumWriters,         \* concurrent API writers (each holds one open transaction)
    CC,                 \* SupportsResourceChangeCapture /\ InvisibleHistory.IsEnabled <> 0
    \* ---- proposed fixes ----
    FixVisibility,      \* H1: MergeInternalAsync validates against the VISIBLE current row
    FixHistoryFilter,   \* H2/H3: SQL history/count excludes RawResource = 0xF rows
    FixWatermark,       \* H5: cleanup watermark only advances over a contiguous aged prefix
    FixRetag,           \* H6: hard delete re-tags the resource's existing 0xF rows with its own HistoryTransactionId
    \* ---- fault-injection mutations (applied on top of Fixed) ----
    MutNoAllowCreate,   \* delete DS:340-344
    MutMoveSkipOnly,    \* "naive" paging fix: test moreResults (SS:735) before the invisible skip (SS:728)
    MutCountRaw,        \* count_big ignores the 0xF filter
    MutIfMatchInvisible \* If-Match (DS:303) still compares against the invisible row

ASSUME PageSize \in Nat \ {0} /\ NumWriters \in Nat \ {0} /\ MaxTx \in Nat

NoRow == [rid |-> 0, ver |-> 0, sid |-> 0, hist |-> FALSE, del |-> FALSE, inv |-> FALSE, htx |-> 0]
Txs   == 1..MaxTx
Max(S) == CHOOSE x \in S : \A y \in S : y <= x
Min2(a, b) == IF a < b THEN a ELSE b

VARIABLES
    (* @link {"bind":[{"id":"fvdel::rows","source":{"symbol":"T:Microsoft.Health.Fhir.SqlServer.Features.Storage.SqlServerFhirDataStore"}}]} *)
    rows,        \* dbo.Resource (RT:22-39)
    clock,       \* last TransactionId handed out by MergeResourcesBeginTransaction
    txState,     \* dbo.Transactions.IsCompleted: "none" | "open" | "done"
    endRank,     \* order of dbo.Transactions.EndDate (MergeResourcesCommitTransaction.sql:21)
    endSeq,
    aged,        \* transactions with EndDate <= now - RetentionPeriodDays (WD:47, :61; GT:20)
    removed,     \* Transactions.InvisibleHistoryRemovedDate IS NOT NULL (WD:72)
    lastCleaned, \* Parameters 'InvisibleHistoryCleanupWatchdog.LastCleanedUpTransactionId' (WD:59, :76)
    pending,     \* writer -> open transaction id (0 = idle)
    vis          \* max Transactions.IsVisible=1 id (MergeResourcesGetTransactionVisibility.sql:10; 0 = none)

vars == <<rows, clock, txState, endRank, endSeq, aged, removed, lastCleaned, pending, vis>>

RowsOfIn(r, R) == {x \in R : x.rid = r}
RowsOf(r)      == RowsOfIn(r, rows)

\* Current row incl. invisible: GetResources.sql:57-59 (IsHistory = 0, no 0xF filter) read by
\* DS:270-271 GetAsync(..., includeInvisible: true). Unique filtered index RT:54-65 => at most one.
CurIn(r, R) == IF \E x \in RowsOfIn(r, R) : ~x.hist
               THEN CHOOSE x \in RowsOfIn(r, R) : ~x.hist
               ELSE NoRow
Cur(r) == CurIn(r, rows)

\* DS:346 (new -> "1") and DS:414-418 (existing incl. invisible -> N+1).
NextVersionIn(r, R) == LET c == CurIn(r, R) IN IF c = NoRow THEN 1 ELSE c.ver + 1
NextVersion(r) == NextVersionIn(r, rows)

Visible(R)    == {x \in R : ~x.inv}
VisibleSids(R) == {x.sid : x \in Visible(R)}

\* MergeResourcesAdvanceTransactionVisibility.sql:23-34: the visibility it would set now = highest id
\* below the first not-completed transaction.
Visibility == Max({v \in 0..clock : \A t \in 1..v : txState[t] = "done"})

---------------------------------------------------------------------------
(* Writes. Each API write = MergeResourcesBeginTransaction (DS:274 / HDR:14) followed by
   one atomic SQL statement batch that also completes the transaction
   (MR:417-418 / HDR:63). Splitting Begin from Complete lets two writers
   commit out of TransactionId order. *)

(* @link {"bind":[{"id":"fvdel::begin","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Storage.SqlStoreClient.MergeResourcesBeginTransactionAsync(System.Int32,System.Threading.CancellationToken,System.Nullable{System.DateTime},System.Boolean)"}}]} *)
Begin(w) ==
    /\ pending[w] = 0
    /\ clock < MaxTx
    /\ clock' = clock + 1
    /\ pending' = [pending EXCEPT ![w] = clock + 1]
    /\ txState' = [txState EXCEPT ![clock + 1] = "open"]
    /\ UNCHANGED <<rows, endRank, endSeq, aged, removed, lastCleaned, vis>>

\* MergeResourcesCommitTransaction.sql:18-24 sets IsCompleted = 1, EndDate = getUTCdate().
Complete(w, newRows) ==
    LET t == pending[w] IN
    /\ rows' = newRows
    /\ pending' = [pending EXCEPT ![w] = 0]
    /\ txState' = [txState EXCEPT ![t] = "done"]
    /\ endSeq' = endSeq + 1
    /\ endRank' = [endRank EXCEPT ![t] = endSeq + 1]
    /\ UNCHANGED <<clock, aged, removed, lastCleaned, vis>>

\* MR:110-125 treatment of the previous current row (found by MR:94-98 LEFT JOIN on IsHistory = 0,
\* which does NOT filter 0xF). keepHist = KeepHistory && metaHistory (DS:473; DS:407-411).
PrevAfter(cur, keepHist, t) ==
    IF cur = NoRow THEN {}
    ELSE IF keepHist THEN {[cur EXCEPT !.hist = TRUE]}                                  \* MR:112-114
    ELSE IF CC THEN {[cur EXCEPT !.hist = TRUE, !.inv = TRUE, !.htx = t]}            \* MR:117-123
    ELSE {}                                                                          \* MR:124-125

(* Successful create / update / resurrect / soft-delete through MergeInternalAsync.
   Validation failures (412/404/405/400/409) do not write and are evaluated as pure
   request outcomes below; AllowCreate=true, no If-Match is the writing path.
   isDel = TRUE is DeletionService soft delete (Shared.Core .../Delete/DeletionService.cs:138). *)
(* @link {"bind":[{"id":"fvdel::merge","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Storage.SqlServerFhirDataStore.MergeInternalAsync(System.Collections.Generic.IReadOnlyList{Microsoft.Health.Fhir.Core.Features.Persistence.ResourceWrapperOperation},System.Boolean,System.Boolean,System.Boolean,System.Boolean,System.Boolean,System.Boolean,System.Boolean,System.Threading.CancellationToken,System.Action{System.Nullable{System.Int64}})"}}]} *)
Merge(w, r, keepHist, isDel) ==
    LET t   == pending[w]
        cur == Cur(r)                                        \* DS:270-271, DS:297
        chk == IF FixVisibility /\ cur # NoRow /\ cur.inv THEN NoRow ELSE cur
        nv  == NextVersion(r)                                \* DS:346 / DS:414-418
        new == [rid |-> r, ver |-> nv, sid |-> t, hist |-> FALSE, del |-> isDel,
                inv |-> FALSE, htx |-> 0]                    \* MR:165-169
    IN
    /\ t # 0
    \* soft delete of absent (DS:323-327) or already-deleted (DS:380-385) resource: outcome null, no write
    /\ isDel => (chk # NoRow /\ ~chk.del)
    \* MR:102-103: Version <= PreviousVersion or SurrogateId <= PreviousSurrogateId -> 50409 (see Abort)
    /\ cur # NoRow => t > cur.sid
    \* RT:46-51 unique (ResourceTypeId, ResourceId, Version) -> 2601 -> 50409 (MR:432-433) (see Abort)
    /\ ~\E x \in RowsOf(r) : x.ver = nv
    /\ Complete(w, IF cur = NoRow THEN rows \cup {new}
                   ELSE (rows \ {cur}) \cup PrevAfter(cur, keepHist, t) \cup {new})

(* dbo.HardDeleteResource. keepCur = TRUE is $purge-history (DeletionService.cs:152),
   FALSE is hard delete (DeletionService.cs:149). CC = SupportsResourceChangeCapture
   passed by DS:1051-1054 / SC:46-54. *)
(* @link {"bind":[{"id":"fvdel::harddelete","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Storage.SqlStoreClient.HardDeleteAsync(System.Int16,System.String,System.Boolean,System.Boolean,System.Threading.CancellationToken)"}}]} *)
HardDelete(w, r, keepCur) ==
    LET t      == pending[w]
        target == {x \in RowsOf(r) : (~keepCur \/ x.hist) /\ ~x.inv}   \* HDR:28-31 / HDR:35-38
        \* proposed fix: also SET HistoryTransactionId = @TransactionId on the resource's existing 0xF rows,
        \* so MDI:21 removes the whole resource in one statement
        retag  == IF FixRetag /\ ~keepCur THEN {x \in RowsOf(r) : x.inv} ELSE {}
    IN
    /\ t # 0
    /\ Complete(w,
         IF CC
         \* HDR:21-31: IsDeleted=1, RawResource=0xF, HistoryTransactionId=@TransactionId; IsHistory untouched
         THEN (rows \ (target \cup retag))
                \cup {[x EXCEPT !.del = TRUE, !.inv = TRUE, !.htx = t] : x \in target}
                \cup {[x EXCEPT !.htx = t] : x \in retag}
         \* HDR:32-38 physical delete
         ELSE rows \ target)

\* Failed merge / conflict: transaction completed with FailureReason (DS:548, DS:558), no rows.
Abort(w) == pending[w] # 0 /\ Complete(w, rows)

\* Wall clock passes: the transaction with the earliest EndDate crosses now - RetentionPeriodDays.
Age ==
    \E t \in Txs :
        /\ txState[t] = "done" /\ t \notin aged
        /\ \A u \in Txs : (txState[u] = "done" /\ u \notin aged) => endRank[t] <= endRank[u]
        /\ aged' = aged \cup {t}
        /\ UNCHANGED <<rows, clock, txState, endRank, endSeq, removed, lastCleaned, pending, vis>>

(* TransactionWatchdog.RunWorkAsync (Watchdogs/TransactionWatchdog.cs:48, :91) ->
   MergeResourcesAdvanceTransactionVisibility.sql:18-36 marks the contiguous completed prefix visible. *)
(* @link {"bind":[{"id":"fvdel::advancevis","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Storage.SqlStoreClient.MergeResourcesAdvanceTransactionVisibilityAsync(System.Threading.CancellationToken)"}}]} *)
AdvanceVisibility ==
    /\ Visibility > vis
    /\ vis' = Visibility
    /\ UNCHANGED <<rows, clock, txState, endRank, endSeq, aged, removed, lastCleaned, pending>>

(* One iteration of the do/while loop in InvisibleHistoryCleanupWatchdog.RunWorkAsync.
   v = visibility read at WD:52 (vis may lag behind Visibility because AdvanceVisibility
   is a separate step). The real loop reuses one v for the whole run; an iteration here
   that sees a newer vis corresponds to the next hourly run (WD:43). The model cleans all
   selected transactions atomically; the real loop deletes them one by one (WD:65-73). *)
(* @link {"bind":[{"id":"fvdel::cleanup","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Watchdogs.InvisibleHistoryCleanupWatchdog.RunWorkAsync(System.Threading.CancellationToken)"}}]} *)
CleanupIter ==
    LET v == vis IN
        LET cand    == {t \in (lastCleaned + 1)..v : t \in aged}          \* WD:61 -> GT:18-20
            elig    == IF FixWatermark
                       THEN {t \in cand : \A u \in (lastCleaned + 1)..t : u \in aged}
                       ELSE cand
            toClean == {t \in elig : t \notin removed}                    \* WD:65
        IN
        /\ elig # {}                                                      \* WD:63
        /\ rows' = {x \in rows : ~(x.inv /\ x.htx \in toClean)}           \* WD:67 -> MDI:21
        /\ removed' = removed \cup toClean                                \* WD:72
        /\ lastCleaned' = Max(elig)                                       \* WD:75-76
        /\ UNCHANGED <<clock, txState, endRank, endSeq, aged, pending, vis>>

Init ==
    /\ rows = {}
    /\ clock = 0
    /\ txState = [t \in Txs |-> "none"]
    /\ endRank = [t \in Txs |-> 0]
    /\ endSeq = 0
    /\ aged = {}
    /\ removed = {}
    /\ lastCleaned = 0
    /\ pending = [w \in 1..NumWriters |-> 0]
    /\ vis = 0

Next ==
    \/ \E w \in 1..NumWriters :
          \/ Begin(w)
          \/ Abort(w)
          \/ \E r \in ResIds, kh \in BOOLEAN, d \in BOOLEAN : Merge(w, r, kh, d)
          \/ \E r \in ResIds, kc \in BOOLEAN : HardDelete(w, r, kc)
    \/ Age
    \/ AdvanceVisibility
    \/ CleanupIter

Spec == Init /\ [][Next]_vars

---------------------------------------------------------------------------
(* Pure request outcomes (no state change), parameterised by the table R so the same
   request can be evaluated against "now", "after cleanup" and "never existed". *)

(* PUT /{type}/{id}. e = If-Match version (0 = none), ac = AllowCreate
   (UpsertResourceHandler.cs:105 CanUpdateCreate), rq = RequireETagOnUpdate (:107). *)
(* @link {"bind":[{"id":"fvdel::putoutcome","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Storage.SqlServerFhirDataStore.MergeInternalAsync(System.Collections.Generic.IReadOnlyList{Microsoft.Health.Fhir.Core.Features.Persistence.ResourceWrapperOperation},System.Boolean,System.Boolean,System.Boolean,System.Boolean,System.Boolean,System.Boolean,System.Boolean,System.Threading.CancellationToken,System.Action{System.Nullable{System.Int64}})"}}]} *)
PutOutcome(r, R, e, ac, rq) ==
    LET ex      == CurIn(r, R)                                            \* DS:270-271 includeInvisible
        chk     == IF FixVisibility /\ ex # NoRow /\ ex.inv THEN NoRow ELSE ex
        eChk    == IF MutIfMatchInvisible THEN ex ELSE chk
        nv      == NextVersionIn(r, R)
        collide == \E x \in RowsOfIn(r, R) : x.ver = nv                   \* RT:46-51 -> MR:432-433 -> DS:196-199
    IN
    IF eChk # NoRow /\ e # 0 /\ e # eChk.ver THEN "412-ifmatch"            \* DS:303-318
    ELSE IF chk = NoRow THEN
        IF e # 0 THEN "404"                                                \* DS:330-338
        ELSE IF ~ac /\ ~MutNoAllowCreate THEN "405"                        \* DS:340-344
        ELSE IF collide THEN "412-conflict"
        ELSE "201"                                                         \* DS:346, DS:477-479
    ELSE IF rq /\ e = 0 THEN "400"                                         \* DS:363-378
    ELSE IF collide THEN "412-conflict"
    ELSE IF chk.del THEN "201"                                             \* DS:388, DS:477-479 resurrection
    ELSE "200"                                                             \* DS:392-406 / DS:477-480

\* GET /{type}/{id}: DS:1035-1038 includeInvisible=false -> SC:82 filter; GetResourceHandler.cs:99-126
GetOutcome(r, R) ==
    LET c == CurIn(r, R) IN
    IF c = NoRow \/ c.inv THEN "404" ELSE IF c.del THEN "410" ELSE "200"

\* GET /{type}/{id}/_history/{v}
VReadOutcome(r, R, v) ==
    IF \E x \in RowsOfIn(r, R) : x.ver = v /\ ~x.inv
    THEN IF (CHOOSE x \in RowsOfIn(r, R) : x.ver = v).del THEN "410" ELSE "200"
    ELSE "404"

\* DELETE (soft): DeletionService.cs:138 -> DS:323-327 / DS:380-385
SoftDeleteOutcome(r, R) ==
    LET ex  == CurIn(r, R)
        chk == IF FixVisibility /\ ex # NoRow /\ ex.inv THEN NoRow ELSE ex
    IN IF chk = NoRow \/ chk.del THEN "noop" ELSE "deleted"

(* ---------------- History paging: SS:566 SearchImpl ----------------
   QG:322-325 TOP(MaxItemCount+1), ORDER BY ResourceSurrogateId (_lastUpdated, SS:1771-1779),
   QG:397-399 + QG:2188-2223 add no predicate for Latest|History|SoftDeleted (CSS:203),
   and nothing filters RawResource = 0xF in SQL. cursor = -1 means first page. *)
RECURSIVE SortAsc(_)
SortAsc(S) ==
    IF S = {} THEN << >>
    ELSE LET m == CHOOSE x \in S : \A y \in S : x.sid <= y.sid
         IN <<m>> \o SortAsc(S \ {m})

Reverse(s) == [i \in 1..Len(s) |-> s[Len(s) - i + 1]]
Sorted(S, order) == IF order = "asc" THEN SortAsc(S) ELSE Reverse(SortAsc(S))

\* SS:2053-2054 continuation predicate: desc -> sid < token, asc -> sid > token
Cands(S, order, cursor) ==
    {x \in S : /\ (FixHistoryFilter => ~x.inv)
               /\ (cursor # -1 => IF order = "desc" THEN x.sid < cursor ELSE x.sid > cursor)}

Window(S, order, cursor) ==
    LET s == Sorted(Cands(S, order, cursor), order) IN SubSeq(s, 1, Min2(PageSize + 1, Len(s)))

(* @link {"bind":[{"id":"fvdel::pageloop","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.SqlServerSearchService.SearchImpl(Microsoft.Health.Fhir.SqlServer.Features.Search.SqlSearchOptions,System.Boolean,System.Threading.CancellationToken)","syntax":"WhileStatement","tokens":"while (await reader.ReadAsync(cancellationToken))"}}]} *)
RECURSIVE Loop(_, _, _, _, _)
Loop(s, i, matched, more, cursor) ==
    IF i > Len(s) THEN [matched |-> matched, more |-> more, cursor |-> cursor]
    ELSE LET x == s[i] IN
      IF MutMoveSkipOnly THEN
        IF Cardinality(matched) >= PageSize THEN Loop(s, i + 1, matched, TRUE, cursor)
        ELSE IF x.inv THEN Loop(s, i + 1, matched, more, cursor)
        ELSE Loop(s, i + 1, matched \cup {x.sid}, more, x.sid)
      ELSE
        IF x.inv THEN Loop(s, i + 1, matched, more, cursor)                           \* SS:728-731 (isInvisible SS:1886)
        ELSE IF Cardinality(matched) >= PageSize THEN Loop(s, i + 1, matched, TRUE, cursor) \* SS:735-740
        ELSE Loop(s, i + 1, matched \cup {x.sid}, more, x.sid)                        \* SS:764-781

Page(S, order, cursor) == Loop(Window(S, order, cursor), 1, {}, FALSE, cursor)

\* Client follows next links; SS:836-845 emits a token only when moreResults.
RECURSIVE Follow(_, _, _, _)
Follow(S, order, cursor, fuel) ==
    LET p == Page(S, order, cursor) IN
    IF p.more /\ fuel > 0 THEN p.matched \cup Follow(S, order, p.cursor, fuel - 1)
    ELSE p.matched

FollowAll(S, order) == Follow(S, order, -1, Cardinality(S) + 1)

\* _summary=count / _count=0 (CSS:179-182): count_big(*) QG:311, returned raw at SS:674-690.
HistCount(S) == Cardinality(IF FixHistoryFilter /\ ~MutCountRaw THEN Visible(S) ELSE S)

\* CSS:212-220: empty first page + public GetAsync (invisible excluded) null -> 404.
NoPublicCurrent(r, R) == LET c == CurIn(r, R) IN c = NoRow \/ c.inv

InstanceHistoryOutcome(r, R, order) ==
    LET S == RowsOfIn(r, R) IN
    IF Page(S, order, -1).matched = {} /\ NoPublicCurrent(r, R) THEN <<"404", {}>>
    ELSE <<"200", FollowAll(S, order)>>

InstanceCountOutcome(r, R) ==
    IF NoPublicCurrent(r, R) THEN "404" ELSE HistCount(RowsOfIn(r, R))   \* CountOnly: Results always empty

Orders == {"desc", "asc"}

RequestOutcomes(r, R) ==
    << [k \in (0..MaxTx) \X BOOLEAN \X BOOLEAN |-> PutOutcome(r, R, k[1], k[2], k[3])],
       GetOutcome(r, R),
       [v \in 1..MaxTx |-> VReadOutcome(r, R, v)],
       SoftDeleteOutcome(r, R),
       [o \in Orders |-> InstanceHistoryOutcome(r, R, o)],
       InstanceCountOutcome(r, R),
       [o \in Orders |-> FollowAll(R, o)],          \* type-level _history
       HistCount(R) >>

---------------------------------------------------------------------------
(* Invariants *)

TypeOK ==
    /\ \A x \in rows : x.rid \in ResIds /\ x.ver \in 1..MaxTx /\ x.sid \in Txs
    /\ clock \in 0..MaxTx /\ lastCleaned \in 0..MaxTx /\ vis \in 0..MaxTx /\ lastCleaned <= vis
    /\ \A r \in ResIds : Cardinality({x \in RowsOf(r) : ~x.hist}) <= 1    \* RT:54-65

\* "Erased": rows of r exist but are all 0xF (committed hard delete, cleanup pending or partial).
Erased(r) == RowsOf(r) # {} /\ \A x \in RowsOf(r) : x.inv
NeverExisted(r) == {x \in rows : x.rid # r}

\* Every request on an erased resource behaves as if r never existed; since cleanup turns the
\* current table into NeverExisted(r), this also equates pre- and post-cleanup outcomes.
HardDeleteErasureEquivalence ==
    \A r \in ResIds : Erased(r) => RequestOutcomes(r, rows) = RequestOutcomes(r, NeverExisted(r))

\* No visible current version + AllowCreate=false + no If-Match => 405 (DS:340-344).
AllowCreateEnforced ==
    \A r \in ResIds : NoPublicCurrent(r, rows) =>
        \A rq \in BOOLEAN : PutOutcome(r, rows, 0, FALSE, rq) = "405"

\* Every non-0xF version is reachable by following next links (instance and type history, both sorts).
HistoryPagingComplete ==
    \A o \in Orders :
        /\ FollowAll(rows, o) = VisibleSids(rows)
        /\ \A r \in ResIds : FollowAll(RowsOf(r), o) = VisibleSids(RowsOf(r))

\* Same property restricted to the default history sort (_lastUpdated descending, CSS:184-201).
HistoryPagingCompleteDefaultSort ==
    /\ FollowAll(rows, "desc") = VisibleSids(rows)
    /\ \A r \in ResIds : FollowAll(RowsOf(r), "desc") = VisibleSids(RowsOf(r))

\* _summary=count equals the number of non-0xF rows.
HistoryCountExact ==
    /\ HistCount(rows) = Cardinality(Visible(rows))
    /\ \A r \in ResIds : ~NoPublicCurrent(r, rows) => HistCount(RowsOf(r)) = Cardinality(Visible(RowsOf(r)))

\* H5: every 0xF row is still eligible for some future cleanup run (its HistoryTransactionId is above
\* the watermark), i.e. the watchdog never permanently strands invisible rows.
NoStrandedInvisibleRows == \A x \in rows : x.inv => x.htx > lastCleaned

\* H5 consequence: the version C# will assign (DS:346 / DS:414-418) is free in the unique index RT:46-51.
VersionSlotFree == \A r \in ResIds : \A x \in RowsOf(r) : x.ver < NextVersion(r)

=============================================================================
