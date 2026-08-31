#!/usr/bin/env bash
set -euo pipefail

project_path="${1:-LightlessSync/LightlessSync.csproj}"
channel="${2:-}"
increment="${3:-automatic}"
version_override="${4:-}"
output_path="${5:-${GITHUB_OUTPUT:-}}"

fail() {
  echo "$1" >&2
  exit 1
}

normalize_component() {
  local value="$1"
  local name="$2"
  local destination="$3"

  while [[ ${#value} -gt 1 && ${value:0:1} == 0 ]]; do
    value=${value:1}
  done

  if (( ${#value} > 5 )) || (( ${#value} == 5 && 10#$value > 65534 )); then
    fail "version component '$name' must be between 0 and 65534"
  fi

  printf -v "$destination" '%d' "$((10#$value))"
}

parse_version() {
  local value="$1"

  if [[ ! "$value" =~ ^([0-9]+)\.([0-9]+)\.([0-9]+)\.([0-9]+)$ ]]; then
    fail "'$value' is not a valid X.X.X.X assembly version"
  fi

  local components=(
    "${BASH_REMATCH[1]}"
    "${BASH_REMATCH[2]}"
    "${BASH_REMATCH[3]}"
    "${BASH_REMATCH[4]}"
  )

  normalize_component "${components[0]}" major version_major
  normalize_component "${components[1]}" minor version_minor
  normalize_component "${components[2]}" patch version_patch
  normalize_component "${components[3]}" testing version_testing
}

[[ -f "$project_path" ]] || fail "project file '$project_path' does not exist"
[[ "$channel" == release || "$channel" == testing ]] || fail "release channel must be 'release' or 'testing'"

case "$increment" in
  automatic|none|major|minor|patch|testing) ;;
  *) fail "version increment '$increment' is not supported" ;;
esac

version_element=$(grep -m1 -oE '<Version>[^<]+</Version>' "$project_path") ||
  fail "project does not define a Version property"
base_version=${version_element#<Version>}
base_version=${base_version%</Version>}
parse_version "$base_version"

base_major=$version_major
base_minor=$version_minor
base_patch=$version_patch
base_testing=$version_testing

selected_increment=$increment
if [[ "$selected_increment" == automatic ]]; then
  if [[ "$channel" == release ]]; then
    selected_increment=patch
  else
    selected_increment=testing
  fi
fi

if [[ -n "$version_override" ]]; then
  parse_version "$version_override"
  selected_increment=override
else
  version_major=$base_major
  version_minor=$base_minor
  version_patch=$base_patch
  version_testing=$base_testing

  case "$selected_increment" in
    major)
      ((version_major += 1))
      version_minor=0
      version_patch=0
      version_testing=0
      ;;
    minor)
      ((version_minor += 1))
      version_patch=0
      version_testing=0
      ;;
    patch)
      ((version_patch += 1))
      version_testing=0
      ;;
    testing)
      run_number=${GITHUB_RUN_NUMBER:-}
      [[ "$run_number" =~ ^[0-9]+$ ]] ||
        fail "GITHUB_RUN_NUMBER must be a positive integer when the testing component is selected"
      normalize_component "$run_number" GITHUB_RUN_NUMBER run_number
      (( run_number >= 1 )) ||
        fail "GITHUB_RUN_NUMBER must be a positive integer when the testing component is selected"
      version_testing=$((base_testing + 1))
      if (( run_number > version_testing )); then
        version_testing=$run_number
      fi
      ;;
  esac
fi

normalize_component "$version_major" major version_major
normalize_component "$version_minor" minor version_minor
normalize_component "$version_patch" patch version_patch
normalize_component "$version_testing" testing version_testing
resolved_version="$version_major.$version_minor.$version_patch.$version_testing"

if [[ "$channel" == release && "$resolved_version" != "$base_version" ]]; then
  sed -i -E "0,/<Version>[^<]*<\/Version>/s//<Version>$resolved_version<\/Version>/" "$project_path"
  grep -Fq "<Version>$resolved_version</Version>" "$project_path" ||
    fail "failed to update the project version"
fi

if [[ -n "$output_path" ]]; then
  {
    echo "base_version=$base_version"
    echo "build_version=$resolved_version"
    echo "increment=$selected_increment"
    echo "version=$resolved_version"
  } >> "$output_path"
fi

echo "Resolved $channel version $resolved_version from $base_version using $selected_increment"
