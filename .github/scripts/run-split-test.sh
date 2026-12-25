#!/usr/bin/env bash
# Runs one test project split in two parallel dotnet test processes (FullyQualifiedName~CLASS
# and its strict boolean complement FullyQualifiedName!~CLASS) into separate result directories.
# Optionally chains a remaining group target (.slnx or .csproj) onto either lane
# (--after-split or --after-rest) so at most two dotnet test processes run concurrently on a
# 4-vCPU runner while keeping both lanes balanced.
#
# Each invocation is bounded by timeout (default 10m, --kill-after=30s) so one hanging test
# host cannot hide the other lane's diagnostics until the job timeout. Waits explicitly on
# both lane PIDs, prints every available log in its own group even on timeout/termination,
# and includes failed test names in the error line.
#
# Usage: run-split-test.sh <csproj> <split-class-fqn> <results-root> [--after-split <target> | --after-rest <target>]
set -euo pipefail

if [ "$#" -lt 3 ] || [ "$#" -gt 5 ]; then
  echo "Usage: $0 <csproj> <split-class-fqn> <results-root> [--after-split <target> | --after-rest <target>]" >&2
  exit 2
fi

project=$1
split_class=$2
results_root=$3
chain_mode=${4:-}
other_target=${5:-}
step_timeout="${NIMBUS_SPLIT_TEST_TIMEOUT:-10m}"

if [ -n "$chain_mode" ]; then
  if [ "$chain_mode" != "--after-split" ] && [ "$chain_mode" != "--after-rest" ] || [ -z "$other_target" ]; then
    echo "::error::Invalid chaining arguments: $chain_mode $other_target" >&2
    exit 2
  fi
fi

log_dir="${RUNNER_TEMP:-/tmp}/nimbus-split-logs-$$"
mkdir -p "$log_dir" "$results_root/split" "$results_root/rest"
if [ -n "$other_target" ]; then
  mkdir -p "$results_root/other"
fi

logs_printed=0
print_logs() {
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
  rm -rf "$log_dir"
}
trap cleanup EXIT

run_test() {
  local rc_file=$1 log_file=$2
  shift 2
  local rc=0
  timeout --kill-after=30s "$step_timeout" "$@" >"$log_file" 2>&1 || rc=$?
  printf '%s\n' "$rc" >"$rc_file"
}

(
  run_test "$log_dir/split.rc" "$log_dir/split.log" \
    dotnet test "$project" --no-build --configuration Release --verbosity normal -nr:false \
    --filter "FullyQualifiedName~$split_class" \
    --logger trx --results-directory "$results_root/split" \
    --collect "Code Coverage;Format=cobertura"
  if [ "$chain_mode" = "--after-split" ]; then
    run_test "$log_dir/other.rc" "$log_dir/other.log" \
      dotnet test "$other_target" --no-build --configuration Release --verbosity normal -nr:false \
      --logger trx --results-directory "$results_root/other" \
      --collect "Code Coverage;Format=cobertura"
  fi
) &
pid_lane1=$!

(
  run_test "$log_dir/rest.rc" "$log_dir/rest.log" \
    dotnet test "$project" --no-build --configuration Release --verbosity normal -nr:false \
    --filter "FullyQualifiedName!~$split_class" \
    --logger trx --results-directory "$results_root/rest" \
    --collect "Code Coverage;Format=cobertura"
  if [ "$chain_mode" = "--after-rest" ]; then
    run_test "$log_dir/other.rc" "$log_dir/other.log" \
      dotnet test "$other_target" --no-build --configuration Release --verbosity normal -nr:false \
      --logger trx --results-directory "$results_root/other" \
      --collect "Code Coverage;Format=cobertura"
  fi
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
    extra+=" Timed out after $step_timeout."
  fi
  echo "::error::Parallel test execution failed (lane1=$wait_rc1, lane2=$wait_rc2, split=$rc_split, rest=$rc_rest, other=$rc_other).$extra"
  exit 1
fi
