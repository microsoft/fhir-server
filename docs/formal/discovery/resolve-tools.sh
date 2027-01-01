#!/usr/bin/env bash
# Resolves JAVA and TLA2TOOLS for the docs/formal/discovery TLC suites.
# Honors pre-set JAVA and TLA2TOOLS environment variables; otherwise uses
# `java` from PATH and downloads pinned tla2tools.jar v1.8.0 into .tools/.

_DISCOVERY_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
_TLA_VERSION="v1.8.0"
_TLA_URL="https://github.com/tlaplus/tlaplus/releases/download/${_TLA_VERSION}/tla2tools.jar"
_TLA_SHA256="d15655eeaff4b3f7b3d65c46b838bc0f35d131b2ef4b1e473689b62c98d4726f"

if [[ -z "${JAVA:-}" ]]; then
  if command -v java >/dev/null 2>&1; then
    JAVA="$(command -v java)"
  else
    echo "ERROR: java not found on PATH. Install JDK 17+ or set JAVA=/path/to/java." >&2
    return 2 2>/dev/null || exit 2
  fi
fi

if [[ ! -x "$JAVA" ]]; then
  echo "ERROR: JAVA is not executable: $JAVA" >&2
  return 2 2>/dev/null || exit 2
fi

if [[ -z "${TLA2TOOLS:-}" ]]; then
  TLA2TOOLS="${_DISCOVERY_ROOT}/.tools/tla2tools.jar"
  if [[ ! -f "$TLA2TOOLS" ]]; then
    mkdir -p "${_DISCOVERY_ROOT}/.tools"
    echo "Downloading tla2tools.jar ${_TLA_VERSION}..." >&2
    curl -fsSL "$_TLA_URL" -o "$TLA2TOOLS"
  fi
  if command -v sha256sum >/dev/null 2>&1; then
    _actual_sha="$(sha256sum "$TLA2TOOLS" | awk '{print $1}')"
  elif command -v shasum >/dev/null 2>&1; then
    _actual_sha="$(shasum -a 256 "$TLA2TOOLS" | awk '{print $1}')"
  else
    echo "ERROR: neither sha256sum nor shasum found to verify tla2tools.jar" >&2
    return 2 2>/dev/null || exit 2
  fi
  if [[ "$_actual_sha" != "$_TLA_SHA256" ]]; then
    echo "ERROR: tla2tools.jar checksum mismatch: got $_actual_sha, expected $_TLA_SHA256" >&2
    rm -f "$TLA2TOOLS"
    return 2 2>/dev/null || exit 2
  fi
fi

if [[ ! -f "$TLA2TOOLS" ]]; then
  echo "ERROR: TLA2TOOLS not found: $TLA2TOOLS" >&2
  return 2 2>/dev/null || exit 2
fi

export JAVA TLA2TOOLS
