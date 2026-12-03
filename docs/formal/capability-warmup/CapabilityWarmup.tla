------------------------------ MODULE CapabilityWarmup ------------------------------
(***************************************************************************)
(* Model of SystemConformanceProvider (Microsoft FHIR Server) concurrency: *)
(*   PR   = capability warmup design (this branch)                         *)
(*   MAIN = origin/main (no warmup, rebuild handler syncs only _builder)   *)
(*                                                                         *)
(* Abstractions                                                            *)
(*  - "World" W = version of the search-parameter/profile state that a     *)
(*    RebuildCapabilityStatement notification announces. A notifier bumps  *)
(*    W BEFORE publishing the notification.                                *)
(*  - A builder's content is abstracted to bver[b] = the world version it  *)
(*    last read (via request-independent providers or Sync calls).              *)
(*    Sync calls read the current W.  Dependent providers don't read W.        *)
(*  - bIndep[b] / bDep[b] count runs of request-independent / -dependent   *)
(*    provider sets on builder b.                                          *)
(*  - AtomicProviders = TRUE: a provider set reads W and writes the        *)
(*    builder in one step. FALSE: read and write are separate steps (a     *)
(*    concurrent Sync can be overwritten with stale data = the builder's   *)
(*    non-thread-safety, which exists on MAIN as well).                    *)
(*  - All metadata-semaphore critical sections are single atomic steps, so *)
(*    _metadataSemaphore needs no variable. _defaultCapabilitySemaphore is *)
(*    `sem` (holder id, 0 = free).                                         *)
(*  - Sequentially consistent memory; Build() is an atomic read of bver.   *)
(***************************************************************************)
EXTENDS Naturals, FiniteSets, TLC

CONSTANTS PR, AtomicProviders, ReadWarmFirst, NFg, NBg, NR, K
\* ReadWarmFirst = TRUE (default PR model) matches the current code: the rebuild handler does
\*   Volatile.Read(ref _warmBuilder) and THEN Volatile.Read(ref _builder); adoption still writes
\*   _builder first, then Volatile.Write(ref _warmBuilder, null).
\* ReadWarmFirst = FALSE is the earlier order that read new[] { _builder, _warmBuilder }.

FG   == 1..NFg
BG   == 11..(10 + NBg)
RB   == 21..(20 + NR)
WARM == 100
LOOP == 101
DISP == 102
NONE == 99            \* null for version-valued variables (W never reaches it)
MaxB == NFg + NBg + 1 \* at most one builder per fg, bg and warmup

(* --algorithm Capability
variables
    W = 0,                               \* world version
    nextB = 1,                           \* builder allocator
    bver = [b \in 1..MaxB |-> 0],
    bIndep = [b \in 1..MaxB |-> 0],
    bDep = [b \in 1..MaxB |-> 0],
    builder = 0,                         \* _builder
    warmBuilder = 0,                     \* _warmBuilder
    sem = 0,                             \* _defaultCapabilitySemaphore holder
    listedV = NONE,                      \* _listedCapabilityStatement (snapshot version)
    bgStmt = NONE,                       \* _backgroundJobCapabilityStatement
    metadata = NONE,                     \* _metadata
    cancelled = FALSE,                   \* _cancellationTokenSource cancelled
    ctsDisposed = FALSE,
    rebuilderStarted = FALSE,            \* _rebuilder != null
    warmupStarted = FALSE,               \* _warmup != null
    \* ---- history variables (for properties only) ----
    completed = {},                      \* versions whose rebuild handler returned
    healedV = 0,                         \* highest W synced by BackgroudLoop and followed by _metadata = null
    warmOK = {},                         \* warm builders whose independent providers all succeeded
    warmBuilders = {},
    bgBuilders = {},
    adopted = {},
    published = {},                      \* foreground publications of _listedCapabilityStatement
    served = {},                         \* /metadata responses
    warmAfterDispose = FALSE;

define
    Max(S) == IF S = {} THEN 0 ELSE CHOOSE x \in S : \A y \in S : x >= y
    MaxC == Max(completed)

    \* (1) adoption only of a fully, successfully warmed builder
    AdoptOnlyComplete == \A b \in adopted : b \in warmOK
    \* (2) providers run exactly once per published statement
    ProvidersOnce == \A p \in published : p.indep = 1 /\ p.dep = 1
    \* (3) background jobs never consume the warm builder
    BgNeverConsumesWarm ==
        /\ bgBuilders \cap warmBuilders = {}
        /\ \A b \in warmBuilders : bDep[b] > 0 => b \in adopted
    \* (4a) strong freshness of the published startup statement
    FreshPublish == \A p \in published : p.v >= p.need
    \* (4b) strong freshness of /metadata: reflects every rebuild completed before GetMetadata started
    FreshMetadata == \A s \in served : s.v >= s.need
    \* (4c) eventual freshness: reflects every world version that BackgroudLoop synced
    \*      (and then invalidated _metadata) before GetMetadata started
    EventualMetadata == \A s \in served : s.v >= s.heal
    \* Warmup task body touching the CTS after DisposeAsync disposed it
    NoWarmupAfterDispose == ~warmAfterDispose
end define;

\* GetMetadata -> GetCapabilityStatementOnStartup, foreground request (real URL)
fair process fg \in FG
variables need = 0, heal = 0, adoptedHere = FALSE, rv = 0;
begin
m0: need := MaxC; heal := healedV;
    if metadata # NONE then
        served := served \cup {[v |-> metadata, need |-> need, heal |-> heal]};
        goto Done;
    elsif listedV # NONE then
        goto m1;
    end if;
s1: await sem = 0;
    sem := self;
s2: if listedV # NONE then
        sem := 0;
        goto m1;
    end if;
s3: if PR /\ warmBuilder # 0 then
        assert warmBuilder \in warmOK /\ bIndep[warmBuilder] = 1 /\ bDep[warmBuilder] = 0;
        builder := warmBuilder;
        adoptedHere := TRUE;
        adopted := adopted \cup {warmBuilder};
    else
        builder := nextB;
        nextB := nextB + 1;
    end if;
s3b: if adoptedHere then warmBuilder := 0; end if;
s4: either
        if adoptedHere then
            bDep[builder] := bDep[builder] + 1;
        elsif AtomicProviders then
            bver[builder] := W || bIndep[builder] := bIndep[builder] + 1 || bDep[builder] := bDep[builder] + 1;
        else
            rv := W;
     s4w:   bver[builder] := rv;
            bIndep[builder] := bIndep[builder] + 1;
            bDep[builder] := bDep[builder] + 1;
        end if;
    or
        \* foreground provider failure is rethrown; finally releases the semaphore
        sem := 0;
        goto Done;
    end either;
s5: listedV := bver[builder];
    published := published \cup {[v |-> bver[builder], need |-> MaxC,
                                   indep |-> bIndep[builder], dep |-> bDep[builder]]};
    rebuilderStarted := TRUE;
s6: sem := 0;
m1: await TRUE;   \* _metadataSemaphore.WaitAsync(request token): build, cache, release atomically
    metadata := bver[builder];
    served := served \cup {[v |-> bver[builder], need |-> need, heal |-> heal]};
end process;

\* GetCapabilityStatementOnStartup from a background job (IsBackgroundTask)
fair process bg \in BG
variables grv = 0;
begin
g0: if listedV # NONE \/ bgStmt # NONE then goto Done; end if;
g1: await sem = 0;
    sem := self;
g2: if listedV # NONE then
        sem := 0;
        goto Done;
    end if;
g3: builder := nextB;
    bgBuilders := bgBuilders \cup {nextB};
    nextB := nextB + 1;
g4: either
        if AtomicProviders then
            bver[builder] := W || bIndep[builder] := bIndep[builder] + 1 || bDep[builder] := bDep[builder] + 1;
        else
            grv := W;
     g4w:   bver[builder] := grv;
            bIndep[builder] := bIndep[builder] + 1;
            bDep[builder] := bDep[builder] + 1;
        end if;
    or
        skip;   \* provider failure swallowed in background context
    end either;
g5: bgStmt := bver[builder];
    sem := 0;
end process;

\* HandleAsync(SearchParametersInitializedNotification) + WarmUpAsync (PR only)
fair process warm = WARM
variables lb = 0, succ = FALSE, wrv = 0;
begin
w0: if ~PR then goto Done; end if;
w0a: if cancelled then goto Done; else warmupStarted := TRUE; end if; \* lock (_warmupLock): start only if not cancelled
w1: if ctsDisposed then
        warmAfterDispose := TRUE; \* ObjectDisposedException on Token, caught and logged
        goto Done;
    end if;
w2: await sem = 0 \/ cancelled;
    if cancelled then goto Done; else sem := WARM; end if;
w3: if listedV # NONE \/ warmBuilder # 0 then
        sem := 0;
        goto Done;
    end if;
w3a: warmBuilders := warmBuilders \cup {nextB};
    lb := nextB;
    nextB := nextB + 1;
w4: warmBuilder := lb;            \* published BEFORE providers run
w5: either
        if AtomicProviders then
            bver[lb] := W || bIndep[lb] := bIndep[lb] + 1;
            succ := TRUE;
            warmOK := warmOK \cup {lb};
        else
            wrv := W;
     w5w:   bver[lb] := wrv;
            bIndep[lb] := bIndep[lb] + 1;
            succ := TRUE;
            warmOK := warmOK \cup {lb};
        end if;
    or
        succ := FALSE;            \* provider failure, or cancellation by DisposeAsync
    end either;
w6: if ~succ then warmBuilder := 0; end if;
w7: sem := 0;
end process;

\* A search-parameter/profile change followed by HandleAsync(RebuildCapabilityStatement)
fair process rb \in RB
variables myv = 0, rb1 = 0, rb2 = 0;
begin
r0: W := W + 1;
    myv := W;
r1: if ~PR then goto r3;
    elsif ReadWarmFirst then rb2 := warmBuilder;
    else rb1 := builder;          \* old order: new[] { _builder, _warmBuilder }
    end if;
r2: if ReadWarmFirst then rb1 := builder; else rb2 := warmBuilder; end if;
r3: if PR then
        if rb1 # 0 then bver[rb1] := W; end if;
    elsif builder # 0 then
        bver[builder] := W;       \* MAIN: if (_builder != null) _builder.Sync...()
    end if;
r4: if PR /\ rb2 # 0 /\ rb2 # rb1 then bver[rb2] := W; end if;
r5: metadata := NONE;             \* under _metadataSemaphore
    completed := completed \cup {myv};
end process;

\* BackgroudLoop, bounded to K iterations
fair process loop = LOOP
variables it = 0, ls = 0;
begin
l0: await rebuilderStarted \/ \A f \in FG : pc[f] = "Done";
    if ~rebuilderStarted then goto Done; end if;
l1: while it < K do
  l2: if cancelled then goto Done; end if;   \* while condition / Task.Delay(token) throws
  l3: either
          if builder # 0 then
              bver[builder] := W;
              ls := W;
          end if;
      or
          await cancelled;                   \* SyncSearchParameters/SyncProfilesAsync/UpdateInstantiates canceled: caught, continue
      end either;
  l4: if cancelled then goto Done; end if;   \* _metadataSemaphore.WaitAsync(token) throws
  l5: metadata := NONE;
      healedV := Max({healedV, ls});
      it := it + 1;
end while;
end process;

\* DisposeAsync
fair process disp = DISP
variables dr = FALSE, dw = FALSE;
begin
d0: cancelled := TRUE;
d1: dr := rebuilderStarted;
d2: if dr then await pc[LOOP] = "Done"; end if;
d3: dw := warmupStarted;
d4: if dw then await pc[WARM] = "Done"; end if;
d5: ctsDisposed := TRUE;
end process;

end algorithm; *)
\* BEGIN TRANSLATION
VARIABLES W, nextB, bver, bIndep, bDep, builder, warmBuilder, sem, listedV, 
          bgStmt, metadata, cancelled, ctsDisposed, rebuilderStarted, 
          warmupStarted, completed, healedV, warmOK, warmBuilders, bgBuilders, 
          adopted, published, served, warmAfterDispose, pc

(* define statement *)
Max(S) == IF S = {} THEN 0 ELSE CHOOSE x \in S : \A y \in S : x >= y
MaxC == Max(completed)


AdoptOnlyComplete == \A b \in adopted : b \in warmOK

ProvidersOnce == \A p \in published : p.indep = 1 /\ p.dep = 1

BgNeverConsumesWarm ==
    /\ bgBuilders \cap warmBuilders = {}
    /\ \A b \in warmBuilders : bDep[b] > 0 => b \in adopted

FreshPublish == \A p \in published : p.v >= p.need

FreshMetadata == \A s \in served : s.v >= s.need


EventualMetadata == \A s \in served : s.v >= s.heal

NoWarmupAfterDispose == ~warmAfterDispose

VARIABLES need, heal, adoptedHere, rv, grv, lb, succ, wrv, myv, rb1, rb2, it, 
          ls, dr, dw

vars == << W, nextB, bver, bIndep, bDep, builder, warmBuilder, sem, listedV, 
           bgStmt, metadata, cancelled, ctsDisposed, rebuilderStarted, 
           warmupStarted, completed, healedV, warmOK, warmBuilders, 
           bgBuilders, adopted, published, served, warmAfterDispose, pc, need, 
           heal, adoptedHere, rv, grv, lb, succ, wrv, myv, rb1, rb2, it, ls, 
           dr, dw >>

ProcSet == (FG) \cup (BG) \cup {WARM} \cup (RB) \cup {LOOP} \cup {DISP}

Init == (* Global variables *)
        /\ W = 0
        /\ nextB = 1
        /\ bver = [b \in 1..MaxB |-> 0]
        /\ bIndep = [b \in 1..MaxB |-> 0]
        /\ bDep = [b \in 1..MaxB |-> 0]
        /\ builder = 0
        /\ warmBuilder = 0
        /\ sem = 0
        /\ listedV = NONE
        /\ bgStmt = NONE
        /\ metadata = NONE
        /\ cancelled = FALSE
        /\ ctsDisposed = FALSE
        /\ rebuilderStarted = FALSE
        /\ warmupStarted = FALSE
        /\ completed = {}
        /\ healedV = 0
        /\ warmOK = {}
        /\ warmBuilders = {}
        /\ bgBuilders = {}
        /\ adopted = {}
        /\ published = {}
        /\ served = {}
        /\ warmAfterDispose = FALSE
        (* Process fg *)
        /\ need = [self \in FG |-> 0]
        /\ heal = [self \in FG |-> 0]
        /\ adoptedHere = [self \in FG |-> FALSE]
        /\ rv = [self \in FG |-> 0]
        (* Process bg *)
        /\ grv = [self \in BG |-> 0]
        (* Process warm *)
        /\ lb = 0
        /\ succ = FALSE
        /\ wrv = 0
        (* Process rb *)
        /\ myv = [self \in RB |-> 0]
        /\ rb1 = [self \in RB |-> 0]
        /\ rb2 = [self \in RB |-> 0]
        (* Process loop *)
        /\ it = 0
        /\ ls = 0
        (* Process disp *)
        /\ dr = FALSE
        /\ dw = FALSE
        /\ pc = [self \in ProcSet |-> CASE self \in FG -> "m0"
                                        [] self \in BG -> "g0"
                                        [] self = WARM -> "w0"
                                        [] self \in RB -> "r0"
                                        [] self = LOOP -> "l0"
                                        [] self = DISP -> "d0"]

m0(self) == /\ pc[self] = "m0"
            /\ need' = [need EXCEPT ![self] = MaxC]
            /\ heal' = [heal EXCEPT ![self] = healedV]
            /\ IF metadata # NONE
                  THEN /\ served' = (served \cup {[v |-> metadata, need |-> need'[self], heal |-> heal'[self]]})
                       /\ pc' = [pc EXCEPT ![self] = "Done"]
                  ELSE /\ IF listedV # NONE
                             THEN /\ pc' = [pc EXCEPT ![self] = "m1"]
                             ELSE /\ pc' = [pc EXCEPT ![self] = "s1"]
                       /\ UNCHANGED served
            /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, 
                            sem, listedV, bgStmt, metadata, cancelled, 
                            ctsDisposed, rebuilderStarted, warmupStarted, 
                            completed, healedV, warmOK, warmBuilders, 
                            bgBuilders, adopted, published, warmAfterDispose, 
                            adoptedHere, rv, grv, lb, succ, wrv, myv, rb1, rb2, 
                            it, ls, dr, dw >>

s1(self) == /\ pc[self] = "s1"
            /\ sem = 0
            /\ sem' = self
            /\ pc' = [pc EXCEPT ![self] = "s2"]
            /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, 
                            listedV, bgStmt, metadata, cancelled, ctsDisposed, 
                            rebuilderStarted, warmupStarted, completed, 
                            healedV, warmOK, warmBuilders, bgBuilders, adopted, 
                            published, served, warmAfterDispose, need, heal, 
                            adoptedHere, rv, grv, lb, succ, wrv, myv, rb1, rb2, 
                            it, ls, dr, dw >>

s2(self) == /\ pc[self] = "s2"
            /\ IF listedV # NONE
                  THEN /\ sem' = 0
                       /\ pc' = [pc EXCEPT ![self] = "m1"]
                  ELSE /\ pc' = [pc EXCEPT ![self] = "s3"]
                       /\ sem' = sem
            /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, 
                            listedV, bgStmt, metadata, cancelled, ctsDisposed, 
                            rebuilderStarted, warmupStarted, completed, 
                            healedV, warmOK, warmBuilders, bgBuilders, adopted, 
                            published, served, warmAfterDispose, need, heal, 
                            adoptedHere, rv, grv, lb, succ, wrv, myv, rb1, rb2, 
                            it, ls, dr, dw >>

s3(self) == /\ pc[self] = "s3"
            /\ IF PR /\ warmBuilder # 0
                  THEN /\ Assert(warmBuilder \in warmOK /\ bIndep[warmBuilder] = 1 /\ bDep[warmBuilder] = 0, 
                                 "Failure of assertion at line 111, column 9.")
                       /\ builder' = warmBuilder
                       /\ adoptedHere' = [adoptedHere EXCEPT ![self] = TRUE]
                       /\ adopted' = (adopted \cup {warmBuilder})
                       /\ nextB' = nextB
                  ELSE /\ builder' = nextB
                       /\ nextB' = nextB + 1
                       /\ UNCHANGED << adopted, adoptedHere >>
            /\ pc' = [pc EXCEPT ![self] = "s3b"]
            /\ UNCHANGED << W, bver, bIndep, bDep, warmBuilder, sem, listedV, 
                            bgStmt, metadata, cancelled, ctsDisposed, 
                            rebuilderStarted, warmupStarted, completed, 
                            healedV, warmOK, warmBuilders, bgBuilders, 
                            published, served, warmAfterDispose, need, heal, 
                            rv, grv, lb, succ, wrv, myv, rb1, rb2, it, ls, dr, 
                            dw >>

s3b(self) == /\ pc[self] = "s3b"
             /\ IF adoptedHere[self]
                   THEN /\ warmBuilder' = 0
                   ELSE /\ TRUE
                        /\ UNCHANGED warmBuilder
             /\ pc' = [pc EXCEPT ![self] = "s4"]
             /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, sem, 
                             listedV, bgStmt, metadata, cancelled, ctsDisposed, 
                             rebuilderStarted, warmupStarted, completed, 
                             healedV, warmOK, warmBuilders, bgBuilders, 
                             adopted, published, served, warmAfterDispose, 
                             need, heal, adoptedHere, rv, grv, lb, succ, wrv, 
                             myv, rb1, rb2, it, ls, dr, dw >>

s4(self) == /\ pc[self] = "s4"
            /\ \/ /\ IF adoptedHere[self]
                        THEN /\ bDep' = [bDep EXCEPT ![builder] = bDep[builder] + 1]
                             /\ pc' = [pc EXCEPT ![self] = "s5"]
                             /\ UNCHANGED << bver, bIndep, rv >>
                        ELSE /\ IF AtomicProviders
                                   THEN /\ /\ bDep' = [bDep EXCEPT ![builder] = bDep[builder] + 1]
                                           /\ bIndep' = [bIndep EXCEPT ![builder] = bIndep[builder] + 1]
                                           /\ bver' = [bver EXCEPT ![builder] = W]
                                        /\ pc' = [pc EXCEPT ![self] = "s5"]
                                        /\ rv' = rv
                                   ELSE /\ rv' = [rv EXCEPT ![self] = W]
                                        /\ pc' = [pc EXCEPT ![self] = "s4w"]
                                        /\ UNCHANGED << bver, bIndep, bDep >>
                  /\ sem' = sem
               \/ /\ sem' = 0
                  /\ pc' = [pc EXCEPT ![self] = "Done"]
                  /\ UNCHANGED <<bver, bIndep, bDep, rv>>
            /\ UNCHANGED << W, nextB, builder, warmBuilder, listedV, bgStmt, 
                            metadata, cancelled, ctsDisposed, rebuilderStarted, 
                            warmupStarted, completed, healedV, warmOK, 
                            warmBuilders, bgBuilders, adopted, published, 
                            served, warmAfterDispose, need, heal, adoptedHere, 
                            grv, lb, succ, wrv, myv, rb1, rb2, it, ls, dr, dw >>

s4w(self) == /\ pc[self] = "s4w"
             /\ bver' = [bver EXCEPT ![builder] = rv[self]]
             /\ bIndep' = [bIndep EXCEPT ![builder] = bIndep[builder] + 1]
             /\ bDep' = [bDep EXCEPT ![builder] = bDep[builder] + 1]
             /\ pc' = [pc EXCEPT ![self] = "s5"]
             /\ UNCHANGED << W, nextB, builder, warmBuilder, sem, listedV, 
                             bgStmt, metadata, cancelled, ctsDisposed, 
                             rebuilderStarted, warmupStarted, completed, 
                             healedV, warmOK, warmBuilders, bgBuilders, 
                             adopted, published, served, warmAfterDispose, 
                             need, heal, adoptedHere, rv, grv, lb, succ, wrv, 
                             myv, rb1, rb2, it, ls, dr, dw >>

s5(self) == /\ pc[self] = "s5"
            /\ listedV' = bver[builder]
            /\ published' = (published \cup {[v |-> bver[builder], need |-> MaxC,
                                               indep |-> bIndep[builder], dep |-> bDep[builder]]})
            /\ rebuilderStarted' = TRUE
            /\ pc' = [pc EXCEPT ![self] = "s6"]
            /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, 
                            sem, bgStmt, metadata, cancelled, ctsDisposed, 
                            warmupStarted, completed, healedV, warmOK, 
                            warmBuilders, bgBuilders, adopted, served, 
                            warmAfterDispose, need, heal, adoptedHere, rv, grv, 
                            lb, succ, wrv, myv, rb1, rb2, it, ls, dr, dw >>

s6(self) == /\ pc[self] = "s6"
            /\ sem' = 0
            /\ pc' = [pc EXCEPT ![self] = "m1"]
            /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, 
                            listedV, bgStmt, metadata, cancelled, ctsDisposed, 
                            rebuilderStarted, warmupStarted, completed, 
                            healedV, warmOK, warmBuilders, bgBuilders, adopted, 
                            published, served, warmAfterDispose, need, heal, 
                            adoptedHere, rv, grv, lb, succ, wrv, myv, rb1, rb2, 
                            it, ls, dr, dw >>

m1(self) == /\ pc[self] = "m1"
            /\ TRUE
            /\ metadata' = bver[builder]
            /\ served' = (served \cup {[v |-> bver[builder], need |-> need[self], heal |-> heal[self]]})
            /\ pc' = [pc EXCEPT ![self] = "Done"]
            /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, 
                            sem, listedV, bgStmt, cancelled, ctsDisposed, 
                            rebuilderStarted, warmupStarted, completed, 
                            healedV, warmOK, warmBuilders, bgBuilders, adopted, 
                            published, warmAfterDispose, need, heal, 
                            adoptedHere, rv, grv, lb, succ, wrv, myv, rb1, rb2, 
                            it, ls, dr, dw >>

fg(self) == m0(self) \/ s1(self) \/ s2(self) \/ s3(self) \/ s3b(self)
               \/ s4(self) \/ s4w(self) \/ s5(self) \/ s6(self) \/ m1(self)

g0(self) == /\ pc[self] = "g0"
            /\ IF listedV # NONE \/ bgStmt # NONE
                  THEN /\ pc' = [pc EXCEPT ![self] = "Done"]
                  ELSE /\ pc' = [pc EXCEPT ![self] = "g1"]
            /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, 
                            sem, listedV, bgStmt, metadata, cancelled, 
                            ctsDisposed, rebuilderStarted, warmupStarted, 
                            completed, healedV, warmOK, warmBuilders, 
                            bgBuilders, adopted, published, served, 
                            warmAfterDispose, need, heal, adoptedHere, rv, grv, 
                            lb, succ, wrv, myv, rb1, rb2, it, ls, dr, dw >>

g1(self) == /\ pc[self] = "g1"
            /\ sem = 0
            /\ sem' = self
            /\ pc' = [pc EXCEPT ![self] = "g2"]
            /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, 
                            listedV, bgStmt, metadata, cancelled, ctsDisposed, 
                            rebuilderStarted, warmupStarted, completed, 
                            healedV, warmOK, warmBuilders, bgBuilders, adopted, 
                            published, served, warmAfterDispose, need, heal, 
                            adoptedHere, rv, grv, lb, succ, wrv, myv, rb1, rb2, 
                            it, ls, dr, dw >>

g2(self) == /\ pc[self] = "g2"
            /\ IF listedV # NONE
                  THEN /\ sem' = 0
                       /\ pc' = [pc EXCEPT ![self] = "Done"]
                  ELSE /\ pc' = [pc EXCEPT ![self] = "g3"]
                       /\ sem' = sem
            /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, 
                            listedV, bgStmt, metadata, cancelled, ctsDisposed, 
                            rebuilderStarted, warmupStarted, completed, 
                            healedV, warmOK, warmBuilders, bgBuilders, adopted, 
                            published, served, warmAfterDispose, need, heal, 
                            adoptedHere, rv, grv, lb, succ, wrv, myv, rb1, rb2, 
                            it, ls, dr, dw >>

g3(self) == /\ pc[self] = "g3"
            /\ builder' = nextB
            /\ bgBuilders' = (bgBuilders \cup {nextB})
            /\ nextB' = nextB + 1
            /\ pc' = [pc EXCEPT ![self] = "g4"]
            /\ UNCHANGED << W, bver, bIndep, bDep, warmBuilder, sem, listedV, 
                            bgStmt, metadata, cancelled, ctsDisposed, 
                            rebuilderStarted, warmupStarted, completed, 
                            healedV, warmOK, warmBuilders, adopted, published, 
                            served, warmAfterDispose, need, heal, adoptedHere, 
                            rv, grv, lb, succ, wrv, myv, rb1, rb2, it, ls, dr, 
                            dw >>

g4(self) == /\ pc[self] = "g4"
            /\ \/ /\ IF AtomicProviders
                        THEN /\ /\ bDep' = [bDep EXCEPT ![builder] = bDep[builder] + 1]
                                /\ bIndep' = [bIndep EXCEPT ![builder] = bIndep[builder] + 1]
                                /\ bver' = [bver EXCEPT ![builder] = W]
                             /\ pc' = [pc EXCEPT ![self] = "g5"]
                             /\ grv' = grv
                        ELSE /\ grv' = [grv EXCEPT ![self] = W]
                             /\ pc' = [pc EXCEPT ![self] = "g4w"]
                             /\ UNCHANGED << bver, bIndep, bDep >>
               \/ /\ TRUE
                  /\ pc' = [pc EXCEPT ![self] = "g5"]
                  /\ UNCHANGED <<bver, bIndep, bDep, grv>>
            /\ UNCHANGED << W, nextB, builder, warmBuilder, sem, listedV, 
                            bgStmt, metadata, cancelled, ctsDisposed, 
                            rebuilderStarted, warmupStarted, completed, 
                            healedV, warmOK, warmBuilders, bgBuilders, adopted, 
                            published, served, warmAfterDispose, need, heal, 
                            adoptedHere, rv, lb, succ, wrv, myv, rb1, rb2, it, 
                            ls, dr, dw >>

g4w(self) == /\ pc[self] = "g4w"
             /\ bver' = [bver EXCEPT ![builder] = grv[self]]
             /\ bIndep' = [bIndep EXCEPT ![builder] = bIndep[builder] + 1]
             /\ bDep' = [bDep EXCEPT ![builder] = bDep[builder] + 1]
             /\ pc' = [pc EXCEPT ![self] = "g5"]
             /\ UNCHANGED << W, nextB, builder, warmBuilder, sem, listedV, 
                             bgStmt, metadata, cancelled, ctsDisposed, 
                             rebuilderStarted, warmupStarted, completed, 
                             healedV, warmOK, warmBuilders, bgBuilders, 
                             adopted, published, served, warmAfterDispose, 
                             need, heal, adoptedHere, rv, grv, lb, succ, wrv, 
                             myv, rb1, rb2, it, ls, dr, dw >>

g5(self) == /\ pc[self] = "g5"
            /\ bgStmt' = bver[builder]
            /\ sem' = 0
            /\ pc' = [pc EXCEPT ![self] = "Done"]
            /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, 
                            listedV, metadata, cancelled, ctsDisposed, 
                            rebuilderStarted, warmupStarted, completed, 
                            healedV, warmOK, warmBuilders, bgBuilders, adopted, 
                            published, served, warmAfterDispose, need, heal, 
                            adoptedHere, rv, grv, lb, succ, wrv, myv, rb1, rb2, 
                            it, ls, dr, dw >>

bg(self) == g0(self) \/ g1(self) \/ g2(self) \/ g3(self) \/ g4(self)
               \/ g4w(self) \/ g5(self)

w0 == /\ pc[WARM] = "w0"
      /\ IF ~PR
            THEN /\ pc' = [pc EXCEPT ![WARM] = "Done"]
            ELSE /\ pc' = [pc EXCEPT ![WARM] = "w0a"]
      /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, sem, 
                      listedV, bgStmt, metadata, cancelled, ctsDisposed, 
                      rebuilderStarted, warmupStarted, completed, healedV, 
                      warmOK, warmBuilders, bgBuilders, adopted, published, 
                      served, warmAfterDispose, need, heal, adoptedHere, rv, 
                      grv, lb, succ, wrv, myv, rb1, rb2, it, ls, dr, dw >>

w0a == /\ pc[WARM] = "w0a"
       /\ IF cancelled
             THEN /\ pc' = [pc EXCEPT ![WARM] = "Done"]
                  /\ UNCHANGED warmupStarted
             ELSE /\ warmupStarted' = TRUE
                  /\ pc' = [pc EXCEPT ![WARM] = "w1"]
       /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, sem, 
                       listedV, bgStmt, metadata, cancelled, ctsDisposed, 
                       rebuilderStarted, completed, healedV, warmOK, 
                       warmBuilders, bgBuilders, adopted, published, served, 
                       warmAfterDispose, need, heal, adoptedHere, rv, grv, lb, 
                       succ, wrv, myv, rb1, rb2, it, ls, dr, dw >>

w1 == /\ pc[WARM] = "w1"
      /\ IF ctsDisposed
            THEN /\ warmAfterDispose' = TRUE
                 /\ pc' = [pc EXCEPT ![WARM] = "Done"]
            ELSE /\ pc' = [pc EXCEPT ![WARM] = "w2"]
                 /\ UNCHANGED warmAfterDispose
      /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, sem, 
                      listedV, bgStmt, metadata, cancelled, ctsDisposed, 
                      rebuilderStarted, warmupStarted, completed, healedV, 
                      warmOK, warmBuilders, bgBuilders, adopted, published, 
                      served, need, heal, adoptedHere, rv, grv, lb, succ, wrv, 
                      myv, rb1, rb2, it, ls, dr, dw >>

w2 == /\ pc[WARM] = "w2"
      /\ sem = 0 \/ cancelled
      /\ IF cancelled
            THEN /\ pc' = [pc EXCEPT ![WARM] = "Done"]
                 /\ sem' = sem
            ELSE /\ sem' = WARM
                 /\ pc' = [pc EXCEPT ![WARM] = "w3"]
      /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, 
                      listedV, bgStmt, metadata, cancelled, ctsDisposed, 
                      rebuilderStarted, warmupStarted, completed, healedV, 
                      warmOK, warmBuilders, bgBuilders, adopted, published, 
                      served, warmAfterDispose, need, heal, adoptedHere, rv, 
                      grv, lb, succ, wrv, myv, rb1, rb2, it, ls, dr, dw >>

w3 == /\ pc[WARM] = "w3"
      /\ IF listedV # NONE \/ warmBuilder # 0
            THEN /\ sem' = 0
                 /\ pc' = [pc EXCEPT ![WARM] = "Done"]
            ELSE /\ pc' = [pc EXCEPT ![WARM] = "w3a"]
                 /\ sem' = sem
      /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, 
                      listedV, bgStmt, metadata, cancelled, ctsDisposed, 
                      rebuilderStarted, warmupStarted, completed, healedV, 
                      warmOK, warmBuilders, bgBuilders, adopted, published, 
                      served, warmAfterDispose, need, heal, adoptedHere, rv, 
                      grv, lb, succ, wrv, myv, rb1, rb2, it, ls, dr, dw >>

w3a == /\ pc[WARM] = "w3a"
       /\ warmBuilders' = (warmBuilders \cup {nextB})
       /\ lb' = nextB
       /\ nextB' = nextB + 1
       /\ pc' = [pc EXCEPT ![WARM] = "w4"]
       /\ UNCHANGED << W, bver, bIndep, bDep, builder, warmBuilder, sem, 
                       listedV, bgStmt, metadata, cancelled, ctsDisposed, 
                       rebuilderStarted, warmupStarted, completed, healedV, 
                       warmOK, bgBuilders, adopted, published, served, 
                       warmAfterDispose, need, heal, adoptedHere, rv, grv, 
                       succ, wrv, myv, rb1, rb2, it, ls, dr, dw >>

w4 == /\ pc[WARM] = "w4"
      /\ warmBuilder' = lb
      /\ pc' = [pc EXCEPT ![WARM] = "w5"]
      /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, sem, listedV, 
                      bgStmt, metadata, cancelled, ctsDisposed, 
                      rebuilderStarted, warmupStarted, completed, healedV, 
                      warmOK, warmBuilders, bgBuilders, adopted, published, 
                      served, warmAfterDispose, need, heal, adoptedHere, rv, 
                      grv, lb, succ, wrv, myv, rb1, rb2, it, ls, dr, dw >>

w5 == /\ pc[WARM] = "w5"
      /\ \/ /\ IF AtomicProviders
                  THEN /\ /\ bIndep' = [bIndep EXCEPT ![lb] = bIndep[lb] + 1]
                          /\ bver' = [bver EXCEPT ![lb] = W]
                       /\ succ' = TRUE
                       /\ warmOK' = (warmOK \cup {lb})
                       /\ pc' = [pc EXCEPT ![WARM] = "w6"]
                       /\ wrv' = wrv
                  ELSE /\ wrv' = W
                       /\ pc' = [pc EXCEPT ![WARM] = "w5w"]
                       /\ UNCHANGED << bver, bIndep, warmOK, succ >>
         \/ /\ succ' = FALSE
            /\ pc' = [pc EXCEPT ![WARM] = "w6"]
            /\ UNCHANGED <<bver, bIndep, warmOK, wrv>>
      /\ UNCHANGED << W, nextB, bDep, builder, warmBuilder, sem, listedV, 
                      bgStmt, metadata, cancelled, ctsDisposed, 
                      rebuilderStarted, warmupStarted, completed, healedV, 
                      warmBuilders, bgBuilders, adopted, published, served, 
                      warmAfterDispose, need, heal, adoptedHere, rv, grv, lb, 
                      myv, rb1, rb2, it, ls, dr, dw >>

w5w == /\ pc[WARM] = "w5w"
       /\ bver' = [bver EXCEPT ![lb] = wrv]
       /\ bIndep' = [bIndep EXCEPT ![lb] = bIndep[lb] + 1]
       /\ succ' = TRUE
       /\ warmOK' = (warmOK \cup {lb})
       /\ pc' = [pc EXCEPT ![WARM] = "w6"]
       /\ UNCHANGED << W, nextB, bDep, builder, warmBuilder, sem, listedV, 
                       bgStmt, metadata, cancelled, ctsDisposed, 
                       rebuilderStarted, warmupStarted, completed, healedV, 
                       warmBuilders, bgBuilders, adopted, published, served, 
                       warmAfterDispose, need, heal, adoptedHere, rv, grv, lb, 
                       wrv, myv, rb1, rb2, it, ls, dr, dw >>

w6 == /\ pc[WARM] = "w6"
      /\ IF ~succ
            THEN /\ warmBuilder' = 0
            ELSE /\ TRUE
                 /\ UNCHANGED warmBuilder
      /\ pc' = [pc EXCEPT ![WARM] = "w7"]
      /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, sem, listedV, 
                      bgStmt, metadata, cancelled, ctsDisposed, 
                      rebuilderStarted, warmupStarted, completed, healedV, 
                      warmOK, warmBuilders, bgBuilders, adopted, published, 
                      served, warmAfterDispose, need, heal, adoptedHere, rv, 
                      grv, lb, succ, wrv, myv, rb1, rb2, it, ls, dr, dw >>

w7 == /\ pc[WARM] = "w7"
      /\ sem' = 0
      /\ pc' = [pc EXCEPT ![WARM] = "Done"]
      /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, 
                      listedV, bgStmt, metadata, cancelled, ctsDisposed, 
                      rebuilderStarted, warmupStarted, completed, healedV, 
                      warmOK, warmBuilders, bgBuilders, adopted, published, 
                      served, warmAfterDispose, need, heal, adoptedHere, rv, 
                      grv, lb, succ, wrv, myv, rb1, rb2, it, ls, dr, dw >>

warm == w0 \/ w0a \/ w1 \/ w2 \/ w3 \/ w3a \/ w4 \/ w5 \/ w5w \/ w6 \/ w7

r0(self) == /\ pc[self] = "r0"
            /\ W' = W + 1
            /\ myv' = [myv EXCEPT ![self] = W']
            /\ pc' = [pc EXCEPT ![self] = "r1"]
            /\ UNCHANGED << nextB, bver, bIndep, bDep, builder, warmBuilder, 
                            sem, listedV, bgStmt, metadata, cancelled, 
                            ctsDisposed, rebuilderStarted, warmupStarted, 
                            completed, healedV, warmOK, warmBuilders, 
                            bgBuilders, adopted, published, served, 
                            warmAfterDispose, need, heal, adoptedHere, rv, grv, 
                            lb, succ, wrv, rb1, rb2, it, ls, dr, dw >>

r1(self) == /\ pc[self] = "r1"
            /\ IF ~PR
                  THEN /\ pc' = [pc EXCEPT ![self] = "r3"]
                       /\ UNCHANGED << rb1, rb2 >>
                  ELSE /\ IF ReadWarmFirst
                             THEN /\ rb2' = [rb2 EXCEPT ![self] = warmBuilder]
                                  /\ rb1' = rb1
                             ELSE /\ rb1' = [rb1 EXCEPT ![self] = builder]
                                  /\ rb2' = rb2
                       /\ pc' = [pc EXCEPT ![self] = "r2"]
            /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, 
                            sem, listedV, bgStmt, metadata, cancelled, 
                            ctsDisposed, rebuilderStarted, warmupStarted, 
                            completed, healedV, warmOK, warmBuilders, 
                            bgBuilders, adopted, published, served, 
                            warmAfterDispose, need, heal, adoptedHere, rv, grv, 
                            lb, succ, wrv, myv, it, ls, dr, dw >>

r2(self) == /\ pc[self] = "r2"
            /\ IF ReadWarmFirst
                  THEN /\ rb1' = [rb1 EXCEPT ![self] = builder]
                       /\ rb2' = rb2
                  ELSE /\ rb2' = [rb2 EXCEPT ![self] = warmBuilder]
                       /\ rb1' = rb1
            /\ pc' = [pc EXCEPT ![self] = "r3"]
            /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, 
                            sem, listedV, bgStmt, metadata, cancelled, 
                            ctsDisposed, rebuilderStarted, warmupStarted, 
                            completed, healedV, warmOK, warmBuilders, 
                            bgBuilders, adopted, published, served, 
                            warmAfterDispose, need, heal, adoptedHere, rv, grv, 
                            lb, succ, wrv, myv, it, ls, dr, dw >>

r3(self) == /\ pc[self] = "r3"
            /\ IF PR
                  THEN /\ IF rb1[self] # 0
                             THEN /\ bver' = [bver EXCEPT ![rb1[self]] = W]
                             ELSE /\ TRUE
                                  /\ bver' = bver
                  ELSE /\ IF builder # 0
                             THEN /\ bver' = [bver EXCEPT ![builder] = W]
                             ELSE /\ TRUE
                                  /\ bver' = bver
            /\ pc' = [pc EXCEPT ![self] = "r4"]
            /\ UNCHANGED << W, nextB, bIndep, bDep, builder, warmBuilder, sem, 
                            listedV, bgStmt, metadata, cancelled, ctsDisposed, 
                            rebuilderStarted, warmupStarted, completed, 
                            healedV, warmOK, warmBuilders, bgBuilders, adopted, 
                            published, served, warmAfterDispose, need, heal, 
                            adoptedHere, rv, grv, lb, succ, wrv, myv, rb1, rb2, 
                            it, ls, dr, dw >>

r4(self) == /\ pc[self] = "r4"
            /\ IF PR /\ rb2[self] # 0 /\ rb2[self] # rb1[self]
                  THEN /\ bver' = [bver EXCEPT ![rb2[self]] = W]
                  ELSE /\ TRUE
                       /\ bver' = bver
            /\ pc' = [pc EXCEPT ![self] = "r5"]
            /\ UNCHANGED << W, nextB, bIndep, bDep, builder, warmBuilder, sem, 
                            listedV, bgStmt, metadata, cancelled, ctsDisposed, 
                            rebuilderStarted, warmupStarted, completed, 
                            healedV, warmOK, warmBuilders, bgBuilders, adopted, 
                            published, served, warmAfterDispose, need, heal, 
                            adoptedHere, rv, grv, lb, succ, wrv, myv, rb1, rb2, 
                            it, ls, dr, dw >>

r5(self) == /\ pc[self] = "r5"
            /\ metadata' = NONE
            /\ completed' = (completed \cup {myv[self]})
            /\ pc' = [pc EXCEPT ![self] = "Done"]
            /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, 
                            sem, listedV, bgStmt, cancelled, ctsDisposed, 
                            rebuilderStarted, warmupStarted, healedV, warmOK, 
                            warmBuilders, bgBuilders, adopted, published, 
                            served, warmAfterDispose, need, heal, adoptedHere, 
                            rv, grv, lb, succ, wrv, myv, rb1, rb2, it, ls, dr, 
                            dw >>

rb(self) == r0(self) \/ r1(self) \/ r2(self) \/ r3(self) \/ r4(self)
               \/ r5(self)

l0 == /\ pc[LOOP] = "l0"
      /\ rebuilderStarted \/ \A f \in FG : pc[f] = "Done"
      /\ IF ~rebuilderStarted
            THEN /\ pc' = [pc EXCEPT ![LOOP] = "Done"]
            ELSE /\ pc' = [pc EXCEPT ![LOOP] = "l1"]
      /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, sem, 
                      listedV, bgStmt, metadata, cancelled, ctsDisposed, 
                      rebuilderStarted, warmupStarted, completed, healedV, 
                      warmOK, warmBuilders, bgBuilders, adopted, published, 
                      served, warmAfterDispose, need, heal, adoptedHere, rv, 
                      grv, lb, succ, wrv, myv, rb1, rb2, it, ls, dr, dw >>

l1 == /\ pc[LOOP] = "l1"
      /\ IF it < K
            THEN /\ pc' = [pc EXCEPT ![LOOP] = "l2"]
            ELSE /\ pc' = [pc EXCEPT ![LOOP] = "Done"]
      /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, sem, 
                      listedV, bgStmt, metadata, cancelled, ctsDisposed, 
                      rebuilderStarted, warmupStarted, completed, healedV, 
                      warmOK, warmBuilders, bgBuilders, adopted, published, 
                      served, warmAfterDispose, need, heal, adoptedHere, rv, 
                      grv, lb, succ, wrv, myv, rb1, rb2, it, ls, dr, dw >>

l2 == /\ pc[LOOP] = "l2"
      /\ IF cancelled
            THEN /\ pc' = [pc EXCEPT ![LOOP] = "Done"]
            ELSE /\ pc' = [pc EXCEPT ![LOOP] = "l3"]
      /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, sem, 
                      listedV, bgStmt, metadata, cancelled, ctsDisposed, 
                      rebuilderStarted, warmupStarted, completed, healedV, 
                      warmOK, warmBuilders, bgBuilders, adopted, published, 
                      served, warmAfterDispose, need, heal, adoptedHere, rv, 
                      grv, lb, succ, wrv, myv, rb1, rb2, it, ls, dr, dw >>

l3 == /\ pc[LOOP] = "l3"
      /\ \/ /\ IF builder # 0
                  THEN /\ bver' = [bver EXCEPT ![builder] = W]
                       /\ ls' = W
                  ELSE /\ TRUE
                       /\ UNCHANGED << bver, ls >>
         \/ /\ cancelled
            /\ UNCHANGED <<bver, ls>>
      /\ pc' = [pc EXCEPT ![LOOP] = "l4"]
      /\ UNCHANGED << W, nextB, bIndep, bDep, builder, warmBuilder, sem, 
                      listedV, bgStmt, metadata, cancelled, ctsDisposed, 
                      rebuilderStarted, warmupStarted, completed, healedV, 
                      warmOK, warmBuilders, bgBuilders, adopted, published, 
                      served, warmAfterDispose, need, heal, adoptedHere, rv, 
                      grv, lb, succ, wrv, myv, rb1, rb2, it, dr, dw >>

l4 == /\ pc[LOOP] = "l4"
      /\ IF cancelled
            THEN /\ pc' = [pc EXCEPT ![LOOP] = "Done"]
            ELSE /\ pc' = [pc EXCEPT ![LOOP] = "l5"]
      /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, sem, 
                      listedV, bgStmt, metadata, cancelled, ctsDisposed, 
                      rebuilderStarted, warmupStarted, completed, healedV, 
                      warmOK, warmBuilders, bgBuilders, adopted, published, 
                      served, warmAfterDispose, need, heal, adoptedHere, rv, 
                      grv, lb, succ, wrv, myv, rb1, rb2, it, ls, dr, dw >>

l5 == /\ pc[LOOP] = "l5"
      /\ metadata' = NONE
      /\ healedV' = Max({healedV, ls})
      /\ it' = it + 1
      /\ pc' = [pc EXCEPT ![LOOP] = "l1"]
      /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, sem, 
                      listedV, bgStmt, cancelled, ctsDisposed, 
                      rebuilderStarted, warmupStarted, completed, warmOK, 
                      warmBuilders, bgBuilders, adopted, published, served, 
                      warmAfterDispose, need, heal, adoptedHere, rv, grv, lb, 
                      succ, wrv, myv, rb1, rb2, ls, dr, dw >>

loop == l0 \/ l1 \/ l2 \/ l3 \/ l4 \/ l5

d0 == /\ pc[DISP] = "d0"
      /\ cancelled' = TRUE
      /\ pc' = [pc EXCEPT ![DISP] = "d1"]
      /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, sem, 
                      listedV, bgStmt, metadata, ctsDisposed, rebuilderStarted, 
                      warmupStarted, completed, healedV, warmOK, warmBuilders, 
                      bgBuilders, adopted, published, served, warmAfterDispose, 
                      need, heal, adoptedHere, rv, grv, lb, succ, wrv, myv, 
                      rb1, rb2, it, ls, dr, dw >>

d1 == /\ pc[DISP] = "d1"
      /\ dr' = rebuilderStarted
      /\ pc' = [pc EXCEPT ![DISP] = "d2"]
      /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, sem, 
                      listedV, bgStmt, metadata, cancelled, ctsDisposed, 
                      rebuilderStarted, warmupStarted, completed, healedV, 
                      warmOK, warmBuilders, bgBuilders, adopted, published, 
                      served, warmAfterDispose, need, heal, adoptedHere, rv, 
                      grv, lb, succ, wrv, myv, rb1, rb2, it, ls, dw >>

d2 == /\ pc[DISP] = "d2"
      /\ IF dr
            THEN /\ pc[LOOP] = "Done"
            ELSE /\ TRUE
      /\ pc' = [pc EXCEPT ![DISP] = "d3"]
      /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, sem, 
                      listedV, bgStmt, metadata, cancelled, ctsDisposed, 
                      rebuilderStarted, warmupStarted, completed, healedV, 
                      warmOK, warmBuilders, bgBuilders, adopted, published, 
                      served, warmAfterDispose, need, heal, adoptedHere, rv, 
                      grv, lb, succ, wrv, myv, rb1, rb2, it, ls, dr, dw >>

d3 == /\ pc[DISP] = "d3"
      /\ dw' = warmupStarted
      /\ pc' = [pc EXCEPT ![DISP] = "d4"]
      /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, sem, 
                      listedV, bgStmt, metadata, cancelled, ctsDisposed, 
                      rebuilderStarted, warmupStarted, completed, healedV, 
                      warmOK, warmBuilders, bgBuilders, adopted, published, 
                      served, warmAfterDispose, need, heal, adoptedHere, rv, 
                      grv, lb, succ, wrv, myv, rb1, rb2, it, ls, dr >>

d4 == /\ pc[DISP] = "d4"
      /\ IF dw
            THEN /\ pc[WARM] = "Done"
            ELSE /\ TRUE
      /\ pc' = [pc EXCEPT ![DISP] = "d5"]
      /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, sem, 
                      listedV, bgStmt, metadata, cancelled, ctsDisposed, 
                      rebuilderStarted, warmupStarted, completed, healedV, 
                      warmOK, warmBuilders, bgBuilders, adopted, published, 
                      served, warmAfterDispose, need, heal, adoptedHere, rv, 
                      grv, lb, succ, wrv, myv, rb1, rb2, it, ls, dr, dw >>

d5 == /\ pc[DISP] = "d5"
      /\ ctsDisposed' = TRUE
      /\ pc' = [pc EXCEPT ![DISP] = "Done"]
      /\ UNCHANGED << W, nextB, bver, bIndep, bDep, builder, warmBuilder, sem, 
                      listedV, bgStmt, metadata, cancelled, rebuilderStarted, 
                      warmupStarted, completed, healedV, warmOK, warmBuilders, 
                      bgBuilders, adopted, published, served, warmAfterDispose, 
                      need, heal, adoptedHere, rv, grv, lb, succ, wrv, myv, 
                      rb1, rb2, it, ls, dr, dw >>

disp == d0 \/ d1 \/ d2 \/ d3 \/ d4 \/ d5

(* Allow infinite stuttering to prevent deadlock on termination. *)
Terminating == /\ \A self \in ProcSet: pc[self] = "Done"
               /\ UNCHANGED vars

Next == warm \/ loop \/ disp
           \/ (\E self \in FG: fg(self))
           \/ (\E self \in BG: bg(self))
           \/ (\E self \in RB: rb(self))
           \/ Terminating

Spec == /\ Init /\ [][Next]_vars
        /\ \A self \in FG : WF_vars(fg(self))
        /\ \A self \in BG : WF_vars(bg(self))
        /\ WF_vars(warm)
        /\ \A self \in RB : WF_vars(rb(self))
        /\ WF_vars(loop)
        /\ WF_vars(disp)

Termination == <>(\A self \in ProcSet: pc[self] = "Done")

\* END TRANSLATION

AllDone == \A p \in ProcSet : pc[p] = "Done"
DisposeTerminates == <>(pc[DISP] = "Done")
=============================================================================
