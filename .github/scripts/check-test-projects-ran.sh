#!/usr/bin/env bash
# Fails when a test project left no results behind, so a project that no CI job runs turns the
# run red instead of dropping out unnoticed. Also fails when a project ran that belongs to
# another job.
#
# Reads what ran (the trx files) and what is expected (a group from .github/test-groups.conf,
# or explicit project paths), matching from the repository root so each test project needs a
# folder of its own.
#
# Usage: check-test-projects-ran.sh <results directory> --group <job>
#        check-test-projects-ran.sh <results directory> --only <csproj...>
#        check-test-projects-ran.sh <results directory> --all-except <csproj...>
# Run from the repository root, with .csproj paths relative to it.
set -euo pipefail

results=$1
mode=$2
shift 2

# grep exits 1 when nothing matches and with 2 or more on an error. Only an error may stop the
# script; without this, an unreadable file would look like one without matches.
search() { "$@" || [ "$?" -eq 1 ]; }

in_tests=$(git ls-files 'tests/*.csproj')
with_sdk=$(search git grep -lE 'Microsoft\.NET\.Test\.Sdk|MSTest\.Sdk' -- '*.csproj')
all=$(printf '%s\n' "$in_tests" "$with_sdk" | sed '/^$/d' | sort -u)

shared=$(awk '{ folder = tolower($0); sub(/\/[^\/]*$/, "", folder) }
  folder in first { print first[folder] " and " $0; next }
  { first[folder] = $0 }' <<<"$all")
if [ -n "$shared" ]; then
  while IFS= read -r pair; do
    echo "::error::$pair are in the same folder, so their results cannot be told apart. Give each test project its own folder."
  done <<<"$shared"
  exit 1
fi

case "$mode" in
  --group)
    [ "$#" -eq 1 ] || { echo "::error::--group requires exactly one job name."; exit 2; }
    expected=$(.github/scripts/test-groups.sh list "$1")
    ;;
  --only)
    [ "$#" -ge 1 ] || { echo "::error::--only requires at least one project path."; exit 2; }
    for project in "$@"; do
      if ! git ls-files --error-unmatch -- "$project" >/dev/null 2>&1; then
        echo "::error::$project is not in the repository. Correct the path in the workflow."
        exit 1
      fi
    done
    expected=$(printf '%s\n' "$@" | sort -u)
    ;;
  --all-except)
    [ "$#" -ge 1 ] || { echo "::error::--all-except requires at least one project path."; exit 2; }
    for project in "$@"; do
      if ! git ls-files --error-unmatch -- "$project" >/dev/null 2>&1; then
        echo "::error::$project is not in the repository. Correct the path in the workflow."
        exit 1
      fi
    done
    excl=$(printf '%s\n' "$@" | sort -u)
    expected=$(comm -23 <(printf '%s\n' "$all") <(printf '%s\n' "$excl"))
    ;;
  *) echo "::error::Unknown mode $mode"; exit 2 ;;
esac

if [ -z "$expected" ]; then
  echo "::error::Expected test project list is empty for mode $mode."
  exit 1
fi

# The trx holds each test's assembly as a full path in lower case. Matching from the repository
# root keeps samples/x/tests/A from counting as tests/A.
root=$(git rev-parse --show-toplevel | tr '[:upper:]' '[:lower:]')
ran=$(search grep -rhoiE --include='*.trx' 'storage="[^"]+"' "$results")
ran=$(tr '[:upper:]' '[:lower:]' <<<"$ran" | sort -u)

count=0
missing=0
unexpected=$ran
while IFS= read -r csproj; do
  [ -z "$csproj" ] && continue
  count=$((count + 1))
  folder=$(dirname "$csproj" | tr '[:upper:]' '[:lower:]')
  output="storage=\"$root/$folder/bin/"
  if ! grep -qF -- "$output" <<<"$ran"; then
    echo "::error::$csproj ran no tests in this job. Add it to src/NimBus.slnx, or run it in its assigned job."
    missing=$((missing + 1))
  fi
  unexpected=$(search grep -vF -- "$output" <<<"$unexpected")
done <<<"$expected"

if [ -n "$unexpected" ]; then
  echo "::error::Tests ran here that belong to another job: $unexpected"
fi

echo "Test projects expected here: $count, without results: $missing"
[ "$missing" -eq 0 ] && [ -z "$unexpected" ]
