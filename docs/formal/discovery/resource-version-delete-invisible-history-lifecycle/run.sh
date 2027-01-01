#!/usr/bin/env bash
# Runs every TLC configuration for Model.tla and checks each result against its expected outcome.
# Usage: ./run.sh [config-name ... | Probe]   (default: all configs plus the two outcome probes)
set -u
DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$DIR/../resolve-tools.sh"
cd "$DIR"
./gen-configs.sh
mkdir -p logs .tlc-tmp states

# name | expected (PASS or FAIL:<InvariantName>) | workers
# Failing configs use 1 worker so BFS reports a minimal-length counterexample.
CONFIGS=(
  "Baseline_Erasure|FAIL:HardDeleteErasureEquivalence|1"
  "Baseline_AllowCreate|FAIL:AllowCreateEnforced|1"
  "Baseline_Paging|FAIL:HistoryPagingComplete|1"
  "Baseline_PagingDesc|FAIL:HistoryPagingCompleteDefaultSort|1"
  "Baseline_PagingP2|FAIL:HistoryPagingComplete|1"
  "Baseline_Count|FAIL:HistoryCountExact|1"
  "Baseline_Watermark|FAIL:NoStrandedInvisibleRows|1"
  "Baseline_Orphan|FAIL:VersionSlotFree|1"
  "Baseline_CCOff|PASS|auto"
  "Fixed|PASS|auto"
  "Fixed_P2|PASS|auto"
  "Fixed_W2|PASS|auto"
  "Fixed_W3|PASS|auto"
  "Mut_NoAllowCreate|FAIL:AllowCreateEnforced|1"
  "Mut_MoveSkipOnly|FAIL:HistoryPagingComplete|1"
  "Mut_CountRaw|FAIL:HistoryCountExact|1"
  "Mut_IfMatchInvisible|FAIL:HardDeleteErasureEquivalence|1"
  "Mut_WatermarkMax|FAIL:NoStrandedInvisibleRows|1"
  "Mut_NoRetag_W3|FAIL:VersionSlotFree|1"
)

want=("$@")
ok=0; bad=0; ran=0; mut_caught=0; mut_total=0
printf '%-22s %-38s %-38s %6s %12s %12s %s\n' CONFIG EXPECTED ACTUAL EXIT GENERATED DISTINCT VERDICT
for entry in "${CONFIGS[@]}"; do
  IFS='|' read -r name expected workers <<<"$entry"
  if [ ${#want[@]} -gt 0 ] && [[ ! " ${want[*]} " =~ " ${name} " ]]; then continue; fi
  log="logs/${name}.log"
  "$JAVA" -Djava.io.tmpdir="$DIR/.tlc-tmp" -XX:+UseParallelGC -cp "$TLA2TOOLS" tlc2.TLC \
    -workers "$workers" -cleanup -noGenerateSpecTE -metadir "$DIR/states/${name}" \
    -config "cfg/${name}.cfg" Model.tla >"$log" 2>&1
  rc=$?
  ran=$((ran + 1))
  gen=$(grep -Eo '^[0-9,]+ states generated' "$log" | tail -1 | grep -Eo '^[0-9,]+' | tr -d ,)
  dist=$(grep -Eo '[0-9,]+ distinct states found' "$log" | tail -1 | grep -Eo '^[0-9,]+' | tr -d ,)
  if [ -z "$gen" ] && grep -q 'violated by the initial state' "$log"; then gen=init; dist=init; fi
  viol=$(grep -Eo 'Invariant [A-Za-z0-9_]+ is violated' "$log" | head -1 | awk '{print $2}')
  if grep -q 'Model checking completed. No error has been found.' "$log"; then
    actual=PASS
  elif [ -n "$viol" ]; then
    actual="FAIL:${viol}"
  else
    actual="ERROR"
  fi
  if [ "$actual" = "$expected" ]; then verdict=OK; ok=$((ok + 1)); else verdict=UNEXPECTED; bad=$((bad + 1)); fi
  if [[ "$name" == Mut_* ]]; then
    mut_total=$((mut_total + 1))
    [ "$verdict" = OK ] && mut_caught=$((mut_caught + 1))
  fi
  printf '%-22s %-38s %-38s %6s %12s %12s %s\n' "$name" "$expected" "$actual" "$rc" "${gen:-?}" "${dist:-?}" "$verdict"
done
# Probes: evaluate the pure request-outcome operators on the counterexample end states (Probe.tla).
if [ ${#want[@]} -eq 0 ] || [[ " ${want[*]} " =~ " Probe " ]]; then
  for p in Probe_Baseline Probe_Fixed; do
    log="logs/${p}.log"
    "$JAVA" -Djava.io.tmpdir="$DIR/.tlc-tmp" -XX:+UseParallelGC -cp "$TLA2TOOLS" tlc2.TLC \
      -workers 1 -cleanup -noGenerateSpecTE -metadir "$DIR/states/${p}" -config "cfg/${p}.cfg" Probe.tla >"$log" 2>&1
    rc=$?
    ran=$((ran + 1))
    if [ $rc -eq 0 ]; then ok=$((ok + 1)); else bad=$((bad + 1)); fi
    echo
    echo "== ${p} (exit ${rc})"
    sed -n '/FLAGS/,/^Computing initial states/p' "$log" | grep -v '^Computing' | tr -s ' ' | paste -sd' ' | sed 's/ <<"/\n<<"/g; s/ << "/\n<< "/g'
  done
fi
rm -rf "$DIR/.tlc-tmp" "$DIR/states"
echo
echo "configs run: $ran  as-expected: $ok  unexpected: $bad  mutations caught: $mut_caught/$mut_total"
[ "$bad" -eq 0 ]
