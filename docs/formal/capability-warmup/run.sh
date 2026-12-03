#!/usr/bin/env bash
# Model-checks CapabilityWarmup.tla with TLC (via Docker; no host Java needed).
# Usage: ./run.sh [LOG [RUN_NAME...]]  (default: every configuration below, log in tlc-output.log)
# Exits non-zero if any run's result differs from its expected result.
set -euo pipefail
cd "$(dirname "$0")"
IMG=eclipse-temurin:21-jre
JAVA=(docker run --rm -u "$(id -u):$(id -g)" -v "$PWD:/spec" -w /spec "$IMG" java -XX:+UseParallelGC)
LOG=${1:-tlc-output.log}
shift || true
ONLY=" $* "
: > "$LOG"

TLA_JAR_SHA256=936a262061c914694dfd669a543be24573c45d5aa0ff20a8b96b23d01e050e88
[ -f tla2tools.jar ] || curl -fsSL -o tla2tools.jar https://github.com/tlaplus/tlaplus/releases/download/v1.7.4/tla2tools.jar
echo "$TLA_JAR_SHA256  tla2tools.jar" | sha256sum -c --quiet -

"${JAVA[@]}" -cp tla2tools.jar pcal.trans -nocfg CapabilityWarmup.tla >> "$LOG" 2>&1

# name expected PR AtomicProviders ReadWarmFirst NFg NBg NR K | INVARIANTS | PROPERTIES
# expected: pass = no violation; violation = TLC must find a counterexample.
SAFE="AdoptOnlyComplete ProvidersOnce BgNeverConsumesWarm EventualMetadata"
LIVE="Termination DisposeTerminates"
FRESH="FreshPublish FreshMetadata"
# Shape A = 2 foreground, 1 background job, 1 rebuild; shape B = 1 foreground, 1 background job, 2 rebuilds.
# (2 foreground + 2 rebuilds exceeded ~90M distinct states at BFS depth 32 without converging.)
# ReadWarmFirst: TRUE = current code (Volatile.Read _warmBuilder, then _builder); FALSE = earlier order (new[] { _builder, _warmBuilder }).
RUNS=(
  "PR_A                      pass      TRUE  TRUE  TRUE  2 1 1 1|$SAFE $FRESH|"
  "PR_B                      pass      TRUE  TRUE  TRUE  1 1 2 1|$SAFE $FRESH|"
  "PR_liveness               pass      TRUE  TRUE  TRUE  1 1 1 1||$LIVE"
  "PR_warmupAfterDispose     pass      TRUE  TRUE  TRUE  1 1 1 1|NoWarmupAfterDispose|"
  "PR_nonatomic_A            violation TRUE  FALSE TRUE  2 1 1 1|$SAFE $FRESH|"
  "PR_oldorder_safety_A      pass      TRUE  TRUE  FALSE 2 1 1 1|$SAFE|"
  "PR_oldorder_safety_B      pass      TRUE  TRUE  FALSE 1 1 2 1|$SAFE|"
  "PR_oldorder_liveness      pass      TRUE  TRUE  FALSE 1 1 1 1||$LIVE"
  "PR_oldorder_freshPublish  violation TRUE  TRUE  FALSE 2 1 1 1|FreshPublish|"
  "PR_oldorder_freshMetadata violation TRUE  TRUE  FALSE 2 1 1 1|FreshMetadata|"
  "MAIN_safety_A             pass      FALSE TRUE  FALSE 2 1 1 1|$SAFE|"
  "MAIN_safety_B             pass      FALSE TRUE  FALSE 1 1 2 1|$SAFE|"
  "MAIN_liveness             pass      FALSE TRUE  FALSE 1 1 1 1||$LIVE"
  "MAIN_fresh_A              pass      FALSE TRUE  FALSE 2 1 1 1|$FRESH|"
  "MAIN_fresh_B              pass      FALSE TRUE  FALSE 1 1 2 1|$FRESH|"
  "MAIN_nonatomic_fresh      violation FALSE FALSE FALSE 2 1 1 1|$FRESH|"
)
failures=0
for r in "${RUNS[@]}"; do
  IFS='|' read -r head invs props <<< "$r"
  read -r name expected pr at rwf nfg nbg nr k <<< "$head"
  [[ "$ONLY" == "  " || "$ONLY" == *" $name "* ]] || continue
  cfg="$name.cfg"
  {
    echo "SPECIFICATION Spec"
    echo "CONSTANTS PR = $pr AtomicProviders = $at ReadWarmFirst = $rwf NFg = $nfg NBg = $nbg NR = $nr K = $k"
    for i in $invs; do echo "INVARIANT $i"; done
    for p in $props; do echo "PROPERTY $p"; done
  } > "$cfg"
  echo "==================== $name ($cfg) ====================" | tee -a "$LOG"
  start=$(date +%s)
  ec=0
  "${JAVA[@]}" -cp tla2tools.jar tlc2.TLC -workers auto -cleanup -metadir "states/$name" -config "$cfg" CapabilityWarmup.tla >> "$LOG" 2>&1 || ec=$?
  # TLC exits 0 when every property holds; 11-13 when it finds a deadlock, safety, or liveness violation.
  case $ec in
    0) actual=pass ;;
    11|12|13) actual=violation ;;
    *) actual="error($ec)" ;;
  esac
  [[ "$actual" == "$expected" ]] && verdict=OK || { verdict=MISMATCH; failures=$((failures + 1)); }
  echo "exit=$ec actual=$actual expected=$expected $verdict wall=$(( $(date +%s) - start ))s" | tee -a "$LOG"
done
rm -rf states CapabilityWarmup.old
[ "$failures" -eq 0 ] || { echo "$failures run(s) did not match the expected result" | tee -a "$LOG"; exit 1; }
