#!/usr/bin/env bash
# Runs every TLC configuration for CapabilityStatementCacheLifecycle.tla and checks each outcome
# against its expectation. Exit code 0 only if every config behaves as expected.
#   expectation "pass"           -> TLC must exit 0 ("No error has been found")
#   expectation "violate:<Inv>"  -> TLC must report "Invariant <Inv> is violated" (exit 12)
set -u
HERE="$(cd "$(dirname "$0")" && pwd)"
cd "$HERE"
source "$HERE/../resolve-tools.sh"
SPEC="CapabilityStatementCacheLifecycle.tla"
mkdir -p logs states

# name | expectation | kind
CONFIGS=(
  "Baseline_H1_MemoCanonical|violate:MemoCanonical|baseline"
  "Baseline_H2_OptionalCaps|violate:OptionalCapsPreserved|baseline"
  "Baseline_H3_EnumRace|violate:UpdatesEnumerationSafe|baseline"
  "Baseline_H3b_LostRegistration|violate:OptionalCapsPreserved|baseline"
  "Baseline_H4a_ServedComplete|violate:ServedComplete|baseline"
  "Baseline_H4a_PostPublish|violate:ServedComplete|baseline"
  "Baseline_H4b_MetadataCoherent_Loop|violate:MetadataCoherent|baseline"
  "Baseline_H4b_MetadataCoherent_Notify|violate:MetadataCoherent|baseline"
  "Baseline_H4c_ListedComplete|violate:ListedComplete|baseline"
  "Baseline_H5_NoBusyRetry|violate:NoBusyRetry|baseline"
  "Baseline_NoStandInLeak|pass|baseline"
  "Fixed_All|pass|fixed"
  "Fixed_All_Large|pass|fixed"
  "Mut_BgPublishes|violate:NoStandInLeak|mutation"
  "Mut_SkipApply|violate:OptionalCapsPreserved|mutation"
  "Mut_NoInvalidate|violate:MetadataCoherent|mutation"
  "Mut_RevertFixMemo|violate:MemoCanonical|mutation"
  "Mut_RevertFixKeepUpdates|violate:OptionalCapsPreserved|mutation"
  "Mut_RevertFixAtomicRebuild|violate:*|mutation"
  "Mut_RevertFixBackoff|violate:NoBusyRetry|mutation"
)

want=("$@")
printf '%-40s %-34s %-12s %12s %10s %6s %-30s %s\n' CONFIG EXPECT KIND GENERATED DISTINCT EXIT OUTCOME RESULT
total=0; ok=0; mut_caught=0; mut_total=0
for entry in "${CONFIGS[@]}"; do
  IFS='|' read -r name expect kind <<<"$entry"
  if [ ${#want[@]} -gt 0 ] && [[ ! " ${want[*]} " =~ " ${name} " ]]; then continue; fi
  log="logs/$name.log"
  rm -rf "states/$name"
  mkdir -p "$HERE/.tlctmp"
  "$JAVA" -XX:+UseParallelGC -Djava.io.tmpdir="$HERE/.tlctmp" -cp "$TLA2TOOLS" tlc2.TLC -workers auto -cleanup -noGenerateSpecTE \
      -metadir "states/$name" -config "configs/$name.cfg" "$SPEC" >"$log" 2>&1
  rc=$?
  gen=$(grep -Eo '^[0-9,]+ states generated' "$log" | tail -1 | grep -Eo '^[0-9,]+' | tr -d ,)
  dist=$(grep -Eo '[0-9,]+ distinct states found' "$log" | tail -1 | grep -Eo '^[0-9,]+' | tr -d ,)
  viol=$(grep -Eo 'Invariant [A-Za-z0-9_]+ is violated' "$log" | head -1 | awk '{print $2}')
  if grep -q 'No error has been found' "$log"; then outcome="pass"
  elif [ -n "$viol" ]; then outcome="violate:$viol"
  elif grep -q 'Deadlock reached' "$log"; then outcome="deadlock"
  else outcome="error"; fi
  match=no
  if [ "$expect" = "$outcome" ]; then match=yes
  elif [ "$expect" = "violate:*" ] && [[ "$outcome" == violate:* ]]; then match=yes; fi
  total=$((total+1))
  [ "$match" = yes ] && ok=$((ok+1))
  if [ "$kind" = mutation ]; then
    mut_total=$((mut_total+1)); [ "$match" = yes ] && mut_caught=$((mut_caught+1))
  fi
  printf '%-40s %-34s %-12s %12s %10s %6s %-30s %s\n' "$name" "$expect" "$kind" "${gen:-?}" "${dist:-?}" "$rc" "$outcome" "$([ $match = yes ] && echo OK || echo MISMATCH)"
done
rm -rf states "$HERE/.tlctmp"
echo
echo "configs run: $total, matching expectation: $ok, mutations caught: $mut_caught/$mut_total"
[ "$ok" -eq "$total" ]
