#!/usr/bin/env python3
"""XML-based TRX evidence gates for CI test jobs.

Parses every .trx file under the given results directory (never `grep | head -1`)
and verifies:
  - each required assembly produced at least one test result and had zero
    NotExecuted / Inconclusive / Skipped outcomes;
  - each `--min-results <dir>` directory (e.g., split halves) produced at least
    one executed test result (Passed or Failed), so a renamed filter class turns red.
"""
import argparse
import collections
import glob
import os
import sys
import xml.etree.ElementTree as ET

NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
SKIP_OUTCOMES = {"NotExecuted", "Inconclusive", "Skipped"}


def parse_trx(path: str):
    """Yield (assembly_name_lower, test_name, outcome) for every UnitTestResult in a TRX."""
    tree = ET.parse(path)
    root = tree.getroot()
    test_to_asm = {}
    for ut in root.findall(".//t:TestDefinitions/t:UnitTest", NS):
        uid = ut.attrib.get("id")
        if not uid:
            continue
        tm = ut.find("t:TestMethod", NS)
        storage = (tm.attrib.get("codeBase") if tm is not None else None) or ut.attrib.get("storage") or ""
        asm = os.path.splitext(os.path.basename(storage.replace("\\", "/")))[0].lower()
        test_to_asm[uid] = asm
    for res in root.findall(".//t:Results/t:UnitTestResult", NS):
        uid = res.attrib.get("testId", "")
        name = res.attrib.get("testName", "")
        outcome = res.attrib.get("outcome", "")
        yield test_to_asm.get(uid, ""), name, outcome


def main() -> int:
    parser = argparse.ArgumentParser(description="Verify TRX evidence gates.")
    parser.add_argument("results_dir", help="Root TestResults directory to scan recursively.")
    parser.add_argument("assemblies", nargs="*", help="Assembly names (without .dll) that must run with zero skips.")
    parser.add_argument(
        "--min-results",
        action="append",
        default=[],
        metavar="DIR",
        help="Directory that must contain at least one executed test result (repeatable).",
    )
    args = parser.parse_args()

    failed = 0
    trx_files = sorted(glob.glob(os.path.join(args.results_dir, "**", "*.trx"), recursive=True))

    asm_counts = collections.defaultdict(lambda: {"passed": 0, "skipped": 0, "failed": 0, "other": 0, "files": collections.defaultdict(lambda: {"passed": 0, "skipped": 0, "failed": 0}), "skipped_names": []})
    for trx in trx_files:
        for asm, name, outcome in parse_trx(trx):
            bucket = asm_counts[asm]
            fbucket = bucket["files"][trx]
            if outcome == "Passed":
                bucket["passed"] += 1
                fbucket["passed"] += 1
            elif outcome in SKIP_OUTCOMES:
                bucket["skipped"] += 1
                fbucket["skipped"] += 1
                if len(bucket["skipped_names"]) < 10:
                    bucket["skipped_names"].append(f"{name} ({outcome})")
            elif outcome in ("Failed", "Error", "Timeout", "Aborted"):
                bucket["failed"] += 1
                fbucket["failed"] += 1
            else:
                bucket["other"] += 1

    for assembly in args.assemblies:
        key = assembly.lower()
        if key.endswith(".dll"):
            key = key[:-4]
        bucket = asm_counts.get(key)
        total = 0 if bucket is None else bucket["passed"] + bucket["skipped"] + bucket["failed"] + bucket["other"]
        if total == 0:
            print(f"::error::No TRX test results found for {assembly} under {args.results_dir}; the suite did not run.")
            failed = 1
            continue
        print(
            f"{assembly}: {bucket['passed']} passed, {bucket['skipped']} skipped/inconclusive, "
            f"{bucket['failed']} failed ({len(bucket['files'])} trx file(s))"
        )
        if len(bucket["files"]) > 1:
            for fpath, fc in sorted(bucket["files"].items()):
                print(f"  - {fpath}: {fc['passed']} passed, {fc['skipped']} skipped, {fc['failed']} failed")
        if bucket["skipped"] > 0:
            examples = ", ".join(bucket["skipped_names"])
            print(
                f"::error::{bucket['skipped']} {assembly} test(s) did not execute "
                f"(examples: {examples}); zero skips required in CI."
            )
            failed = 1

    for min_dir in args.min_results:
        dir_trx = sorted(glob.glob(os.path.join(min_dir, "**", "*.trx"), recursive=True))
        executed = 0
        for trx in dir_trx:
            for _asm, _name, outcome in parse_trx(trx):
                if outcome not in SKIP_OUTCOMES:
                    executed += 1
        print(f"Split directory {min_dir}: {executed} executed test(s) across {len(dir_trx)} trx file(s)")
        if executed == 0:
            print(f"::error::Split directory {min_dir} executed 0 tests (filter matched nothing or run failed before writing TRX).")
            failed = 1

    return failed


if __name__ == "__main__":
    sys.exit(main())
