------------------------- MODULE BundleOrchestratorBarrier -------------------------
(***************************************************************************)
(* Bounded model of the parallel-bundle orchestration protocol in          *)
(* microsoft/fhir-server @ origin/main ea384eeb8:                          *)
(*                                                                         *)
(*  - BundleOrchestratorOperation (status machine, barrier counter,        *)
(*    single-shot merge task, Append/Release/Cancel signals)               *)
(*  - BundleHandlerParallelOperations (per-entry lambda, 429 retry,        *)
(*    transaction failure -> Cancel + CancelAsync, Release decision)       *)
(*  - BundleHandlerRuntime.IsFailedTransactionEntry                         *)
(*  - ProvenanceHeaderBehavior (post-next() Provenance side effect)         *)
(*  - DataStoreOperationIdentifier equality (identity of an appended entry) *)
(*  - SqlServerFhirDataStore.MergeAsync outcome shapes (abstracted)         *)
(*                                                                         *)
(* Paths below are relative to the repository root.  Abbreviations:        *)
(*   BOO  = src/Microsoft.Health.Fhir.Core/Features/Persistence/           *)
(*          Orchestration/BundleOrchestratorOperation.cs                   *)
(*   BO   = src/Microsoft.Health.Fhir.Core/Features/Persistence/           *)
(*          Orchestration/BundleOrchestrator.cs                            *)
(*   BHPO = src/Microsoft.Health.Fhir.Shared.Api/Features/Resources/       *)
(*          Bundle/BundleHandlerParallelOperations.cs                      *)
(*   BHR  = src/Microsoft.Health.Fhir.Shared.Api/Features/Resources/       *)
(*          Bundle/BundleHandlerRuntime.cs                                 *)
(*   BH   = src/Microsoft.Health.Fhir.Shared.Api/Features/Resources/       *)
(*          Bundle/BundleHandler.cs                                        *)
(*   PHB  = src/Microsoft.Health.Fhir.Shared.Api/Features/Resources/       *)
(*          ProvenanceHeaderBehavior.cs                                    *)
(*   DSOI = src/Microsoft.Health.Fhir.Core/Features/Persistence/           *)
(*          DataStoreOperationIdentifier.cs                                *)
(*   SQLDS= src/Microsoft.Health.Fhir.SqlServer/Features/Storage/          *)
(*          SqlServerFhirDataStore.cs                                      *)
(*   OOEF = src/Microsoft.Health.Fhir.Shared.Api/Features/Filters/         *)
(*          OperationOutcomeExceptionFilterAttribute.cs                    *)
(***************************************************************************)
EXTENDS Naturals, Integers, FiniteSets

CONSTANTS
    N,                  \* number of entries handled by ONE orchestrator operation
    IsTx,               \* TRUE = transaction (one op for all entries, BH:464-486)
                        \* FALSE = batch (one op per HTTP verb, BH:440-462)
    KindSet,            \* entry kinds: "W" write that reaches AppendResourceAsync,
                        \* "R" GET/HEAD, "F" write that fails before Append (e.g. 412),
                        \* "N" write that returns 2xx without Append (cond. create match)
    SameKey,            \* entries 1 and 2 target the same ResourceType/Id
    ETagged,            \* writes carry If-Match (a fresh WeakETag object per parse)
    \* ---- environment knobs (nondeterministic faults / inputs) ----
    EnvSideEffect,      \* outer bundle request carries X-Provenance (PHB:61-86)
    EnvPostCommitFail,  \* Provenance creation after next() fails (validation 400)
    EnvPostCommit429,   \* Provenance creation after next() is throttled (429)
    EnvMergeEntryFail,  \* data store merge returns per-entry failures
    EnvMergeError,      \* data store merge throws (generic, 500)
    EnvMergeThrottle,   \* data store merge throws RequestRateExceeded (429)
    EnvClientCancel,    \* client aborts the outer HTTP request
    EnvLostOCE,         \* an OperationCanceledException escapes Handler.Invoke
    EnvEscape,          \* the 100 s escape timer may fire (BOO:342)
    EnvLookupMiss,      \* own identifier missing from merge results (version bumped)
    EnvNullOO,          \* a non-2xx entry response without an OperationOutcome body
    \* ---- proposed fixes (all FALSE = actual origin/main code) ----
    FixStatusTerminal,  \* SetStatusSafe: Completed is terminal (ignore Canceled/Failed)
    FixPostCommit,      \* Provenance enlisted in the orchestrated merge (no post-commit failure)
    FixRetry,           \* do not re-invoke the handler for an entry that already appended
    FixFinally,         \* remove identifier in finally even when the merge task faulted
    FixSignal,          \* exactly-once per-entry signal (guarded Release/Cancel, always release)
    FixReleaseToken,    \* Release uses the linked request token ct instead of the outer token
    FixLoopStatusExit,  \* merge barrier loop exits when status is Canceled/Failed
    FixIdentity,        \* duplicate detection by ResourceType/Id only
    FixOutcomeNull,     \* any non-2xx entry fails the transaction, Outcome or not
    \* ---- fault-injection mutations (used on top of the Fixed model) ----
    MutNoBarrier,       \* merge starts as soon as one resource is appended
    MutCancelSilent,    \* Cancel only decrements: drops BOO:291 SetStatusSafe(Canceled) and BHPO:174 CancelAsync
    MutDoubleRelease,   \* Release decrements the barrier twice
    MutSkipSignal,      \* read-only entries never release
    MutNoDupCheck       \* AppendResourceAsync ignores a failed TryAdd (BOO:157/:228)

ASSUME N \in Nat \ {0}
ASSUME KindSet \subseteq {"W", "R", "F", "N"} /\ KindSet # {}
\* TransactionBundleValidator.cs:52-66 rejects duplicate resource ids in a transaction.
ASSUME IsTx => ~SameKey

Entries == 1..N
Statuses == {"Open", "Waiting", "Processing", "Completed", "Canceled", "Failed"}
Codes == {"none", "ok", "dup", "c400", "c408", "c412", "c424", "c429", "c500"}
\* BHPO:46-53 _bundleExpectedStatusCodes = {200, 201, 204, 400, 404}
ExpectedCodes == {"ok", "dup", "c400"}

\* ResourceType/Id of an entry.
Key(e) == IF SameKey /\ e \in {1, 2} THEN 1 ELSE e

(* DataStoreOperationIdentifier equality, DSOI:49-66.  WeakETag
   (src/Microsoft.Health.Fhir.Core/Features/Persistence/WeakETag.cs:12) has no
   Equals/== override, so DSOI:64 `WeakETag == other.WeakETag` is reference
   equality.  Every parse of If-Match yields a new object, so two identifiers
   with an ETag are never equal.  Without an ETag the identifier is the
   (Type, Id, Version, flags) value of the entry. *)
Ident(e, a) == IF FixIdentity \/ ~ETagged THEN <<Key(e), 0, 0>> ELSE <<Key(e), e, a + 1>>

VARIABLES
    status, everCompleted, expected, resources,
    mpc, mtok, mres, mergedSet, failedSet, committedSet,
    sideCommitted, provOwner,
    ctCanceled, outerCanceled, escapeFired,
    pc, kind, attempt, code, hasOO, signals, appended, hasEntry,
    txFailed, bundleFault, client, ownViol

opVars  == <<status, everCompleted, expected, resources>>
mVars   == <<mpc, mtok, mres, mergedSet, failedSet, committedSet>>
envVars == <<ctCanceled, outerCanceled, escapeFired>>
eVars   == <<pc, kind, attempt, code, hasOO, signals, appended, hasEntry>>
outVars == <<txFailed, bundleFault, client, ownViol, sideCommitted, provOwner>>
vars == <<opVars, mVars, envVars, eVars, outVars>>

committed == committedSet # {}
AllDone == \A e \in Entries : pc[e] = "done"
Toks(S) == {x[1] : x \in S}

(* A merge task is bound to the token of the first caller of
   InitializeMergeTaskSafe (BOO:305-322, :319).  "ct" is the linked request
   token created at BHPO:86; "outer" is the bundle request token. *)
TokCanceled(t) == \/ (t = "ct" /\ (ctCanceled \/ outerCanceled))
                  \/ (t = "outer" /\ outerCanceled)

(* SetStatusSafe, BOO:441-476.  Returns <<newStatus, exception>> where
   exception \in {"none", "booce", "invalid"}.
   @link BOO:445-447  same status -> no-op
   @link BOO:449-451  Canceled/Failed accepted from ANY state (incl. Completed)
   @link BOO:453-455  from Failed/Canceled -> BundleOrchestratorOperationCanceledException
   @link BOO:457-468  Open->Waiting, Waiting->Processing, Processing->Completed
   @link BOO:469-471  otherwise BundleOrchestratorException "Invalid status change" *)
SS(cur, sug) ==
    IF sug = cur THEN <<cur, "none">>
    ELSE IF FixStatusTerminal /\ cur = "Completed" /\ sug \in {"Canceled", "Failed"}
         THEN <<cur, "none">>
    ELSE IF FixStatusTerminal /\ cur = "Completed"
         THEN <<cur, "booce">>
    ELSE IF sug \in {"Canceled", "Failed"} THEN <<sug, "none">>
    ELSE IF cur \in {"Failed", "Canceled"} THEN <<cur, "booce">>
    ELSE IF sug = "Waiting" /\ cur = "Open" THEN <<"Waiting", "none">>
    ELSE IF sug = "Processing" /\ cur = "Waiting" THEN <<"Processing", "none">>
    ELSE IF sug = "Completed" /\ cur = "Processing" THEN <<"Completed", "none">>
    ELSE <<cur, "invalid">>

(* InitializeMergeTaskSafe, BOO:305-322: the merge task is created once and
   bound to the caller's token (BOO:319). *)
InitMerge(t) == IF mpc = "none" THEN mpc' = "loop" /\ mtok' = t
                ELSE UNCHANGED <<mpc, mtok>>

(* BHR:173-195 IsFailedTransactionEntry: Outcome == null -> FALSE (BHR:177-180). *)
IsFailedTxEntry(e) == IF FixOutcomeNull THEN code[e] # "ok"
                      ELSE hasOO[e] /\ code[e] # "ok"

SetPc(e, p)   == pc' = [pc EXCEPT ![e] = p]
SetCode(e, c, oo) == code' = [code EXCEPT ![e] = c] /\ hasOO' = [hasOO EXCEPT ![e] = oo]

Init ==
    /\ status = "Open" /\ everCompleted = FALSE
    /\ expected = N                    \* BO:67-82 CreateNewOperation(expectedNumberOfResources)
    /\ resources = {}
    /\ mpc = "none" /\ mtok = "none" /\ mres = "none"
    /\ mergedSet = {} /\ failedSet = {} /\ committedSet = {}
    /\ sideCommitted = FALSE /\ provOwner = 0
    /\ ctCanceled = FALSE /\ outerCanceled = FALSE /\ escapeFired = FALSE
    /\ pc = [e \in Entries |-> "start"]
    /\ kind \in [Entries -> KindSet]
    \* Batch: one operation per HTTP verb (BH:440-462): GET op holds only reads.
    /\ ~IsTx => ((\A e \in Entries : kind[e] = "R") \/ (\A e \in Entries : kind[e] # "R"))
    /\ attempt = [e \in Entries |-> 0]
    /\ code = [e \in Entries |-> "none"]
    /\ hasOO = [e \in Entries |-> FALSE]
    /\ signals = [e \in Entries |-> 0]
    /\ appended = [e \in Entries |-> FALSE]
    /\ hasEntry = [e \in Entries |-> FALSE]
    /\ txFailed = FALSE /\ bundleFault = FALSE
    /\ client = "pending" /\ ownViol = FALSE

-----------------------------------------------------------------------------
(* Entry e: Handler.Invoke (BHPO:381 attempt 1, BHPO:424 attempt 2).
   @link BHPO:360    httpContext.RequestAborted = ct (linked token)
   @link PHB:63-68   first create/upsert to reach the behavior owns the
                     (scoped, shared) IProvenanceHeaderState.Intercepted flag;
                     inner contexts share RequestServices (BH:190, BH:715).
   @link OOEF:265-268 an OCE inside the action becomes a 408 OperationOutcome. *)
Start(e) ==
    /\ pc[e] = "start"
    /\ provOwner' = IF kind[e] \in {"W", "F"} /\ EnvSideEffect /\ provOwner = 0
                    THEN e ELSE provOwner
    /\ \/ /\ kind[e] = "W"                         \* -> SQLDS:1007-1012 -> AppendResourceAsync
          /\ SetPc(e, "app_chk") /\ UNCHANGED <<code, hasOO>>
       \/ /\ kind[e] = "W" /\ FixPostCommit /\ EnvPostCommitFail
          /\ provOwner' = e /\ attempt[e] = 0       \* fix: Provenance validated before Append
          /\ SetPc(e, "resp") /\ SetCode(e, "c400", TRUE)
       \/ /\ kind[e] \in {"R", "N"}
          /\ SetPc(e, "resp") /\ SetCode(e, "ok", FALSE)
       \/ /\ kind[e] = "F"
          /\ SetPc(e, "resp") /\ SetCode(e, "c412", TRUE)
       \/ /\ kind[e] = "F" /\ EnvNullOO               \* BH:1004-1015 Outcome only for an OO body
          /\ SetPc(e, "resp") /\ SetCode(e, "c412", FALSE)
       \/ /\ TokCanceled("ct")
          /\ SetPc(e, "resp") /\ SetCode(e, "c408", TRUE)
       \/ /\ EnvLostOCE                              \* BHPO:129-133 OCE only logged
          /\ IF FixSignal
             THEN SetPc(e, "resp") /\ SetCode(e, "c408", TRUE)
             ELSE SetPc(e, "done") /\ UNCHANGED <<code, hasOO>>
    /\ UNCHANGED <<opVars, mVars, envVars, kind, attempt, signals, appended, hasEntry,
                   txFailed, bundleFault, client, ownViol, sideCommitted>>

(* AppendResourceAsync prologue, BOO:123-150.
   @link BOO:130-134  if (!_resources.Any()) { ThrowIfCancellationRequested; SetStatusSafe(Waiting) }
   @link BOO:136      InitializeMergeTaskSafe(dataStore, ct)
   @link BOO:138-142  BOOCE rethrown -> OOEF:260-263 424
   @link BOO:144-149  any other exception (OCE, invalid status) -> SetStatusSafe(Failed), rethrow *)
AppChk(e) ==
    /\ pc[e] = "app_chk"
    /\ IF resources = {}
       THEN IF TokCanceled("ct")
            THEN /\ status' = SS(status, "Failed")[1]
                 /\ SetPc(e, "resp") /\ SetCode(e, "c408", TRUE)
                 /\ UNCHANGED <<mpc, mtok>>
            ELSE LET r == SS(status, "Waiting") IN
                 IF r[2] = "booce"
                 THEN /\ SetPc(e, "resp") /\ SetCode(e, "c424", TRUE)
                      /\ UNCHANGED <<status, mpc, mtok>>
                 ELSE IF r[2] = "invalid"
                 THEN /\ status' = SS(status, "Failed")[1]
                      /\ SetPc(e, "resp") /\ SetCode(e, "c500", TRUE)
                      /\ UNCHANGED <<mpc, mtok>>
                 ELSE /\ status' = r[1]
                      /\ InitMerge("ct")
                      /\ SetPc(e, "app_add") /\ UNCHANGED <<code, hasOO>>
       ELSE /\ InitMerge("ct")
            /\ SetPc(e, "app_add") /\ UNCHANGED <<status, code, hasOO>>
    /\ UNCHANGED <<everCompleted, expected, resources, mres, mergedSet, failedSet,
                   committedSet, envVars, kind, attempt, signals, appended, hasEntry,
                   outVars>>

(* @link BOO:154-157  identifier = resource.GetIdentifier(); _resources.TryAdd(identifier, ...)
   @link BOO:228-232  TryAdd failed -> RequestNotValidException DuplicatedResourceInABundle (400) *)
AppAdd(e) ==
    /\ pc[e] = "app_add"
    /\ LET tok == <<e, attempt[e]>> IN
       IF ~MutNoDupCheck /\ Ident(e, attempt[e]) \in {Ident(x[1], x[2]) : x \in resources}
       THEN /\ SetPc(e, "resp") /\ SetCode(e, "dup", TRUE)
            /\ UNCHANGED <<resources, signals, appended>>
       ELSE /\ resources' = resources \cup {tok}
            /\ signals' = [signals EXCEPT ![e] = @ + 1]
            /\ appended' = [appended EXCEPT ![e] = TRUE]
            /\ SetPc(e, "app_wait") /\ UNCHANGED <<code, hasOO>>
    /\ UNCHANGED <<status, everCompleted, expected, mVars, envVars, kind, attempt,
                   hasEntry, outVars>>

(* @link BOO:160      await _mergeAsyncTask  (OUTSIDE the try/finally at BOO:164-226)
   @link BOO:167      TryGetValue(identifier)
   @link BOO:174-213  fallback by ResourceType/Id: 1 -> use it, 0 or >1 -> BundleOrchestratorException (500)
   @link BOO:216-218  failed outcome -> throw outcome exception (e.g. 412)
   @link BOO:223-226  finally TryRemove(identifier)
   @link SQLDS:480,485-487 a transaction with any failure returns CompletedWithFailures,
                      nothing persisted, but the other entries keep UpsertOutcome successes. *)
AppWait(e) ==
    /\ pc[e] = "app_wait" /\ mpc = "done"
    /\ LET tok == <<e, attempt[e]>> IN
       IF mres \in {"ok", "okfail"}
       THEN /\ resources' = resources \ {tok}
            /\ \E hit \in (IF tok \in mergedSet
                           THEN (IF EnvLookupMiss THEN {TRUE, FALSE} ELSE {TRUE})
                           ELSE {FALSE}) :
                 IF hit
                 THEN /\ UNCHANGED ownViol
                      /\ IF tok \in failedSet
                         THEN SetPc(e, "resp") /\ SetCode(e, "c412", TRUE)
                         ELSE SetPc(e, "post") /\ SetCode(e, "ok", FALSE)
                 ELSE LET m == {x \in mergedSet : Key(x[1]) = Key(e)} IN
                      IF Cardinality(m) = 1
                      THEN LET x == CHOOSE y \in m : TRUE IN
                           /\ ownViol' = (ownViol \/ x[1] # e)
                           /\ IF x \in failedSet
                              THEN SetPc(e, "resp") /\ SetCode(e, "c412", TRUE)
                              ELSE SetPc(e, "post") /\ SetCode(e, "ok", FALSE)
                      ELSE /\ UNCHANGED ownViol
                           /\ SetPc(e, "resp") /\ SetCode(e, "c500", TRUE)
       ELSE \* faulted merge task (or null outcome -> NullReferenceException inside the try)
            /\ resources' = IF FixFinally \/ mres = "null" THEN resources \ {tok} ELSE resources
            /\ SetPc(e, "resp")
            /\ SetCode(e, CASE mres = "oce"       -> "c408"    \* OOEF:265
                            [] mres = "booce"     -> "c424"    \* OOEF:260
                            [] mres = "throttled" -> "c429"
                            [] OTHER              -> "c500", TRUE)
            /\ UNCHANGED ownViol
    /\ UNCHANGED <<status, everCompleted, expected, mVars, envVars, kind, attempt,
                   signals, appended, hasEntry, txFailed, bundleFault, client,
                   sideCommitted, provOwner>>

(* ProvenanceHeaderBehavior after next(): PHB:70-83.  The Provenance is sent
   with bundleResourceContext: null (PHB:82), so SQLDS:1014-1021 merges it on
   its own, outside the orchestrated (atomic) merge.  Only attempt 0 can own it:
   on the 429 retry the shared Intercepted flag is already set (PHB:63-66). *)
Post(e) ==
    /\ pc[e] = "post"
    /\ IF provOwner = e /\ attempt[e] = 0 /\ ~FixPostCommit
       THEN \/ /\ sideCommitted' = TRUE
               /\ SetPc(e, "resp") /\ SetCode(e, "ok", FALSE)
            \/ /\ EnvPostCommitFail /\ UNCHANGED sideCommitted
               /\ SetPc(e, "resp") /\ SetCode(e, "c400", TRUE)
            \/ /\ EnvPostCommit429 /\ UNCHANGED sideCommitted     \* SqlStoreClient.cs:255-257
               /\ SetPc(e, "resp") /\ SetCode(e, "c429", TRUE)
       ELSE /\ SetPc(e, "resp") /\ UNCHANGED <<code, hasOO, sideCommitted>>
    /\ UNCHANGED <<opVars, mVars, envVars, kind, attempt, signals, appended, hasEntry,
                   txFailed, bundleFault, client, ownViol, provOwner>>

(* HandleRequestAsync tail, BHPO:387-482.
   @link BHPO:387-424 one 429 retry re-invokes the handler (attempt 2)
   @link BHPO:399-420,494-497 cancellation during the retry delay -> 408 entry
   @link BHPO:473-480 transaction && IsFailedTransactionEntry -> RaiseFhirTransactionException
   @link BHPO:482     responseBundle.Entry[index] = entryComponent *)
Resp(e) ==
    /\ pc[e] = "resp"
    /\ IF code[e] = "c429" /\ attempt[e] = 0 /\ ~(FixRetry /\ appended[e])
       THEN IF TokCanceled("ct")
            THEN /\ SetCode(e, "c408", TRUE) /\ UNCHANGED <<pc, attempt, hasEntry>>
            ELSE /\ attempt' = [attempt EXCEPT ![e] = 1]
                 /\ SetPc(e, "start") /\ UNCHANGED <<code, hasOO, hasEntry>>
       ELSE IF IsTx /\ IsFailedTxEntry(e)
       THEN /\ SetPc(e, "cancel") /\ UNCHANGED <<attempt, code, hasOO, hasEntry>>
       ELSE /\ hasEntry' = [hasEntry EXCEPT ![e] = TRUE]
            /\ SetPc(e, "setstat") /\ UNCHANGED <<attempt, code, hasOO>>
    /\ UNCHANGED <<opVars, mVars, envVars, kind, signals, appended, outVars>>

(* SetResourceProcessingStatusAsync, BHPO:278-320, called at BHPO:125 with the
   OUTER cancellationToken.
   @link BHPO:282     if (bundleOperation.Status != Completed)
   @link BHPO:284-294 read-only verb -> Release
   @link BHPO:296-305 status code not in expected list -> Release
   @link BHPO:307-318 status Open/WaitingForResources -> Release *)
SetStat(e) ==
    /\ pc[e] = "setstat"
    /\ IF FixSignal
       THEN SetPc(e, IF signals[e] = 0 /\ ~(MutSkipSignal /\ kind[e] = "R")
                     THEN "rel_chk" ELSE "done")
       ELSE SetPc(e, IF /\ status # "Completed"
                        /\ \/ kind[e] = "R"
                           \/ code[e] \notin ExpectedCodes
                           \/ status \in {"Open", "Waiting"}
                     THEN "rel_chk" ELSE "done")
    /\ UNCHANGED <<opVars, mVars, envVars, kind, attempt, code, hasOO, signals,
                   appended, hasEntry, outVars>>

(* ReleaseResourceAsync, BOO:235-273.
   @link BOO:241-245  if (!_resources.Any()) { ThrowIfCancellationRequested; SetStatusSafe(Waiting) }
   @link BOO:247      Interlocked.Decrement(ref _currentExpectedNumberOfResources)
   @link BOO:249      InitializeMergeTaskSafe(null, token)  -- token = OUTER token (BHPO:125)
   @link BOO:251-256  BOOCE swallowed BEFORE the decrement -> lost signal
   @link BOO:257-262  OCE -> SetStatusSafe(Canceled), rethrow (logged at BHPO:129-133)
   @link BOO:264-270  other -> SetStatusSafe(Failed), rethrow (escapes the lambda) *)
RelChk(e) ==
    /\ pc[e] = "rel_chk"
    /\ LET t == IF FixReleaseToken THEN "ct" ELSE "outer"
           d == IF MutDoubleRelease THEN 2 ELSE 1
           dec == ~(FixSignal /\ signals[e] > 0)
       IN IF FixSignal
          THEN /\ expected' = IF dec THEN expected - d ELSE expected
               /\ signals' = IF dec THEN [signals EXCEPT ![e] = @ + d] ELSE signals
               /\ InitMerge(t)
               /\ SetPc(e, "rel_wait")
               /\ UNCHANGED <<status, bundleFault>>
          ELSE IF resources = {}
          THEN IF TokCanceled(t)
               THEN /\ status' = SS(status, "Canceled")[1]
                    /\ SetPc(e, "done")
                    /\ UNCHANGED <<expected, signals, mpc, mtok, bundleFault>>
               ELSE LET r == SS(status, "Waiting") IN
                    IF r[2] = "booce"
                    THEN /\ SetPc(e, "done")
                         /\ UNCHANGED <<status, expected, signals, mpc, mtok, bundleFault>>
                    ELSE IF r[2] = "invalid"
                    THEN /\ status' = SS(status, "Failed")[1]
                         /\ bundleFault' = TRUE
                         /\ SetPc(e, "done")
                         /\ UNCHANGED <<expected, signals, mpc, mtok>>
                    ELSE /\ status' = r[1]
                         /\ expected' = expected - d
                         /\ signals' = [signals EXCEPT ![e] = @ + d]
                         /\ InitMerge(t)
                         /\ SetPc(e, "rel_wait")
                         /\ UNCHANGED bundleFault
          ELSE /\ expected' = expected - d
               /\ signals' = [signals EXCEPT ![e] = @ + d]
               /\ InitMerge(t)
               /\ SetPc(e, "rel_wait")
               /\ UNCHANGED <<status, bundleFault>>
    /\ UNCHANGED <<everCompleted, resources, mres, mergedSet, failedSet, committedSet,
                   envVars, kind, attempt, code, hasOO, appended, hasEntry,
                   txFailed, client, ownViol, sideCommitted, provOwner>>

(* @link BOO:272  await _mergeAsyncTask (outside the try): OCE is logged at
   BHPO:129-133; BOOCE / other exceptions escape the lambda and fault
   Task.WhenAll (BHPO:215-240). *)
RelWait(e) ==
    /\ pc[e] = "rel_wait" /\ mpc = "done"
    /\ bundleFault' = (bundleFault \/ mres \in {"booce", "failed", "throttled"})
    /\ SetPc(e, "done")
    /\ UNCHANGED <<opVars, mVars, envVars, kind, attempt, code, hasOO, signals,
                   appended, hasEntry, txFailed, client, ownViol, sideCommitted, provOwner>>

(* Transaction failure path, BHPO:150-177.
   @link BHPO:172  bundleOperation.Cancel(...)  -> BOO:285-303
   @link BOO:291   SetStatusSafe(Canceled)  (accepted even from Completed, BOO:449-451)
   @link BOO:293   Interlocked.Decrement  (a 2nd signal if the entry already appended)
   @link BHPO:174  requestCancellationToken.CancelAsync()  (cancels ct only)
   @link BHPO:176  throw -> Task.WhenAll -> failed transaction response *)
CancelStep(e) ==
    /\ pc[e] = "cancel"
    /\ LET r == SS(status, "Canceled")
           dec == ~(FixSignal /\ signals[e] > 0)
       IN /\ status' = IF MutCancelSilent THEN status ELSE r[1]
          /\ expected' = IF dec THEN expected - 1 ELSE expected
          /\ signals' = IF dec THEN [signals EXCEPT ![e] = @ + 1] ELSE signals
    /\ ctCanceled' = (ctCanceled \/ ~MutCancelSilent)
    /\ txFailed' = TRUE
    /\ SetPc(e, "done")
    /\ UNCHANGED <<everCompleted, resources, mVars, outerCanceled, escapeFired, kind,
                   attempt, code, hasOO, appended, hasEntry, bundleFault, client,
                   ownViol, sideCommitted, provOwner>>

-----------------------------------------------------------------------------
(* MergeAsync, BOO:335-439. *)
EscapeCond == \/ TokCanceled(mtok) \/ escapeFired
              \/ (FixLoopStatusExit /\ status \in {"Canceled", "Failed"})

(* @link BOO:340-342 linked cts with CancelAfter(_maxExecutionTimeInSeconds)
   @link BOO:347-354 escape: SetStatusSafe(Canceled); throw OCE
   @link BOO:425-430 OCE -> SetStatusSafe(Canceled), rethrow *)
MergeEscape ==
    /\ mpc = "loop" /\ EscapeCond
    /\ IF ~(TokCanceled(mtok) \/ escapeFired)
       THEN mres' = "booce" /\ UNCHANGED status          \* fix: terminal status observed
       ELSE status' = SS(status, "Canceled")[1] /\ mres' = "oce"
    /\ mpc' = "done"
    /\ UNCHANGED <<everCompleted, expected, resources, mtok, mergedSet, failedSet,
                   committedSet, envVars, eVars, outVars>>

(* @link BOO:361      while (_resources.Count != CurrentExpectedNumberOfResources && !escape)
                      (the loop never inspects Status)
   @link BOO:366-370  expected == 0 -> SetStatusSafe(Canceled); return null
   @link BOO:379      SetStatusSafe(Processing)  (BOOCE if already Canceled/Failed)
   @link BOO:421-437  BOOCE rethrown; other -> SetStatusSafe(Failed) *)
MergeBarrier ==
    /\ mpc = "loop" /\ ~EscapeCond
    /\ IF MutNoBarrier THEN resources # {} ELSE Cardinality(resources) = expected
    /\ IF expected = 0
       THEN /\ status' = SS(status, "Canceled")[1]
            /\ mres' = "null" /\ mpc' = "done"
       ELSE LET r == SS(status, "Processing") IN
            IF r[2] = "booce"
            THEN mres' = "booce" /\ mpc' = "done" /\ UNCHANGED status
            ELSE IF r[2] = "invalid"
            THEN status' = SS(status, "Failed")[1] /\ mres' = "failed" /\ mpc' = "done"
            ELSE status' = r[1] /\ mpc' = "proc" /\ UNCHANGED mres
    /\ UNCHANGED <<everCompleted, expected, resources, mtok, mergedSet, failedSet,
                   committedSet, envVars, eVars, outVars>>

(* @link BOO:381  cancellationToken.ThrowIfCancellationRequested()  (merge's own token)
   @link BOO:384-400 verb-sorted `resources` list is built and never used
   @link BOO:405  MergeOptions(enlistTransaction: false, isBundleTransaction)
   @link BOO:408  _dataStore.MergeAsync(_resources.Values.ToList(), ...)  == COMMIT
   @link SQLDS:150-233, :485-487 outcome shapes *)
MergeProc ==
    /\ mpc = "proc"
    /\ IF TokCanceled(mtok)
       THEN /\ status' = SS(status, "Canceled")[1]
            /\ mres' = "oce" /\ mpc' = "done"
            /\ UNCHANGED <<mergedSet, failedSet, committedSet, sideCommitted>>
       ELSE \/ /\ mergedSet' = resources /\ failedSet' = {}
               /\ committedSet' = committedSet \cup Toks(resources)
               /\ sideCommitted' = (sideCommitted \/
                                     (FixPostCommit /\ provOwner \in Toks(resources)))
               /\ mres' = "ok" /\ mpc' = "committed" /\ UNCHANGED status
            \/ /\ EnvMergeEntryFail
               /\ \E F \in (SUBSET resources) \ {{}} :
                    /\ failedSet' = F /\ mergedSet' = resources
                    /\ committedSet' = IF IsTx THEN committedSet
                                       ELSE committedSet \cup Toks(resources \ F)
                    /\ sideCommitted' = (sideCommitted \/
                          (FixPostCommit /\ ~IsTx /\ provOwner \in Toks(resources \ F)))
               /\ mres' = "okfail" /\ mpc' = "committed" /\ UNCHANGED status
            \/ /\ EnvMergeError
               /\ status' = SS(status, "Failed")[1]
               /\ mres' = "failed" /\ mpc' = "done"
               /\ UNCHANGED <<mergedSet, failedSet, committedSet, sideCommitted>>
            \/ /\ EnvMergeThrottle                \* SqlStoreClient.cs:255-257 before commit
               /\ status' = SS(status, "Failed")[1]
               /\ mres' = "throttled" /\ mpc' = "done"
               /\ UNCHANGED <<mergedSet, failedSet, committedSet, sideCommitted>>
    /\ UNCHANGED <<everCompleted, expected, resources, mtok, envVars, eVars,
                   txFailed, bundleFault, client, ownViol, provOwner>>

(* @link BOO:410  SetStatusSafe(Completed) after the commit; BOOCE if a Cancel
   slipped in between commit and :410 (rethrown at BOO:421-423). *)
MergeComplete ==
    /\ mpc = "committed"
    /\ LET r == SS(status, "Completed") IN
       IF r[2] = "none"
       THEN /\ status' = r[1]
            /\ everCompleted' = (everCompleted \/ r[1] = "Completed")
            /\ UNCHANGED mres
       ELSE IF r[2] = "booce"
       THEN mres' = "booce" /\ UNCHANGED <<status, everCompleted>>
       ELSE /\ status' = SS(status, "Failed")[1] /\ mres' = "failed"
            /\ UNCHANGED everCompleted
    /\ mpc' = "done"
    /\ UNCHANGED <<expected, resources, mtok, mergedSet, failedSet, committedSet,
                   envVars, eVars, outVars>>

-----------------------------------------------------------------------------
(* Environment. *)
OuterCancel ==
    /\ EnvClientCancel /\ ~outerCanceled /\ client = "pending"
    /\ outerCanceled' = TRUE
    /\ UNCHANGED <<opVars, mVars, ctCanceled, escapeFired, eVars, outVars>>

EscapeTimer ==                                 \* BundleConfiguration.cs:28 (100 s)
    /\ EnvEscape /\ mpc = "loop" /\ ~escapeFired
    /\ escapeFired' = TRUE
    /\ UNCHANGED <<opVars, mVars, ctCanceled, outerCanceled, eVars, outVars>>

(* Task.WhenAll completes (BHPO:215-246); CompleteOperation -> Clear
   (BHPO:243, BO:94-108, BOO:275-283); BundleHandler builds the response. *)
Finish ==
    /\ client = "pending" /\ AllDone
    /\ client' = IF outerCanceled THEN "disconnected"
                 ELSE IF txFailed \/ bundleFault THEN "failure" ELSE "success"
    /\ resources' = {}
    /\ UNCHANGED <<status, everCompleted, expected, mVars, envVars, eVars,
                   txFailed, bundleFault, ownViol, sideCommitted, provOwner>>

Idle == client # "pending" /\ mpc \in {"none", "done"} /\ UNCHANGED vars

EntryStep(e) == Start(e) \/ AppChk(e) \/ AppAdd(e) \/ AppWait(e) \/ Post(e)
                \/ Resp(e) \/ SetStat(e) \/ RelChk(e) \/ RelWait(e) \/ CancelStep(e)

SysNext == (\E e \in Entries : EntryStep(e))
           \/ MergeEscape \/ MergeBarrier \/ MergeProc \/ MergeComplete \/ Finish

Next == SysNext \/ OuterCancel \/ EscapeTimer \/ Idle

Spec == Init /\ [][Next]_vars
LiveSpec == Spec /\ WF_vars(SysNext)
\* Same, but the 100 s escape timer (BOO:342, BundleConfiguration.cs:28) is guaranteed to fire.
LiveSpecEsc == LiveSpec /\ WF_vars(EscapeTimer)

-----------------------------------------------------------------------------
(* Safety properties. *)
TypeOK ==
    /\ status \in Statuses
    /\ mpc \in {"none", "loop", "proc", "committed", "done"}
    /\ \A e \in Entries : pc[e] \in {"start", "app_chk", "app_add", "app_wait", "post",
                                     "resp", "setstat", "rel_chk", "rel_wait", "cancel", "done"}
    /\ \A e \in Entries : code[e] \in Codes

\* If a transaction failure is visible to the client, nothing was committed.
TxAtomicity == (IsTx /\ client = "failure") => (~committed /\ ~sideCommitted)

\* Completed is never followed by Canceled or Failed.
StatusMonotone == everCompleted => status = "Completed"

\* Processing implies every entry has appended, released or canceled.
BarrierSoundness == status = "Processing" => \A e \in Entries : signals[e] >= 1

\* Before the merge leaves the barrier no entry signals twice.
AtMostOneSignalPreMerge == mpc \in {"none", "loop"} => \A e \in Entries : signals[e] <= 1

\* When all entries finished, each contributed exactly one signal.
ExactlyOneSignal == AllDone => \A e \in Entries : signals[e] = 1

\* Each entry receives the outcome of its own identifier.
OutcomeOwnership == ~ownViol

\* A successful transaction has no failed (or missing) entry.
NoFailedEntryInSuccessfulTransaction ==
    (IsTx /\ client = "success") => \A e \in Entries : hasEntry[e] /\ code[e] = "ok"

\* A successful batch response has an entry for every request.
BatchEntryComplete == (~IsTx /\ client = "success") => \A e \in Entries : hasEntry[e]

\* Two merged resources never share ResourceType/Id.
UniqueKeyInMerge == \A x, y \in mergedSet : x # y => Key(x[1]) # Key(y[1])

\* A batch entry whose write was committed is not reported as failed.
BatchOutcomeFidelity ==
    ~IsTx => \A e \in Entries :
                (pc[e] = "done" /\ hasEntry[e] /\ e \in committedSet) => code[e] = "ok"

\* "Duplicated resource in a bundle" (400) only when another entry has the same key.
DuplicateOnlyForRealDuplicates ==
    \A e \in Entries : code[e] = "dup" => \E f \in Entries \ {e} : Key(f) = Key(e)

(* Vacuity witnesses: each is EXPECTED to be violated in the Fixed configs,
   proving that success, failure, commit, Provenance and retry paths are reachable. *)
Witness_NoSuccess == client # "success"
Witness_NoFailure == client # "failure"
Witness_NoCommit == committedSet = {}
Witness_NoProvenance == ~sideCommitted
Witness_NoRetry == \A e \in Entries : attempt[e] = 0

(* Liveness (checked with LiveSpec). *)
ClientResponds == <>(client # "pending")
MergeSettles == <>[](mpc \in {"none", "done"})
==============================================================================
