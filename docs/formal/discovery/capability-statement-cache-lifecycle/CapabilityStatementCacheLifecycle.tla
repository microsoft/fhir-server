---------------------- MODULE CapabilityStatementCacheLifecycle ----------------------
(***************************************************************************)
(* Bounded model of the SystemConformanceProvider capability-statement     *)
(* lifecycle in microsoft/fhir-server @ origin/main ea384eeb8.              *)
(*                                                                         *)
(* Source files (all paths relative to the repository root):               *)
(*   SCP = src/Microsoft.Health.Fhir.Core/Features/Conformance/            *)
(*         SystemConformanceProvider.cs                                    *)
(*   CPB = src/Microsoft.Health.Fhir.Core/Features/Conformance/            *)
(*         ConformanceProviderBase.cs                                      *)
(*   CSB = src/Microsoft.Health.Fhir.Core/Features/Conformance/            *)
(*         CapabilityStatementBuilder.cs                                   *)
(*   CPE = src/Microsoft.Health.Fhir.Core/Features/Conformance/            *)
(*         ConformanceProviderExtensions.cs                                *)
(*   VPC = src/Microsoft.Health.Fhir.Shared.Api/Modules/FeatureFlags/      *)
(*         Validate/ValidatePostConfigureOptions.cs                        *)
(*   VCP = src/Microsoft.Health.Fhir.Core/Features/Validation/             *)
(*         ValidateCapabilityPreProcessor.cs                               *)
(*                                                                         *)
(* Abstractions                                                            *)
(*  * A capability statement is a record                                   *)
(*      [bid, url, caps, sp, partial]                                      *)
(*    bid     : identity of the ICapabilityStatementBuilder it came from   *)
(*    url     : "abs" (IUrlResolver, SCP:137) or "rel" (SCP:132 stand-in)  *)
(*    caps    : capability tokens contributed by IProvideCapability        *)
(*              providers (Providers) and ConfigureOptionalCapabilities    *)
(*              post-configurations (OptCap = $validate, VPC:34-45)        *)
(*    sp      : set of search-parameter versions currently reflected by    *)
(*              the clear-then-add collections (CSB:210, :238, :361,       *)
(*              :386). Complete <=> exactly one version. {} = cleared but  *)
(*              not yet re-added (torn); 2+ = mixed (torn).                *)
(*    partial : some provider threw while this builder was populated       *)
(*              (SCP:154-163)                                              *)
(*  * A SatisfiesAsync FHIRPath predicate q is "q \in stmt.caps".          *)
(*    "hist" stands for the versioning predicate of CanKeepHistory         *)
(*    (CPE:13-23), contributed by the data-store provider                  *)
(*    (SqlServerFhirDataStore.cs:1369-1389, PopulateDefaultResource-       *)
(*    Interactions + SyncSearchParameters).                                *)
(*  * Each ThreadSafeHashSet operation (Models/ThreadSafeHashSet.cs:46-78) *)
(*    is atomic; composite clear-then-add sequences are NOT.               *)
(*  * _configurationUpdates is a plain List<T> (SCP:51); an Add during a   *)
(*    foreach makes the enumerator throw (enumFault).                      *)
(*                                                                         *)
(* Fix flags (all FALSE = actual origin/main behaviour):                   *)
(*   FixMemo          SatisfiesAsync only memoizes answers computed        *)
(*                    against the listed (canonical) statement.            *)
(*   FixKeepUpdates   _configurationUpdates cleared only when a listed     *)
(*                    statement is published (not in every finally).       *)
(*   FixRegLock       ConfigureOptionalCapabilities takes                  *)
(*                    _defaultCapabilitySemaphore and re-checks.           *)
(*   FixAtomicRebuild _builder is published only together with the listed *)
(*                    statement; HandleAsync/BackgroudLoop hold            *)
(*                    _metadataSemaphore across sync+invalidate and sync   *)
(*                    into a shadow copy swapped in only on success.       *)
(*   FixBackoff       BackgroudLoop delays before retrying a failed sync.  *)
(* Mutation flags (fault injection used to prove invariants can fail):     *)
(*   MutBgPublishes   drop `cacheResult = false` at SCP:133.               *)
(*   MutSkipApply     drop the post-configuration loop SCP:177-180.        *)
(*   MutNoInvalidate  drop `_metadata = null` at SCP:283 / SCP:376.        *)
(***************************************************************************)
EXTENDS Naturals, Sequences, FiniteSets, TLC

CONSTANTS
    NULL, NONE,
    MaxHttpOps, MaxBgOps, EnableReg, MaxNotify, MaxLoopIters, MaxSpVer,
    EnableSyncReq, ProviderFaults, SyncFaults, MaxFaults,
    FixMemo, FixKeepUpdates, FixRegLock, FixAtomicRebuild, FixBackoff,
    MutBgPublishes, MutSkipApply, MutNoInvalidate

(* @link T:Microsoft.Health.Fhir.Core.Features.Conformance.IProvideCapability
   providers resolved at SCP:142-144 (DI order, FhirModule.cs:159-162).
   "hist" = SqlServerFhirDataStore.BuildAsync (SqlServerFhirDataStore.cs:1369-1389)
   "op"   = e.g. OperationsCapabilityProvider / SecurityProvider. *)
Providers  == <<"hist", "op">>
OptCap     == "validate"            \* VPC:34-45 adds OperationTypes.Validate
AllCaps    == {"hist", "op", OptCap}
HttpQueries == {"hist"}             \* CanKeepHistory from Create/Upsert/Delete handlers
BgQueries   == {"hist"}             \* DeletionService.cs:544,551; BulkUpdateService.cs:577,587
AllQueries  == HttpQueries \cup BgQueries

HttpThreads == {"h1"}   \* HTTP request flow (IsBackgroundTask = false)
BgThreads   == {"b1"}   \* background job flow, e.g. BulkDeleteProcessingJob.cs:67-78 (IsBackgroundTask = true)
Threads     == HttpThreads \cup BgThreads \cup {"reg", "ntf", "loop"}
IsBg(t)     == t \in BgThreads    \* @link M:...SystemConformanceProvider.IsBackgroundJob  SCP:206-209

VARIABLES
    pc,          \* per-thread program counter
    loc,         \* per-thread locals
    listed,      \* SCP:57  _listedCapabilityStatement
    bgStmt,      \* SCP:58  _backgroundJobCapabilityStatement
    metadata,    \* SCP:59  _metadata
    curB,        \* SCP:60  _builder (0 = null), id into bstate
    nextB,       \* next builder id (CapabilityStatementBuilder.Create, SCP:140)
    bstate,      \* builder id -> [url, caps, sp, partial] (CSB:35 _statement)
    updates,     \* SCP:51  _configurationUpdates (set of optional caps)
    regOk,       \* ghost: optional caps whose ConfigureOptionalCapabilities returned normally
    defSem,      \* SCP:38  _defaultCapabilitySemaphore holder
    metaSem,     \* SCP:39  _metadataSemaphore holder
    memo,        \* CPB:20  _evaluatedQueries
    env,         \* [spVer, syncReq, syncReqUsed, faults]
    g,           \* ghosts [mutating, lastSyncFailed, delayed, busyRetry, servedTorn, enumFault]
    cnt          \* bounds [ntf, loop]

vars == <<pc, loc, listed, bgStmt, metadata, curB, nextB, bstate, updates, regOk,
          defSem, metaSem, memo, env, g, cnt>>

BuildOf(b) ==  \* @link M:...CapabilityStatementBuilder.Build  CSB:404-445 (atomic snapshot; JsonConvert at CSB:427)
    [bid |-> b, url |-> bstate[b].url, caps |-> bstate[b].caps,
     sp |-> bstate[b].sp, partial |-> bstate[b].partial]

Complete(s) == Cardinality(s.sp) = 1

AfterOp(t) == IF loc[t].ops = 0 THEN "done" ELSE "idle"

\* Locals are dropped when an operation completes (state-space reduction only; no C# effect).
CleanLoc(ops) == [ret |-> NULL, cacheRes |-> FALSE, provIdx |-> 0, snap |-> {},
                  wb |-> 0, ver |-> 0, q |-> "hist", retPc |-> "idle", ops |-> ops]
EndOp(t) == [loc EXCEPT ![t] = CleanLoc(loc[t].ops)]

\* SCP:196-199 finally { _configurationUpdates.Clear(); ... } on every exit path.
ExitUpdates == IF FixKeepUpdates THEN updates ELSE {}

-----------------------------------------------------------------------------
Init ==
    /\ pc = [t \in Threads |->
               CASE t \in HttpThreads -> IF MaxHttpOps > 0 THEN "idle" ELSE "done"
                 [] t \in BgThreads   -> IF MaxBgOps > 0 THEN "idle" ELSE "done"
                 [] t = "reg"  -> IF EnableReg
                                     THEN (IF FixRegLock THEN "reg_lock" ELSE "reg_check")
                                     ELSE "done"
                 [] t = "ntf"  -> IF MaxNotify > 0 THEN "ha_start" ELSE "done"
                 [] t = "loop" -> "bl_off"]
    /\ loc = [t \in Threads |->
               CleanLoc(IF t \in HttpThreads THEN MaxHttpOps
                        ELSE IF t \in BgThreads THEN MaxBgOps ELSE 0)]
    /\ listed = NULL /\ bgStmt = NULL /\ metadata = NULL
    /\ curB = 0 /\ nextB = 1
    /\ bstate = [b \in {} |-> NULL]
    /\ updates = {} /\ regOk = {}
    /\ defSem = NONE /\ metaSem = NONE
    /\ memo = [q \in AllQueries |-> "none"]
    /\ env = [spVer |-> 0, syncReq |-> FALSE, syncReqUsed |-> FALSE, faults |-> 0]
    /\ g = [mutating |-> {}, lastSyncFailed |-> FALSE, delayed |-> FALSE,
            busyRetry |-> FALSE, servedTorn |-> FALSE, enumFault |-> FALSE]
    /\ cnt = [ntf |-> MaxNotify, loop |-> MaxLoopIters]

-----------------------------------------------------------------------------
(* Top-level operations of request / job threads.                         *)

\* HTTP: GET /metadata (FhirController.cs:745-750 -> GetCapabilitiesHandler.cs:25-32 -> SCP:384)
\*       or a CRUD request calling SatisfiesAsync (CPE:13-23 via CreateResourceHandler.cs:76,
\*       VCP:44-46 for IRequireCapability requests).
StartHttpOp(t) ==
    /\ t \in HttpThreads /\ pc[t] = "idle" /\ loc[t].ops > 0
    /\ \E k \in {"meta", "sat"}, q \in HttpQueries :
         /\ loc' = [loc EXCEPT ![t].ops = @ - 1, ![t].q = q,
                               ![t].retPc = IF k = "meta" THEN "gm_wait" ELSE "sa_memo"]
         /\ pc' = [pc EXCEPT ![t] = IF k = "meta" THEN "gm_check" ELSE "gcs_enter"]
    /\ UNCHANGED <<listed, bgStmt, metadata, curB, nextB, bstate, updates, regOk,
                   defSem, metaSem, memo, env, g, cnt>>

\* Background job: CanKeepHistory (DeletionService.cs:544,551) -> CPB:29-36.
StartBgOp(t) ==
    /\ t \in BgThreads /\ pc[t] = "idle" /\ loc[t].ops > 0
    /\ \E q \in BgQueries :
         /\ loc' = [loc EXCEPT ![t].ops = @ - 1, ![t].q = q, ![t].retPc = "sa_memo"]
         /\ pc' = [pc EXCEPT ![t] = "gcs_enter"]
    /\ UNCHANGED <<listed, bgStmt, metadata, curB, nextB, bstate, updates, regOk,
                   defSem, metaSem, memo, env, g, cnt>>

FinishIdle(t) ==
    /\ t \in HttpThreads \cup BgThreads /\ pc[t] = "idle" /\ loc[t].ops = 0
    /\ pc' = [pc EXCEPT ![t] = "done"]
    /\ UNCHANGED <<loc, listed, bgStmt, metadata, curB, nextB, bstate, updates, regOk,
                   defSem, metaSem, memo, env, g, cnt>>

-----------------------------------------------------------------------------
(* @link M:Microsoft.Health.Fhir.Core.Features.Conformance.SystemConformanceProvider.GetCapabilityStatementOnStartup(System.Threading.CancellationToken)
   SCP:102-204 *)

\* SCP:109-118 unsynchronized fast paths; SCP:203 return _listedCapabilityStatement.
GcsEnter(t) ==
    /\ pc[t] = "gcs_enter"
    /\ IF listed # NULL
         THEN /\ loc' = [loc EXCEPT ![t].ret = listed]
              /\ pc' = [pc EXCEPT ![t] = loc[t].retPc]
         ELSE IF IsBg(t) /\ bgStmt # NULL                 \* SCP:112-117
              THEN /\ loc' = [loc EXCEPT ![t].ret = bgStmt]
                   /\ pc' = [pc EXCEPT ![t] = loc[t].retPc]
              ELSE /\ pc' = [pc EXCEPT ![t] = "gcs_wait"]
                   /\ UNCHANGED loc
    /\ UNCHANGED <<listed, bgStmt, metadata, curB, nextB, bstate, updates, regOk,
                   defSem, metaSem, memo, env, g, cnt>>

\* SCP:122 await _defaultCapabilitySemaphore.WaitAsync
GcsWait(t) ==
    /\ pc[t] = "gcs_wait" /\ defSem = NONE
    /\ defSem' = t
    /\ pc' = [pc EXCEPT ![t] = "gcs_recheck"]
    /\ UNCHANGED <<loc, listed, bgStmt, metadata, curB, nextB, bstate, updates, regOk,
                   metaSem, memo, env, g, cnt>>

\* SCP:126 double-check; SCP:129-140 url choice, cacheResult, new builder assigned to _builder.
GcsRecheck(t) ==
    /\ pc[t] = "gcs_recheck"
    /\ IF listed # NULL
         THEN /\ loc' = [loc EXCEPT ![t].ret = listed]
              /\ pc' = [pc EXCEPT ![t] = loc[t].retPc]
              /\ defSem' = NONE                             \* SCP:199
              /\ updates' = ExitUpdates                     \* SCP:198
              /\ UNCHANGED <<bstate, nextB, curB>>
         ELSE /\ bstate' = bstate @@ (nextB :> [url |-> IF IsBg(t) THEN "rel" ELSE "abs",
                                                caps |-> {}, sp |-> {}, partial |-> FALSE])
              /\ nextB' = nextB + 1
              \* SCP:140 `_builder = CapabilityStatementBuilder.Create(...)` publishes the
              \* half-built builder immediately; the fix keeps it private until SCP:184.
              /\ curB' = IF FixAtomicRebuild THEN curB ELSE nextB
              /\ loc' = [loc EXCEPT ![t].wb = nextB, ![t].provIdx = 1,
                                    ![t].cacheRes = (~IsBg(t)) \/ MutBgPublishes]  \* SCP:111, :133
              /\ pc' = [pc EXCEPT ![t] = "gcs_prov"]
              /\ UNCHANGED <<defSem, updates>>
    /\ UNCHANGED <<listed, bgStmt, metadata, regOk, metaSem, memo, env, g, cnt>>

\* SCP:145-153 provider.BuildAsync(_builder) succeeds.
GcsProvOk(t) ==
    /\ pc[t] = "gcs_prov"
    /\ LET i == loc[t].provIdx
           c == Providers[i]
           b == loc[t].wb
       IN /\ bstate' = [bstate EXCEPT ![b].caps = @ \cup {c},
                                      ![b].sp = IF c = "hist" THEN {env.spVer} ELSE @]
          /\ loc' = [loc EXCEPT ![t].provIdx = i + 1]
          /\ pc' = [pc EXCEPT ![t] = IF i = Len(Providers) THEN "gcs_enum" ELSE "gcs_prov"]
    /\ UNCHANGED <<listed, bgStmt, metadata, curB, nextB, updates, regOk,
                   defSem, metaSem, memo, env, g, cnt>>

\* SCP:154-169 provider throws: background swallows and marks cacheResult=false (SCP:156-163);
\* HTTP logs and rethrows (SCP:164-168) through the finally at SCP:196-200.
GcsProvFail(t) ==
    /\ pc[t] = "gcs_prov" /\ ProviderFaults /\ env.faults < MaxFaults
    /\ env' = [env EXCEPT !.faults = @ + 1]
    /\ LET i == loc[t].provIdx
           b == loc[t].wb
       IN /\ bstate' = [bstate EXCEPT ![b].partial = TRUE]
          /\ IF IsBg(t)
               THEN /\ loc' = [loc EXCEPT ![t].provIdx = i + 1, ![t].cacheRes = FALSE]
                    /\ pc' = [pc EXCEPT ![t] = IF i = Len(Providers) THEN "gcs_enum" ELSE "gcs_prov"]
                    /\ UNCHANGED <<defSem, updates>>
               ELSE /\ pc' = [pc EXCEPT ![t] = AfterOp(t)]    \* exception -> 500
                    /\ defSem' = NONE
                    /\ updates' = ExitUpdates
                    /\ loc' = EndOp(t)
    /\ UNCHANGED <<listed, bgStmt, metadata, curB, nextB, regOk, metaSem, memo, g, cnt>>

\* SCP:177 foreach (... in _configurationUpdates): GetEnumerator snapshot.
GcsEnum(t) ==
    /\ pc[t] = "gcs_enum"
    /\ loc' = [loc EXCEPT ![t].snap = updates]
    /\ pc' = [pc EXCEPT ![t] = "gcs_apply"]
    /\ UNCHANGED <<listed, bgStmt, metadata, curB, nextB, bstate, updates, regOk,
                   defSem, metaSem, memo, env, g, cnt>>

\* SCP:177-180 apply post-configurations; List<T>.Enumerator.MoveNext throws
\* InvalidOperationException if SCP:301 Add ran during the enumeration.
GcsApply(t) ==
    /\ pc[t] = "gcs_apply"
    /\ IF updates # loc[t].snap
         THEN /\ g' = [g EXCEPT !.enumFault = TRUE]
              /\ pc' = [pc EXCEPT ![t] = AfterOp(t)]   \* InvalidOperationException escapes
              /\ defSem' = NONE
              /\ updates' = ExitUpdates
              /\ loc' = EndOp(t)
              /\ UNCHANGED bstate
         ELSE /\ bstate' = [bstate EXCEPT ![loc[t].wb].caps =
                               @ \cup (IF MutSkipApply THEN {} ELSE loc[t].snap)]
              /\ pc' = [pc EXCEPT ![t] = "gcs_publish"]
              /\ UNCHANGED <<g, defSem, updates, loc>>
    /\ UNCHANGED <<listed, bgStmt, metadata, curB, nextB, regOk, metaSem, memo, env, cnt>>

\* SCP:182-193 publish listed (+ start BackgroudLoop, SCP:187) or stand-in; SCP:196-200 finally.
GcsPublish(t) ==
    /\ pc[t] = "gcs_publish"
    /\ LET b == loc[t].wb
           s == BuildOf(b)
       IN /\ loc' = [loc EXCEPT ![t].ret = s]
          /\ IF loc[t].cacheRes
               THEN /\ listed' = s                               \* SCP:184
                    /\ bgStmt' = s                               \* SCP:185
                    /\ curB' = b
                    /\ pc' = [pc EXCEPT ![t] = loc[t].retPc,
                                        !["loop"] = IF @ = "bl_off" /\ MaxLoopIters > 0
                                                      THEN "bl_wait" ELSE @]   \* SCP:187
                    /\ updates' = {}                             \* SCP:198
               ELSE /\ bgStmt' = s                               \* SCP:191-192
                    /\ pc' = [pc EXCEPT ![t] = loc[t].retPc]
                    /\ updates' = ExitUpdates                    \* SCP:198
                    /\ UNCHANGED <<listed, curB>>
    /\ defSem' = NONE                                            \* SCP:199
    /\ UNCHANGED <<metadata, nextB, bstate, regOk, metaSem, memo, env, g, cnt>>

-----------------------------------------------------------------------------
(* @link M:Microsoft.Health.Fhir.Core.Features.Conformance.ConformanceProviderBase.SatisfiesAsync(...)
   CPB:29-36: GetOrAdd memo keyed only by the FHIRPath predicate; ClearCache (CPB:24-27)
   has no production caller. *)
SaMemo(t) ==
    /\ pc[t] = "sa_memo"
    /\ LET q     == loc[t].q
           s     == loc[t].ret
           canon == listed # NULL /\ s = listed
           ans   == IF q \in s.caps THEN "T" ELSE "F"
       IN memo' = IF canon \/ ~FixMemo
                    THEN [memo EXCEPT ![q] = IF @ = "none" THEN ans ELSE @]
                    ELSE memo
    /\ pc' = [pc EXCEPT ![t] = AfterOp(t)]
    /\ loc' = EndOp(t)
    /\ UNCHANGED <<listed, bgStmt, metadata, curB, nextB, bstate, updates, regOk,
                   defSem, metaSem, env, g, cnt>>

-----------------------------------------------------------------------------
(* @link M:Microsoft.Health.Fhir.Core.Features.Conformance.SystemConformanceProvider.GetMetadata(System.Threading.CancellationToken)
   SCP:384-413 *)

\* SCP:393-396 return cached _metadata; else SCP:398 GetCapabilityStatementOnStartup.
GmCheck(t) ==
    /\ pc[t] = "gm_check"
    /\ IF metadata # NULL
         THEN /\ g' = [g EXCEPT !.servedTorn = @ \/ ~Complete(metadata)]
              /\ pc' = [pc EXCEPT ![t] = AfterOp(t)]
              /\ loc' = EndOp(t)
         ELSE /\ pc' = [pc EXCEPT ![t] = "gcs_enter"]
              /\ UNCHANGED <<g, loc>>
    /\ UNCHANGED <<listed, bgStmt, metadata, curB, nextB, bstate, updates, regOk,
                   defSem, metaSem, memo, env, cnt>>

\* SCP:403 await _metadataSemaphore.WaitAsync
GmWait(t) ==
    /\ pc[t] = "gm_wait" /\ metaSem = NONE
    /\ metaSem' = t
    /\ pc' = [pc EXCEPT ![t] = "gm_build"]
    /\ loc' = EndOp(t)   \* GetCapabilityStatementOnStartup result is discarded (SCP:398)
    /\ UNCHANGED <<listed, bgStmt, metadata, curB, nextB, bstate, updates, regOk,
                   defSem, memo, env, g, cnt>>

\* SCP:406-407 _metadata = _builder.Build(); SCP:411 release. Builder mutators do NOT
\* hold _metadataSemaphore in the actual code, so Build may observe a torn builder.
GmBuild(t) ==
    /\ pc[t] = "gm_build" /\ curB # 0
    /\ LET s == BuildOf(curB)
       IN /\ metadata' = s
          /\ g' = [g EXCEPT !.servedTorn = @ \/ ~Complete(s)]
    /\ metaSem' = NONE
    /\ pc' = [pc EXCEPT ![t] = AfterOp(t)]
    /\ UNCHANGED <<loc, listed, bgStmt, curB, nextB, bstate, updates, regOk,
                   defSem, memo, env, cnt>>

-----------------------------------------------------------------------------
(* @link M:Microsoft.Health.Fhir.Core.Features.Conformance.SystemConformanceProvider.ConfigureOptionalCapabilities(System.Action{...ListedCapabilityStatement})
   SCP:292-302, called from ValidatePostConfigureOptions.PostConfigure (VPC:32-46). *)

RegLock ==   \* fix only: serialize with the build under _defaultCapabilitySemaphore
    /\ pc["reg"] = "reg_lock" /\ defSem = NONE
    /\ defSem' = "reg"
    /\ pc' = [pc EXCEPT !["reg"] = "reg_check"]
    /\ UNCHANGED <<loc, listed, bgStmt, metadata, curB, nextB, bstate, updates, regOk,
                   metaSem, memo, env, g, cnt>>

\* SCP:296-299 throw if already published.
RegCheck ==
    /\ pc["reg"] = "reg_check"
    /\ IF listed # NULL
         THEN /\ pc' = [pc EXCEPT !["reg"] = "done"]
              /\ defSem' = IF FixRegLock THEN NONE ELSE defSem
         ELSE /\ pc' = [pc EXCEPT !["reg"] = "reg_add"]
              /\ UNCHANGED defSem
    /\ UNCHANGED <<loc, listed, bgStmt, metadata, curB, nextB, bstate, updates, regOk,
                   metaSem, memo, env, g, cnt>>

\* SCP:301 _configurationUpdates.Add(builder) -- no lock in the actual code.
RegAdd ==
    /\ pc["reg"] = "reg_add"
    /\ updates' = updates \cup {OptCap}
    /\ regOk' = regOk \cup {OptCap}
    /\ defSem' = IF FixRegLock THEN NONE ELSE defSem
    /\ pc' = [pc EXCEPT !["reg"] = "done"]
    /\ UNCHANGED <<loc, listed, bgStmt, metadata, curB, nextB, bstate,
                   metaSem, memo, env, g, cnt>>

-----------------------------------------------------------------------------
(* @link M:Microsoft.Health.Fhir.Core.Features.Conformance.SystemConformanceProvider.HandleAsync(...RebuildCapabilityStatement,System.Threading.CancellationToken)
   SCP:346-382. Published by SearchParameterDefinitionManager.cs:344 (retried up to 3x,
   :337-352) and ServerProvideProfileValidation.cs:228. *)

NtfNext == IF cnt.ntf > 0 THEN "ha_start" ELSE "done"

HaStart ==
    /\ pc["ntf"] = "ha_start" /\ cnt.ntf > 0
    /\ cnt' = [cnt EXCEPT !.ntf = @ - 1]
    /\ IF FixAtomicRebuild
         THEN /\ pc' = [pc EXCEPT !["ntf"] = "ha_lock"]
              /\ UNCHANGED <<loc, bstate, g>>
         ELSE /\ g' = [g EXCEPT !.mutating = @ \cup {"ntf"}]
              /\ IF curB # 0                                         \* SCP:357
                   THEN \* SCP:363 -> CSB:357-376: SearchRevInclude.Clear (CSB:361),
                        \* SearchParam.Clear (CSB:210), SearchInclude.Clear (CSB:238)
                        /\ loc' = [loc EXCEPT !["ntf"].wb = curB, !["ntf"].ver = env.spVer]
                        /\ bstate' = [bstate EXCEPT ![curB].sp = {}]
                        /\ pc' = [pc EXCEPT !["ntf"] = "ha_add"]
                   ELSE /\ pc' = [pc EXCEPT !["ntf"] = "ha_wait_meta"]
                        /\ UNCHANGED <<loc, bstate>>
    /\ UNCHANGED <<listed, bgStmt, metadata, curB, nextB, updates, regOk,
                   defSem, metaSem, memo, env>>

\* re-add half of the clear-then-add (CSB:211-228, :239-259)
HaAddOk ==
    /\ pc["ntf"] = "ha_add"
    /\ bstate' = [bstate EXCEPT ![loc["ntf"].wb].sp = @ \cup {loc["ntf"].ver}]
    /\ pc' = [pc EXCEPT !["ntf"] = "ha_wait_meta"]
    /\ UNCHANGED <<loc, listed, bgStmt, metadata, curB, nextB, updates, regOk,
                   defSem, metaSem, memo, env, g, cnt>>

\* Sync throws mid-way (e.g. SearchParameterDefinitionManager.cs:150-151 / :155): the exception
\* escapes HandleAsync before SCP:373-381, so _metadata is NOT invalidated.
HaAddFail ==
    /\ pc["ntf"] = "ha_add" /\ SyncFaults /\ env.faults < MaxFaults
    /\ env' = [env EXCEPT !.faults = @ + 1]
    /\ g' = [g EXCEPT !.mutating = @ \ {"ntf"}]
    /\ pc' = [pc EXCEPT !["ntf"] = NtfNext]   \* SPDM retry loop :337-352
    /\ loc' = EndOp("ntf")
    /\ UNCHANGED <<listed, bgStmt, metadata, curB, nextB, bstate, updates, regOk,
                   defSem, metaSem, memo, cnt>>

\* SCP:373
HaWaitMeta ==
    /\ pc["ntf"] = "ha_wait_meta" /\ metaSem = NONE
    /\ metaSem' = "ntf"
    /\ pc' = [pc EXCEPT !["ntf"] = "ha_inval"]
    /\ UNCHANGED <<loc, listed, bgStmt, metadata, curB, nextB, bstate, updates, regOk,
                   defSem, memo, env, g, cnt>>

\* SCP:376 _metadata = null; SCP:380 release
HaInval ==
    /\ pc["ntf"] = "ha_inval"
    /\ metadata' = IF MutNoInvalidate THEN metadata ELSE NULL
    /\ metaSem' = NONE
    /\ g' = [g EXCEPT !.mutating = @ \ {"ntf"}]
    /\ pc' = [pc EXCEPT !["ntf"] = NtfNext]
    /\ loc' = EndOp("ntf")
    /\ UNCHANGED <<listed, bgStmt, curB, nextB, bstate, updates, regOk,
                   defSem, memo, env, cnt>>

\* ---- FixAtomicRebuild variant of HandleAsync ----
HaLock ==
    /\ pc["ntf"] = "ha_lock" /\ metaSem = NONE
    /\ metaSem' = "ntf"
    /\ g' = [g EXCEPT !.mutating = @ \cup {"ntf"}]
    /\ pc' = [pc EXCEPT !["ntf"] = "ha_sync"]
    /\ UNCHANGED <<loc, listed, bgStmt, metadata, curB, nextB, bstate, updates, regOk,
                   defSem, memo, env, cnt>>

HaSyncAtomic ==
    /\ pc["ntf"] = "ha_sync"
    /\ \E ok \in (IF SyncFaults /\ env.faults < MaxFaults THEN {TRUE, FALSE} ELSE {TRUE}) :
         /\ bstate' = IF ok /\ curB # 0 THEN [bstate EXCEPT ![curB].sp = {env.spVer}] ELSE bstate
         /\ env' = IF ok THEN env ELSE [env EXCEPT !.faults = @ + 1]
    /\ metadata' = IF MutNoInvalidate THEN metadata ELSE NULL   \* invalidate in finally
    /\ metaSem' = NONE
    /\ g' = [g EXCEPT !.mutating = @ \ {"ntf"}]
    /\ pc' = [pc EXCEPT !["ntf"] = NtfNext]
    /\ UNCHANGED <<loc, listed, bgStmt, curB, nextB, updates, regOk, defSem, memo, cnt>>

-----------------------------------------------------------------------------
(* @link M:Microsoft.Health.Fhir.Core.Features.Conformance.SystemConformanceProvider.BackgroudLoop
   SCP:211-290 (started once at SCP:187). Profile-sync request flag from
   ServerProvideProfileValidation.cs:98-106, :337-348; cleared by CSB:400. *)

BreakAllowed == ~FixBackoff \/ ~g.lastSyncFailed \/ g.delayed

\* SCP:232-236 break immediately (no delay) when a profile sync is requested.
BlBreak ==
    /\ pc["loop"] = "bl_wait"
    /\ curB # 0 /\ env.syncReq /\ BreakAllowed
    /\ g' = [g EXCEPT !.busyRetry = @ \/ (g.lastSyncFailed /\ ~g.delayed)]
    /\ pc' = [pc EXCEPT !["loop"] = "bl_sync"]
    /\ UNCHANGED <<loc, listed, bgStmt, metadata, curB, nextB, bstate, updates, regOk,
                   defSem, metaSem, memo, env, cnt>>

\* SCP:238 Task.Delay(_cacheRefreshInterval); SCP:230 rebuild interval may elapse.
BlDelay ==
    /\ pc["loop"] = "bl_wait"
    /\ ~(curB # 0 /\ env.syncReq /\ BreakAllowed)
    /\ g' = [g EXCEPT !.delayed = TRUE]
    /\ \E nx \in {"bl_wait", "bl_sync"} : pc' = [pc EXCEPT !["loop"] = nx]
    /\ UNCHANGED <<loc, listed, bgStmt, metadata, curB, nextB, bstate, updates, regOk,
                   defSem, metaSem, memo, env, cnt>>

\* SCP:262-265 _builder.SyncSearchParameters() (clear half, CSB:359-362, :210, :238)
BlSync ==
    /\ pc["loop"] = "bl_sync"
    /\ IF FixAtomicRebuild
         THEN /\ pc' = [pc EXCEPT !["loop"] = "bl_lock"]
              /\ UNCHANGED <<loc, bstate, g>>
         ELSE /\ g' = [g EXCEPT !.mutating = @ \cup {"loop"}]
              /\ IF curB # 0
                   THEN /\ loc' = [loc EXCEPT !["loop"].wb = curB, !["loop"].ver = env.spVer]
                        /\ bstate' = [bstate EXCEPT ![curB].sp = {}]
                        /\ pc' = [pc EXCEPT !["loop"] = "bl_add"]
                   ELSE /\ pc' = [pc EXCEPT !["loop"] = "bl_wait_meta"]
                        /\ UNCHANGED <<loc, bstate>>
    /\ UNCHANGED <<listed, bgStmt, metadata, curB, nextB, updates, regOk,
                   defSem, metaSem, memo, env, cnt>>

\* SCP:265-271 complete; CSB:400 MarkSyncCompleted
BlAddOk ==
    /\ pc["loop"] = "bl_add"
    /\ bstate' = [bstate EXCEPT ![loc["loop"].wb].sp = @ \cup {loc["loop"].ver}]
    /\ env' = [env EXCEPT !.syncReq = FALSE]
    /\ g' = [g EXCEPT !.lastSyncFailed = FALSE, !.delayed = FALSE]
    /\ pc' = [pc EXCEPT !["loop"] = "bl_wait_meta"]
    /\ UNCHANGED <<loc, listed, bgStmt, metadata, curB, nextB, updates, regOk,
                   defSem, metaSem, memo, cnt>>

\* SCP:274-278 exception swallowed; builder left torn; MarkSyncCompleted (CSB:400) skipped.
BlAddFail ==
    /\ pc["loop"] = "bl_add" /\ SyncFaults /\ env.faults < MaxFaults
    /\ env' = [env EXCEPT !.faults = @ + 1]
    /\ g' = [g EXCEPT !.lastSyncFailed = TRUE, !.delayed = FALSE]
    /\ pc' = [pc EXCEPT !["loop"] = "bl_wait_meta"]
    /\ UNCHANGED <<loc, listed, bgStmt, metadata, curB, nextB, bstate, updates, regOk,
                   defSem, metaSem, memo, cnt>>

\* SCP:280
BlWaitMeta ==
    /\ pc["loop"] = "bl_wait_meta" /\ metaSem = NONE
    /\ metaSem' = "loop"
    /\ pc' = [pc EXCEPT !["loop"] = "bl_inval"]
    /\ UNCHANGED <<loc, listed, bgStmt, metadata, curB, nextB, bstate, updates, regOk,
                   defSem, memo, env, g, cnt>>

\* SCP:283 _metadata = null; SCP:287 release
BlInval ==
    /\ pc["loop"] = "bl_inval"
    /\ metadata' = IF MutNoInvalidate THEN metadata ELSE NULL
    /\ metaSem' = NONE
    /\ g' = [g EXCEPT !.mutating = @ \ {"loop"}]
    /\ cnt' = [cnt EXCEPT !.loop = @ - 1]
    /\ pc' = [pc EXCEPT !["loop"] = IF cnt.loop - 1 > 0 THEN "bl_wait" ELSE "bl_done"]
    /\ loc' = EndOp("loop")
    /\ UNCHANGED <<listed, bgStmt, curB, nextB, bstate, updates, regOk,
                   defSem, memo, env>>

\* ---- FixAtomicRebuild variant of the loop body ----
BlLock ==
    /\ pc["loop"] = "bl_lock" /\ metaSem = NONE
    /\ metaSem' = "loop"
    /\ g' = [g EXCEPT !.mutating = @ \cup {"loop"}]
    /\ pc' = [pc EXCEPT !["loop"] = "bl_sync_atomic"]
    /\ UNCHANGED <<loc, listed, bgStmt, metadata, curB, nextB, bstate, updates, regOk,
                   defSem, memo, env, cnt>>

BlSyncAtomic ==
    /\ pc["loop"] = "bl_sync_atomic"
    /\ \E ok \in (IF SyncFaults /\ env.faults < MaxFaults THEN {TRUE, FALSE} ELSE {TRUE}) :
         /\ bstate' = IF ok /\ curB # 0 THEN [bstate EXCEPT ![curB].sp = {env.spVer}] ELSE bstate
         /\ env' = IF ok THEN [env EXCEPT !.syncReq = FALSE]
                         ELSE [env EXCEPT !.faults = @ + 1]
         /\ g' = [g EXCEPT !.lastSyncFailed = ~ok, !.delayed = FALSE,
                           !.mutating = @ \ {"loop"}]
    /\ metadata' = IF MutNoInvalidate THEN metadata ELSE NULL
    /\ metaSem' = NONE
    /\ cnt' = [cnt EXCEPT !.loop = @ - 1]
    /\ pc' = [pc EXCEPT !["loop"] = IF cnt.loop - 1 > 0 THEN "bl_wait" ELSE "bl_done"]
    /\ UNCHANGED <<loc, listed, bgStmt, curB, nextB, updates, regOk, defSem, memo>>

-----------------------------------------------------------------------------
(* Environment *)

\* Search-parameter definitions change (SearchParameterDefinitionManager), version bump.
EnvSpChange ==
    /\ env.spVer < MaxSpVer
    /\ env' = [env EXCEPT !.spVer = @ + 1]
    /\ UNCHANGED <<pc, loc, listed, bgStmt, metadata, curB, nextB, bstate, updates, regOk,
                   defSem, metaSem, memo, g, cnt>>

\* ServerProvideProfileValidation.BackgroundLoop sets the sync flag (:341, :347).
EnvSyncReq ==
    /\ EnableSyncReq /\ ~env.syncReqUsed
    /\ env' = [env EXCEPT !.syncReq = TRUE, !.syncReqUsed = TRUE]
    /\ UNCHANGED <<pc, loc, listed, bgStmt, metadata, curB, nextB, bstate, updates, regOk,
                   defSem, metaSem, memo, g, cnt>>

AllDone == \A t \in Threads : pc[t] \in {"done", "bl_off", "bl_done"}

Terminating == AllDone /\ UNCHANGED vars

ThreadStep(t) ==
    \/ StartHttpOp(t) \/ StartBgOp(t) \/ FinishIdle(t)
    \/ GcsEnter(t) \/ GcsWait(t) \/ GcsRecheck(t) \/ GcsProvOk(t) \/ GcsProvFail(t)
    \/ GcsEnum(t) \/ GcsApply(t) \/ GcsPublish(t)
    \/ SaMemo(t) \/ GmCheck(t) \/ GmWait(t) \/ GmBuild(t)

Next ==
    \/ \E t \in HttpThreads \cup BgThreads : ThreadStep(t)
    \/ RegLock \/ RegCheck \/ RegAdd
    \/ HaStart \/ HaAddOk \/ HaAddFail \/ HaWaitMeta \/ HaInval \/ HaLock \/ HaSyncAtomic
    \/ BlBreak \/ BlDelay \/ BlSync \/ BlAddOk \/ BlAddFail \/ BlWaitMeta \/ BlInval
    \/ BlLock \/ BlSyncAtomic
    \/ EnvSpChange \/ EnvSyncReq
    \/ Terminating

Spec == Init /\ [][Next]_vars

-----------------------------------------------------------------------------
(* Invariants *)

TypeOK ==
    /\ \A t \in Threads : pc[t] \in
         {"idle", "done", "gcs_enter", "gcs_wait", "gcs_recheck", "gcs_prov", "gcs_enum",
          "gcs_apply", "gcs_publish", "sa_memo", "gm_check", "gm_wait", "gm_build",
          "reg_lock", "reg_check", "reg_add",
          "ha_start", "ha_add", "ha_wait_meta", "ha_inval", "ha_lock", "ha_sync",
          "bl_off", "bl_wait", "bl_sync", "bl_add", "bl_wait_meta", "bl_inval",
          "bl_lock", "bl_sync_atomic", "bl_done"}
    /\ defSem \in Threads \cup {NONE}
    /\ metaSem \in Threads \cup {NONE}
    /\ updates \subseteq {OptCap} /\ regOk \subseteq {OptCap}
    /\ memo \in [AllQueries -> {"none", "T", "F"}]
    /\ curB \in 0..(nextB - 1)
    /\ env.faults \in 0..MaxFaults

\* MemoCanonical: once a listed statement exists, every memoized SatisfiesAsync answer equals
\* the predicate evaluated against the listed statement (IConformanceProvider.cs:30-35 contract).
MemoCanonical ==
    listed # NULL =>
        \A q \in AllQueries : memo[q] # "none" => ((memo[q] = "T") <=> (q \in listed.caps))

\* OptionalCapsPreserved: an optional capability whose ConfigureOptionalCapabilities call returned
\* normally (did not throw at SCP:298) is present in the listed statement.
OptionalCapsPreserved == listed # NULL => regOk \subseteq listed.caps

\* NoStandInLeak: neither listed nor /metadata derives from the relative-URL or partial stand-in.
NoStandInLeak ==
    /\ listed # NULL => (listed.url = "abs" /\ ~listed.partial)
    /\ metadata # NULL => (metadata.url = "abs" /\ ~metadata.partial)

\* MetadataCoherent: when no rebuild (HandleAsync / BackgroudLoop iteration) is running, the cached
\* metadata is null or a complete Build() of the current builder.
MetadataCoherent ==
    g.mutating = {} =>
        (metadata = NULL \/ (curB # 0 /\ metadata = BuildOf(curB) /\ Complete(metadata)))

\* ServedComplete: /metadata never returns a torn statement.
ServedComplete == ~g.servedTorn

\* ListedComplete: the listed statement (permanent for the process lifetime) is not torn.
ListedComplete == listed # NULL => Complete(listed)

\* UpdatesEnumerationSafe: SCP:301 Add never races the SCP:177 foreach.
UpdatesEnumerationSafe == ~g.enumFault

\* NoBusyRetry: a failed BackgroudLoop sync is never retried without an intervening delay.
NoBusyRetry == ~g.busyRetry

\* NoNullBuilderDeref: SCP:406 never dereferences a null _builder.
NoNullBuilderDeref == \A t \in HttpThreads : pc[t] = "gm_build" => curB # 0
=============================================================================
