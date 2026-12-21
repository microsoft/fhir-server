--------------------------- MODULE SqlQueryGeneratorLifecycle ---------------------------
(***************************************************************************)
(* CTE lifecycle of SqlQueryGenerator.VisitSqlRoot and of the rewriters    *)
(* that shape its table-expression list.                                    *)
(*                                                                         *)
(* One behavior is one search. Init picks an input shape (regular unions,  *)
(* SMART scope legs, table-expression units, sort, include mode); RunAll   *)
(* compiles it op by op in the order the C# emits CTEs; the invariants     *)
(* judge the emitted CTE log. Each CTE is a record: id, statement,         *)
(* projected columns, the CTE columns it reads, and rs, the set of tokens  *)
(* its rows are guaranteed to satisfy (plus markers for narrowed rows).    *)
(* Link comments bind operators to C# members (TlaLink annotation v4).     *)
(*                                                                         *)
(* Mutations names a set of single known-broken edits; {} is the current  *)
(* code. Each mutation re-creates a fixed bug or removes a guard, and its  *)
(* configuration must violate the named invariant (see expectations.txt). *)
(***************************************************************************)
EXTENDS Integers, Sequences, FiniteSets, TLC

CONSTANTS RegularUnionSets, \* names of regular-union shapes, see RUShape (legs per union)
          SmartShapes,      \* names of SMART scope union shapes, see SUShape
          PreUnits, MinPre, MaxPre, PostUnits, MinPost, MaxPost,
          OpModes, IncModes, AllFlags, SortFlags, RemFlags,
          SmartSplitFlags,  \* TRUE: the first SMART scope leg holds a numeric comparison that NumericRangeRewriter splits
          Mutations

VARIABLES inp, pc, g
vars == <<inp, pc, g>>

\* TLC configuration files cannot spell tuples, so shapes are named
RUShape(n) == CASE n = "none" -> <<>> [] n = "u1" -> <<1>> [] n = "u2" -> <<2>> [] n = "u3" -> <<3>>
                [] n = "u1u2" -> <<1, 2>> [] n = "u2u1" -> <<2, 1>> [] n = "u2u2" -> <<2, 2>>
\* SMART legs: 0 = non-multiary leg (HandleParamTableUnion), k >= 1 = multiary leg with k children
SUShape(n) == CASE n = "none" -> <<>> [] n = "s0" -> <<0>> [] n = "s1" -> <<1>> [] n = "s2" -> <<2>> [] n = "s3" -> <<3>>
                [] n = "s00" -> <<0, 0>> [] n = "s01" -> <<0, 1>> [] n = "s10" -> <<1, 0>> [] n = "s11" -> <<1, 1>>
                [] n = "s02" -> <<0, 2>> [] n = "s20" -> <<2, 0>> [] n = "s12" -> <<1, 2>> [] n = "s21" -> <<2, 1>>
                [] n = "s22" -> <<2, 2>> [] n = "s002" -> <<0, 0, 2>> [] n = "s210" -> <<2, 1, 0>> [] n = "s111" -> <<1, 1, 1>>
Mut(m) == m \in Mutations
Range(s) == {s[i] : i \in DOMAIN s}
Seqs(S, lo, hi) == UNION {[1..n -> S] : n \in lo..hi}
RECURSIVE CatAll(_)
CatAll(ss) == IF ss = <<>> THEN <<>> ELSE Head(ss) \o CatAll(Tail(ss))
InterAll(S) == IF S = {} THEN {} ELSE {x \in UNION S : \A y \in S : x \in y}

C2 == {"T1", "Sid1"}
C3 == C2 \cup {"SV"}
C4 == C2 \cup {"T2", "Sid2"}
C5 == C2 \cup {"IsMatch", "IsPartial"}

(***************************************************************************)
(* Table expressions (the list _rootExpression.SearchParamTableExpressions)*)
(***************************************************************************)
T(kind, lvl, k, part, m, res, tok, ent) ==
  [kind |-> kind, lvl |-> lvl, k |-> k, part |-> part, m |-> m, res |-> res, tok |-> tok,
   ent |-> ent, body |-> TRUE, role |-> "te", u |-> 0, j |-> 0, it |-> FALSE, src |-> "P", tgt |-> "A"]
NoT == T("None", 0, 0, 0, 0, FALSE, {}, "self")
\* The predicate ResourceColumnPredicatePushdownRewriter pushes onto every root-level table expression
\* (for example _type). A union carrier keeps the same predicate as its remaining CTE.
Pd(r) == IF r.remR \/ r.remS THEN {<<"Rm", 0>>} ELSE {}
Half(k, p) == IF p = 1 THEN {<<"D", k, 1>>} ELSE {<<"H", k, p>>}
N0T(r, k, p, m) == T(IF p = 1 THEN "Normal" ELSE "Concat", 0, k, p, m, FALSE, Half(k, p) \cup Pd(r), "self")
Chn(r, k, lvl) == T("Chain", lvl, k, 0, 1, FALSE, IF lvl = 1 THEN Pd(r) ELSE {}, IF lvl = 1 THEN "self" ELSE <<k, lvl - 1>>)
NLT(k, lvl, p, m, res) == T(IF p = 1 THEN "Normal" ELSE "Concat", lvl, k, p, m, res, Half(k, p), <<k, lvl>>)
\* N: one filter; NC: a filter split into two halves (Normal + Concatenation); X: a :not or :missing=false NotExists;
\* M: :missing=true, or the missing-value phase of an ascending sort (MissingSearchParamVisitor seeds it with an All);
\* HG/HGr: a chain with a filter on its target (HGr: on the Resource table); CHC: a chain whose target filter is split;
\* CHH: a two-level chain.
UnitTEs(r, nm, k) ==
  CASE nm = "N"   -> <<N0T(r, k, 1, 1)>>
    [] nm = "NC"  -> <<N0T(r, k, 1, 2), N0T(r, k, 2, 2)>>
    [] nm = "HG"  -> <<Chn(r, k, 1), NLT(k, 1, 1, 1, FALSE)>>
    [] nm = "HGr" -> <<Chn(r, k, 1), NLT(k, 1, 1, 1, TRUE)>>
    [] nm = "CHC" -> <<Chn(r, k, 1), NLT(k, 1, 1, 2, FALSE), NLT(k, 1, 2, 2, FALSE)>>
    [] nm = "CHH" -> <<Chn(r, k, 1), Chn(r, k, 2), NLT(k, 2, 1, 1, FALSE)>>
    [] nm = "X"   -> <<T("NotExists", 0, k, 1, 1, FALSE, {<<"D", k, 1>>}, "self")>>
    [] nm = "M"   -> <<T("NotExists", 0, k, 1, 1, FALSE, {<<"D", k, 1>>}, "self")>>
UnitParts(nm) == CASE nm = "NC" -> 2 [] nm = "CHC" -> 2 [] OTHER -> 1
IsChainUnit(nm) == nm \in {"HG", "HGr", "CHC", "CHH"}
UnitName(r, k) == IF k <= Len(r.pre) THEN r.pre[k] ELSE r.post[k - Len(r.pre)]
NUnits(r) == Len(r.pre) + Len(r.post)

Carrier == [T("Union", 0, 0, 0, 0, FALSE, {}, "self") EXCEPT !.body = FALSE]
\* The Concatenation copy of a SMART carrier, produced only by the SplitSmartCarrier mutation
CarrierC == [Carrier EXCEPT !.kind = "Concat"]
\* NotExpressionRewriter's seed: every resource of the type
SeedT(r) == T("Normal", 0, 0, 1, 1, TRUE, Pd(r), "self")
\* The All that ResourceColumnPredicatePushdownRewriter prepends holds every Resource-table predicate (_id and _type).
(* @link {"bind":[{"id":"sqlqglife::AllT","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.ResourceColumnPredicatePushdownRewriter.VisitSqlRoot(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SqlRootExpression,System.Object)"}}]} *)
AllT(r) == T("All", 0, 0, 0, 0, TRUE, {<<"Id">>} \cup Pd(r), "self")
\* The seed of MissingSearchParamVisitor: every resource of the type.
(* @link {"bind":[{"id":"sqlqglife::SeedAllT","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.MissingSearchParamVisitor.VisitSqlRoot(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SqlRootExpression,System.Object)"}}]} *)
SeedAllT(r) == T("All", 0, 0, 0, 0, TRUE, Pd(r), "self")
SortT(r) == T("Sort", 0, 0, 0, 0, FALSE, Pd(r), "self")
TopT == T("Top", 0, 0, 0, 0, FALSE, {}, "self")
IncT(j, it, src, tgt) == [T("Include", 0, 0, 0, 0, FALSE, {}, "self") EXCEPT !.j = j, !.it = it, !.src = src, !.tgt = tgt]
ILT == T("IL", 0, 0, 0, 0, FALSE, {}, "self")
IUT == T("IU", 0, 0, 0, 0, FALSE, {}, "self")

\* ConcatenationRewriter keeps one SMART carrier: a split scope leg becomes more legs of the same union.
(* @link {"bind":[{"id":"sqlqglife::SplitCarrier","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.ConcatenationRewriter.VisitSqlRoot(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SqlRootExpression,System.Object)","syntax":"ExpressionStatement","tokens":"newTableExpressions.Add(ConcatenateUnionLegs(searchParamTableExpression, context));"}}]} *)
SplitCarrier(r) == r.suSplit /\ Mut("SplitSmartCarrier")
\* The first leg holds one numeric comparison: the leg as written, then the leg on the range column.
(* @link {"bind":[{"id":"sqlqglife::SmartLegs","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.ConcatenationRewriter.ConcatenateUnionLegs(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,System.Object)"}}]} *)
SmartLegs(r) == IF r.suSplit /\ ~SplitCarrier(r) THEN <<r.su[1], r.su[1]>> \o Tail(r.su) ELSE r.su

PreList(r) == CatAll([q \in 1..(Len(r.pre) + 1) |->
    (IF r.ru # <<>> /\ r.at = q - 1 THEN [x \in 1..Len(r.ru) |-> Carrier] ELSE <<>>)
    \o (IF r.su # <<>> /\ r.atS = q - 1 THEN (IF SplitCarrier(r) THEN <<Carrier, CarrierC>> ELSE <<Carrier>>) ELSE <<>>)
    \o (IF q <= Len(r.pre) THEN UnitTEs(r, r.pre[q], q) ELSE <<>>)])
PostUnitTEs(r, q) == UnitTEs(r, r.post[q], Len(r.pre) + q)
PostList(r) == CatAll([q \in 1..Len(r.post) |-> PostUnitTEs(r, q)])
PostChains(r) == CatAll([q \in 1..Len(r.post) |-> IF IsChainUnit(r.post[q]) THEN PostUnitTEs(r, q) ELSE <<>>])
PostOthers(r) == CatAll([q \in 1..Len(r.post) |-> IF IsChainUnit(r.post[q]) THEN <<>> ELSE PostUnitTEs(r, q)])
\* Units after Sort as the Scout scores order them: SearchParamTableExpressionReorderer moves the chains before Sort.
(* @link {"bind":[{"id":"sqlqglife::ChainsBeforeSort","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.SearchParamTableExpressionReorderer.VisitSqlRoot(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SqlRootExpression,System.Object)","syntax":"ExpressionStatement","tokens":"reorderedExpressions.InsertRange(sortIndex, chainsAfterSort);"}}]} *)
ChainsBeforeSort(r) == IF Mut("ChainAfterSort") THEN <<SortT(r)>> \o PostList(r)
                       ELSE PostChains(r) \o <<SortT(r)>> \o PostOthers(r)
IncList(r) ==
  LET i1 == IncT(1, FALSE, "P", "A")
      i2 == IF r.inc = "twoIterate" THEN IncT(2, TRUE, "A", "B") ELSE IncT(2, FALSE, "P", "B")
      incs == IF r.inc = "one" THEN <<i1>> ELSE <<i1, i2>>
  IN IF r.inc = "none" THEN <<>>
     ELSE IF r.op = "search" THEN CatAll([q \in 1..Len(incs) |-> <<incs[q], ILT>>]) \o <<IUT>>
     ELSE incs \o <<IUT, ILT>>
Body(r) == PreList(r) \o (IF r.sort THEN ChainsBeforeSort(r) ELSE <<>>)
           \o (IF r.op # "count" THEN <<TopT>> ELSE <<>>) \o IncList(r)
FirstUnit(r) == IF r.pre # <<>> THEN r.pre[1] ELSE IF r.post # <<>> THEN r.post[1] ELSE "none"
\* When ResourceColumnPredicatePushdownRewriter prepends its All, it drops the seed All of MissingSearchParamVisitor.
(* @link {"bind":[{"id":"sqlqglife::SeedAllDropped","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.ResourceColumnPredicatePushdownRewriter.VisitSqlRoot(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SqlRootExpression,System.Object)","syntax":"ContinueStatement","tokens":"continue;"}}]} *)
SeedAllDropped(r) == r.all /\ ~Mut("SeedAllKept")
\* Rewriter order: MissingSearchParamVisitor and NotExpressionRewriter seed a list that starts with a NotExists;
\* only then does ResourceColumnPredicatePushdownRewriter prepend its own All.
Seed(r) == LET b == Body(r) IN
           IF b = <<>> \/ b[1].kind # "NotExists" THEN <<>>
           ELSE IF FirstUnit(r) = "M" THEN (IF SeedAllDropped(r) THEN <<>> ELSE <<SeedAllT(r)>>)
           ELSE <<SeedT(r)>>
BuildL(r) == (IF r.all THEN <<AllT(r)>> ELSE <<>>) \o Seed(r) \o Body(r)

(***************************************************************************)
(* Ops: the order in which VisitSqlRoot emits CTEs                          *)
(***************************************************************************)
Op(o, u, j, n, ch, rp) == [o |-> o, u |-> u, j |-> j, n |-> n, ch |-> ch, rp |-> rp, te |-> NoT]
TeOp(t) == [Op("te", 0, 0, 0, 0, FALSE) EXCEPT !.te = t]
\* SortExpressionsByQueryLogic: regular unions, then the SMART union, then the rest in list order. With a SMART
\* carrier present only the last carrier (SMART) emits its remaining CTE.
RegOps(r) == CatAll([u \in 1..Len(r.ru) |->
    [j \in 1..r.ru[u] |-> Op("uleg", u, j, r.ru[u], 0, FALSE)]
    \o <<Op("uagg", u, 0, r.ru[u], 0, FALSE)>>
    \o (IF r.remR /\ r.su = <<>> THEN <<Op("rem", u, 0, 0, 0, FALSE)>> ELSE <<>>)])
SmartLegOps(r, rp) == LET legs == SmartLegs(r) IN CatAll([j \in 1..Len(legs) |->
    IF legs[j] = 0 THEN <<Op("sleg", 0, j, Len(legs), 0, rp)>>
    ELSE [ch \in 1..legs[j] |-> Op("schild", 0, j, legs[j], ch, rp)]])
SmartOps(r) == IF r.su = <<>> THEN <<>>
               ELSE <<Op("sbegin", 0, 0, 0, 0, FALSE)>> \o SmartLegOps(r, FALSE)
                    \o <<Op("sagg", 0, 0, 0, 0, FALSE)>>
                    \o (IF SplitCarrier(r) THEN <<Op("sbegin2", 0, 0, 0, 0, FALSE)>> \o SmartLegOps(r, FALSE)
                                                \o <<Op("sagg", 0, 0, 0, 0, FALSE)>> ELSE <<>>)
                    \o (IF r.remS THEN <<Op("rem", 0, 0, 0, 0, FALSE)>> ELSE <<>>)
(* @link {"bind":[{"id":"sqlqglife::RootReplaySmartUnion","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.VisitSqlRoot(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SqlRootExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"ExpressionStatement","tokens":"AppendSmartNewSetOfUnionAllTableExpressions(context, smartV2UnionExpression, true);"}}]} *)
RootReplaySmartUnion(r) == IF r.su = <<>> THEN <<>> ELSE SmartLegOps(r, TRUE) \o <<Op("sagg", 0, 0, 0, 0, TRUE)>>
RECURSIVE BodyFrom(_, _, _, _)
BodyFrom(r, L, q, bnd) ==
  IF q > Len(L) THEN <<>>
  ELSE LET t == L[q]
           boundary == IF t.kind = "Include" /\ ~bnd /\ r.op # "includesCount"
                       THEN <<Op("incb", 0, 0, 0, 0, FALSE)>> \o RootReplaySmartUnion(r) \o <<Op("fd", 0, 0, 0, 0, FALSE)>>
                       ELSE <<>>
           me == IF ~t.body THEN <<>> ELSE <<TeOp(t)>>
       IN boundary \o me \o BodyFrom(r, L, q + 1, bnd \/ t.kind = "Include")
Ops(r, L) == RegOps(r) \o SmartOps(r) \o BodyFrom(r, L, 1, FALSE) \o <<Op("fin", 0, 0, 0, 0, FALSE)>>

(***************************************************************************)
(* Generator state and the CTE log                                          *)
(***************************************************************************)
G0(r) == [c |-> -1, minC |-> -1, st |-> 1, rp |-> FALSE, log |-> <<>>, L |-> BuildL(r), r |-> r,
          cin |-> -1, startsLeg |-> FALSE, free |-> {},
          unionAgg |-> -1, unionVisited |-> FALSE, smartVisited |-> FALSE, firstCau |-> FALSE,
          chainIdx |-> {}, lastChainJoin |-> FALSE, halfPos |-> 0, sortVisited |-> FALSE, savedSort |-> FALSE,
          scope |-> -1, smartCounter |-> -1, saved |-> -1, lastAnded |-> <<>>, top |-> -1,
          limits |-> [x \in {"P", "A", "B"} |-> {}], incIds |-> <<>>,
          fin |-> FALSE, result |-> {}, half |-> 1]
RecDefaults == [def |-> TRUE, st |-> 1, rp |-> FALSE, id |-> -1, role |-> "te", kind |-> "none",
                u |-> 0, j |-> 0, cols |-> {}, rd |-> {}, rs |-> {}, ip |-> -1, jt2 |-> FALSE,
                t2 |-> "none", sv |-> "none", res |-> FALSE, del |-> FALSE, br |-> {}, split |-> 0]
Mk(s, f) == (f @@ [st |-> s.st, rp |-> s.rp]) @@ RecDefaults
Emit(s, rec) == [s EXCEPT !.log = Append(@, rec)]
DefIdx(log, st, id) ==
  LET qs == {q \in DOMAIN log : log[q].def /\ log[q].st = st /\ log[q].id = id}
  IN IF qs = {} THEN 0 ELSE CHOOSE q \in qs : \A p \in qs : p <= q
Def(s, id) == LET q == DefIdx(s.log, s.st, id) IN IF q = 0 THEN RecDefaults ELSE s.log[q]
RSOf(s, id) == IF id < 0 THEN {} ELSE IF DefIdx(s.log, s.st, id) = 0 THEN {<<"Dangling">>} ELSE Def(s, id).rs
SVOf(s, id) == LET q == DefIdx(s.log, s.st, id) IN IF q = 0 \/ "SV" \notin s.log[q].cols THEN "dangling" ELSE s.log[q].sv
T2Of(s, id) == LET q == DefIdx(s.log, s.st, id) IN IF q = 0 THEN "none" ELSE s.log[q].t2
TopRec(s) == LET qs == {q \in DOMAIN s.log : s.log[q].role = "top" /\ s.log[q].st = 1}
             IN IF qs = {} THEN RecDefaults ELSE s.log[CHOOSE q \in qs : TRUE]
LegToks(u, j) == {<<"L", u, j>>, <<"U", u>>}
\* With the SplitSmartCarrier mutation each carrier grants only its half of the scope.
LegToksOf(s, u, j) == IF u = 0 /\ SplitCarrier(s.r) THEN {<<"L", 0, j>>, <<"Us", s.half>>} ELSE LegToks(u, j)

(* @link {"bind":[{"id":"sqlqglife::CteCounter","source":{"symbol":"F:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator._tableExpressionCounter"}}]} *)
CteCounter(s) == s.c
NextCte(s) == [s EXCEPT !.c = CteCounter(s) + 1]

\* The legacy list-slot lookup: it indexes the table-expression list with the CTE counter.
(* @link {"bind":[{"id":"sqlqglife::FindImpl","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.FindRestrictingPredecessorTableExpressionIndex","syntax":"ReturnStatement","tokens":"return FindImpl(currentIndex - 1);"}}]} *)
FindImpl(s) == LET F[i \in -1..Len(s.L)] ==
                     IF i < 0 THEN -1
                     ELSE IF i < Len(s.L) /\ s.L[i + 1].kind = "Concat" THEN F[i - 1] ELSE i - 1
               IN IF s.c >= Len(s.L) THEN s.c - 1 ELSE F[s.c]

\* The CTE emitted just before this one, except where the legacy lookup skips a restriction-free CTE.
(* @link {"bind":[{"id":"sqlqglife::RestrictingPredecessorIndex","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.RestrictingPredecessorIndex","syntax":"ReturnStatement","tokens":"return _restrictionFreeCteIndexes.Contains(previous) && FindRestrictingPredecessorTableExpressionIndex() == previous - 1 ? previous - 1 : previous;"}}]} *)
RestrictingPredecessorIndex(s) == IF (s.c - 1) \in s.free /\ FindImpl(s) = s.c - 2 THEN s.c - 2 ELSE s.c - 1

(* @link {"bind":[{"id":"sqlqglife::IsInSortMode","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.IsInSortMode(Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"LogicalAndExpression","tokens":"context.Sort != null && context.Sort.Count > 0 && _sortVisited"}}]} *)
IsInSortMode(s) == s.r.sort /\ s.sortVisited

\* EXISTS (or JOIN) against cte{pred} only when a predecessor exists
(* @link {"bind":[{"id":"sqlqglife::IntersectWithPredecessor","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.AppendIntersectionWithPredecessor(Microsoft.Health.SqlServer.IndentedStringBuilder.DelimitedScope,Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,System.String)","syntax":"GreaterThanOrEqualExpression","tokens":"predecessorIndex >= 0"}}]} *)
IntersectWithPredecessor(pred) == IF pred >= 0 THEN pred ELSE -1

\* specialCaseTableName.Equals(VLatest.Resource) is reference equality on the table object
(* @link {"bind":[{"id":"sqlqglife::DeletedClause","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.HandleParamTableUnion(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"IfStatement","tokens":"if (specialCaseTableName.Equals(VLatest.Resource)) { ResourceVersionSqlWriter.AppendDeletedClause(delimited, context.ResourceVersionTypes); }"}}]} *)
DeletedClause(table) == table = "VLatest.Resource"
(* @link {"bind":[{"id":"sqlqglife::ResourceTableAfterUnion","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.HandleTableKindNormal(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"ExpressionStatement","tokens":"specialCaseTableName = new VLatest.ResourceTable();"}}]} *)
ResourceTableAfterUnion == "new VLatest.ResourceTable()"
TableOf(t, lvl1u) == IF ~t.res THEN "SearchParamTable" ELSE IF lvl1u THEN ResourceTableAfterUnion ELSE "VLatest.Resource"

(***************************************************************************)
(* VisitTable: the single CTE input cursor                                  *)
(***************************************************************************)
(* @link {"bind":[{"id":"sqlqglife::ChainIndexAdd","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.VisitTable(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"ExpressionStatement","tokens":"_chainTableExpressionIndexes.Add(_tableExpressionCounter);"}}]} *)
ChainIndexAdd(s) == [s EXCEPT !.chainIdx = @ \cup {s.c}]
\* A Concatenation keeps its first half's input; the first predicate of a SMART leg has none; root-level
\* filters, All and Sort restrict the restricting predecessor; everything else reads the CTE before it.
(* @link {"bind":[{"id":"sqlqglife::CteInput","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.VisitTable(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"ExpressionStatement","tokens":"_cteInput = searchParamTableExpression switch { { Kind: SearchParamTableExpressionKind.Concatenation } => _cteInput, _ when _startsUnionLeg => -1, { ChainLevel: 0, Kind: SearchParamTableExpressionKind.Normal or SearchParamTableExpressionKind.All or SearchParamTableExpressionKind.Sort or SearchParamTableExpressionKind.SortWithFilter } => RestrictingPredecessorIndex(), _ => _tableExpressionCounter - 1, };"}}]} *)
CteInput(s, t) ==
  IF t.kind = "Concat" /\ ~Mut("ConcatTakesOwnInput") THEN s.cin
  ELSE IF s.startsLeg /\ ~Mut("LegStartsWithPredecessor") THEN -1
  ELSE IF t.lvl = 0 /\ t.kind \in {"Normal", "All", "Sort"}
       THEN (IF Mut("LegacyListSlot") THEN FindImpl(s) ELSE RestrictingPredecessorIndex(s))
  ELSE s.c - 1
(* @link {"bind":[{"id":"sqlqglife::StartsUnionLegConsumed","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.VisitTable(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"ExpressionStatement","tokens":"_startsUnionLeg = false;"}}]} *)
StartsUnionLegConsumed(s) == [s EXCEPT !.startsLeg = FALSE]
\* Bookkeeping uses the counter value at entry (the previous id for union legs, which increment it themselves)
VisitTable(s0, t) ==
  LET s == IF t.lvl > 0 THEN ChainIndexAdd(s0) ELSE [s0 EXCEPT !.chainIdx = @ \ {s0.c}]
  IN StartsUnionLegConsumed([s EXCEPT !.cin = CteInput(s, t)])

(***************************************************************************)
(* Regular unions                                                           *)
(***************************************************************************)
UnionTE == T("Union", 0, 0, 0, 0, FALSE, {}, "self")
(* @link {"bind":[{"id":"sqlqglife::UnionLegCte","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.HandleParamTableUnion(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"ExpressionStatement","tokens":"StringBuilder.Append(TableExpressionName(++_tableExpressionCounter)).AppendLine(\" AS\").AppendLine(\"(\");"}}]} *)
UnionLegCte(s0, u, j, res) ==
  LET s == NextCte(s0)
  IN Emit(s, Mk(s, [id |-> s.c, role |-> "leg", kind |-> "Union", u |-> u, j |-> j,
                    cols |-> IF Mut("RegularLegC3") /\ u > 0 /\ j = 2 THEN C3 ELSE C2,
                    rs |-> LegToksOf(s, u, j), res |-> res, del |-> res /\ ~Mut("LegNoDeleted")]))
ULeg(s, op) == UnionLegCte(VisitTable(s, UnionTE), op.u, op.j, op.j = 1)

AggRec(s, u, ids, all) ==
  Mk(s, [id |-> s.c, role |-> "agg", kind |-> "Union", u |-> u, cols |-> Def(s, ids[1]).cols,
         br |-> {Def(s, i).cols : i \in Range(ids)}, rd |-> {<<i, Def(s, i).cols>> : i \in Range(ids)},
         rs |-> InterAll({Def(s, i).rs : i \in Range(ids)})
                \cup {<<"Miss", u, x>> : x \in {y \in 1..Len(all) : all[y] \notin Range(ids)}}])
(* @link {"bind":[{"id":"sqlqglife::UnionAggregateCte","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.AppendNewSetOfUnionAllTableExpressions(Microsoft.Health.Fhir.Core.Features.Search.SearchOptions,Microsoft.Health.Fhir.Core.Features.Search.Expressions.UnionExpression)","syntax":"ExpressionStatement","tokens":"StringBuilder.Append(TableExpressionName(++_tableExpressionCounter)).AppendLine(\" AS\").AppendLine(\"(\");","match":1,"expected_matches":2}}]} *)
UnionAggregateCte(s0, u, n) ==
  LET all == [x \in 1..n |-> s0.c - n + x]
      s == NextCte(s0)
  IN Emit(s, AggRec(s, u, all, all))
\* A single-leg aggregate holds exactly its leg's rows.
(* @link {"bind":[{"id":"sqlqglife::UnionAggregateFree","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.AppendNewSetOfUnionAllTableExpressions(Microsoft.Health.Fhir.Core.Features.Search.SearchOptions,Microsoft.Health.Fhir.Core.Features.Search.Expressions.UnionExpression)","syntax":"ExpressionStatement","tokens":"_restrictionFreeCteIndexes.Add(_tableExpressionCounter);"}}]} *)
UnionAggregateFree(s, n) == IF n = 1 THEN [s EXCEPT !.free = @ \cup {s.c}] ELSE s
JoinPrev(s0, u) ==
  LET s == NextCte(s0)
  IN Emit(s, Mk(s, [id |-> s.c, role |-> "join", kind |-> "Union", u |-> u, cols |-> C2,
                    rd |-> {<<s0.unionAgg, C2>>, <<s0.c, C2>>}, rs |-> RSOf(s, s0.unionAgg) \cup RSOf(s, s0.c)]))
(* @link {"bind":[{"id":"sqlqglife::UnionJoinPreviousCte","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.AppendNewSetOfUnionAllTableExpressions(Microsoft.Health.Fhir.Core.Features.Search.SearchOptions,Microsoft.Health.Fhir.Core.Features.Search.Expressions.UnionExpression)","syntax":"ExpressionStatement","tokens":"StringBuilder.Append(TableExpressionName(++_tableExpressionCounter)).AppendLine(\" AS\").AppendLine(\"(\");","match":2,"expected_matches":2}}]} *)
UnionJoinPreviousCte(s, u) == JoinPrev(s, u)
(* @link {"bind":[{"id":"sqlqglife::UnionVisited","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.AppendNewSetOfUnionAllTableExpressions(Microsoft.Health.Fhir.Core.Features.Search.SearchOptions,Microsoft.Health.Fhir.Core.Features.Search.Expressions.UnionExpression)","syntax":"ExpressionStatement","tokens":"_unionVisited = true;"}}]} *)
UnionVisited(s) == [s EXCEPT !.unionVisited = TRUE, !.firstCau = FALSE, !.unionAgg = s.c]
UAgg(s, op) ==
  LET a == UnionAggregateFree(UnionAggregateCte(s, op.u, op.n), op.n)
      b == IF s.unionAgg > -1 THEN UnionJoinPreviousCte(a, op.u) ELSE a
  IN UnionVisited(b)

(***************************************************************************)
(* SMART scope union (AppendSmartNewSetOfUnionAllTableExpressions)          *)
(***************************************************************************)
SLeg(s, op) ==
  LET s2 == UnionLegCte(VisitTable(s, UnionTE), 0, op.j, TRUE)
  IN [s2 EXCEPT !.lastAnded = Append(@, s2.c)]
(* @link {"bind":[{"id":"sqlqglife::SmartLegChildCte","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.AppendSmartNewSetOfUnionAllTableExpressions(Microsoft.Health.Fhir.Core.Features.Search.SearchOptions,Microsoft.Health.Fhir.Core.Features.Search.Expressions.UnionExpression,System.Boolean)","syntax":"ExpressionStatement","tokens":"StringBuilder.Append(TableExpressionName(++_tableExpressionCounter)).AppendLine(\" AS\").AppendLine(\"(\");","match":2,"expected_matches":4}}]} *)
SmartLegChildCte(s) == NextCte(s)
(* @link {"bind":[{"id":"sqlqglife::StartsUnionLeg","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.AppendSmartNewSetOfUnionAllTableExpressions(Microsoft.Health.Fhir.Core.Features.Search.SearchOptions,Microsoft.Health.Fhir.Core.Features.Search.Expressions.UnionExpression,System.Boolean)","syntax":"ExpressionStatement","tokens":"_startsUnionLeg = firstQueryParamExpression;"}}]} *)
StartsUnionLeg(s, first) == [s EXCEPT !.startsLeg = first]
GrantLeg(s, op) ==
  LET q == Len(s.log)
  IN [s EXCEPT !.log[q].rs = IF \A ch \in 1..op.n : <<"Pt", 0, op.j, ch>> \in @ THEN @ \cup LegToksOf(s, 0, op.j) ELSE @]
(* @link {"bind":[{"id":"sqlqglife::SmartAggregateCte","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.AppendSmartNewSetOfUnionAllTableExpressions(Microsoft.Health.Fhir.Core.Features.Search.SearchOptions,Microsoft.Health.Fhir.Core.Features.Search.Expressions.UnionExpression,System.Boolean)","syntax":"ExpressionStatement","tokens":"StringBuilder.Append(TableExpressionName(++_tableExpressionCounter)).AppendLine(\" AS\").AppendLine(\"(\");","match":3,"expected_matches":4}}]} *)
SmartAggregateCte(s0) == LET s == NextCte(s0) IN Emit(s, AggRec(s, 0, s0.lastAnded, s0.lastAnded))
(* @link {"bind":[{"id":"sqlqglife::SmartSetScopeCte","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.AppendSmartNewSetOfUnionAllTableExpressions(Microsoft.Health.Fhir.Core.Features.Search.SearchOptions,Microsoft.Health.Fhir.Core.Features.Search.Expressions.UnionExpression,System.Boolean)","syntax":"ExpressionStatement","tokens":"_smartv2ScopeUnionCTE = _tableExpressionCounter;"}}]} *)
SmartSetScopeCte(s) == [s EXCEPT !.scope = s.c]
\* A single-leg aggregate holds exactly the rows of its leg's last CTE.
(* @link {"bind":[{"id":"sqlqglife::SmartAggregateFree","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.AppendSmartNewSetOfUnionAllTableExpressions(Microsoft.Health.Fhir.Core.Features.Search.SearchOptions,Microsoft.Health.Fhir.Core.Features.Search.Expressions.UnionExpression,System.Boolean)","syntax":"ExpressionStatement","tokens":"_restrictionFreeCteIndexes.Add(_tableExpressionCounter);"}}]} *)
SmartAggregateFree(s) == IF Len(s.lastAnded) = 1 THEN [s EXCEPT !.free = @ \cup {s.c}] ELSE s
(* @link {"bind":[{"id":"sqlqglife::SmartJoinPreviousCte","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.AppendSmartNewSetOfUnionAllTableExpressions(Microsoft.Health.Fhir.Core.Features.Search.SearchOptions,Microsoft.Health.Fhir.Core.Features.Search.Expressions.UnionExpression,System.Boolean)","syntax":"ExpressionStatement","tokens":"StringBuilder.Append(TableExpressionName(++_tableExpressionCounter)).AppendLine(\" AS\").AppendLine(\"(\");","match":4,"expected_matches":4}}]} *)
SmartJoinPreviousCte(s) == JoinPrev(s, 0)
(* @link {"bind":[{"id":"sqlqglife::SmartUnionVisited","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.AppendSmartNewSetOfUnionAllTableExpressions(Microsoft.Health.Fhir.Core.Features.Search.SearchOptions,Microsoft.Health.Fhir.Core.Features.Search.Expressions.UnionExpression,System.Boolean)","syntax":"ExpressionStatement","tokens":"_smartV2UnionVisited = true;"}}]} *)
SmartUnionVisited(s) == [s EXCEPT !.unionVisited = TRUE, !.smartVisited = TRUE, !.firstCau = FALSE, !.lastAnded = <<>>]
SAgg(s, op) ==
  LET a == SmartAggregateFree(SmartSetScopeCte(SmartAggregateCte(s)))
      b == IF ~op.rp /\ s.unionAgg > -1 THEN SmartJoinPreviousCte(a) ELSE a
  IN SmartUnionVisited(b)

(***************************************************************************)
(* HandleTableKindNormal / Concatenation                                    *)
(***************************************************************************)
(* @link {"bind":[{"id":"sqlqglife::ConcatReadsPrevious","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.VisitTable(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"ExpressionStatement","tokens":"StringBuilder.Append(\"SELECT * FROM \").AppendLine(TableExpressionName(_tableExpressionCounter - 1));"}}]} *)
ConcatPrev(s) == Def(s, s.c - 1)
ConcatGain(t, prs, srs) ==
  IF <<"D", t.k, t.part - 1>> \in prs /\ <<"H", t.k, t.part>> \in srs THEN {<<"D", t.k, t.part>>} ELSE {}

\* Shared tail: emit a Normal/Concat record
NormalRec(s, t, ip, jt2, t2, selCols, selSv, selRs, rdSel, del) ==
  LET isC == t.kind = "Concat"
      prev == ConcatPrev(s)
      cols == IF isC THEN prev.cols ELSE selCols
  IN Mk(s, [id |-> s.c, kind |-> t.kind, role |-> t.role, u |-> t.u, j |-> t.j, cols |-> cols,
            rd |-> rdSel \cup (IF isC THEN {<<s.c - 1, prev.cols>>} ELSE {}),
            rs |-> IF isC THEN (prev.rs \cap selRs) \cup ConcatGain(t, prev.rs, selRs) ELSE selRs,
            ip |-> ip, jt2 |-> jt2, t2 |-> t2,
            sv |-> IF "SV" \notin cols THEN "none" ELSE IF isC /\ prev.sv # selSv THEN "mixed" ELSE selSv,
            res |-> t.res, del |-> del, br |-> IF isC THEN {prev.cols, selCols} ELSE {},
            split |-> IF isC THEN s.halfPos ELSE 0])
MarkHalf(s, t) == IF t.kind = "Normal" /\ t.body THEN [s EXCEPT !.halfPos = Len(s.log)] ELSE s

(* @link {"bind":[{"id":"sqlqglife::Level0Predecessor","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.HandleTableKindNormal(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"LocalDeclarationStatement","tokens":"int predecessorIndex = _cteInput;","match":1,"expected_matches":3}}]} *)
Level0Predecessor(s) == s.cin
\* Chain level 0 (root-level filters, SMART leg predicates, the :not seed)
N0(s, t) ==
  LET pred == Level0Predecessor(s)
      sm == IsInSortMode(s) /\ pred >= 0
      ip == IF sm THEN pred ELSE IntersectWithPredecessor(pred)
      selCols == IF sm THEN C3 ELSE C2
      rec == NormalRec(s, t, ip, FALSE, "none", selCols, IF sm THEN SVOf(s, pred) ELSE "none",
                       t.tok \cup RSOf(s, ip), IF ip >= 0 THEN {<<ip, selCols>>} ELSE {},
                       DeletedClause(TableOf(t, FALSE)))
  IN MarkHalf(Emit(s, rec), t)

(* @link {"bind":[{"id":"sqlqglife::ChainAfterUnionPredecessor","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.HandleTableKindNormal(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"LocalDeclarationStatement","tokens":"int predecessorIndex = _cteInput;","match":2,"expected_matches":3}}]} *)
ChainAfterUnionPredecessor(s) == s.cin
(* @link {"bind":[{"id":"sqlqglife::ChainedPredecessor","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.HandleTableKindNormal(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"LocalDeclarationStatement","tokens":"int predecessorIndex = _cteInput;","match":3,"expected_matches":3}}]} *)
ChainedPredecessor(s) == s.cin
(* @link {"bind":[{"id":"sqlqglife::ConcatJoinsLikeFirstHalf","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.HandleTableKindNormal(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"ExpressionStatement","tokens":"joinOnChainTarget = _lastChainAfterUnionJoinOnTarget;"}}]} *)
ConcatJoinsLikeFirstHalf(s) == s.lastChainJoin
(* @link {"bind":[{"id":"sqlqglife::JoinOnChainTarget","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.HandleTableKindNormal(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"ExpressionStatement","tokens":"joinOnChainTarget = _firstChainAfterUnionVisited || _chainTableExpressionIndexes.Contains(predecessorIndex);"}}]} *)
JoinOnChainTarget(s, pred) == Mut("JoinT2Always") \/ s.firstCau \/ pred \in s.chainIdx
(* @link {"bind":[{"id":"sqlqglife::FirstChainAfterUnionVisited","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.HandleTableKindNormal(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"ExpressionStatement","tokens":"_firstChainAfterUnionVisited = true;"}}]} *)
FirstChainAfterUnionVisited(s) == [s EXCEPT !.firstCau = TRUE]

\* Chain level >= 1 (chained targets and the remaining predicate of a union carrier)
NL(s, t) ==
  LET isC == t.kind = "Concat"
      lvl1u == t.lvl = 1 /\ s.unionVisited
      pred == IF lvl1u THEN ChainAfterUnionPredecessor(s) ELSE ChainedPredecessor(s)
      jt2 == CASE lvl1u /\ isC -> ConcatJoinsLikeFirstHalf(s)
               [] lvl1u -> JoinOnChainTarget(s, pred)
               [] OTHER -> TRUE
      applied == IF jt2 THEN T2Of(s, pred) ELSE "self"
      ok == applied = t.ent
      selRs == (IF ok THEN t.tok ELSE {<<"Bad", t.k>>}) \cup RSOf(s, pred)
      rec == NormalRec(s, t, pred, jt2, applied, C4, "none", selRs, {<<pred, IF jt2 THEN C4 ELSE C2>>},
                       DeletedClause(TableOf(t, lvl1u)))
      s1 == Emit(s, rec)
      s2 == CASE lvl1u /\ ~isC -> [s1 EXCEPT !.lastChainJoin = jt2]
              [] ~lvl1u /\ s.unionVisited /\ ~isC -> [s1 EXCEPT !.lastChainJoin = TRUE]
              [] OTHER -> s1
      s3 == IF lvl1u THEN FirstChainAfterUnionVisited(s2) ELSE s2
  IN MarkHalf(s3, t)

SChild(s0, op) ==
  LET t == [T("Normal", 0, 0, 1, 1, op.ch = 1, {<<"Pt", 0, op.j, op.ch>>}, "self")
              EXCEPT !.role = "leg", !.j = op.j, !.body = FALSE]
      s1 == StartsUnionLeg(SmartLegChildCte(s0), op.ch = 1)
      s2 == N0(VisitTable(s1, t), t)
      last == op.ch = op.n
      s3 == IF last THEN GrantLeg(s2, op) ELSE s2
  IN [s3 EXCEPT !.lastAnded = IF last THEN Append(@, s3.c) ELSE @]

RemTE(u) == [T("Normal", 1, 100 + u, 1, 1, TRUE, {<<"Rm", 0>>}, "self") EXCEPT !.role = "rem", !.u = u, !.body = FALSE]
(* @link {"bind":[{"id":"sqlqglife::RootRemainingCte","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.VisitSqlRoot(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SqlRootExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"ExpressionStatement","tokens":"AppendNewTableExpression(sb, allOtherRemainingExpressions, ++_tableExpressionCounter, context);"}}]} *)
RootRemainingCte(s0, u) == LET t == RemTE(u) IN NL(VisitTable(NextCte(s0), t), t)
\* Every reader of the remaining CTE carries the same pushed-down predicate, so it may be skipped.
(* @link {"bind":[{"id":"sqlqglife::RootRemainingFree","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.VisitSqlRoot(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SqlRootExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"ExpressionStatement","tokens":"_restrictionFreeCteIndexes.Add(_tableExpressionCounter);"}}]} *)
RootRemainingFree(s) == [s EXCEPT !.free = @ \cup {s.c}]
(* @link {"bind":[{"id":"sqlqglife::RootRemainingAggregate","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.VisitSqlRoot(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SqlRootExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"ExpressionStatement","tokens":"_unionAggregateCTEIndex = _tableExpressionCounter;"}}]} *)
RootRemainingAggregate(s) == [s EXCEPT !.unionAgg = s.c]
Rem(s, u) == RootRemainingAggregate(RootRemainingFree(RootRemainingCte(s, u)))

(***************************************************************************)
(* Chain, All, NotExists, Sort, Top                                         *)
(***************************************************************************)
(* @link {"bind":[{"id":"sqlqglife::ChainJoinsCteInput","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.HandleTableKindChain(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"InvocationExpression","tokens":"TableExpressionName(_cteInput)"}}]} *)
ChainJoinsCteInput(s) == s.cin
ChainH(s, t) ==
  LET pred == ChainJoinsCteInput(s)
      \* level 1 intersects (EXISTS on T1/Sid1) only when a predecessor exists; deeper levels always JOIN on T2/Sid2
      ip == IF t.lvl = 1 THEN IntersectWithPredecessor(pred) ELSE pred
      src == IF t.lvl = 1 THEN "self" ELSE T2Of(s, ip)
      ok == src = t.ent
  IN Emit(s, Mk(s, [id |-> s.c, kind |-> "Chain", cols |-> C4,
                    rd |-> IF t.lvl > 1 THEN {<<ip, C4>>} ELSE IF ip >= 0 THEN {<<ip, C2>>} ELSE {},
                    rs |-> RSOf(s, ip) \cup t.tok \cup (IF ok THEN {} ELSE {<<"Bad", t.k>>}), ip |-> ip, jt2 |-> t.lvl > 1,
                    t2 |-> IF ok THEN <<t.k, t.lvl>> ELSE "bad", del |-> TRUE]))

(* @link {"bind":[{"id":"sqlqglife::AllPredecessor","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.HandleTableKindAll(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"LocalDeclarationStatement","tokens":"int predecessorIndex = _cteInput;"}}]} *)
AllPredecessor(s) == s.cin
(* @link {"bind":[{"id":"sqlqglife::AllJoinsUnion","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.HandleTableKindAll(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"LogicalAndExpression","tokens":"_unionVisited && searchParamTableExpression.ChainLevel == 0"}}]} *)
AllJoinsUnion(s, t) == s.unionVisited /\ t.lvl = 0
AllH(s, t) ==
  LET ip == IF AllJoinsUnion(s, t) THEN AllPredecessor(s) ELSE -1
  IN Emit(s, Mk(s, [id |-> s.c, kind |-> "All", cols |-> C2, rd |-> IF ip >= 0 THEN {<<ip, C2>>} ELSE {},
                    rs |-> RSOf(s, ip) \cup t.tok, ip |-> ip, res |-> TRUE, del |-> DeletedClause("VLatest.Resource")]))

(* @link {"bind":[{"id":"sqlqglife::NotExistsReadsPrevious","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.HandleTableKindNotExists(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"LocalDeclarationStatement","tokens":"var predecessorName = TableExpressionName(_tableExpressionCounter - 1);"}}]} *)
NotExistsReadsPrevious(s) == s.c - 1
(* @link {"bind":[{"id":"sqlqglife::NotExistsSortValue","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.HandleTableKindNotExists(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"ExpressionStatement","tokens":"StringBuilder.AppendLine(IsInSortMode(context) ? \", SortValue\" : string.Empty);"}}]} *)
NotExistsSortValue(s) == IsInSortMode(s) /\ ~Mut("NotExistsDropsSort")
NotExistsH(s, t) ==
  LET p == NotExistsReadsPrevious(s)
      sm == NotExistsSortValue(s)
      cols == IF sm THEN C3 ELSE C2
  IN Emit(s, Mk(s, [id |-> s.c, kind |-> "NotExists", cols |-> cols, rd |-> {<<p, cols>>},
                    rs |-> RSOf(s, p) \cup t.tok, ip |-> p, sv |-> IF sm THEN SVOf(s, p) ELSE "none"]))

(* @link {"bind":[{"id":"sqlqglife::SortVisited","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.HandleTableKindSort(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"ExpressionStatement","tokens":"_sortVisited = true;"}}]} *)
SortVisited(s) == [s EXCEPT !.sortVisited = TRUE]
SortH(s, t) ==
  LET ip == IntersectWithPredecessor(s.cin)
  IN SortVisited(Emit(s, Mk(s, [id |-> s.c, kind |-> "Sort", cols |-> C3, rd |-> IF ip >= 0 THEN {<<ip, C2>>} ELSE {},
                                rs |-> RSOf(s, ip) \cup t.tok, ip |-> ip, sv |-> "sort"])))

(* @link {"bind":[{"id":"sqlqglife::TopSetsMainSelect","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.HandleTableKindTop(Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"ExpressionStatement","tokens":"_cteMainSelect = TableExpressionName(_tableExpressionCounter);","match":2,"expected_matches":2}}]} *)
TopSetsMainSelect(s) == [s EXCEPT !.top = s.c]
TopH(s, t) ==
  LET r == s.r
      readSV == r.sort /\ r.op # "includesCount"
      row == r.inc # "none" \/ r.op = "includesCount"
      cols == C5 \cup (IF readSV THEN {"SV"} ELSE {}) \cup (IF row THEN {"Row"} ELSE {})
  IN TopSetsMainSelect(Emit(s, Mk(s, [id |-> s.c, kind |-> "Top", role |-> "top", cols |-> cols,
        rd |-> {<<s.c - 1, C2 \cup (IF readSV THEN {"SV"} ELSE {})>>}, rs |-> RSOf(s, s.c - 1), ip |-> s.c - 1,
        sv |-> IF readSV THEN SVOf(s, s.c - 1) ELSE "none"])))

(***************************************************************************)
(* Includes (IncludeSqlWriter) and the @FilteredData statement boundary     *)
(***************************************************************************)
IsOp(r) == r.op \in {"includes", "includesCount"}
IsCnt(r) == r.op = "includesCount"
SvCols(b) == IF b THEN {"SV"} ELSE {}

\* $includes count: the include CTE itself is the :iterate source; otherwise the CTE that follows it
(* @link {"bind":[{"id":"sqlqglife::IncludeLimitCte","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.IncludeSqlWriter.AppendInclude(Microsoft.Health.Fhir.Core.Features.Search.Expressions.IncludeExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions,System.String,System.String,System.String,System.String,Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SmartCompartmentMembershipContext)","syntax":"LocalDeclarationStatement","tokens":"var curLimitCte = IsIncludesCount(context) ? includeCte : nextCte;"}}]} *)
IncludeLimitCte(s) == IF IsCnt(s.r) THEN s.c ELSE s.c + 1
(* @link {"bind":[{"id":"sqlqglife::IncludeScopeCte","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.VisitTable(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"ConditionalExpression","tokens":"_smartV2UnionVisited ? TableExpressionName(_smartv2ScopeUnionCTE) : null"}}]} *)
IncludeScopeCte(s) == s.smartVisited /\ ~Mut("IncludeWithoutScopeUnion")
IncH(s, t) ==
  LET lim == s.limits[t.src]
      from == IF ~t.it \/ lim = {} THEN {s.top} ELSE lim
      rowRead == ~t.it /\ ~IsOp(s.r)
      scopeOn == IncludeScopeCte(s)
      rec == Mk(s, [id |-> s.c, role |-> "inc", kind |-> "Include", j |-> t.j, cols |-> C5,
                    rd |-> {<<f, C2 \cup (IF rowRead THEN {"Row"} ELSE {})>> : f \in from}
                           \cup (IF scopeOn THEN {<<s.scope, C2>>} ELSE {}),
                    rs |-> {<<"Inc", t.j>>} \cup (IF scopeOn THEN RSOf(s, s.scope) ELSE {}),
                    ip |-> IF scopeOn THEN s.scope ELSE -1])
      s1 == Emit(s, rec)
      s2 == [s1 EXCEPT !.limits[t.tgt] = @ \cup {IncludeLimitCte(s1)}]
  IN IF IsOp(s.r) THEN [s2 EXCEPT !.incIds = Append(@, s.c)] ELSE s2

ILH(s, t) ==
  LET s1 == Emit(s, Mk(s, [id |-> s.c, role |-> "il", kind |-> "IncludeLimit", cols |-> C5,
                           rd |-> {<<s.c - 1, IF IsCnt(s.r) THEN C5 ELSE C2 \cup {"IsMatch"}>>},
                           rs |-> RSOf(s, s.c - 1), ip |-> s.c - 1]))
  IN IF ~IsOp(s.r) THEN [s1 EXCEPT !.incIds = Append(@, s.c)] ELSE s1

(* @link {"bind":[{"id":"sqlqglife::IncludeUnionSortValue","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.VisitTable(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"ExpressionStatement","tokens":"Includes.AppendUnionAll(context, _cteMainSelect, !context.IsIncludesOperation && IsSortValueNeeded(context));"}}]} *)
IncludeUnionSortValue(r) == ~IsOp(r) /\ r.sort /\ ~Mut("IncludeUnionDropsSort")
IUH(s, t) ==
  LET r == s.r
      withSv == IncludeUnionSortValue(r)
      colsU == C5 \cup SvCols(withSv)
      root == IF IsOp(r) THEN s.incIds[1] ELSE s.top
      others == IF IsOp(r) THEN Tail(s.incIds) ELSE s.incIds
      rd == IF IsCnt(r) THEN {<<i, C5>> : i \in Range(s.incIds)} \cup {<<s.top, C2>>}
            ELSE {<<root, C5 \cup SvCols(~IsOp(r) /\ r.sort)>>} \cup {<<i, C5>> : i \in Range(others)}
                 \cup (IF others # <<>> THEN {<<s.top, C2>>} ELSE {})
  IN Emit(s, Mk(s, [id |-> s.c, role |-> "iu", kind |-> "IncludeUnionAll", cols |-> IF IsCnt(r) THEN C5 ELSE colsU,
                    rd |-> rd, sv |-> IF withSv THEN SVOf(s, root) ELSE "none"]))

(* @link {"bind":[{"id":"sqlqglife::RootReplayResetCounter","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.VisitSqlRoot(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SqlRootExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"ExpressionStatement","tokens":"_tableExpressionCounter = smartV2TableCounter;"}}]} *)
RootReplayResetCounter(s) == [s EXCEPT !.c = s.smartCounter]
\* The include statement has no Sort CTE, so the scope union is replayed as it was first generated.
(* @link {"bind":[{"id":"sqlqglife::ReplayWithoutSort","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.VisitSqlRoot(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SqlRootExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"ExpressionStatement","tokens":"_sortVisited = false;"}}]} *)
ReplayWithoutSort(s) == [s EXCEPT !.savedSort = s.sortVisited, !.sortVisited = Mut("ReplayKeepsSort") /\ s.sortVisited]
(* @link {"bind":[{"id":"sqlqglife::ReplayRestoreSort","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.VisitSqlRoot(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SqlRootExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"ExpressionStatement","tokens":"_sortVisited = saveSortVisited;"}}]} *)
ReplayRestoreSort(s) == [s EXCEPT !.sortVisited = s.savedSort]
(* @link {"bind":[{"id":"sqlqglife::RootReplayRestoreCounter","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.VisitSqlRoot(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SqlRootExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)","syntax":"ExpressionStatement","tokens":"_tableExpressionCounter = saveTableExpressionCounter;"}}]} *)
RootReplayRestoreCounter(s) == [s EXCEPT !.c = IF Mut("NoCounterRestore") THEN @ ELSE s.saved]

\* INSERT INTO @FilteredData ... FROM cte{c}; then a new ;WITH statement that replays the SMART scope union
IncBoundary(s) ==
  LET ins == Mk(s, [def |-> FALSE, id |-> s.c, role |-> "insert", kind |-> "Insert",
                    rd |-> {<<s.c, C5 \cup {"Row"} \cup SvCols(s.r.sort)>>}, rs |-> RSOf(s, s.c)])
      s1 == [Emit(s, ins) EXCEPT !.st = 2, !.saved = s.c, !.rp = s.smartVisited]
  IN IF s.smartVisited THEN ReplayWithoutSort(RootReplayResetCounter(s1)) ELSE s1
FilteredData(s0) ==
  LET s1 == IF s0.smartVisited THEN RootReplayRestoreCounter(ReplayRestoreSort(s0)) ELSE s0
      s == [s1 EXCEPT !.rp = FALSE]
      tp == TopRec(s)
  IN Emit(s, Mk(s, [id |-> s.c, role |-> "fd", kind |-> "FilteredData", cols |-> C5 \cup {"Row"} \cup SvCols(s.r.sort),
                    rs |-> tp.rs, sv |-> IF s.r.sort THEN tp.sv ELSE "none"]))

Fin(s) ==
  LET r == s.r
      countOnly == r.op \in {"count", "includesCount"}
      cols == IF countOnly THEN C2 ELSE C5 \cup SvCols(r.sort /\ ~IsOp(r))
      s1 == Emit(s, Mk(s, [def |-> FALSE, id |-> s.c, role |-> "final", kind |-> "Final", rd |-> {<<s.c, cols>>},
                           sv |-> IF "SV" \in cols THEN SVOf(s, s.c) ELSE "none"]))
  IN [s1 EXCEPT !.fin = TRUE, !.result = IF r.op = "count" THEN RSOf(s, s.c) ELSE TopRec(s).rs]

(***************************************************************************)
(* One CTE-emitting operation                                               *)
(***************************************************************************)
TeStep(s0, t) ==
  LET s == VisitTable(NextCte(s0), t)
  IN CASE t.kind \in {"Normal", "Concat"} -> (IF t.lvl = 0 THEN N0(s, t) ELSE NL(s, t))
       [] t.kind = "Chain"     -> ChainH(s, t)
       [] t.kind = "All"       -> AllH(s, t)
       [] t.kind = "NotExists" -> NotExistsH(s, t)
       [] t.kind = "Sort"      -> SortH(s, t)
       [] t.kind = "Top"       -> TopH(s, t)
       [] t.kind = "Include"   -> IncH(s, t)
       [] t.kind = "IL"        -> ILH(s, t)
       [] t.kind = "IU"        -> IUH(s, t)
Step(s0, op) ==
  LET s == CASE op.o = "uleg"    -> ULeg(s0, op)
             [] op.o = "uagg"    -> UAgg(s0, op)
             [] op.o = "rem"     -> Rem(s0, op.u)
             [] op.o = "sbegin"  -> [s0 EXCEPT !.smartCounter = s0.c, !.lastAnded = <<>>]
             [] op.o = "sbegin2" -> [s0 EXCEPT !.smartCounter = s0.c, !.lastAnded = <<>>, !.half = 2]
             [] op.o = "sleg"    -> SLeg(s0, op)
             [] op.o = "schild"  -> SChild(s0, op)
             [] op.o = "sagg"    -> SAgg(s0, op)
             [] op.o = "te"      -> TeStep(s0, op.te)
             [] op.o = "incb"    -> IncBoundary(s0)
             [] op.o = "fd"      -> FilteredData(s0)
             [] op.o = "fin"     -> Fin(s0)
  IN [s EXCEPT !.minC = IF s.c < @ THEN s.c ELSE @]
RECURSIVE RunOps(_, _, _)
RunOps(s, ops, i) ==
  IF i > Len(ops) THEN s
  ELSE LET s2 == Step(s, ops[i]) IN IF s2.minC < -50 THEN s2 ELSE RunOps(s2, ops, i + 1)

(***************************************************************************)
(* Inputs and behavior                                                      *)
(***************************************************************************)
\* SqlServerSearchService rejects a paged $includes request with an :iterate include before any SQL is built.
(* @link {"bind":[{"id":"sqlqglife::IncludesRejectIterate","source":{"symbol":"M:Microsoft.Health.Fhir.SqlServer.Features.Search.SqlServerSearchService.SearchAsync(Microsoft.Health.Fhir.Core.Features.Search.SearchOptions,System.Threading.CancellationToken)","syntax":"ThrowStatement","tokens":"throw new BadRequestException(Resources.IncludesOperationDoesNotSupportIterativeInclude);"}}]} *)
IncludesRejectIterate(r) == r.op = "includes" /\ r.inc = "twoIterate"
Valid(r) ==
  /\ r.op = "count" => r.inc = "none" /\ ~r.sort
  /\ IsOp(r) => r.inc # "none"
  \* every carrier holds the same pushed-down predicate
  /\ (r.ru # <<>> /\ r.su # <<>>) => r.remR = r.remS
  \* a numeric comparison sits in a multiary scope leg (it always comes with its resource type)
  /\ r.suSplit => r.su[1] >= 1
  /\ ~(IncludesRejectIterate(r) /\ ~Mut("PagedIterate"))
  /\ r.ru # <<>> \/ r.su # <<>> \/ r.pre # <<>> \/ r.sort \/ r.all

Init ==
  /\ pc = 0
  /\ \E run \in RegularUnionSets, sun \in SmartShapes, pre \in Seqs(PreUnits, MinPre, MaxPre),
        sort \in SortFlags, all \in AllFlags, op \in OpModes, inc \in IncModes :
     LET ru == RUShape(run)
         su == SUShape(sun)
     IN
     \E post \in (IF sort THEN Seqs(PostUnits, MinPost, MaxPost) ELSE {<<>>}),
        at \in (IF ru # <<>> THEN 0..Len(pre) ELSE {0}),
        atS \in (IF su # <<>> THEN 0..Len(pre) ELSE {0}),
        remR \in (IF ru # <<>> THEN RemFlags ELSE {FALSE}),
        remS \in (IF su # <<>> THEN RemFlags ELSE {FALSE}),
        split \in (IF su # <<>> THEN SmartSplitFlags ELSE {FALSE}) :
       LET r == [ru |-> ru, su |-> su, pre |-> pre, post |-> post, sort |-> sort, all |-> all, op |-> op,
                 inc |-> inc, at |-> at, atS |-> atS, remR |-> remR, remS |-> remS, suSplit |-> split]
       IN /\ Valid(r)
          /\ inp = r
          /\ g = G0(r)

RunAll == /\ pc = 0
          /\ g' = RunOps(g, Ops(inp, g.L), 1)
          /\ pc' = -1
          /\ UNCHANGED inp
Done == pc = -1 /\ UNCHANGED vars
Next == RunAll \/ Done
Spec == Init /\ [][Next]_vars

(***************************************************************************)
(* What was asked, and what counts as narrower than asked                   *)
(***************************************************************************)
Req(r) == {<<"D", k, UnitParts(UnitName(r, k))>> : k \in 1..NUnits(r)}
          \cup {<<"U", u>> : u \in 1..Len(r.ru)}
          \cup (IF r.su # <<>> /\ ~SplitCarrier(r) THEN {<<"U", 0>>} ELSE {})
          \cup (IF r.all THEN {<<"Id">>} ELSE {})
          \cup Pd(r)
IsNarrow(r, x) ==
  \/ x[1] = "D" /\ x[3] < UnitParts(UnitName(r, x[2]))
  \/ x[1] = "H"
  \/ x[1] = "L" /\ x[2] > 0 /\ r.ru[x[2]] >= 2
  \/ x[1] = "L" /\ x[2] = 0 /\ Len(SmartLegs(r)) >= 2
  \/ x[1] = "Pt" /\ Len(SmartLegs(r)) >= 2
  \/ x[1] = "Miss"
  \/ x[1] = "Us"
  \/ x[1] = "Bad"

(***************************************************************************)
(* Invariants                                                               *)
(***************************************************************************)
LatestDefBefore(log, q, id) ==
  LET ps == {p \in 1..(q - 1) : log[p].def /\ log[p].st = log[q].st /\ log[p].id = id}
  IN IF ps = {} THEN 0 ELSE CHOOSE p \in ps : \A p2 \in ps : p2 <= p
ColsBefore(log, q, id) == LET p == LatestDefBefore(log, q, id) IN IF p = 0 THEN {} ELSE log[p].cols
Resolves(log, q, ref) == ref[2] \subseteq ColsBefore(log, q, ref[1])

TypeOK == /\ pc \in {0, -1}
          /\ g.minC >= -1
          /\ g.st \in {1, 2}
\* every CTE reference made inside a statement resolves to an earlier CTE of that statement with those columns
NoDanglingCteRef == \A q \in DOMAIN g.log : g.log[q].role # "final" => \A ref \in g.log[q].rd : Resolves(g.log, q, ref)
FinalSelectResolves == \A q \in DOMAIN g.log : g.log[q].role = "final" => \A ref \in g.log[q].rd : Resolves(g.log, q, ref)
UniqueCteNamesPerStatement ==
  \A p, q \in DOMAIN g.log : (p < q /\ g.log[p].def /\ g.log[q].def /\ g.log[p].st = g.log[q].st) => g.log[p].id # g.log[q].id
\* any SortValue that is projected or read comes from the Sort CTE
SortValueFromProjector == \A q \in DOMAIN g.log : ("SV" \in g.log[q].cols \/ g.log[q].sv # "none") => g.log[q].sv = "sort"
UnionBranchesAgree == \A q \in DOMAIN g.log : Cardinality(g.log[q].br) <= 1
\* a union leg (or SMART leg predicate) is restricted only by its own predicate(s)
LegIsolation ==
  \A q \in DOMAIN g.log : g.log[q].role = "leg" =>
    \A x \in g.log[q].rs : x \in LegToks(g.log[q].u, g.log[q].j) \/ x[1] = "Us" \/ (x[1] = "Pt" /\ x[3] = g.log[q].j)
\* both halves of a split predicate restrict the same input in the same way
SplitHalvesShareInput ==
  \A q \in DOMAIN g.log : (g.log[q].kind = "Concat" /\ g.log[q].split > 0) =>
    g.log[g.log[q].split].ip = g.log[q].ip /\ g.log[g.log[q].split].jt2 = g.log[q].jt2
JoinOnT2RequiresT2Projection ==
  \A q \in DOMAIN g.log : g.log[q].jt2 => "T2" \in ColsBefore(g.log, q, g.log[q].ip)
\* every requested restriction reaches the result
NeverWiderThanAsked == g.fin => Req(inp) \subseteq g.result
\* the result is not cut down to part of a split predicate, one union leg or one half of the scope
NeverNarrowerThanAsked == g.fin => \A x \in g.result : ~IsNarrow(inp, x)
\* a CTE that starts from the Resource table without a predecessor filters out deleted resources
ResourceRowsExcludeDeleted == \A q \in DOMAIN g.log : (g.log[q].def /\ g.log[q].res /\ g.log[q].ip < 0) => g.log[q].del
\* the scope union repeated for _include/_revinclude is the scope union of the first statement
ReplayMatchesFirstPass ==
  \A q \in DOMAIN g.log : (g.log[q].rp /\ g.log[q].def) =>
    \E p \in DOMAIN g.log : /\ g.log[p].st = 1 /\ g.log[p].def /\ ~g.log[p].rp
                            /\ g.log[p].id = g.log[q].id /\ g.log[p].role = g.log[q].role
                            /\ g.log[p].cols = g.log[q].cols /\ g.log[p].rs = g.log[q].rs
                            /\ {x[1] : x \in g.log[p].rd} = {x[1] : x \in g.log[q].rd}
\* with SMART scopes, every include reads the scope union CTE, and that CTE exists in the include's statement
IncludesReadScopeUnion ==
  \A q \in DOMAIN g.log : (g.log[q].kind = "Include" /\ inp.su # <<>>) =>
    g.log[q].ip >= 0 /\ <<"Dangling">> \notin g.log[q].rs

Checks == {<<"TypeOK", TypeOK>>, <<"NoDanglingCteRef", NoDanglingCteRef>>, <<"FinalSelectResolves", FinalSelectResolves>>,
           <<"UniqueCteNamesPerStatement", UniqueCteNamesPerStatement>>, <<"SortValueFromProjector", SortValueFromProjector>>,
           <<"UnionBranchesAgree", UnionBranchesAgree>>, <<"LegIsolation", LegIsolation>>,
           <<"SplitHalvesShareInput", SplitHalvesShareInput>>, <<"JoinOnT2RequiresT2Projection", JoinOnT2RequiresT2Projection>>,
           <<"NeverWiderThanAsked", NeverWiderThanAsked>>, <<"NeverNarrowerThanAsked", NeverNarrowerThanAsked>>,
           <<"ResourceRowsExcludeDeleted", ResourceRowsExcludeDeleted>>, <<"ReplayMatchesFirstPass", ReplayMatchesFirstPass>>,
           <<"IncludesReadScopeUnion", IncludesReadScopeUnion>>}
Violated == {c[1] : c \in {x \in Checks : ~x[2]}}

\* Optional trace view: add "ALIAS AliasFull" to a configuration to print each CTE instead of the raw state.
CteView(rec) == [def |-> rec.def, st |-> rec.st, id |-> rec.id, role |-> rec.role, kind |-> rec.kind, cols |-> rec.cols,
                 rd |-> rec.rd, rs |-> rec.rs, ip |-> rec.ip, jt2 |-> rec.jt2, sv |-> rec.sv, rp |-> rec.rp]
AliasFull == [inp |-> inp, pc |-> pc, viol |-> Violated, req |-> Req(inp), result |-> g.result,
              ctes |-> [q \in DOMAIN g.log |-> CteView(g.log[q])]]
=============================================================================
