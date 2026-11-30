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
#   STEPS, WARMUP, DURATION, COOLDOWN, FRACTIONS, SHARD_COUNT, SEED, ONLY
#                               Override the config (e.g. STEPS=32,64 DURATION=120 FRACTIONS=0,0.2).
#   WORK_DIR                    Build output, samples, results and logs (default: ~/shard-load).
#   SKIP_BUILD=1                Reuse the last published build.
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
export DOTNET_ROOT="${DOTNET_ROOT:-$HOME/.dotnet}"
export PATH="$DOTNET_ROOT:$PATH"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

if [[ "${SKIP_BUILD:-0}" != "1" ]]; then
  if ! dotnet --list-sdks 2>/dev/null | grep -q "^$SDK_VERSION "; then
    log "Installing .NET SDK $SDK_VERSION into $DOTNET_ROOT"
    curl -sSL https://dot.net/v1/dotnet-install.sh -o "$WORK_DIR/dotnet-install.sh"
    bash "$WORK_DIR/dotnet-install.sh" --version "$SDK_VERSION" --install-dir "$DOTNET_ROOT"
  fi

  log "Publishing PerfTester (Release) to $BIN_DIR"
  dotnet publish "$REPO_ROOT/tools/PerfTester/PerfTester.csproj" -c Release -o "$BIN_DIR" -nologo -v q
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

sweep_args=(--samples "$SAMPLES" --out "$WORK_DIR/results")
[[ -n "${CONFIG:-}" ]] && sweep_args+=(--config "$CONFIG")
[[ -n "${SHARDED_URL:-}" ]] && sweep_args+=(--sharded "$SHARDED_URL")
[[ -n "${BASELINE_URL:-}" ]] && sweep_args+=(--baseline "$BASELINE_URL")
[[ -n "${ONLY:-}" ]] && sweep_args+=(--only "$ONLY")
[[ -n "${STEPS:-}" ]] && sweep_args+=(--steps "$STEPS")
[[ -n "${WARMUP:-}" ]] && sweep_args+=(--warmup "$WARMUP")
[[ -n "${DURATION:-}" ]] && sweep_args+=(--duration "$DURATION")
[[ -n "${COOLDOWN:-}" ]] && sweep_args+=(--cooldown "$COOLDOWN")
[[ -n "${FRACTIONS:-}" ]] && sweep_args+=(--cross-shard-fractions "$FRACTIONS")
[[ -n "${SHARD_COUNT:-}" ]] && sweep_args+=(--shard-count "$SHARD_COUNT")
[[ -n "${SEED:-}" ]] && sweep_args+=(--seed "$SEED")

log "Running shard-sweep ${sweep_args[*]} $*"
"$HARNESS" shard-sweep "${sweep_args[@]}" "${auth_args[@]}" "$@"
log "Done. Results under $WORK_DIR/results; log at $LOG"
