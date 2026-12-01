#!/usr/bin/env bash
# -------------------------------------------------------------------------------------------------
# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
# -------------------------------------------------------------------------------------------------
#
# Builds the PerfTester shard load harness and runs it on a Linux load VM (run the VM in the same
# region as the FHIR servers; WAN latency hides fan-out overhead).
#
#   SHARDED_URL=https://sharded... BASELINE_URL=https://baseline... AUTH_MODE=azure \
#     tools/PerfTester/ShardLoad/run-on-vm.sh
#
# Environment (all optional unless noted):
#   SHARDED_URL / BASELINE_URL  Target base URLs. At least one is required unless CONFIG sets the endpoints.
#   SAMPLE_FROM                 Server to sample from when SAMPLES does not exist (default: BASELINE_URL, else SHARDED_URL).
#   SAMPLES                     Samples file or blob URL (default: $WORK_DIR/samples.json).
#   RESAMPLE=1                  Re-run shard-sample even if SAMPLES exists.
#   SAMPLE_PATIENTS             Patients to sample (default 2000).
#   AUTH_MODE                   none | bearer | azure (default none). bearer reads FHIR_BEARER_TOKEN.
#   AUTH_SCOPE                  Token scope for azure mode (default {endpoint}/.default).
#   CONFIG                      Workload file (default: the published ShardLoad/workload.json).
#   PROFILE                     Workload profile from the config, e.g. pointer-stress (default: the config's mix).
#   CROSS_PATIENT_SAMPLES       cross-patient-samples.json and/or placement-report.json from data generation
#                               (comma-separated). Merged with what shard-sample derived from the server.
#   DIFF                        1 runs shard-diff (baseline vs sharded correctness) before the sweeps; 0 skips it.
#                               Default 1 when both SHARDED_URL and BASELINE_URL are set. A mismatch is reported
#                               but does not stop the sweeps.
#   DIFF_ARGS                   Extra shard-diff arguments, e.g. "--per-template 10 --max-pages 200".
#   STEPS, WARMUP, DURATION, COOLDOWN, FRACTIONS, SHARD_COUNT, SEED, ONLY
#                               Override the config (e.g. STEPS=32,64 DURATION=120 FRACTIONS=0,0.2).
#   WORK_DIR                    Build output, samples, results and logs (default: ~/shard-load).
#   SKIP_BUILD=1                Reuse the last published build.
#   TARGET_FRAMEWORK            Framework to publish (default: the last of the repo's TargetFrameworks).
#   METRICS_RESOURCES           server-resources.json for capture-metrics.py. When set, server metrics are captured
#                               into <run-dir>/server-metrics as soon as the sweep ends (even if it failed), and the
#                               vmstat and run logs are copied into the run directory.
# Any extra arguments are passed to shard-sweep.

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../../.." && pwd)"
WORK_DIR="${WORK_DIR:-$HOME/shard-load}"
BIN_DIR="$WORK_DIR/bin"
SAMPLES="${SAMPLES:-$WORK_DIR/samples.json}"
AUTH_MODE="${AUTH_MODE:-none}"
mkdir -p "$WORK_DIR/logs"
LOG="$WORK_DIR/logs/run-$(date -u +%Y%m%d-%H%M%S).log"
exec > >(tee -a "$LOG") 2>&1

log() { echo "[$(date -u +%H:%M:%S)] $*"; }

# The SDK pinned in global.json; installed per user if missing.
SDK_VERSION="$(sed -n 's/.*"version"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$REPO_ROOT/global.json" | head -n 1)"
# DOTNET_ROOT must name the real install, or the published apphost cannot find the runtime.
if [[ -z "${DOTNET_ROOT:-}" ]]; then
  if [[ -x "$HOME/.dotnet/dotnet" ]]; then
    DOTNET_ROOT="$HOME/.dotnet"
  elif command -v dotnet >/dev/null 2>&1; then
    DOTNET_ROOT="$(dirname "$(readlink -f "$(command -v dotnet)")")"
  else
    DOTNET_ROOT="$HOME/.dotnet"
  fi
fi
export DOTNET_ROOT
export PATH="$DOTNET_ROOT:$PATH"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

if [[ "${SKIP_BUILD:-0}" != "1" ]]; then
  if ! dotnet --list-sdks 2>/dev/null | grep -q "^$SDK_VERSION "; then
    # A system install (e.g. /usr/share/dotnet) is not user-writable; install side by side per user.
    [[ -w "$DOTNET_ROOT" ]] || DOTNET_ROOT="$HOME/.dotnet"
    export DOTNET_ROOT PATH="$DOTNET_ROOT:$PATH"
    log "Installing .NET SDK $SDK_VERSION into $DOTNET_ROOT"
    curl -sSL https://dot.net/v1/dotnet-install.sh -o "$WORK_DIR/dotnet-install.sh"
    bash "$WORK_DIR/dotnet-install.sh" --version "$SDK_VERSION" --install-dir "$DOTNET_ROOT"
  fi

  # The repo multi-targets (TargetFrameworks), and publish needs exactly one; default to the last listed.
  PROJECT="$REPO_ROOT/tools/PerfTester/PerfTester.csproj"
  TFM="${TARGET_FRAMEWORK:-$(dotnet msbuild "$PROJECT" -getProperty:TargetFrameworks -nologo | tr ';' '\n' | sed '/^[[:space:]]*$/d' | tail -n 1 | tr -d '[:space:]')}"
  log "Publishing PerfTester (Release, $TFM) to $BIN_DIR"
  dotnet publish "$PROJECT" -c Release -f "$TFM" -o "$BIN_DIR" -nologo -v q
fi

HARNESS="$BIN_DIR/Microsoft.Health.Internal.Fhir.PerfTester"
[[ -x "$HARNESS" ]] || { echo "Harness not found at $HARNESS; run without SKIP_BUILD." >&2; exit 1; }

# 512 concurrent connections plus retries need far more than the default 1024 descriptors.
ulimit -n 65536 2>/dev/null || ulimit -n "$(ulimit -Hn)" || true
log "Open file limit: $(ulimit -n); CPUs: $(nproc); host: $(hostname)"

auth_args=(--auth "$AUTH_MODE")
[[ -n "${AUTH_SCOPE:-}" ]] && auth_args+=(--scope "$AUTH_SCOPE")

SAMPLE_FROM="${SAMPLE_FROM:-${BASELINE_URL:-${SHARDED_URL:-}}}"
if [[ "${RESAMPLE:-0}" == "1" || ( ! -f "$SAMPLES" && "$SAMPLES" != http* ) ]]; then
  [[ -n "$SAMPLE_FROM" ]] || { echo "No samples at $SAMPLES; set SAMPLE_FROM, BASELINE_URL or SHARDED_URL." >&2; exit 1; }
  log "Sampling $SAMPLE_FROM into $SAMPLES"
  "$HARNESS" shard-sample --endpoint "$SAMPLE_FROM" --out "$SAMPLES" \
    --patients "${SAMPLE_PATIENTS:-2000}" --shard-count "${SHARD_COUNT:-10}" "${auth_args[@]}"
fi

cross_args=()
[[ -n "${CROSS_PATIENT_SAMPLES:-}" ]] && cross_args+=(--cross-patient-samples "$CROSS_PATIENT_SAMPLES")

# Run the diff first: the sweeps write tagged resources, and the diff compares untouched data.
DEFAULT_DIFF=0
[[ -n "${SHARDED_URL:-}" && -n "${BASELINE_URL:-}" ]] && DEFAULT_DIFF=1
if [[ "${DIFF:-$DEFAULT_DIFF}" == "1" ]]; then
  [[ -n "${SHARDED_URL:-}" && -n "${BASELINE_URL:-}" ]] || { echo "DIFF=1 needs SHARDED_URL and BASELINE_URL." >&2; exit 1; }
  DIFF_OUT="$WORK_DIR/diff/$(date -u +%Y%m%d-%H%M%S)"
  log "Running shard-diff into $DIFF_OUT"
  # shellcheck disable=SC2086
  if "$HARNESS" shard-diff --baseline "$BASELINE_URL" --sharded "$SHARDED_URL" --samples "$SAMPLES" \
      --out "$DIFF_OUT" --shard-count "${SHARD_COUNT:-10}" "${cross_args[@]}" "${auth_args[@]}" ${DIFF_ARGS:-}; then
    log "shard-diff PASS; report at $DIFF_OUT/diff-report.md"
  else
    log "shard-diff did not pass (exit $?); see $DIFF_OUT/diff-report.md. Continuing with the sweeps."
  fi
fi

sweep_args=(--samples "$SAMPLES" --out "$WORK_DIR/results" "${cross_args[@]}")
[[ -n "${CONFIG:-}" ]] && sweep_args+=(--config "$CONFIG")
[[ -n "${SHARDED_URL:-}" ]] && sweep_args+=(--sharded "$SHARDED_URL")
[[ -n "${BASELINE_URL:-}" ]] && sweep_args+=(--baseline "$BASELINE_URL")
[[ -n "${ONLY:-}" ]] && sweep_args+=(--only "$ONLY")
[[ -n "${PROFILE:-}" ]] && sweep_args+=(--profile "$PROFILE")
[[ -n "${STEPS:-}" ]] && sweep_args+=(--steps "$STEPS")
[[ -n "${WARMUP:-}" ]] && sweep_args+=(--warmup "$WARMUP")
[[ -n "${DURATION:-}" ]] && sweep_args+=(--duration "$DURATION")
[[ -n "${COOLDOWN:-}" ]] && sweep_args+=(--cooldown "$COOLDOWN")
[[ -n "${FRACTIONS:-}" ]] && sweep_args+=(--cross-shard-fractions "$FRACTIONS")
[[ -n "${SHARD_COUNT:-}" ]] && sweep_args+=(--shard-count "$SHARD_COUNT")
[[ -n "${SEED:-}" ]] && sweep_args+=(--seed "$SEED")

log "Running shard-sweep ${sweep_args[*]} $*"
# Load-VM CPU and memory every 15 s, to show the harness itself is not the bottleneck.
VMSTAT_PID=""
if command -v vmstat >/dev/null 2>&1; then
  VMSTAT_LOG="$WORK_DIR/logs/vmstat-$(date -u +%Y%m%d-%H%M%S).log"
  vmstat -t -w 15 > "$VMSTAT_LOG" &
  VMSTAT_PID=$!
  trap '[[ -n "$VMSTAT_PID" ]] && kill "$VMSTAT_PID" 2>/dev/null || true' EXIT
fi
SWEEP_STATUS=0
"$HARNESS" shard-sweep "${sweep_args[@]}" "${auth_args[@]}" "$@" || SWEEP_STATUS=$?
[[ -n "$VMSTAT_PID" ]] && kill "$VMSTAT_PID" 2>/dev/null || true
VMSTAT_PID=""
RUN_DIR="$(ls -1dt "$WORK_DIR/results"/*/ 2>/dev/null | head -n 1)"
RUN_DIR="${RUN_DIR%/}"
if [[ -n "${METRICS_RESOURCES:-}" && -n "$RUN_DIR" ]]; then
  [[ -n "${VMSTAT_LOG:-}" ]] && cp "$VMSTAT_LOG" "$RUN_DIR/"
  log "Capturing server metrics into $RUN_DIR/server-metrics"
  python3 "$SCRIPT_DIR/capture-metrics.py" "$RUN_DIR" --resources "$METRICS_RESOURCES" \
    || log "capture-metrics failed (exit $?); rerun it before the resources are deleted."
  cp "$LOG" "$RUN_DIR/"
else
  log "Server metrics: python3 $SCRIPT_DIR/capture-metrics.py <run-dir> --resources server-resources.json"
fi
log "Done (shard-sweep exit $SWEEP_STATUS). Results under ${RUN_DIR:-$WORK_DIR/results}; log at $LOG"
exit "$SWEEP_STATUS"
