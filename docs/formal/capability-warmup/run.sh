#!/usr/bin/env bash
# Model-checks CapabilityWarmup.tla with TLC (via Docker; no host Java needed).
# Usage: ./run.sh [LOG [RUN_NAME...]]  (default: every configuration below, log in tlc-output.log)
set -u
cd "$(dirname "$0")"
IMG=eclipse-temurin:21-jre
JAVA="docker run --rm -u $(id -u):$(id -g) -v $PWD:/spec -w /spec $IMG java -XX:+UseParallelGC"
LOG=${1:-tlc-output.log}
shift || true
ONLY=" $* "
: > "$LOG"

[ -f tla2tools.jar ] || curl -fsSL -o tla2tools.jar https://github.com/tlaplus/tlaplus/releases/download/v1.7.4/tla2tools.jar

$JAVA -cp tla2tools.jar pcal.trans -nocfg CapabilityWarmup.tla >> "$LOG" 2>&1

# name PR AtomicProviders ReadWarmFirst NFg NBg NR K | INVARIANTS | PROPERTIES
SAFE="AdoptOnlyComplete ProvidersOnce BgNeverConsumesWarm EventualMetadata"
LIVE="Termination DisposeTerminates"
FRESH="FreshPublish FreshMetadata"
# Shape A = 2 foreground, 1 background job, 1 rebuild; shape B = 1 foreground, 1 background job, 2 rebuilds.
# (2 foreground + 2 rebuilds exceeded ~90M distinct states at BFS depth 32 without converging.)
# ReadWarmFirst: TRUE = current code (Volatile.Read _warmBuilder, then _builder); FALSE = old order (7e8d1a871).
RUNS=(
  "PR_A                   TRUE  TRUE  TRUE  2 1 1 1|$SAFE $FRESH|"
  "PR_B                   TRUE  TRUE  TRUE  1 1 2 1|$SAFE $FRESH|"
  "PR_liveness            TRUE  TRUE  TRUE  1 1 1 1||$LIVE"
  "PR_warmupAfterDispose  TRUE  TRUE  TRUE  1 1 1 1|NoWarmupAfterDispose|"
  "PR_nonatomic_A         TRUE  FALSE TRUE  2 1 1 1|$SAFE $FRESH|"
  "PR_oldorder_safety_A   TRUE  TRUE  FALSE 2 1 1 1|$SAFE|"
  "PR_oldorder_safety_B   TRUE  TRUE  FALSE 1 1 2 1|$SAFE|"
  "PR_oldorder_liveness   TRUE  TRUE  FALSE 1 1 1 1||$LIVE"
  "PR_oldorder_freshPublish  TRUE TRUE FALSE 2 1 1 1|FreshPublish|"
  "PR_oldorder_freshMetadata TRUE TRUE FALSE 2 1 1 1|FreshMetadata|"
  "MAIN_safety_A          FALSE TRUE  FALSE 2 1 1 1|$SAFE|"
  "MAIN_safety_B          FALSE TRUE  FALSE 1 1 2 1|$SAFE|"
  "MAIN_liveness          FALSE TRUE  FALSE 1 1 1 1||$LIVE"
  "MAIN_fresh_A           FALSE TRUE  FALSE 2 1 1 1|$FRESH|"
  "MAIN_fresh_B           FALSE TRUE  FALSE 1 1 2 1|$FRESH|"
  "MAIN_nonatomic_fresh   FALSE FALSE FALSE 2 1 1 1|$FRESH|"
)
for r in "${RUNS[@]}"; do
  IFS='|' read -r head invs props <<< "$r"
  read -r name pr at rwf nfg nbg nr k <<< "$head"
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
  $JAVA -cp tla2tools.jar tlc2.TLC -workers auto -cleanup -metadir states/$name -config "$cfg" CapabilityWarmup.tla >> "$LOG" 2>&1
  echo "exit=$? wall=$(( $(date +%s) - start ))s" | tee -a "$LOG"
done
rm -rf states CapabilityWarmup.old
