#!/usr/bin/env bash
# Runs one test project split in two parallel dotnet test processes (FullyQualifiedName~CLASS
# and its strict boolean complement FullyQualifiedName!~CLASS) into separate result directories.
# Each lane runs against its own cp -a copy of the project's output folder at the same depth
# (bin/Release/<tfm>-split and -rest) so Microsoft.CodeCoverage's in-place static DLL/PDB
# instrumentation cannot race between the two processes.
# Optionally runs a remaining group target (.slnx or .csproj) ahead of either lane
# (--before-split or --before-rest) so at most two dotnet test processes run concurrently on a
# 4-vCPU runner.
#
# Usage: run-split-test.sh <csproj> <split-class-fqn> <results-root> [--before-split <target> | --before-rest <target>]
set -euo pipefail

if [ "$#" -lt 3 ] || [ "$#" -gt 5 ]; then
  echo "Usage: $0 <csproj> <split-class-fqn> <results-root> [--before-split <target> | --before-rest <target>]" >&2
  exit 2
fi

project=$1
split_class=$2
results_root=$3
chain_mode=${4:-}
other_target=${5:-}
step_timeout="${NIMBUS_SPLIT_TEST_TIMEOUT:-10m}"
coverage_settings=".github/coverage.runsettings"

if [ ! -f "$coverage_settings" ]; then
  echo "::error::Missing coverage runsettings file: $coverage_settings" >&2
  exit 1
fi

if [ -n "$chain_mode" ]; then
  if [ "$chain_mode" != "--before-split" ] && [ "$chain_mode" != "--before-rest" ] || [ -z "$other_target" ]; then
    echo "::error::Invalid chaining arguments: $chain_mode $other_target" >&2
    exit 2
  fi
fi

proj_dir=$(dirname "$project")
proj_name=$(basename "$project" .csproj)
release_dir="$proj_dir/bin/Release"
rm -rf "$release_dir"/*-split "$release_dir"/*-rest
mapfile -t tfm_dirs < <(find "$release_dir" -mindepth 1 -maxdepth 1 -type d 2>/dev/null | sort)
if [ "${#tfm_dirs[@]}" -ne 1 ]; then
  echo "::error::Expected one built target-framework folder under $release_dir (found ${#tfm_dirs[@]})." >&2
  exit 1
fi
src_bin="${tfm_dirs[0]}"
tfm=$(basename "$src_bin")
split_bin="$release_dir/${tfm}-split"
rest_bin="$release_dir/${tfm}-rest"

log_dir="${RUNNER_TEMP:-/tmp}/nimbus-split-logs-$$"
mkdir -p "$log_dir" "$results_root/split" "$results_root/rest"
if [ -n "$other_target" ]; then
  mkdir -p "$results_root/other"
fi

tests_started=0
logs_printed=0
print_logs() {
  [ "$tests_started" -eq 0 ] && return
  [ "$logs_printed" -eq 1 ] && return
  logs_printed=1
  local rc_s rc_r rc_o
  rc_s=$(cat "$log_dir/split.rc" 2>/dev/null || echo "running/killed")
  rc_r=$(cat "$log_dir/rest.rc" 2>/dev/null || echo "running/killed")
  echo "::group::Split half (~$split_class, exit $rc_s)"
  cat "$log_dir/split.log" 2>/dev/null || true
  echo "::endgroup::"
  echo "::group::Complement half (!~$split_class, exit $rc_r)"
  cat "$log_dir/rest.log" 2>/dev/null || true
  echo "::endgroup::"
  if [ -n "$other_target" ]; then
    rc_o=$(cat "$log_dir/other.rc" 2>/dev/null || echo "running/killed")
    echo "::group::Remaining group target ($other_target, exit $rc_o)"
    cat "$log_dir/other.log" 2>/dev/null || true
    echo "::endgroup::"
  fi
}

cleanup() {
  print_logs
  rm -rf "$log_dir" "$split_bin" "$rest_bin"
}
trap cleanup EXIT

# Code Coverage statically rewrites .dll/.pdb files in place (*.orig), so each half runs on its
# own copy at the same directory depth to prevent races while keeping relative repo paths intact.
for copy_bin in "$split_bin" "$rest_bin"; do
  if ! cp -a "$src_bin" "$copy_bin" || [ ! -f "$copy_bin/$proj_name.dll" ]; then
    echo "::error::Failed to prepare isolated test output copy $copy_bin from $src_bin (missing $copy_bin/$proj_name.dll)." >&2
    exit 1
  fi
done
tests_started=1

run_test() {
  local rc_file=$1 log_file=$2
  shift 2
  local rc=0
  timeout --kill-after=30s "$step_timeout" "$@" >"$log_file" 2>&1 || rc=$?
  printf '%s\n' "$rc" >"$rc_file"
}

(
  if [ "$chain_mode" = "--before-split" ]; then
    run_test "$log_dir/other.rc" "$log_dir/other.log" \
      dotnet test "$other_target" --no-build --configuration Release --verbosity normal -nr:false \
      --logger trx --results-directory "$results_root/other" \
      --settings "$coverage_settings" \
      --collect "Code Coverage;Format=cobertura"
  fi
  run_test "$log_dir/split.rc" "$log_dir/split.log" \
    dotnet test "$project" --no-build --configuration Release --verbosity normal -nr:false \
    "-p:OutputPath=bin/Release/${tfm}-split/" -p:AppendTargetFrameworkToOutputPath=false \
    --filter "FullyQualifiedName~$split_class" \
    --logger trx --results-directory "$results_root/split" \
    --settings "$coverage_settings" \
    --collect "Code Coverage;Format=cobertura"
) &
pid_lane1=$!

(
  if [ "$chain_mode" = "--before-rest" ]; then
    run_test "$log_dir/other.rc" "$log_dir/other.log" \
      dotnet test "$other_target" --no-build --configuration Release --verbosity normal -nr:false \
      --logger trx --results-directory "$results_root/other" \
      --settings "$coverage_settings" \
      --collect "Code Coverage;Format=cobertura"
  fi
  run_test "$log_dir/rest.rc" "$log_dir/rest.log" \
    dotnet test "$project" --no-build --configuration Release --verbosity normal -nr:false \
    "-p:OutputPath=bin/Release/${tfm}-rest/" -p:AppendTargetFrameworkToOutputPath=false \
    --filter "FullyQualifiedName!~$split_class" \
    --logger trx --results-directory "$results_root/rest" \
    --settings "$coverage_settings" \
    --collect "Code Coverage;Format=cobertura"
) &
pid_lane2=$!

wait_rc1=0; wait "$pid_lane1" || wait_rc1=$?
wait_rc2=0; wait "$pid_lane2" || wait_rc2=$?

rc_split=$(cat "$log_dir/split.rc" 2>/dev/null || echo 1)
rc_rest=$(cat "$log_dir/rest.rc" 2>/dev/null || echo 1)
rc_other=0
if [ -n "$other_target" ]; then
  rc_other=$(cat "$log_dir/other.rc" 2>/dev/null || echo 1)
fi

failed_tests=$(
  grep -hE '^[[:space:]]+Failed[[:space:]]+' "$log_dir"/*.log 2>/dev/null \
    | sed -E 's/^[[:space:]]+Failed[[:space:]]+//; s/[[:space:]]+\[[^]]+\][[:space:]]*$//' \
    | head -n 20 \
    | paste -sd ', ' - || true
)

print_logs

if [ "$wait_rc1" -ne 0 ] || [ "$wait_rc2" -ne 0 ] || [ "$rc_split" -ne 0 ] || [ "$rc_rest" -ne 0 ] || [ "$rc_other" -ne 0 ]; then
  extra=""
  if [ -n "$failed_tests" ]; then
    extra=" Failed tests: $failed_tests."
  fi
  if [ "$rc_split" -eq 124 ] || [ "$rc_rest" -eq 124 ] || [ "$rc_other" -eq 124 ] || [ "$rc_split" -eq 137 ] || [ "$rc_rest" -eq 137 ] || [ "$rc_other" -eq 137 ]; then
    extra+=" Timed out or killed after $step_timeout."
  fi
  echo "::error::Parallel test execution failed (lane1=$wait_rc1, lane2=$wait_rc2, split=$rc_split, rest=$rc_rest, other=$rc_other).$extra"
  exit 1
fi
