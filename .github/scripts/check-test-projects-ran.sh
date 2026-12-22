#!/usr/bin/env bash
# Fails when a test project left no results behind, so a project that no CI job runs turns the
# run red instead of dropping out unnoticed. Also fails when a project ran that belongs to the
# other job.
#
# Reads what ran (the trx files) and what exists (the tracked project files), so there is no list
# to maintain. A test project is every .csproj under tests/, and any other one that references
# Microsoft.NET.Test.Sdk or MSTest.Sdk. It ran when a trx names a test from its bin folder, which
# is why each test project needs a folder of its own.
#
# Usage: check-test-projects-ran.sh <results directory> --only <csproj>
#        check-test-projects-ran.sh <results directory> --all-except <csproj>
# Run from the repository root, with the .csproj path relative to it.
set -euo pipefail

results=$1
mode=$2
project=$3

# grep exits 1 when nothing matches and with 2 or more on an error. Only an error may stop the
# script; without this, an unreadable file would look like one without matches.
search() { "$@" || [ "$?" -eq 1 ]; }

if ! git ls-files --error-unmatch -- "$project" >/dev/null 2>&1; then
  echo "::error::$project is not in the repository. Correct the path in the workflow."
  exit 1
fi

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
  --only) expected=$project ;;
  --all-except) expected=$(grep -vxF -- "$project" <<<"$all") ;;
  *) echo "::error::Unknown mode $mode"; exit 1 ;;
esac

# The trx holds each test's assembly as a full path in lower case. Matching from the repository
# root keeps samples/x/tests/A from counting as tests/A.
root=$(git rev-parse --show-toplevel | tr '[:upper:]' '[:lower:]')
ran=$(search grep -rhoiE --include='*.trx' 'storage="[^"]+"' "$results")
ran=$(tr '[:upper:]' '[:lower:]' <<<"$ran" | sort -u)

count=0
missing=0
unexpected=$ran
while IFS= read -r csproj; do
  count=$((count + 1))
  folder=$(dirname "$csproj" | tr '[:upper:]' '[:lower:]')
  output="storage=\"$root/$folder/bin/"
  if ! grep -qF -- "$output" <<<"$ran"; then
    echo "::error::$csproj ran no tests in this job. Add it to src/NimBus.slnx, or run it in a job of its own."
    missing=$((missing + 1))
  fi
  unexpected=$(search grep -vF -- "$output" <<<"$unexpected")
done <<<"$expected"

if [ -n "$unexpected" ]; then
  echo "::error::Tests ran here that belong to another job: $unexpected"
fi

echo "Test projects expected here: $count, without results: $missing"
[ "$missing" -eq 0 ] && [ -z "$unexpected" ]
