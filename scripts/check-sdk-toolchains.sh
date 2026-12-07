#!/usr/bin/env bash
set -euo pipefail

parse_tool_version() {
  local tool="$1" line version
  while IFS= read -r line; do
    case "$tool:$line" in
      java:openjdk\ version\ \"*|java:java\ version\ \"*) version="${line#*\"}" ;;
      javac:javac\ *) version="${line#javac }" ;;
      go:go\ version\ go*) version="${line#go version go}" ;;
      rustc:rustc\ *|cargo:cargo\ *) version="${line#* }" ;;
      python:Python\ *|python3:Python\ *) version="${line#Python }" ;;
      *) continue ;;
    esac
    if [[ "$version" =~ ^([0-9]+)(\.([0-9]+))?($|[.\"+[:space:]-]) ]]; then
      printf '%s %s\n' "${BASH_REMATCH[1]}" "${BASH_REMATCH[3]:-0}"
      return
    fi
  done
  return 1
}

emit_failure() {
  local message="$1"
  if [[ "${TOOL_CHECK_OPTIONAL:-0}" == "1" ]]; then
    printf '%s\n' "$message" >&2
  else
    echo "::error::$message"
  fi
}

require_version() {
  local tool="$1" minimum_major="$2" minimum_minor="$3" output parsed major minor
  shift 3
  if ! command -v "$tool" >/dev/null 2>&1; then
    emit_failure "Install $tool $minimum_major.$minimum_minor or newer and put it on the runner PATH."
    return 1
  fi
  if ! output="$("$tool" "$@" 2>&1)" || ! parsed="$(parse_tool_version "$tool" <<< "$output")"; then
    emit_failure "Could not determine $tool version from $output"
    return 1
  fi
  read -r major minor <<< "$parsed"
  if (( major < minimum_major || (major == minimum_major && minor < minimum_minor) )); then
    emit_failure "$tool $minimum_major.$minimum_minor or newer is required. Found $output"
    return 1
  fi
  printf '%s\n' "$output"
}

if [[ "${1:-}" == --self-test ]]; then
  notice='Picked up JAVA_TOOL_OPTIONS: -Xmx2g'
  [[ "$(parse_tool_version java <<< "$notice"$'\nopenjdk version "21.0.8"')" == '21 0' ]]
  [[ "$(parse_tool_version javac <<< "$notice"$'\njavac 21')" == '21 0' ]]
  [[ "$(parse_tool_version go <<< "$notice"$'\ngo version go1.23.0 linux/amd64')" == '1 23' ]]
  [[ "$(parse_tool_version rustc <<< 'rustc 1.85.1 (4eb161250 2025-03-15)')" == '1 85' ]]
  [[ "$(parse_tool_version python3 <<< 'Python 3.12.3')" == '3 12' ]]
  ! parse_tool_version java <<< "$notice"
  if optional_out="$(TOOL_CHECK_OPTIONAL=1 require_version missing_tool_xyz 1 0 --version 2>&1)"; then
    exit 1
  fi
  [[ "$optional_out" != *"::error::"* ]]
  exit
fi

if [[ "${1:-}" == --tool ]]; then
  case "${2:-}" in
    python)
      require_version "${3:-python3}" 3 10 --version
      ;;
    go)
      require_version go 1 22 version
      ;;
    rust)
      require_version cargo 1 75 --version
      require_version rustc 1 75 --version
      ;;
    java)
      require_version javac 21 0 -version
      require_version java 21 0 -version
      ;;
    *)
      echo "Usage: $0 --tool <python|go|rust|java> [python-command]" >&2
      exit 2
      ;;
  esac
  exit
fi

require_version "${1:-python3}" 3 10 --version
require_version go 1 22 version
require_version cargo 1 75 --version
require_version rustc 1 75 --version
require_version javac 21 0 -version
require_version java 21 0 -version
