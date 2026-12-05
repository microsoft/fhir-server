#!/usr/bin/env bash
# Model-checks CapabilityWarmup.tla with TLC (via Docker; no host Java needed).
# Usage: ./run.sh [LOG [RUN_NAME...]]  (default: every configuration below, log in tlc-output.log)
# Exits non-zero if any run's result differs from its expected result.
set -euo pipefail
cd "$(dirname "$0")"
IMG=eclipse-temurin:21-jre
JAVA=(docker run --rm -u "$(id -u):$(id -g)" -v "$PWD:/spec" -w /spec/generated "$IMG" java -XX:+UseParallelGC)
LOG=${1:-tlc-output.log}
shift || true
ONLY=" $* "

# name expected AtomicProviders ForegroundRequests BackgroundRequests RebuildNotifications LoopIterations | INVARIANTS | PROPERTIES
# Expected violations name the invariant TLC must report.
SAFE="AdoptOnlyComplete ProvidersOnce BgNeverConsumesWarm MetadataAfterHeal NoPendingAdopted WarmTaskLifetime"
LIVE="Termination DisposeTerminates"
FRESH="FreshSnapshot FreshMetadata"
RUNS=(
  "ConcurrentRequests    pass                    TRUE  2 1 1 1|$SAFE $FRESH|"
  "ConcurrentRebuilds    pass                    TRUE  1 1 2 1|$SAFE $FRESH|"
  "Liveness              pass                    TRUE  1 1 1 1||$LIVE"
  "WarmupLifetime        pass                    TRUE  1 1 1 1|NoWarmupAfterDispose WarmTaskLifetime|"
  "PublicationWindow     violation:FreshPublish  TRUE  1 0 1 1|FreshPublish|"
  "NonAtomicSnapshot     violation:FreshSnapshot FALSE 2 1 1 1|FreshSnapshot|"
  "NonAtomicMetadata     violation:FreshMetadata FALSE 2 1 1 1|FreshMetadata|"
)
for r in "${RUNS[@]}"; do
  read -r name _ <<< "${r%%|*}"
  if [[ "$LOG" == "$name" ]]; then
    echo "The first argument is a log path, not a run name: $LOG" >&2
    exit 1
  fi
done
for requested in "$@"; do
  found=false
  for r in "${RUNS[@]}"; do
    read -r name _ <<< "${r%%|*}"
    if [[ "$name" == "$requested" ]]; then found=true; break; fi
  done
  if [[ "$found" == false ]]; then
    echo "Unknown run: $requested" >&2
    exit 1
  fi
done
: > "$LOG"

TLA_JAR_SHA256=936a262061c914694dfd669a543be24573c45d5aa0ff20a8b96b23d01e050e88
[ -f tla2tools.jar ] || curl -fsSL -o tla2tools.jar https://github.com/tlaplus/tlaplus/releases/download/v1.7.4/tla2tools.jar
echo "$TLA_JAR_SHA256  tla2tools.jar" | sha256sum -c --quiet -

mkdir -p generated
cp CapabilityWarmup.tla generated/CapabilityWarmup.tla
translationlog="$(mktemp "./pcal.XXXXXXXX.log")"
ec=0
"${JAVA[@]}" -cp /spec/tla2tools.jar pcal.trans -nocfg CapabilityWarmup.tla > "$translationlog" 2>&1 || ec=$?
cat "$translationlog" >> "$LOG"
if [[ "$ec" != 0 ]] || ! grep -Fq 'Translation completed.' "$translationlog"; then
  rm -f -- "$translationlog"
  echo "PlusCal translation failed; see $LOG" >&2
  exit 1
fi
rm -f -- "$translationlog"

failures=0
mkdir -p states
for r in "${RUNS[@]}"; do
  IFS='|' read -r head invs props <<< "$r"
  read -r name expected atomic foreground background rebuilds iterations <<< "$head"
  [[ "$ONLY" == "  " || "$ONLY" == *" $name "* ]] || continue
  cfg="$name.cfg"
  {
    echo "SPECIFICATION Spec"
    echo "CONSTANTS AtomicProviders = $atomic ForegroundRequests = $foreground BackgroundRequests = $background RebuildNotifications = $rebuilds LoopIterations = $iterations"
    for i in $invs; do echo "INVARIANT $i"; done
    for p in $props; do echo "PROPERTY $p"; done
  } > "$cfg"
  echo "==================== $name ($cfg) ====================" | tee -a "$LOG"
  start=$(date +%s)
  ec=0
  runlog="$(mktemp "./$name.XXXXXXXX.log")"
  "${JAVA[@]}" -cp /spec/tla2tools.jar tlc2.TLC -workers 2 -cleanup -metadir "/spec/states/$name" -config "/spec/$cfg" CapabilityWarmup.tla > "$runlog" 2>&1 || ec=$?
  cat "$runlog" >> "$LOG"
  case $ec in
    0) actual=pass ;;
    12)
      if [[ "$expected" == violation:* ]] && grep -Fq "Error: Invariant ${expected#violation:} is violated." "$runlog"; then
        actual="$expected"
      else
        actual="unexpected-violation($ec)"
      fi
      ;;
    11|13) actual="unexpected-violation($ec)" ;;
    *) actual="error($ec)" ;;
  esac
  rm -f -- "$runlog"
  [[ "$actual" == "$expected" ]] && verdict=OK || { verdict=MISMATCH; failures=$((failures + 1)); }
  echo "exit=$ec actual=$actual expected=$expected $verdict wall=$(( $(date +%s) - start ))s" | tee -a "$LOG"
done
rm -rf states
rm -f generated/CapabilityWarmup.old
[ "$failures" -eq 0 ] || { echo "$failures run(s) did not match the expected result" | tee -a "$LOG"; exit 1; }
