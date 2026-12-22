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

if ! git ls-files --error-unmatch -- "$project" >/dev/null 2>&1; then
  echo "::error::$project is not in the repository. Correct the path in the workflow."
  exit 1
fi

all=$({
  git ls-files 'tests/*.csproj'
  git grep -lE 'Microsoft\.NET\.Test\.Sdk|MSTest\.Sdk' -- '*.csproj'
} | sort -u)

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

# The trx holds each test's assembly path in lower case.
ran=$(grep -rhoiE --include='*.trx' 'storage="[^"]+"' "$results" | tr '[:upper:]' '[:lower:]' | sort -u || true)

count=0
missing=0
unexpected=$ran
while IFS= read -r csproj; do
  count=$((count + 1))
  folder=$(dirname "$csproj" | tr '[:upper:]' '[:lower:]')
  if ! grep -qF -- "/$folder/bin/" <<<"$ran"; then
    echo "::error::$csproj ran no tests in this job. Add it to src/NimBus.slnx, or run it in a job of its own."
    missing=$((missing + 1))
  fi
  unexpected=$(grep -vF -- "/$folder/bin/" <<<"$unexpected" || true)
done <<<"$expected"

if [ -n "$unexpected" ]; then
  echo "::error::Tests ran here that belong to another job: $unexpected"
fi

echo "Test projects expected here: $count, without results: $missing"
[ "$missing" -eq 0 ] && [ -z "$unexpected" ]
