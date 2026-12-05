#!/usr/bin/env bash
# Compiles and lints every NimBus Bicep template and compiles every sample .bicepparam file.
# deploy/bicep/bicepconfig.json sets the linter rules to error; compiler warnings (BCPxxx)
# fail the run too. Info-level diagnostics are reported but do not fail it.
#
# Usage: .github/scripts/validate-bicep.sh [path-to-bicep-cli]   (default: bicep on PATH)
set -uo pipefail

bicep="${1:-bicep}"
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$root/deploy/bicep" || exit 1
shopt -s globstar nullglob

log="$(mktemp)"
trap 'rm -f "$log"' EXIT
failed=0

run() {
  echo "::group::$*"
  if ! "$bicep" "$@" >/dev/null 2>"$log"; then failed=1; fi
  cat "$log"
  if grep -Eq ': (Warning|Error) ' "$log"; then failed=1; fi
  echo "::endgroup::"
}

"$bicep" --version
for template in *.bicep; do run build "$template" --stdout; done
for template in **/*.bicep; do run lint "$template"; done
for parameters in parameters/*.bicepparam; do run build-params "$parameters" --stdout; done

if [ "$failed" != "0" ]; then
  echo "::error::Bicep build or lint reported warnings or errors."
  exit 1
fi
echo "Bicep templates and parameter files are clean."
