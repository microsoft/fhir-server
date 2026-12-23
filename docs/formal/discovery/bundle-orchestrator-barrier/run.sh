#!/usr/bin/env bash
# Runs every TLC configuration of BundleOrchestratorBarrier.tla and compares the
# outcome with the expectation recorded below.
#   ./run.sh                 run all configs
#   ./run.sh <Name> [...]    run only the named configs
# Exit code 0 iff every executed config matches its expectation.
set -u

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$HERE/../resolve-tools.sh"
JAR="$TLA2TOOLS"
SPEC=BundleOrchestratorBarrier
CFG_DIR="$HERE/configs"
LOG_DIR="$HERE/logs"
STATE_DIR="$HERE/states"
JTMP="$HERE/.jtmp"
mkdir -p "$CFG_DIR" "$LOG_DIR" "$STATE_DIR"

CONSTS=(N IsTx KindSet SameKey ETagged
        EnvSideEffect EnvPostCommitFail EnvPostCommit429 EnvMergeEntryFail EnvMergeError
        EnvMergeThrottle EnvClientCancel EnvLostOCE EnvEscape EnvLookupMiss EnvNullOO
        FixStatusTerminal FixPostCommit FixRetry FixFinally FixSignal FixReleaseToken
        FixLoopStatusExit FixIdentity FixOutcomeNull
        MutNoBarrier MutCancelSilent MutDoubleRelease MutSkipSignal MutNoDupCheck)

FIX_ALL="FixStatusTerminal=TRUE FixPostCommit=TRUE FixRetry=TRUE FixFinally=TRUE FixSignal=TRUE FixReleaseToken=TRUE FixLoopStatusExit=TRUE FixIdentity=TRUE FixOutcomeNull=TRUE"
ALL_INV="TypeOK TxAtomicity StatusMonotone BarrierSoundness AtMostOneSignalPreMerge ExactlyOneSignal OutcomeOwnership NoFailedEntryInSuccessfulTransaction BatchEntryComplete UniqueKeyInMerge BatchOutcomeFidelity DuplicateOnlyForRealDuplicates"

# name | expectation (pass | inv:<Name> | prop | deadlock) | spec | INVARIANT/PROPERTY list | deadlock(on/off) | overrides
CONFIGS=(
# ---------------- Baseline: actual origin/main code (all Fix*/Mut* FALSE) ----------------
"Baseline_H1_StatusMonotone|inv:StatusMonotone|Spec|INVARIANT StatusMonotone|off|N=2 IsTx=TRUE KindSet={\"W\"} EnvSideEffect=TRUE EnvPostCommitFail=TRUE"
"Baseline_H1_TxAtomicity|inv:TxAtomicity|Spec|INVARIANT TxAtomicity|off|N=2 IsTx=TRUE KindSet={\"W\"} EnvSideEffect=TRUE EnvPostCommitFail=TRUE"
"Baseline_H1_429_TxAtomicity|inv:TxAtomicity|Spec|INVARIANT TxAtomicity|off|N=2 IsTx=TRUE KindSet={\"W\"} EnvSideEffect=TRUE EnvPostCommit429=TRUE"
"Baseline_TxEntryFail_StatusMonotone|inv:StatusMonotone|Spec|INVARIANT StatusMonotone|off|N=2 IsTx=TRUE KindSet={\"W\"} EnvMergeEntryFail=TRUE"
"Baseline_H1b_TxAtomicity|inv:TxAtomicity|Spec|INVARIANT TxAtomicity|off|N=2 IsTx=TRUE KindSet={\"W\"} EnvSideEffect=TRUE EnvMergeEntryFail=TRUE"
"Baseline_H7a_StatusMonotone|inv:StatusMonotone|Spec|INVARIANT StatusMonotone|off|N=2 IsTx=FALSE KindSet={\"W\"} EnvSideEffect=TRUE EnvPostCommit429=TRUE"
"Baseline_H7a_BatchOutcomeFidelity|inv:BatchOutcomeFidelity|Spec|INVARIANT BatchOutcomeFidelity|off|N=2 IsTx=FALSE KindSet={\"W\"} EnvSideEffect=TRUE EnvPostCommit429=TRUE"
"Baseline_H7b_Duplicate|inv:DuplicateOnlyForRealDuplicates|Spec|INVARIANT DuplicateOnlyForRealDuplicates|off|N=2 IsTx=FALSE KindSet={\"W\"} EnvMergeThrottle=TRUE"
"Baseline_H2L1_Liveness|prop|LiveSpec|PROPERTY ClientResponds|off|N=3 IsTx=TRUE KindSet={\"R\",\"F\",\"N\"}"
"Baseline_H2L1_WithEscape|pass|LiveSpecEsc|PROPERTY ClientResponds|off|N=3 IsTx=TRUE KindSet={\"R\",\"F\",\"N\"} EnvEscape=TRUE"
"Baseline_ExactlyOneSignal|inv:ExactlyOneSignal|Spec|INVARIANT ExactlyOneSignal|off|N=3 IsTx=TRUE KindSet={\"R\",\"F\",\"N\"}"
"Baseline_H3_BatchEntryComplete|inv:BatchEntryComplete|Spec|INVARIANT BatchEntryComplete|off|N=2 IsTx=FALSE KindSet={\"W\"} EnvLostOCE=TRUE EnvEscape=TRUE"
"Baseline_H5_UniqueKey|inv:UniqueKeyInMerge|Spec|INVARIANT UniqueKeyInMerge|off|N=2 IsTx=FALSE KindSet={\"W\"} SameKey=TRUE ETagged=TRUE"
"Baseline_H5_BatchOutcomeFidelity|inv:BatchOutcomeFidelity|Spec|INVARIANT BatchOutcomeFidelity|off|N=2 IsTx=FALSE KindSet={\"W\"} SameKey=TRUE ETagged=TRUE EnvLookupMiss=TRUE"
"Baseline_H6_NullOO|inv:NoFailedEntryInSuccessfulTransaction|Spec|INVARIANT NoFailedEntryInSuccessfulTransaction|off|N=2 IsTx=TRUE KindSet={\"W\",\"F\"} EnvNullOO=TRUE"
"Baseline_SafetyHolds_Tx|pass|Spec|INVARIANT TypeOK BarrierSoundness AtMostOneSignalPreMerge OutcomeOwnership UniqueKeyInMerge|off|N=3 IsTx=TRUE KindSet={\"W\",\"R\",\"F\",\"N\"} EnvSideEffect=TRUE EnvMergeEntryFail=TRUE EnvMergeError=TRUE EnvClientCancel=TRUE EnvEscape=TRUE EnvLookupMiss=TRUE"
"Baseline_SafetyHolds_Batch|pass|Spec|INVARIANT TypeOK BarrierSoundness AtMostOneSignalPreMerge OutcomeOwnership|off|N=3 IsTx=FALSE KindSet={\"W\",\"F\",\"N\"} SameKey=TRUE ETagged=TRUE EnvSideEffect=TRUE EnvPostCommit429=TRUE EnvMergeThrottle=TRUE EnvClientCancel=TRUE EnvEscape=TRUE EnvLookupMiss=TRUE"
# ---------------- Minimal fixes: each baseline scenario + one proposed fix ----------------
"MinFix_H1_StatusTerminalOnly|inv:TxAtomicity|Spec|INVARIANT StatusMonotone TxAtomicity|off|N=2 IsTx=TRUE KindSet={\"W\"} EnvSideEffect=TRUE EnvPostCommitFail=TRUE FixStatusTerminal=TRUE"
"MinFix_H1_PostCommit|pass|Spec|INVARIANT TxAtomicity|off|N=2 IsTx=TRUE KindSet={\"W\"} EnvSideEffect=TRUE EnvPostCommitFail=TRUE EnvPostCommit429=TRUE EnvMergeEntryFail=TRUE FixPostCommit=TRUE"
"MinFix_H1_PostCommit_StatusTerminal|pass|Spec|INVARIANT StatusMonotone TxAtomicity|off|N=2 IsTx=TRUE KindSet={\"W\"} EnvSideEffect=TRUE EnvPostCommitFail=TRUE EnvPostCommit429=TRUE EnvMergeEntryFail=TRUE FixPostCommit=TRUE FixStatusTerminal=TRUE"
"MinFix_H7a_PostCommit|pass|Spec|INVARIANT StatusMonotone BatchOutcomeFidelity|off|N=2 IsTx=FALSE KindSet={\"W\"} EnvSideEffect=TRUE EnvPostCommit429=TRUE FixPostCommit=TRUE"
"MinFix_H7b_Finally|pass|Spec|INVARIANT DuplicateOnlyForRealDuplicates|off|N=2 IsTx=FALSE KindSet={\"W\"} EnvMergeThrottle=TRUE FixFinally=TRUE"
"MinFix_L1_ReleaseToken|pass|LiveSpec|PROPERTY ClientResponds|off|N=3 IsTx=TRUE KindSet={\"R\",\"F\",\"N\"} FixReleaseToken=TRUE"
"MinFix_L1_LoopStatusExit|pass|LiveSpec|PROPERTY ClientResponds|off|N=3 IsTx=TRUE KindSet={\"R\",\"F\",\"N\"} FixLoopStatusExit=TRUE"
"MinFix_Signal|pass|Spec|INVARIANT ExactlyOneSignal BatchEntryComplete|off|N=3 IsTx=TRUE KindSet={\"R\",\"F\",\"N\"} FixSignal=TRUE"
"MinFix_H3_Signal|pass|Spec|INVARIANT BatchEntryComplete ExactlyOneSignal|off|N=2 IsTx=FALSE KindSet={\"W\"} EnvLostOCE=TRUE EnvEscape=TRUE FixSignal=TRUE"
"MinFix_H5_Identity|pass|Spec|INVARIANT UniqueKeyInMerge|off|N=2 IsTx=FALSE KindSet={\"W\"} SameKey=TRUE ETagged=TRUE FixIdentity=TRUE"
"MinFix_H6_OutcomeNull|pass|Spec|INVARIANT NoFailedEntryInSuccessfulTransaction|off|N=2 IsTx=TRUE KindSet={\"W\",\"F\"} EnvNullOO=TRUE FixOutcomeNull=TRUE"
# ---------------- Fixed: all proposed fixes, broad environment, deadlock checking ON ----------------
"Fixed_Tx|pass|Spec|INVARIANT $ALL_INV|on|N=3 IsTx=TRUE KindSet={\"W\",\"R\",\"F\",\"N\"} EnvSideEffect=TRUE EnvPostCommitFail=TRUE EnvPostCommit429=TRUE EnvMergeEntryFail=TRUE EnvMergeError=TRUE EnvMergeThrottle=TRUE EnvClientCancel=TRUE EnvLostOCE=TRUE EnvLookupMiss=TRUE EnvNullOO=TRUE $FIX_ALL"
"Fixed_Batch|pass|Spec|INVARIANT $ALL_INV|on|N=3 IsTx=FALSE KindSet={\"W\",\"F\",\"N\"} SameKey=TRUE ETagged=TRUE EnvSideEffect=TRUE EnvPostCommitFail=TRUE EnvPostCommit429=TRUE EnvMergeEntryFail=TRUE EnvMergeError=TRUE EnvMergeThrottle=TRUE EnvClientCancel=TRUE EnvLostOCE=TRUE EnvLookupMiss=TRUE EnvNullOO=TRUE $FIX_ALL"
"Fixed_Batch_Reads|pass|Spec|INVARIANT $ALL_INV|on|N=3 IsTx=FALSE KindSet={\"R\"} EnvClientCancel=TRUE EnvLostOCE=TRUE $FIX_ALL"
"Fixed_Liveness_Tx|pass|LiveSpec|PROPERTY ClientResponds MergeSettles|off|N=3 IsTx=TRUE KindSet={\"W\",\"R\",\"F\",\"N\"} EnvSideEffect=TRUE EnvPostCommitFail=TRUE EnvMergeEntryFail=TRUE EnvMergeError=TRUE EnvLostOCE=TRUE EnvClientCancel=TRUE $FIX_ALL"
"Fixed_Liveness_Batch|pass|LiveSpec|PROPERTY ClientResponds MergeSettles|off|N=3 IsTx=FALSE KindSet={\"W\",\"F\",\"N\"} SameKey=TRUE ETagged=TRUE EnvSideEffect=TRUE EnvPostCommit429=TRUE EnvMergeThrottle=TRUE EnvLostOCE=TRUE $FIX_ALL"
# ---------------- Vacuity witnesses on the Fixed models (each must be violated = path reachable) ----------------
"Witness_Tx_NoSuccess|inv:Witness_NoSuccess|Spec|INVARIANT Witness_NoSuccess|off|N=3 IsTx=TRUE KindSet={\"W\",\"R\",\"F\",\"N\"} EnvSideEffect=TRUE EnvPostCommitFail=TRUE EnvPostCommit429=TRUE EnvMergeEntryFail=TRUE EnvMergeError=TRUE EnvMergeThrottle=TRUE EnvClientCancel=TRUE EnvLostOCE=TRUE EnvLookupMiss=TRUE EnvNullOO=TRUE $FIX_ALL"
"Witness_Tx_NoFailure|inv:Witness_NoFailure|Spec|INVARIANT Witness_NoFailure|off|N=3 IsTx=TRUE KindSet={\"W\",\"R\",\"F\",\"N\"} EnvSideEffect=TRUE EnvPostCommitFail=TRUE EnvPostCommit429=TRUE EnvMergeEntryFail=TRUE EnvMergeError=TRUE EnvMergeThrottle=TRUE EnvClientCancel=TRUE EnvLostOCE=TRUE EnvLookupMiss=TRUE EnvNullOO=TRUE $FIX_ALL"
"Witness_Tx_NoCommit|inv:Witness_NoCommit|Spec|INVARIANT Witness_NoCommit|off|N=3 IsTx=TRUE KindSet={\"W\",\"R\",\"F\",\"N\"} EnvSideEffect=TRUE EnvPostCommitFail=TRUE EnvPostCommit429=TRUE EnvMergeEntryFail=TRUE EnvMergeError=TRUE EnvMergeThrottle=TRUE EnvClientCancel=TRUE EnvLostOCE=TRUE EnvLookupMiss=TRUE EnvNullOO=TRUE $FIX_ALL"
"Witness_Tx_NoProvenance|inv:Witness_NoProvenance|Spec|INVARIANT Witness_NoProvenance|off|N=3 IsTx=TRUE KindSet={\"W\",\"R\",\"F\",\"N\"} EnvSideEffect=TRUE EnvPostCommitFail=TRUE EnvPostCommit429=TRUE EnvMergeEntryFail=TRUE EnvMergeError=TRUE EnvMergeThrottle=TRUE EnvClientCancel=TRUE EnvLostOCE=TRUE EnvLookupMiss=TRUE EnvNullOO=TRUE $FIX_ALL"
"Witness_Batch_NoSuccess|inv:Witness_NoSuccess|Spec|INVARIANT Witness_NoSuccess|off|N=3 IsTx=FALSE KindSet={\"W\",\"F\",\"N\"} SameKey=TRUE ETagged=TRUE EnvSideEffect=TRUE EnvPostCommitFail=TRUE EnvPostCommit429=TRUE EnvMergeEntryFail=TRUE EnvMergeError=TRUE EnvMergeThrottle=TRUE EnvClientCancel=TRUE EnvLostOCE=TRUE EnvLookupMiss=TRUE EnvNullOO=TRUE $FIX_ALL"
"Witness_Batch_NoCommit|inv:Witness_NoCommit|Spec|INVARIANT Witness_NoCommit|off|N=3 IsTx=FALSE KindSet={\"W\",\"F\",\"N\"} SameKey=TRUE ETagged=TRUE EnvSideEffect=TRUE EnvPostCommitFail=TRUE EnvPostCommit429=TRUE EnvMergeEntryFail=TRUE EnvMergeError=TRUE EnvMergeThrottle=TRUE EnvClientCancel=TRUE EnvLostOCE=TRUE EnvLookupMiss=TRUE EnvNullOO=TRUE $FIX_ALL"
"Witness_Batch_NoProvenance|inv:Witness_NoProvenance|Spec|INVARIANT Witness_NoProvenance|off|N=3 IsTx=FALSE KindSet={\"W\",\"F\",\"N\"} SameKey=TRUE ETagged=TRUE EnvSideEffect=TRUE EnvPostCommitFail=TRUE EnvPostCommit429=TRUE EnvMergeEntryFail=TRUE EnvMergeError=TRUE EnvMergeThrottle=TRUE EnvClientCancel=TRUE EnvLostOCE=TRUE EnvLookupMiss=TRUE EnvNullOO=TRUE $FIX_ALL"
"Witness_Batch_NoRetry|pass|Spec|INVARIANT Witness_NoRetry|off|N=3 IsTx=FALSE KindSet={\"W\",\"F\",\"N\"} SameKey=TRUE ETagged=TRUE EnvSideEffect=TRUE EnvPostCommitFail=TRUE EnvPostCommit429=TRUE EnvMergeEntryFail=TRUE EnvMergeError=TRUE EnvMergeThrottle=TRUE EnvClientCancel=TRUE EnvLostOCE=TRUE EnvLookupMiss=TRUE EnvNullOO=TRUE $FIX_ALL"
# ---------------- Fault-injection mutations on top of the Fixed model ----------------
"Mut_NoBarrier|inv:BarrierSoundness|Spec|INVARIANT $ALL_INV|on|N=2 IsTx=TRUE KindSet={\"W\",\"R\"} $FIX_ALL MutNoBarrier=TRUE"
"Mut_CancelSilent|inv:TxAtomicity|Spec|INVARIANT $ALL_INV|on|N=2 IsTx=TRUE KindSet={\"W\",\"F\"} $FIX_ALL MutCancelSilent=TRUE"
"Mut_DoubleRelease|inv:AtMostOneSignalPreMerge|Spec|INVARIANT $ALL_INV|on|N=2 IsTx=TRUE KindSet={\"W\",\"R\"} $FIX_ALL MutDoubleRelease=TRUE"
"Mut_SkipSignal|prop|LiveSpec|PROPERTY ClientResponds|off|N=2 IsTx=TRUE KindSet={\"W\",\"R\"} $FIX_ALL MutSkipSignal=TRUE"
"Mut_NoDupCheck|inv:UniqueKeyInMerge|Spec|INVARIANT $ALL_INV|on|N=2 IsTx=FALSE KindSet={\"W\"} SameKey=TRUE $FIX_ALL MutNoDupCheck=TRUE"
)

gen_cfg() { # name spec checks overrides
  local name=$1 spec=$2 checks=$3 overrides=$4
  declare -A v=()
  local c kv
  for c in "${CONSTS[@]}"; do v[$c]=FALSE; done
  v[N]=2; v[IsTx]=TRUE; v[KindSet]='{"W"}'
  for kv in $overrides; do v[${kv%%=*}]=${kv#*=}; done
  {
    echo "\\* Generated by run.sh -- $name"
    echo "SPECIFICATION $spec"
    echo "CONSTANTS"
    for c in "${CONSTS[@]}"; do echo "    $c = ${v[$c]}"; done
    local kw=${checks%% *} rest=${checks#* }
    for x in $rest; do echo "$kw $x"; done
  } > "$CFG_DIR/$name.cfg"
}

run_cfg() { # name expect spec checks deadlock overrides
  local name=$1 expect=$2 spec=$3 checks=$4 dl=$5 overrides=$6
  gen_cfg "$name" "$spec" "$checks" "$overrides"
  local log="$LOG_DIR/$name.log" flags=()
  [[ $dl == off ]] && flags+=(-deadlock)
  mkdir -p "$JTMP"
  local t0=$SECONDS
  (cd "$HERE" && "$JAVA" -XX:+UseParallelGC -Djava.io.tmpdir="$JTMP" -cp "$JAR" tlc2.TLC \
      -workers auto -cleanup -noGenerateSpecTE -metadir "$STATE_DIR/$name" "${flags[@]}" \
      -config "$CFG_DIR/$name.cfg" "$SPEC.tla") > "$log" 2>&1
  local ec=$? secs=$((SECONDS - t0))
  local actual
  if grep -q "Model checking completed. No error has been found" "$log"; then actual=pass
  elif inv=$(grep -oE "Invariant [A-Za-z0-9_]+ is violated" "$log" | head -1) && [[ -n $inv ]]; then
       actual="inv:$(awk '{print $2}' <<<"$inv")"
  elif grep -qE "Temporal propert(y [A-Za-z0-9_]+ was|ies were) violated" "$log"; then actual=prop
  elif grep -q "Deadlock reached" "$log"; then actual=deadlock
  else actual="error"; fi
  local states gen
  states=$(grep -oE "[0-9,]+ distinct states found" "$log" | tail -1 | awk '{print $1}')
  gen=$(grep -oE "[0-9,]+ states generated" "$log" | tail -1 | awk '{print $1}')
  local depth
  depth=$(grep -oE "depth of the complete state graph search is [0-9]+" "$log" | awk '{print $NF}')
  local tlen
  tlen=$(grep -cE "^State [0-9]+:" "$log")
  local verdict=MATCH
  [[ $actual != "$expect" ]] && verdict=MISMATCH
  printf "%-36s %-42s %-42s exit=%-3s distinct=%-10s generated=%-11s depth=%-4s trace=%-3s %4ss %s\n" \
    "$name" "expect=$expect" "actual=$actual" "$ec" "${states:-?}" "${gen:-?}" "${depth:--}" "$tlen" "$secs" "$verdict"
  [[ $verdict == MATCH ]]
}

fails=0; ran=0
echo "TLC: $JAR ; Java: $JAVA ; spec: $HERE/$SPEC.tla"
for row in "${CONFIGS[@]}"; do
  IFS='|' read -r name expect spec checks dl overrides <<<"$row"
  if (($# > 0)); then
    want=0; for a in "$@"; do [[ $a == "$name" ]] && want=1; done
    ((want)) || continue
  fi
  ran=$((ran + 1))
  run_cfg "$name" "$expect" "$spec" "$checks" "$dl" "$overrides" || fails=$((fails + 1))
done
rm -rf "$JTMP"
echo "configs run: $ran ; mismatches: $fails"
exit $((fails > 0))
