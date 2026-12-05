#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$SCRIPT_DIR"

# Run the baseline faithful check first, which also ensures tla2tools.jar and translation exist.
"$SCRIPT_DIR/run.sh"

IMAGE="${TLA_DOCKER_IMAGE:-eclipse-temurin:21-jre}"
TLA_JAR="$SCRIPT_DIR/tla2tools.jar"
WORKERS="${TLC_WORKERS:-2}"

run_mutation() {
    local name="$1"
    local expected_inv="$2"
    local bug_flag="$3"

    local cfg_file="$SCRIPT_DIR/generated/${name}.cfg"
    local log_file="$SCRIPT_DIR/generated/${name}.out"

    local b1=FALSE b2=FALSE b3=FALSE b4=FALSE b5=FALSE b6=FALSE b7=FALSE
    local invs="$4"
    case "$bug_flag" in
        BugPublishBucketsBeforeUrls) b1=TRUE ;;
        BugPublishUrlsBeforeResolutions) b2=TRUE ;;
        BugDeleteUrlBeforeBuckets) b3=TRUE ;;
        BugMutateOnFailedApply) b4=TRUE ;;
        BugNoCompositeStaging) b5=TRUE ;;
        BugNoDuplicateUrlGuard) b6=TRUE ;;
        BugLeakSessionUrlDuringApply) b7=TRUE ;;
        *) echo "Unknown bug flag: $bug_flag" >&2; exit 1 ;;
    esac

    cat > "$cfg_file" <<EOF
SPECIFICATION Spec
CONSTANTS
    BugPublishBucketsBeforeUrls = $b1
    BugPublishUrlsBeforeResolutions = $b2
    BugDeleteUrlBeforeBuckets = $b3
    BugMutateOnFailedApply = $b4
    BugNoCompositeStaging = $b5
    BugNoDuplicateUrlGuard = $b6
    BugLeakSessionUrlDuringApply = $b7
INVARIANTS
    $invs
EOF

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
        docker run --rm -u "$(id -u):$(id -g)" \
            -v "$SCRIPT_DIR:/spec" \
            -w /spec/generated \
            "$IMAGE" \
            java -XX:+UseParallelGC -cp /spec/tla2tools.jar tlc2.TLC \
            -workers "$WORKERS" \
            -deadlock \
            -metadir "/spec/states/${name}" \
            -config "${name}.cfg" \
            SearchParameterPublish.tla > "$log_file" 2>&1
        rc=$?
    fi
    set -e

    if [[ $rc -eq 0 ]]; then
        echo "FAIL [mutation:$name]: expected violation of $expected_inv, but TLC passed!" >&2
        exit 1
    fi

    if ! grep -q "Invariant $expected_inv is violated" "$log_file"; then
        echo "FAIL [mutation:$name]: expected violation of $expected_inv, got:" >&2
        grep -E 'Error:|violated' "$log_file" >&2 || cat "$log_file" >&2
        exit 1
    fi

    echo "PASS [mutation:$name]: violated $expected_inv as expected"
}

ALL_INVS="TypeOK
    NoDanglingBucketReference
    NoUnresolvedCompositePublished
    NoUnpublishedProfileMutation
    NoUnpublishedSessionLeak
    ReaderNeverSeesUnresolved
    NoDuplicateStoredUrlAccepted
    CompositeResolvedAfterLoad"

echo ""
echo "=== Verifying mutation controls (every invariant must fail on a broken variant) ==="
run_mutation "mut_buckets_before_urls" "NoDanglingBucketReference" "BugPublishBucketsBeforeUrls" "$ALL_INVS"
run_mutation "mut_urls_before_resolutions" "NoUnresolvedCompositePublished" "BugPublishUrlsBeforeResolutions" "$ALL_INVS"
run_mutation "mut_reader_sees_unresolved" "ReaderNeverSeesUnresolved" "BugPublishUrlsBeforeResolutions" "TypeOK
    ReaderNeverSeesUnresolved"
run_mutation "mut_delete_url_before_buckets" "NoDanglingBucketReference" "BugDeleteUrlBeforeBuckets" "$ALL_INVS"
run_mutation "mut_mutate_on_failed_apply" "NoUnpublishedProfileMutation" "BugMutateOnFailedApply" "$ALL_INVS"
run_mutation "mut_leak_session_during_apply" "NoUnpublishedSessionLeak" "BugLeakSessionUrlDuringApply" "$ALL_INVS"
run_mutation "mut_no_composite_staging" "CompositeResolvedAfterLoad" "BugNoCompositeStaging" "$ALL_INVS"
run_mutation "mut_no_duplicate_url_guard" "NoDuplicateStoredUrlAccepted" "BugNoDuplicateUrlGuard" "$ALL_INVS"
echo "All 8 mutation controls caught every target invariant!"
