#!/usr/bin/env bash
# Model-checks every configuration listed in formal/expectations.txt and compares the outcome with its expectation.
# <Module>.cfg and <Module>_<Case>.cfg both check <Module>.tla.
# Usage: scripts/check.sh [cfg-name-filter]
# Env:   TLA2TOOLS (required) path to tla2tools.jar 1.8.0 or later; JAVA (optional) java 11+ executable.
# Each run replaces <repo>/artifacts/sql-query-generator-lifecycle-tlc (ignored by git) and leaves one TLC log per
# configuration there: <cfg-name>.out.
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
formal="$here/../formal"
java="${JAVA:-java}"
jar="${TLA2TOOLS:?set TLA2TOOLS to the path of tla2tools.jar}"
filter="${1:-}"
work="$(git -C "$here" rev-parse --show-toplevel)/artifacts/sql-query-generator-lifecycle-tlc"
rm -rf "$work"
mkdir -p "$work"
# TLC writes trace files next to the model on a violation, so check a scratch copy.
cp "$formal"/*.tla "$formal"/*.cfg "$work/"

failures=0
while read -r cfg expected; do
  [[ -z "$cfg" || ( -n "$filter" && "$cfg" != *"$filter"* ) ]] && continue
  name="${cfg%.cfg}"
  module="${name%%_*}.tla"
  out="$work/$name.out"
  start=$SECONDS
  (cd "$work" && "$java" -XX:+UseParallelGC -Djava.io.tmpdir="$work" -cp "$jar" tlc2.TLC \
      -workers auto -metadir "$work/meta-$name" -config "$cfg" "$module") </dev/null >"$out" 2>&1 || true
  rm -rf "$work/meta-$name" "$work"/tlc-*
  elapsed=$((SECONDS - start))
  states="$(grep -oE '[0-9,]+ distinct states found' "$out" | tail -1 | cut -d' ' -f1 || true)"
  if [[ "$expected" == PASS ]]; then
    grep -q 'Model checking completed. No error has been found.' "$out" && verdict=ok || verdict=FAIL
  else
    grep -q "Invariant $expected is violated" "$out" && verdict=ok || verdict=FAIL
  fi
  if grep -qE 'StackOverflowError|OutOfMemoryError|Error: TLC threw|Parse Error|Semantic errors' "$out"; then
    verdict=FAIL
  fi
  printf '%-4s %-58s expected %-28s %8s states %4ss\n' "$verdict" "$cfg" "$expected" "${states:-?}" "$elapsed"
  if [[ "$verdict" != ok ]]; then
    failures=$((failures + 1))
    grep -m1 -A20 -E 'Error|is violated' "$out" || tail -20 "$out"
  fi
done <"$formal/expectations.txt"

echo "TLC logs: $work"
if ((failures > 0)); then
  echo "$failures configuration(s) did not match their expectation" >&2
  exit 1
fi
