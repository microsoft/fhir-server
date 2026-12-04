#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$SCRIPT_DIR"

IMAGE="${TLA_DOCKER_IMAGE:-eclipse-temurin:21-jre}"
TLA_VERSION="1.7.4"
TLA_JAR="$SCRIPT_DIR/tla2tools.jar"
TLA_URL="https://github.com/tlaplus/tlaplus/releases/download/v${TLA_VERSION}/tla2tools.jar"
TLA_SHA256="936a262061c914694dfd669a543be24573c45d5aa0ff20a8b96b23d01e050e88"
WORKERS="${TLC_WORKERS:-2}"

sha256_file() {
    if command -v sha256sum >/dev/null 2>&1; then
        sha256sum "$1" | awk '{print $1}'
    else
        shasum -a 256 "$1" | awk '{print $1}'
    fi
}

ensure_jar() {
    if [[ ! -f "$TLA_JAR" ]]; then
        curl -fSL "$TLA_URL" -o "$TLA_JAR.tmp"
        local downloaded
        downloaded="$(sha256_file "$TLA_JAR.tmp")"
        if [[ "$downloaded" != "$TLA_SHA256" ]]; then
            rm -f "$TLA_JAR.tmp"
            echo "ERROR: downloaded tla2tools.jar checksum mismatch (got $downloaded, expected $TLA_SHA256)" >&2
            exit 1
        fi
        mv "$TLA_JAR.tmp" "$TLA_JAR"
    fi
    local actual
    actual="$(sha256_file "$TLA_JAR")"
    if [[ "$actual" != "$TLA_SHA256" ]]; then
        echo "ERROR: tla2tools.jar checksum mismatch (got $actual, expected $TLA_SHA256)" >&2
        exit 1
    fi
}

run_java() {
    if command -v java >/dev/null 2>&1; then
        java "$@"
    else
        docker run --rm -u "$(id -u):$(id -g)" \
            -v "$SCRIPT_DIR:/spec" \
            -w /spec/generated \
            "$IMAGE" \
            java "$@"
    fi
}

translate() {
    mkdir -p "$SCRIPT_DIR/generated" "$SCRIPT_DIR/states"
    cp "$SCRIPT_DIR/SearchParameterPublish.tla" "$SCRIPT_DIR/generated/SearchParameterPublish.tla"
    if command -v java >/dev/null 2>&1; then
        (cd "$SCRIPT_DIR/generated" && java -cp "$TLA_JAR" pcal.trans -nocfg SearchParameterPublish.tla >/dev/null)
    else
        run_java -cp /spec/tla2tools.jar pcal.trans -nocfg SearchParameterPublish.tla >/dev/null
    fi
}

run_tlc() {
    local name="$1"
    local cfg_body="$2"

    local cfg_file="$SCRIPT_DIR/generated/${name}.cfg"
    local log_file="$SCRIPT_DIR/generated/${name}.out"
    printf '%s\n' "$cfg_body" > "$cfg_file"

    rm -rf "$SCRIPT_DIR/states/${name}"
    set +e
    if command -v java >/dev/null 2>&1; then
        (cd "$SCRIPT_DIR/generated" && java -XX:+UseParallelGC -cp "$TLA_JAR" tlc2.TLC \
            -workers "$WORKERS" \
            -deadlock \
            -metadir "$SCRIPT_DIR/states/${name}" \
            -config "${name}.cfg" \
            SearchParameterPublish.tla) > "$log_file" 2>&1
        rc=$?
    else
        run_java -XX:+UseParallelGC -cp /spec/tla2tools.jar tlc2.TLC \
            -workers "$WORKERS" \
            -deadlock \
            -metadir "/spec/states/${name}" \
            -config "${name}.cfg" \
            SearchParameterPublish.tla > "$log_file" 2>&1
        rc=$?
    fi
    set -e

    local stats
    stats="$(grep -E 'states generated|Error:|violated' "$log_file" | head -n 5 || true)"
    if [[ $rc -ne 0 ]]; then
        echo "FAIL [$name]: expected PASS, got exit code $rc"
        echo "$stats"
        cat "$log_file"
        return 1
    fi
    echo "PASS [$name]: $stats"
}

ensure_jar
translate

run_tlc "faithful" "SPECIFICATION Spec
CONSTANTS
    BugPublishBucketsBeforeUrls = FALSE
    BugPublishUrlsBeforeResolutions = FALSE
    BugDeleteUrlBeforeBuckets = FALSE
    BugMutateOnFailedApply = FALSE
    BugNoCompositeStaging = FALSE
    BugNoDuplicateUrlGuard = FALSE
    BugLeakSessionUrlDuringApply = FALSE
INVARIANTS
    TypeOK
    NoDanglingBucketReference
    NoUnresolvedCompositePublished
    NoUnpublishedProfileMutation
    NoUnpublishedSessionLeak
    ReaderNeverSeesUnresolved
    NoDuplicateStoredUrlAccepted
    CompositeResolvedAfterLoad"
