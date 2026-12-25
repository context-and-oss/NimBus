#!/usr/bin/env bash
# Validates the test-project partition in .github/test-groups.conf, lists a job's projects,
# and writes minimal per-job .slnx files built from test projects and their dependencies only.
#
# Usage:
#   test-groups.sh validate
#   test-groups.sh list <job>
#   test-groups.sh write-slnx <job> <output-slnx-under-src> [--exclude <csproj>] [first-csproj...]
set -euo pipefail

CONFIG=".github/test-groups.conf"
WORKFLOW=".github/workflows/dotnet.yml"
SOLUTION="src/NimBus.slnx"
CATCH_ALL="other-tests"

search() { "$@" || [ "$?" -eq 1 ]; }

discover_disk_test_projects() {
  local in_tests with_sdk
  in_tests=$(git ls-files 'tests/*.csproj')
  with_sdk=$(search git grep -lE 'Microsoft\.NET\.Test\.Sdk|MSTest\.Sdk' -- '*.csproj')
  printf '%s\n' "$in_tests" "$with_sdk" | sed '/^$/d' | sort -u
}

discover_solution_test_projects() {
  python3 - "$SOLUTION" <<'PY'
import os, re, subprocess, sys
sys.stdout.reconfigure(newline="\n")

sln = sys.argv[1]
sln_dir = os.path.dirname(sln)
txt = open(sln, encoding="utf-8").read()
paths = []
for m in re.finditer(r'<Project\s+[^>]*Path="([^"]+)"', txt):
    rel = os.path.normpath(os.path.join(sln_dir, m.group(1).replace("\\", "/"))).replace("\\", "/")
    paths.append(rel)

with_sdk = set(
    subprocess.run(
        ["git", "grep", "-lE", r"Microsoft\.NET\.Test\.Sdk|MSTest\.Sdk", "--", "*.csproj"],
        check=False, text=True, capture_output=True
    ).stdout.splitlines()
)
test_paths = sorted({p for p in paths if p.startswith("tests/") or p in with_sdk})
for p in test_paths:
    print(p)
PY
}

required_dotnet_jobs_from_workflow() {
  python3 - "$WORKFLOW" <<'PY'
import re, sys
sys.stdout.reconfigure(newline="\n")

lines = open(sys.argv[1], encoding="utf-8").read().splitlines()
in_ci = False
needs = []
for line in lines:
    if re.match(r'^  ci:\s*$', line):
        in_ci = True
        continue
    if in_ci and re.match(r'^  \S', line):
        break
    if in_ci:
        m = re.match(r'^\s+needs:\s*\[([^\]]+)\]', line)
        if m:
            needs = [x.strip().strip('"\'') for x in m.group(1).split(",") if x.strip()]
            break
if not needs:
    sys.stderr.write(f"::error::Could not parse ci.needs from {sys.argv[1]}.\n")
    sys.exit(1)
for job in sorted(j for j in needs if j != "frontend-tests"):
    print(job)
PY
}

parse_config() {
  awk '{
    sub(/\r$/, "")
    sub(/#.*/, "")
    gsub(/^[[:space:]]+|[[:space:]]+$/, "")
    if ($0 == "") next
    if (NF != 2) {
      printf "::error::Malformed line in %s: %s\n", FILENAME, $0 > "/dev/stderr"
      exit 1
    }
    print $1 "\t" $2
  }' "$CONFIG"
}

validate_partition() {
  local disk sln req_jobs entries err=0

  [ -f "$CONFIG" ] || { echo "::error::Missing $CONFIG"; exit 1; }
  disk=$(discover_disk_test_projects)
  sln=$(discover_solution_test_projects)
  req_jobs=$(required_dotnet_jobs_from_workflow)
  entries=$(parse_config)

  # Every test project needs its own folder so trx storage paths cannot collide.
  local shared
  shared=$(awk '{ folder = tolower($0); sub(/\/[^\/]*$/, "", folder) }
    folder in first { print first[folder] " and " $0; next }
    { first[folder] = $0 }' <<<"$disk")
  if [ -n "$shared" ]; then
    while IFS= read -r pair; do
      echo "::error::$pair are in the same folder, so their results cannot be told apart. Give each test project its own folder."
    done <<<"$shared"
    err=1
  fi

  # 1. Tracked test projects on disk must equal test projects in src/NimBus.slnx.
  local missing_from_sln extra_in_sln
  missing_from_sln=$(comm -23 <(printf '%s\n' "$disk") <(printf '%s\n' "$sln"))
  extra_in_sln=$(comm -13 <(printf '%s\n' "$disk") <(printf '%s\n' "$sln"))
  if [ -n "$missing_from_sln" ]; then
    while IFS= read -r p; do
      echo "::error::Test project on disk is not in $SOLUTION (belongs to no job): $p"
    done <<<"$missing_from_sln"
    err=1
  fi
  if [ -n "$extra_in_sln" ]; then
    while IFS= read -r p; do
      echo "::error::Test project in $SOLUTION is not tracked on disk: $p"
    done <<<"$extra_in_sln"
    err=1
  fi

  # 2. Catch-all job must be in ci.needs.
  if ! grep -qxF -- "$CATCH_ALL" <<<"$req_jobs"; then
    echo "::error::Catch-all job '$CATCH_ALL' is not listed in ci.needs of $WORKFLOW."
    err=1
  fi

  # 3. Validate each mapping entry: known required job, not catch-all, tracked test project, no duplicates.
  local seen="" job proj
  while IFS=$'\t' read -r job proj; do
    [ -z "$job" ] && continue
    if [ "$job" = "$CATCH_ALL" ]; then
      echo "::error::Do not list '$CATCH_ALL' in $CONFIG; it is computed as the catch-all."
      err=1
    elif ! grep -qxF -- "$job" <<<"$req_jobs"; then
      echo "::error::Job '$job' in $CONFIG is not a required .NET job in ci.needs of $WORKFLOW."
      err=1
    fi
    if ! grep -qxF -- "$proj" <<<"$disk"; then
      echo "::error::Project '$proj' in $CONFIG is not a tracked test project on disk."
      err=1
    fi
    if grep -qxF -- "$proj" <<<"$seen"; then
      echo "::error::Project '$proj' is assigned to more than one group (or listed twice) in $CONFIG."
      err=1
    fi
    seen+="${seen:+$'\n'}$proj"
  done <<<"$entries"

  # 4. Every explicit required .NET job must have at least one mapped project.
  while IFS= read -r job; do
    [ "$job" = "$CATCH_ALL" ] && continue
    if ! awk -F'\t' -v j="$job" '$1 == j { found=1; exit } END { exit !found }' <<<"$entries"; then
      echo "::error::Required job '$job' has no test projects in $CONFIG."
      err=1
    fi
  done <<<"$req_jobs"

  # 5. Computed catch-all must be non-empty, and union of all groups must equal disk == sln.
  local explicit catch_all_list union_list
  explicit=$(awk -F'\t' '{ print $2 }' <<<"$entries" | sort -u)
  catch_all_list=$(comm -23 <(printf '%s\n' "$sln") <(printf '%s\n' "$explicit"))
  if [ -z "$catch_all_list" ]; then
    echo "::error::Computed catch-all job '$CATCH_ALL' has no test projects."
    err=1
  fi
  union_list=$(printf '%s\n%s\n' "$explicit" "$catch_all_list" | sed '/^$/d' | sort)
  if [ "$union_list" != "$disk" ]; then
    echo "::error::Union of test groups does not match tracked test projects on disk."
    err=1
  fi

  [ "$err" -eq 0 ] || exit 1

  local total_count catch_count
  total_count=$(printf '%s\n' "$disk" | wc -l | tr -d ' ')
  catch_count=$(printf '%s\n' "$catch_all_list" | wc -l | tr -d ' ')
  echo "Test-group partition valid: $total_count test projects across $(printf '%s\n' "$req_jobs" | wc -l | tr -d ' ') required .NET jobs ($catch_count in $CATCH_ALL)."
}

list_job() {
  local job=$1 entries explicit sln
  entries=$(parse_config)
  if [ "$job" = "$CATCH_ALL" ]; then
    sln=$(discover_solution_test_projects)
    explicit=$(awk -F'\t' '{ print $2 }' <<<"$entries" | sort -u)
    comm -23 <(printf '%s\n' "$sln") <(printf '%s\n' "$explicit")
  else
    awk -F'\t' -v j="$job" '$1 == j { print $2 }' <<<"$entries" | sort -u
  fi
}

write_slnx() {
  local job=$1 out=$2
  shift 2
  local exclude_projects=()
  local first_projects=()
  while [ "$#" -gt 0 ]; do
    if [ "$1" = "--exclude" ]; then
      [ "$#" -ge 2 ] || { echo "::error::--exclude requires a project path."; exit 2; }
      exclude_projects+=("$2")
      shift 2
    else
      first_projects+=("$1")
      shift
    fi
  done
  local projects p

  projects=$(list_job "$job")
  if [ -z "$projects" ]; then
    echo "::error::No test projects found for job '$job'."
    exit 1
  fi

  for p in "${exclude_projects[@]}"; do
    if ! grep -qxF -- "$p" <<<"$projects"; then
      echo "::error::Excluded project '$p' is not in job '$job'."
      exit 1
    fi
    projects=$(grep -vxF -- "$p" <<<"$projects" || true)
  done

  if [ -z "$projects" ]; then
    echo "::error::No test projects remain for job '$job' after exclusions."
    exit 1
  fi

  for p in "${first_projects[@]}"; do
    if ! grep -qxF -- "$p" <<<"$projects"; then
      echo "::error::Priority project '$p' is not in job '$job'."
      exit 1
    fi
  done

  local out_dir
  out_dir=$(dirname "$out")
  python3 - "$out" "$out_dir" "$projects" "${first_projects[@]}" <<'PY'
import os, re, sys
sys.stdout.reconfigure(newline="\n")

out_path = sys.argv[1]
out_dir = sys.argv[2]
test_projects = [p for p in sys.argv[3].splitlines() if p]
first_projects = sys.argv[4:]
first_set = set(first_projects)
test_set = set(test_projects)
rest_tests = [p for p in test_projects if p not in first_set]

# Walk transitive ProjectReference dependencies so MSBuild builds every referenced
# library and executable (including ReferenceOutputAssembly="false" projects such as
# NimBus.ServiceBusEmulator) in the solution's Release configuration rather than
# unsetting Configuration and falling back to Debug.
seen = set(test_projects)
stack = list(test_projects)
deps = []
while stack:
    cur = stack.pop()
    cur_dir = os.path.dirname(cur)
    txt = open(cur, encoding="utf-8", errors="replace").read()
    for m in re.finditer(r'<ProjectReference\s+[^>]*Include="([^"]+)"', txt):
        target = os.path.normpath(os.path.join(cur_dir, m.group(1).replace("\\", "/"))).replace("\\", "/")
        if target not in seen:
            seen.add(target)
            stack.append(target)
            if target not in test_set:
                deps.append(target)
deps.sort()

def rel(p):
    return os.path.relpath(p, out_dir).replace("\\", "/")

lines = [
    "<Solution>",
    "  <Configurations>",
    '    <Platform Name="Any CPU" />',
    '    <Platform Name="x64" />',
    '    <Platform Name="x86" />',
    "  </Configurations>",
]
if first_projects:
    for p in first_projects:
        lines.append(f'  <Project Path="{rel(p)}" />')
    if rest_tests:
        lines.append('  <Folder Name="/Rest/">')
        for p in rest_tests:
            lines.append(f'    <Project Path="{rel(p)}" />')
        lines.append("  </Folder>")
else:
    for p in test_projects:
        lines.append(f'  <Project Path="{rel(p)}" />')
if deps:
    lines.append('  <Folder Name="/Dependencies/">')
    for p in deps:
        lines.append(f'    <Project Path="{rel(p)}" />')
    lines.append("  </Folder>")
lines.append("</Solution>")

with open(out_path, "w", encoding="utf-8", newline="\n") as f:
    f.write("\n".join(lines) + "\n")

print(f"Wrote {out_path} with {len(test_projects)} test project(s) + {len(deps)} dependency project(s) ({len(seen)} total).")
PY
}

cmd=${1:-}
shift || true
case "$cmd" in
  validate) validate_partition ;;
  list) [ "$#" -eq 1 ] || { echo "Usage: $0 list <job>" >&2; exit 2; }; list_job "$1" ;;
  write-slnx) [ "$#" -ge 2 ] || { echo "Usage: $0 write-slnx <job> <out.slnx> [first-csproj...]" >&2; exit 2; }; write_slnx "$@" ;;
  *) echo "Usage: $0 validate | list <job> | write-slnx <job> <out.slnx> [first-csproj...]" >&2; exit 2 ;;
esac
