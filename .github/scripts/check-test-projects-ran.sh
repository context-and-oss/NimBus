#!/usr/bin/env bash
# Fails when an assigned test project left no TRX storage entry behind, or when a project ran
# that belongs to another job. Paired with check-trx-gates.py, which enforces at least one
# executed test per assigned project and rejects unapproved skips.
#
# Usage: check-test-projects-ran.sh <results directory> --group <job>
# Run from the repository root.
set -euo pipefail

if [ "$#" -ne 3 ] || [ "$2" != "--group" ]; then
  echo "Usage: $0 <results directory> --group <job>" >&2
  exit 2
fi

results=$1
job=$3

# grep exits 1 when nothing matches and with 2 or more on an error. Only an error may stop the
# script; without this, an unreadable file would look like one without matches.
search() { "$@" || [ "$?" -eq 1 ]; }

expected=$(.github/scripts/test-groups.sh list "$job")
if [ -z "$expected" ]; then
  echo "::error::Expected test project list is empty for group '$job'."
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
