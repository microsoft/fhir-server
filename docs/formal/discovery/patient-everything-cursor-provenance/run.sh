#!/usr/bin/env bash
# Run every TLC config for PatientEverythingCursor.tla.  Print the state counts and
# whether each outcome matches the expected one in configs/expected.tsv.
# Usage: ./run.sh [config-name-substring]
set -u
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$HERE/../resolve-tools.sh"
SPEC="PatientEverythingCursor.tla"
FILTER="${1:-}"
LOGDIR="$HERE/tlc-logs"
mkdir -p "$LOGDIR"
cd "$HERE"

[[ -x "$JAVA" ]] || { echo "java not found: $JAVA" >&2; exit 2; }
[[ -f "$TLA2TOOLS" ]] || { echo "tla2tools.jar not found: $TLA2TOOLS" >&2; exit 2; }

SUMMARY="$LOGDIR/summary.tsv"
printf "config\texpected\tactual\texit\tgenerated\tdistinct\tdepth\tseconds\tverdict\n" > "$SUMMARY"
mismatches=0
total=0

while IFS=$'\t' read -r name expected; do
  [[ -z "$name" ]] && continue
  [[ -n "$FILTER" && "$name" != *"$FILTER"* ]] && continue
  total=$((total + 1))
  cfg="configs/$name.cfg"
  log="$LOGDIR/$name.log"
  meta="$LOGDIR/states-$name"
  start=$(date +%s)
  "$JAVA" -XX:+UseParallelGC -Xss16m -cp "$TLA2TOOLS" tlc2.TLC \
      -workers auto -cleanup -noGenerateSpecTE -metadir "$meta" -config "$cfg" "$SPEC" > "$log" 2>&1
  rc=$?
  secs=$(( $(date +%s) - start ))
  rm -rf "$meta"

  inv=$(grep -oE '^Error: Invariant [A-Za-z0-9_]+ is violated' "$log" | head -1 | awk '{print $3}')
  if [[ -n "$inv" ]]; then
    actual="violate:$inv"
  elif grep -qE '^Error: Temporal propert(y|ies) .*(was|were) violated' "$log"; then
    tp=$(sed -nE 's/^Error: Temporal property ([A-Za-z0-9_]+) was violated.*/\1/p' "$log" | head -1)
    actual="violate:${tp:-TemporalProperty}"
  elif grep -q 'Model checking completed. No error has been found' "$log"; then
    actual="pass"
  else
    actual="error"
  fi
  stats=$(grep -E '[0-9]+ states generated, [0-9]+ distinct states found' "$log" | tail -1)
  gen=$(sed -E 's/^([0-9]+) states generated.*/\1/' <<<"$stats")
  dist=$(sed -E 's/.* ([0-9]+) distinct states found.*/\1/' <<<"$stats")
  depth=$(grep -oE 'depth of the complete state graph search is [0-9]+' "$log" | grep -oE '[0-9]+$')
  [[ -z "$depth" ]] && depth=$(grep -cE '^State [0-9]+:' "$log")
  if [[ "$actual" == "$expected" ]]; then verdict="OK"; else verdict="MISMATCH"; mismatches=$((mismatches + 1)); fi
  printf "%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n" "$name" "$expected" "$actual" "$rc" "${gen:-?}" "${dist:-?}" "${depth:-?}" "$secs" "$verdict" >> "$SUMMARY"
  printf "%-38s expected=%-30s actual=%-30s exit=%-3s distinct=%-10s generated=%-10s %ss  %s\n" \
    "$name" "$expected" "$actual" "$rc" "${dist:-?}" "${gen:-?}" "$secs" "$verdict"
done < configs/expected.tsv

echo
echo "configs run: $total, outcome mismatches: $mismatches (summary: $SUMMARY)"
[[ $mismatches -eq 0 ]]
