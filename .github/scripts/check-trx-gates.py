#!/usr/bin/env python3
"""XML-based TRX evidence gates for CI test jobs.

Parses every .trx file recursively as XML (including descendant InnerResults rows) and enforces:
  - non-empty TRX files, valid TestDefinition testIds/assemblies, recognized outcomes only;
  - every project in --group <job> executed at least one Passed/Failed test with zero
    unapproved skips (only two documented tests allowed when --allow-known-skips is passed);
  - for split jobs (--split-class + --split-dir + --rest-dir), split and rest contain the
    same single assembly (the split class exclusively in split, absent in rest), and every
    remaining assigned assembly executed in --other-dir.
"""
import argparse
import collections
import glob
import os
import subprocess
import sys
import xml.etree.ElementTree as ET

NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
EXECUTED_OUTCOMES = {"Passed", "Failed"}
SKIP_OUTCOMES = {"NotExecuted", "Inconclusive", "Skipped"}

# The only two tests allowed to skip in CI (enabled via --allow-known-skips on other-tests).
ALLOWED_SKIPS = {
    "FailureAgent.Runner.Tests.LiveAgentTests.The_gate_fails_closed_and_inherited_settings_have_no_effect": (
        "Opt-in live agent CLI check (requires NIMBUS_FAILUREAGENT_LIVE_TEST=1)."
    ),
    "NimBus.CommandLine.Tests.DoctorTests.Local_checks_find_an_npm_installed_func_cmd_on_windows": (
        "Windows-only func.cmd resolution check on ubuntu-latest."
    ),
}


def group_assemblies(job: str) -> list[str]:
    proc = subprocess.run(
        ["bash", ".github/scripts/test-groups.sh", "list", job],
        check=True,
        text=True,
        capture_output=True,
    )
    return [os.path.splitext(os.path.basename(p.strip()))[0] for p in proc.stdout.splitlines() if p.strip()]


def parse_trx(path: str):
    """Parse one TRX file into (records, errors)."""
    try:
        root = ET.parse(path).getroot()
    except ET.ParseError as exc:
        return [], [f"Malformed TRX XML {path}: {exc}"]

    defs = {}
    for ut in root.findall(".//t:TestDefinitions/t:UnitTest", NS):
        uid = ut.attrib.get("id")
        if not uid:
            continue
        tm = ut.find("t:TestMethod", NS)
        storage = (tm.attrib.get("codeBase") if tm is not None else None) or ut.attrib.get("storage") or ""
        asm = os.path.splitext(os.path.basename(storage.replace("\\", "/")))[0]
        cls = (tm.attrib.get("className", "").split(",", 1)[0].strip()) if tm is not None else ""
        method = (tm.attrib.get("name", "") if tm is not None else "") or ut.attrib.get("name", "")
        defs[uid] = (asm, cls, method)

    top_results = root.findall("./t:Results/t:UnitTestResult", NS)
    if not top_results:
        return [], [f"TRX file {path} contains 0 UnitTestResult entries."]

    records, errors = [], []

    def visit(el: ET.Element):
        uid = el.attrib.get("testId", "")
        test_name = el.attrib.get("testName", "")
        outcome = el.attrib.get("outcome", "")
        if uid not in defs or not defs[uid][0]:
            errors.append(f"Unresolved testId/assembly '{uid}' (test '{test_name}') in {path}.")
            return
        inner = el.find("t:InnerResults", NS)
        children = inner.findall("t:UnitTestResult", NS) if inner is not None else []
        if children:
            if outcome not in EXECUTED_OUTCOMES:
                _record(defs[uid], test_name, outcome)
            for child in children:
                visit(child)
            return
        _record(defs[uid], test_name, outcome)

    def _record(defn, test_name: str, outcome: str):
        asm, cls, method = defn
        full_name = f"{cls}.{method}" if cls and method else (method or test_name)
        if outcome not in EXECUTED_OUTCOMES and outcome not in SKIP_OUTCOMES:
            errors.append(f"Unrecognized outcome '{outcome}' for {full_name} ({asm}) in {path}; only Passed/Failed count as executed.")
            return
        records.append({"trx": path, "asm": asm, "class_name": cls, "full_name": full_name, "outcome": outcome})

    for top in top_results:
        visit(top)
    return records, errors


def check_results(
    results_dir: str,
    assemblies: list[str],
    allow_known_skips: bool = False,
    split_class: str | None = None,
    split_dir: str | None = None,
    rest_dir: str | None = None,
    other_dir: str | None = None,
) -> tuple[int, list[str]]:
    """Run all TRX gates and return (exit_code, output_lines)."""
    out: list[str] = []
    if not assemblies:
        return 1, ["::error::Expected assembly list is empty."]
    if split_class is not None and not split_class.strip():
        return 1, ["::error::--split-class must not be empty."]
    if (split_dir or rest_dir) and not split_class:
        return 1, ["::error::--split-dir/--rest-dir require --split-class."]

    trx_files = sorted(glob.glob(os.path.join(results_dir, "**", "*.trx"), recursive=True))
    if not trx_files:
        return 1, [f"::error::No .trx files found under {results_dir}."]

    failed = 0
    all_records = []
    for trx in trx_files:
        recs, errs = parse_trx(trx)
        for err in errs:
            out.append(f"::error::{err}")
            failed = 1
        all_records.extend(recs)

    allowed = ALLOWED_SKIPS if allow_known_skips else {}
    buckets = collections.defaultdict(lambda: {"passed": 0, "failed": 0, "allowed_skip": 0, "bad_skip": 0, "bad_names": [], "files": set()})
    for r in all_records:
        b = buckets[r["asm"].lower()]
        b["files"].add(r["trx"])
        if r["outcome"] == "Passed":
            b["passed"] += 1
        elif r["outcome"] == "Failed":
            b["failed"] += 1
        elif r["full_name"] in allowed:
            b["allowed_skip"] += 1
        else:
            b["bad_skip"] += 1
            if len(b["bad_names"]) < 10:
                b["bad_names"].append(f"{r['full_name']} ({r['outcome']})")

    expected_keys = {a.lower(): a for a in assemblies}
    for key in sorted(expected_keys.keys() | buckets.keys()):
        label = expected_keys.get(key, key)
        b = buckets.get(key)
        if b is None:
            out.append(
                f"::error::No TRX test results found for {label} under {results_dir}; "
                "the suite did not run (assembly name must equal the project file name)."
            )
            failed = 1
            continue
        out.append(
            f"{label}: {b['passed']} passed, {b['failed']} failed, "
            f"{b['allowed_skip']} allowed-skip, {b['bad_skip']} unexpected-skip ({len(b['files'])} trx file(s))"
        )
        if key in expected_keys and b["passed"] + b["failed"] == 0:
            out.append(f"::error::{label} executed 0 tests (all skipped or empty); at least 1 executed test required.")
            failed = 1
        if b["bad_skip"] > 0:
            out.append(f"::error::{b['bad_skip']} unexpected skipped/inconclusive test(s) in {label} (examples: {', '.join(b['bad_names'])}).")
            failed = 1

    if split_class:
        if not split_dir or not rest_dir:
            return 1, out + ["::error::--split-class requires both --split-dir and --rest-dir."]

        def in_dir(d: str):
            prefix = os.path.abspath(d) + os.sep
            return [r for r in all_records if os.path.abspath(r["trx"]).startswith(prefix)]

        split_recs, rest_recs = in_dir(split_dir), in_dir(rest_dir)
        split_exec = [r for r in split_recs if r["outcome"] in EXECUTED_OUTCOMES]
        rest_exec = [r for r in rest_recs if r["outcome"] in EXECUTED_OUTCOMES]
        split_asms = {r["asm"].lower() for r in split_recs}
        rest_asms = {r["asm"].lower() for r in rest_recs}

        out.append(f"Split directory {split_dir}: {len(split_exec)} executed test(s) for {split_class}")
        out.append(f"Rest directory {rest_dir}: {len(rest_exec)} executed test(s) excluding {split_class}")

        if not split_exec:
            out.append(f"::error::Split directory {split_dir} executed 0 tests for {split_class} (renamed class or empty filter).")
            failed = 1
        if not rest_exec:
            out.append(f"::error::Rest directory {rest_dir} executed 0 tests.")
            failed = 1
        wrong_cls = sorted({r["class_name"] for r in split_recs if r["class_name"] != split_class})
        if wrong_cls:
            out.append(f"::error::Split directory {split_dir} contains unexpected class(es) {wrong_cls} (expected only {split_class}).")
            failed = 1
        if any(r["class_name"] == split_class for r in rest_recs):
            out.append(f"::error::Split class {split_class} also ran in rest directory {rest_dir}; filter split is broken.")
            failed = 1
        if len(split_asms) != 1 or split_asms != rest_asms or not split_asms.issubset(expected_keys):
            out.append(
                f"::error::Split ({sorted(split_asms)}) and rest ({sorted(rest_asms)}) must hold the exact same "
                "single assigned assembly."
            )
            failed = 1

        remaining = expected_keys.keys() - split_asms
        if remaining:
            if not other_dir:
                out.append(f"::error::Remaining group assemblies {sorted(remaining)} require --other-dir.")
                failed = 1
            else:
                other_recs = in_dir(other_dir)
                other_exec_asms = {r["asm"].lower() for r in other_recs if r["outcome"] in EXECUTED_OUTCOMES}
                other_all_asms = {r["asm"].lower() for r in other_recs}
                out.append(f"Other directory {other_dir}: {sum(r['outcome'] in EXECUTED_OUTCOMES for r in other_recs)} executed test(s)")
                missing_other = sorted(remaining - other_exec_asms)
                if missing_other:
                    out.append(f"::error::Assigned assembly/assemblies missing executed tests in {other_dir}: {missing_other}.")
                    failed = 1
                unexpected_other = sorted(other_all_asms - remaining)
                if unexpected_other:
                    out.append(f"::error::Unexpected assembly/assemblies in {other_dir}: {unexpected_other}.")
                    failed = 1

    return failed, out


def main() -> int:
    parser = argparse.ArgumentParser(description="Verify XML TRX evidence gates.")
    parser.add_argument("results_dir", help="Root TestResults directory to scan recursively.")
    parser.add_argument("--group", required=True, help="Job name from .github/test-groups.conf.")
    parser.add_argument("--allow-known-skips", action="store_true", help="Allow the two documented CI skips (other-tests only).")
    parser.add_argument("--split-class", help="Exact fully qualified class name expected exclusively in --split-dir.")
    parser.add_argument("--split-dir", help="Results directory for the ~SPLIT_CLASS half.")
    parser.add_argument("--rest-dir", help="Results directory for the !~SPLIT_CLASS half.")
    parser.add_argument("--other-dir", help="Results directory for remaining group assemblies.")
    args = parser.parse_args()

    rc, lines = check_results(
        results_dir=args.results_dir,
        assemblies=group_assemblies(args.group),
        allow_known_skips=args.allow_known_skips,
        split_class=args.split_class,
        split_dir=args.split_dir,
        rest_dir=args.rest_dir,
        other_dir=args.other_dir,
    )
    for line in lines:
        print(line)
    return rc


if __name__ == "__main__":
    sys.exit(main())
