------------------------------- MODULE Probe -------------------------------
(* Evaluates Model's pure request-outcome operators on the final states of the TLC
   counterexamples, so the report can quote concrete HTTP outcomes produced by TLC itself.
   Run with cfg/Probe_Baseline.cfg (origin/main flags) and cfg/Probe_Fixed.cfg (all fixes). *)
EXTENDS Model

Row(i, v, s, h, d, x, t) == [rid |-> i, ver |-> v, sid |-> s, hist |-> h, del |-> d, inv |-> x, htx |-> t]

\* Baseline_Erasure / Baseline_AllowCreate final state: r1 v1 hard-deleted in T2 with CC on.
HD     == {Row(1, 1, 1, FALSE, TRUE, TRUE, 2)}
Never  == {}
PutReqs == << <<1, TRUE, FALSE>>, <<2, TRUE, FALSE>>, <<0, FALSE, FALSE>>, <<0, TRUE, TRUE>>, <<0, TRUE, FALSE>> >>
PutVec(R) == [i \in 1..Len(PutReqs) |-> PutOutcome(1, R, PutReqs[i][1], PutReqs[i][2], PutReqs[i][3])]

\* Baseline_Paging final state: r1 updated twice with KeepHistory = false.
P1 == {Row(1, 1, 1, TRUE, FALSE, TRUE, 2), Row(1, 2, 2, TRUE, FALSE, TRUE, 3), Row(1, 3, 3, FALSE, FALSE, FALSE, 0)}
\* Baseline_PagingDesc final state: r1 v1, r2 v1 (0xF), r2 v2.
PD == {Row(1, 1, 1, FALSE, FALSE, FALSE, 0), Row(2, 1, 2, TRUE, FALSE, TRUE, 3), Row(2, 2, 3, FALSE, FALSE, FALSE, 0)}
\* Baseline_Count final state.
PC == {Row(1, 1, 1, TRUE, FALSE, TRUE, 2), Row(1, 2, 2, FALSE, FALSE, FALSE, 0)}
\* Baseline_Orphan / Mut_NoRetag_W3 final state: only a 0xF history row of r1 is left.
PO == {Row(1, 1, 1, TRUE, FALSE, TRUE, 2)}

ASSUME PrintT(<<"FLAGS FixVisibility/FixHistoryFilter/FixWatermark/FixRetag", FixVisibility, FixHistoryFilter, FixWatermark, FixRetag>>)
ASSUME PrintT(<<"H1 PUT [ifmatch=1, ifmatch=2, allowCreate=false, requireETag no-etag, plain] after hard delete", PutVec(HD)>>)
ASSUME PrintT(<<"H1 PUT same requests, resource never existed / after cleanup", PutVec(Never)>>)
ASSUME PrintT(<<"H1 next version after hard delete vs never existed", NextVersionIn(1, HD), NextVersionIn(1, Never)>>)
ASSUME PrintT(<<"H1 GET / soft DELETE / instance _history desc / instance count after hard delete", GetOutcome(1, HD), SoftDeleteOutcome(1, HD), InstanceHistoryOutcome(1, HD, "desc"), InstanceCountOutcome(1, HD)>>)
ASSUME PrintT(<<"H1 type _history?_summary=count after hard delete vs never existed", HistCount(HD), HistCount(Never)>>)
ASSUME PrintT(<<"H2 instance _history _count=1 _sort=_lastUpdated: first page, all pages, visible sids", Page(P1, "asc", -1), FollowAll(P1, "asc"), VisibleSids(P1)>>)
ASSUME PrintT(<<"H2 type _history _count=1 default sort desc: first page, all pages, visible sids", Page(PD, "desc", -1), FollowAll(PD, "desc"), VisibleSids(PD)>>)
ASSUME PrintT(<<"H3 type _history count, instance _history count, visible rows", HistCount(PC), InstanceCountOutcome(1, PC), Cardinality(Visible(PC))>>)
ASSUME PrintT(<<"H5/H6 orphan: plain PUT, GET, vread v1, next version", PutOutcome(1, PO, 0, TRUE, FALSE), GetOutcome(1, PO), VReadOutcome(1, PO, 1), NextVersionIn(1, PO)>>)

ProbeNext == UNCHANGED vars
=============================================================================
