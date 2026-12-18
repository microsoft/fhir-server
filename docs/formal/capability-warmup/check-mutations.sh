#!/usr/bin/env bash
set -euo pipefail

source_dir="$(cd "$(dirname "$0")" && pwd)"
output_root=${1:?Usage: ./check-mutations.sh OUTPUT_DIRECTORY}
mkdir -p "$output_root"
output_root="$(cd "$output_root" && pwd)"
work_dir="$(mktemp -d "$output_root/capability-warmup.XXXXXXXX")"
jar="$source_dir/tla2tools.jar"
echo "936a262061c914694dfd669a543be24573c45d5aa0ff20a8b96b23d01e050e88  $jar" | sha256sum -c --quiet -
cp "$jar" "$work_dir/tla2tools.jar"

run_case() {
  local name=$1 invariant=$2 foreground=$3 mutation=$4 expected=$5 rebuilds=${6:-0}
  local dir="$work_dir/$name" ec=0
  mkdir "$dir"
  cp "$source_dir/CapabilityWarmup.tla" "$dir/CapabilityWarmup.tla"
  case "$mutation" in
    clear)
      [[ $(grep -Fxc 'RequestClearWarmBuilder: if adoptedHere then warmBuilder := 0; end if;' "$dir/CapabilityWarmup.tla") == 1 ]] ||
        { echo "Cannot locate handoff clear in $dir/CapabilityWarmup.tla" >&2; return 1; }
      sed -i 's/^RequestClearWarmBuilder: if adoptedHere then warmBuilder := 0; end if;$/RequestClearWarmBuilder: skip;/' "$dir/CapabilityWarmup.tla"
      ;;
    await)
      [[ $(grep -Fxc 'DisposeAwaitWarmup: if awaitWarmup then await pc[WarmupActor] = "Done"; end if;' "$dir/CapabilityWarmup.tla") == 1 ]] ||
        { echo "Cannot locate warmup wait in $dir/CapabilityWarmup.tla" >&2; return 1; }
      sed -i 's/^DisposeAwaitWarmup: if awaitWarmup then await pc\[WarmupActor\] = "Done"; end if;$/DisposeAwaitWarmup: skip;/' "$dir/CapabilityWarmup.tla"
      ;;
    read-order)
      [[ $(grep -Fxc 'RebuildReadWarm: pendingBuilder := warmBuilder;' "$dir/CapabilityWarmup.tla") == 1 &&
         $(grep -Fxc 'RebuildReadCurrent: currentBuilder := builder;' "$dir/CapabilityWarmup.tla") == 1 ]] ||
        { echo "Cannot locate builder reads in $dir/CapabilityWarmup.tla" >&2; return 1; }
      sed -i \
        -e 's/^RebuildReadWarm: pendingBuilder := warmBuilder;$/RebuildReadWarm: currentBuilder := builder;/' \
        -e 's/^RebuildReadCurrent: currentBuilder := builder;$/RebuildReadCurrent: pendingBuilder := warmBuilder;/' \
        "$dir/CapabilityWarmup.tla"
      ;;
    none) ;;
    *) echo "Unknown mutation: $mutation" >&2; return 1 ;;
  esac
  printf 'SPECIFICATION Spec\nCONSTANTS AtomicProviders = TRUE ForegroundRequests = %s BackgroundRequests = 0 RebuildNotifications = %s LoopIterations = 0\nINVARIANT %s\n' "$foreground" "$rebuilds" "$invariant" > "$dir/check.cfg"

  local -a java=(docker run --rm -u "$(id -u):$(id -g)" -v "$work_dir:/spec" -w "/spec/$name" eclipse-temurin:21-jre java -XX:+UseParallelGC -cp /spec/tla2tools.jar)
  "${java[@]}" pcal.trans -nocfg CapabilityWarmup.tla > "$dir/translate.log" 2>&1 ||
    { echo "Translation failed; see $dir/translate.log" >&2; return 1; }
  grep -Fq 'Translation completed.' "$dir/translate.log" ||
    { echo "Translation did not complete; see $dir/translate.log" >&2; return 1; }
  "${java[@]}" tlc2.TLC -workers 2 -cleanup -config check.cfg CapabilityWarmup.tla > "$dir/tlc.log" 2>&1 || ec=$?
  if [[ "$expected" == pass && "$ec" == 0 ]]; then
    printf '%s: %s (exit %s)\n' "$name" "$expected" "$ec"
  elif [[ "$expected" == violation && "$ec" == 12 ]] && grep -Fq "Error: Invariant $invariant is violated." "$dir/tlc.log"; then
    printf '%s: %s (exit %s)\n' "$name" "$expected" "$ec"
  else
    printf '%s: unexpected exit %s; see %s/tlc.log\n' "$name" "$ec" "$dir" >&2
    return 1
  fi
}

run_case handoff-baseline NoPendingAdopted 2 none pass
run_case handoff-not-cleared NoPendingAdopted 2 clear violation
run_case dispose-baseline WarmTaskLifetime 1 none pass
run_case dispose-does-not-wait WarmTaskLifetime 1 await violation
run_case read-order-baseline FreshSnapshot 2 none pass 1
run_case current-read-first-snapshot FreshSnapshot 2 read-order violation 1
run_case current-read-first-metadata FreshMetadata 2 read-order violation 1
printf 'Logs: %s\n' "$work_dir"
