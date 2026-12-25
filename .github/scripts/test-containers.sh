#!/usr/bin/env bash
# Starts and verifies the CI test containers (.github/test-containers.compose.yml).
# Usage: test-containers.sh start | wait
set -euo pipefail

export COMPOSE_ANSI=never
SELF="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/$(basename "${BASH_SOURCE[0]}")"
STATE_DIR="${RUNNER_TEMP:-/tmp}/nimbus-test-containers"
LOG="$STATE_DIR/start.log" PIDF="$STATE_DIR/start.pid" RCF="$STATE_DIR/start.rc"

compose() { docker compose -f .github/test-containers.compose.yml -p nimbus-ci-tests "$@"; }

fail() {
  local code=$1; shift
  if ! [[ "$code" =~ ^[0-9]+$ ]] || [ "$((code % 256))" -eq 0 ]; then code=1; fi
  echo "::error::$*"
  echo "=== Container startup log ($LOG) ==="
  if [ -f "$LOG" ]; then cat "$LOG" || true; else echo "(missing)"; fi
  echo "=== docker compose ps -a ==="; compose ps -a || true
  echo "=== docker compose logs --tail 200 ==="; compose logs --tail 200 || true
  exit "$code"
}

verify_containers() {
  local svc cid state health
  for svc in azurite sqlserver cosmos; do
    cid=$(compose ps -a -q "$svc") || fail "$?" "Failed to look up container '$svc'."
    cid=${cid%%$'\n'*}
    [ -n "$cid" ] || fail 1 "Expected container '$svc' does not exist."
    state=$(docker inspect -f '{{.State.Status}}' "$cid") || fail "$?" "Failed to inspect container '$svc' ($cid)."
    [ "$state" = "running" ] || fail 1 "Container '$svc' ($cid) is not running (status: ${state:-unknown})."
    if [ "$svc" = "sqlserver" ]; then
      health=$(docker inspect -f '{{if .State.Health}}{{.State.Health.Status}}{{end}}' "$cid") || fail "$?" "Failed to inspect health of 'sqlserver' ($cid)."
      [ "$health" = "healthy" ] || fail 1 "Container 'sqlserver' ($cid) is not healthy (health: ${health:-none})."
    fi
  done
}

run_pull_and_up() {
  local attempt=1 rc=0
  # Match actions/runner (ContainerOperationProvider): retry transient pulls up to 3 times.
  while [ "$attempt" -le 3 ]; do
    echo "[$(date -u +%H:%M:%SZ)] Pulling images (attempt ${attempt}/3)..."
    if compose pull; then rc=0; break; else rc=$?; fi
    echo "[$(date -u +%H:%M:%SZ)] Pull failed (exit ${rc})."
    if [ "$attempt" -lt 3 ]; then sleep 5; fi
    attempt=$((attempt + 1))
  done
  [ "$rc" -eq 0 ] || return "$rc"
  echo "[$(date -u +%H:%M:%SZ)] Starting containers..."
  compose up -d --pull never --wait --wait-timeout 180
}

cmd_wait() {
  local deadline pid rc
  deadline=$(( $(date +%s) + 300 ))
  if [ ! -f "$PIDF" ] && [ ! -f "$RCF" ]; then fail 1 "Container startup was not launched."; fi
  while [ ! -f "$RCF" ]; do
    pid=$(cat "$PIDF" 2>/dev/null || true)
    if [[ "$pid" =~ ^[0-9]+$ ]] && ! kill -0 "$pid" 2>/dev/null; then
      if [ -f "$RCF" ]; then break; else fail 1 "Background launcher (pid $pid) exited without status."; fi
    fi
    if [ "$(date +%s)" -ge "$deadline" ]; then fail 124 "Timed out after 300s waiting for startup."; fi
    sleep 2
  done
  rc=$(cat "$RCF") || fail "$?" "Failed to read container startup status."
  if ! [[ "$rc" =~ ^(0|[1-9][0-9]*)$ ]] || [ "$rc" -gt 255 ]; then fail 1 "Invalid startup status: '${rc}'."; fi
  [ "$rc" -eq 0 ] || fail "$rc" "Background container startup failed (exit ${rc})."
  verify_containers
  # The gateway on 8081 answers almost immediately, so it is not a readiness signal;
  # the documented health probe on 8080 is. Probe both schemes so readiness does not
  # itself become a bet on which one the probe endpoint serves.
  timeout 300 bash -c 'until curl -sf http://localhost:8080/ready >/dev/null \
    || curl -sfk https://localhost:8080/ready >/dev/null; do sleep 5; done' \
    || fail "$?" "Cosmos DB emulator not ready on port 8080 within 300s."
  verify_containers
  echo "::group::Container startup log"; cat "$LOG" || true; echo "::endgroup::"
  echo "All test containers are running (sqlserver healthy, cosmos ready)."
}

case "${1:-}" in
  start)
    mkdir "$STATE_DIR"
    nohup "$SELF" _bg </dev/null >"$LOG" 2>&1 &
    pid=$!; printf '%s\n' "$pid" >"$PIDF"
    echo "Started test container launcher (pid $pid)." ;;
  _bg) rc=0; timeout -k 10 300 "$SELF" _run || rc=$?; printf '%s\n' "$rc" >"$RCF.tmp" && mv "$RCF.tmp" "$RCF"; exit "$rc" ;;
  _run) run_pull_and_up ;;
  wait) cmd_wait ;;
  *) echo "Usage: $0 start|wait" >&2; exit 2 ;;
esac
