#!/usr/bin/env python3
"""XML-based TRX evidence gates for CI test jobs.

Parses every .trx file recursively as XML (including nested InnerResults rows) and enforces:
  - every TRX file is non-empty, every UnitTestResult resolves to a known TestDefinition
    assembly, and every outcome is a recognized Passed/Failed or skip outcome;
  - every required assembly (or every project in --group <job>) executed at least one test
    (Passed or Failed) and had zero unapproved skips;
  - for split jobs (--split-class + --split-dir + --rest-dir), the split class ran with
    at least one executed test exclusively in --split-dir and nowhere in --rest-dir.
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


def strip_ns(tag: str) -> str:
    return tag.split("}", 1)[-1]


def normalize_class(class_name: str) -> str:
    return class_name.split(",", 1)[0].strip()


def resolve_csproj_assembly(csproj_path: str) -> str:
    base = os.path.splitext(os.path.basename(csproj_path))[0]
    try:
        root = ET.parse(csproj_path).getroot()
        for el in root.iter():
            if strip_ns(el.tag) == "AssemblyName" and el.text and el.text.strip():
                return el.text.strip()
    except OSError:
        pass
    return base


def group_assemblies(job: str) -> list[str]:
    proc = subprocess.run(
        ["bash", ".github/scripts/test-groups.sh", "list", job],
        check=True,
        text=True,
        capture_output=True,
    )
    csprojs = [line.strip() for line in proc.stdout.splitlines() if line.strip()]
    return [resolve_csproj_assembly(p) for p in csprojs]


def iter_leaf_results(result_el: ET.Element):
    """Yield every leaf UnitTestResult, plus any parent carrying a skip/unknown outcome."""
    inner = result_el.find("t:InnerResults", NS)
    children = inner.findall("t:UnitTestResult", NS) if inner is not None else []
    if not children:
        yield result_el
        return
    parent_outcome = result_el.attrib.get("outcome", "")
    if parent_outcome not in EXECUTED_OUTCOMES:
        yield result_el
    for child in children:
        yield from iter_leaf_results(child)


def parse_trx(path: str):
    """Parse one TRX file into (records, errors).

    Each record is a dict: {trx, asm, class_name, method_name, full_name, test_name, outcome}.
    """
    records = []
    errors = []
    try:
        tree = ET.parse(path)
    except ET.ParseError as exc:
        return [], [f"Malformed TRX XML {path}: {exc}"]

    root = tree.getroot()
    defs = {}
    for ut in root.findall(".//t:TestDefinitions/t:UnitTest", NS):
        uid = ut.attrib.get("id")
        if not uid:
            continue
        tm = ut.find("t:TestMethod", NS)
        storage = (tm.attrib.get("codeBase") if tm is not None else None) or ut.attrib.get("storage") or ""
        asm = os.path.splitext(os.path.basename(storage.replace("\\", "/")))[0]
        class_name = normalize_class(tm.attrib.get("className", "")) if tm is not None else ""
        method_name = (tm.attrib.get("name", "") if tm is not None else "") or ut.attrib.get("name", "")
        defs[uid] = (asm, class_name, method_name)

    top_results = root.findall("./t:Results/t:UnitTestResult", NS)
    if not top_results:
        errors.append(f"TRX file {path} contains 0 UnitTestResult entries.")
        return [], errors

    for top in top_results:
        for res in iter_leaf_results(top):
            uid = res.attrib.get("testId", "")
            test_name = res.attrib.get("testName", "")
            outcome = res.attrib.get("outcome", "")
            if uid not in defs:
                errors.append(f"Unresolved testId '{uid}' (test '{test_name}') in {path}.")
                continue
            asm, class_name, method_name = defs[uid]
            if not asm:
                errors.append(f"Unresolved assembly for testId '{uid}' (test '{test_name}') in {path}.")
                continue
            full_name = f"{class_name}.{method_name}" if class_name and method_name else (method_name or test_name)
            if outcome not in EXECUTED_OUTCOMES and outcome not in SKIP_OUTCOMES:
                errors.append(
                    f"Unrecognized outcome '{outcome}' for {full_name} ({asm}) in {path}; "
                    "only Passed/Failed count as executed."
                )
                continue
            records.append(
                {
                    "trx": path,
                    "asm": asm,
                    "class_name": class_name,
                    "method_name": method_name,
                    "full_name": full_name,
                    "test_name": test_name,
                    "outcome": outcome,
                }
            )
    return records, errors


def check_results(
    results_dir: str,
    assemblies: list[str],
    allow_known_skips: bool = False,
    split_class: str | None = None,
    split_dir: str | None = None,
    rest_dir: str | None = None,
    other_dirs: list[str] | None = None,
) -> tuple[int, list[str]]:
    """Run all TRX gates and return (exit_code, output_lines)."""
    out: list[str] = []
    failed = 0
    trx_files = sorted(glob.glob(os.path.join(results_dir, "**", "*.trx"), recursive=True))
    if not trx_files:
        out.append(f"::error::No .trx files found under {results_dir}.")
        return 1, out

    all_records = []
    for trx in trx_files:
        recs, errs = parse_trx(trx)
        for e in errs:
            out.append(f"::error::{e}")
            failed = 1
        all_records.extend(recs)

    allowed = ALLOWED_SKIPS if allow_known_skips else {}
    asm_buckets = collections.defaultdict(
        lambda: {
            "passed": 0,
            "failed": 0,
            "allowed_skipped": 0,
            "disallowed_skipped": 0,
            "disallowed_names": [],
            "files": collections.defaultdict(lambda: {"passed": 0, "failed": 0, "skipped": 0}),
        }
    )

    for r in all_records:
        key = r["asm"].lower()
        b = asm_buckets[key]
        fb = b["files"][r["trx"]]
        if r["outcome"] == "Passed":
            b["passed"] += 1
            fb["passed"] += 1
        elif r["outcome"] == "Failed":
            b["failed"] += 1
            fb["failed"] += 1
        elif r["outcome"] in SKIP_OUTCOMES:
            fb["skipped"] += 1
            if r["full_name"] in allowed:
                b["allowed_skipped"] += 1
            else:
                b["disallowed_skipped"] += 1
                if len(b["disallowed_names"]) < 10:
                    b["disallowed_names"].append(f"{r['full_name']} ({r['outcome']})")

    for assembly in assemblies:
        key = assembly.lower()
        if key.endswith(".dll"):
            key = key[:-4]
        b = asm_buckets.get(key)
        executed = 0 if b is None else b["passed"] + b["failed"]
        if b is None:
            out.append(f"::error::No TRX test results found for {assembly} under {results_dir}; the suite did not run.")
            failed = 1
            continue
        out.append(
            f"{assembly}: {b['passed']} passed, {b['failed']} failed, "
            f"{b['allowed_skipped']} allowed-skip, {b['disallowed_skipped']} unexpected-skip "
            f"({len(b['files'])} trx file(s))"
        )
        if len(b["files"]) > 1:
            for fpath, fc in sorted(b["files"].items()):
                out.append(f"  - {fpath}: {fc['passed']} passed, {fc['failed']} failed, {fc['skipped']} skipped")
        if executed == 0:
            out.append(f"::error::{assembly} executed 0 tests (all skipped or empty); at least 1 executed test required.")
            failed = 1
        if b["disallowed_skipped"] > 0:
            examples = ", ".join(b["disallowed_names"])
            out.append(
                f"::error::{b['disallowed_skipped']} unexpected skipped/inconclusive test(s) in {assembly} "
                f"(examples: {examples})."
            )
            failed = 1

    # Also catch unexpected skips in any TRX file under results_dir even if not named explicitly.
    checked_keys = {a.lower()[:-4] if a.lower().endswith(".dll") else a.lower() for a in assemblies}
    for key, b in sorted(asm_buckets.items()):
        if key in checked_keys:
            continue
        if b["disallowed_skipped"] > 0:
            examples = ", ".join(b["disallowed_names"])
            out.append(
                f"::error::{b['disallowed_skipped']} unexpected skipped/inconclusive test(s) in {key} "
                f"(examples: {examples})."
            )
            failed = 1

    if split_class:
        if not split_dir or not rest_dir:
            out.append("::error::--split-class requires both --split-dir and --rest-dir.")
            return 1, out
        split_abs = os.path.abspath(split_dir) + os.sep
        rest_abs = os.path.abspath(rest_dir) + os.sep
        split_recs = [r for r in all_records if os.path.abspath(r["trx"]).startswith(split_abs)]
        rest_recs = [r for r in all_records if os.path.abspath(r["trx"]).startswith(rest_abs)]

        split_exec = [r for r in split_recs if r["outcome"] in EXECUTED_OUTCOMES]
        rest_exec = [r for r in rest_recs if r["outcome"] in EXECUTED_OUTCOMES]
        out.append(f"Split directory {split_dir}: {len(split_exec)} executed test(s) for {split_class}")
        out.append(f"Rest directory {rest_dir}: {len(rest_exec)} executed test(s) excluding {split_class}")

        if len(split_exec) == 0:
            out.append(f"::error::Split directory {split_dir} executed 0 tests for {split_class} (renamed class or empty filter).")
            failed = 1
        wrong_in_split = sorted({r["class_name"] for r in split_recs if r["class_name"] != split_class})
        if wrong_in_split:
            out.append(
                f"::error::Split directory {split_dir} contains unexpected class(es) {wrong_in_split} "
                f"(expected only {split_class})."
            )
            failed = 1
        if len(rest_exec) == 0:
            out.append(f"::error::Rest directory {rest_dir} executed 0 tests.")
            failed = 1
        leaked_in_rest = [r for r in rest_recs if r["class_name"] == split_class]
        if leaked_in_rest:
            out.append(
                f"::error::Split class {split_class} also ran in rest directory {rest_dir} "
                f"({len(leaked_in_rest)} result(s)); filter split is broken."
            )
            failed = 1

    for odir in other_dirs or []:
        o_abs = os.path.abspath(odir) + os.sep
        o_exec = [r for r in all_records if os.path.abspath(r["trx"]).startswith(o_abs) and r["outcome"] in EXECUTED_OUTCOMES]
        out.append(f"Other directory {odir}: {len(o_exec)} executed test(s)")
        if len(o_exec) == 0:
            out.append(f"::error::Other directory {odir} executed 0 tests.")
            failed = 1

    return failed, out


def main() -> int:
    parser = argparse.ArgumentParser(description="Verify XML TRX evidence gates.")
    parser.add_argument("results_dir", help="Root TestResults directory to scan recursively.")
    parser.add_argument("assemblies", nargs="*", help="Explicit assembly names (without .dll) to verify.")
    parser.add_argument("--group", help="Job name from .github/test-groups.conf; checks every project in the group.")
    parser.add_argument(
        "--allow-known-skips",
        action="store_true",
        help="Allow the documented known CI skips (for other-tests only).",
    )
    parser.add_argument("--split-class", help="Exact fully qualified class name expected exclusively in --split-dir.")
    parser.add_argument("--split-dir", help="Results directory for the ~SPLIT_CLASS half.")
    parser.add_argument("--rest-dir", help="Results directory for the !~SPLIT_CLASS half.")
    parser.add_argument("--other-dir", action="append", default=[], help="Additional result directory requiring >=1 executed test.")
    args = parser.parse_args()

    assemblies = list(args.assemblies)
    if args.group:
        for asm in group_assemblies(args.group):
            if asm not in assemblies:
                assemblies.append(asm)

    rc, lines = check_results(
        results_dir=args.results_dir,
        assemblies=assemblies,
        allow_known_skips=args.allow_known_skips,
        split_class=args.split_class,
        split_dir=args.split_dir,
        rest_dir=args.rest_dir,
        other_dirs=args.other_dir,
    )
    for line in lines:
        print(line)
    return rc


if __name__ == "__main__":
    sys.exit(main())
