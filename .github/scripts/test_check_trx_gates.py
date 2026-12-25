#!/usr/bin/env python3
"""Unit tests for .github/scripts/check-trx-gates.py."""
import importlib.util
import os
import tempfile
import unittest

SCRIPT_PATH = os.path.join(os.path.dirname(os.path.abspath(__file__)), "check-trx-gates.py")
SPEC = importlib.util.spec_from_file_location("check_trx_gates", SCRIPT_PATH)
assert SPEC and SPEC.loader
gates = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(gates)


def write_text(path: str, content: str) -> None:
    with open(path, "w", encoding="utf-8", newline="\n") as handle:
        handle.write(content)


def make_trx(defs_xml: str, results_xml: str) -> str:
    return (
        '<?xml version="1.0" encoding="utf-8"?>\n'
        '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">\n'
        f"  <TestDefinitions>{defs_xml}</TestDefinitions>\n"
        f"  <Results>{results_xml}</Results>\n"
        "</TestRun>\n"
    )


def unit_def(uid: str, asm: str, cls: str, method: str) -> str:
    path = f"/repo/tests/{asm}/bin/Release/net10.0/{asm}.dll"
    return (
        f'<UnitTest name="{method}" id="{uid}" storage="{path}">'
        f'<TestMethod codeBase="{path}" className="{cls}" name="{method}" />'
        "</UnitTest>"
    )


class CheckTrxGatesTests(unittest.TestCase):
    def test_normal_file_passes(self):
        with tempfile.TemporaryDirectory() as d:
            trx = make_trx(
                unit_def("u1", "A.Tests", "A.Tests.SampleTests", "Works"),
                '<UnitTestResult testId="u1" testName="Works" outcome="Passed" />',
            )
            write_text(os.path.join(d, "a.trx"), trx)
            rc, out = gates.check_results(d, ["A.Tests"])
            self.assertEqual(0, rc, out)

    def test_nested_skip_inside_passing_parent_fails(self):
        with tempfile.TemporaryDirectory() as d:
            trx = make_trx(
                unit_def("u1", "A.Tests", "A.Tests.DataTests", "RowTest"),
                '<UnitTestResult testId="u1" testName="RowTest" outcome="Passed">'
                "<InnerResults>"
                '<UnitTestResult testId="u1" testName="RowTest (1)" outcome="Passed" />'
                '<UnitTestResult testId="u1" testName="RowTest (2)" outcome="NotExecuted" />'
                "</InnerResults>"
                "</UnitTestResult>",
            )
            write_text(os.path.join(d, "a.trx"), trx)
            rc, out = gates.check_results(d, ["A.Tests"])
            self.assertNotEqual(0, rc, out)
            self.assertTrue(any("unexpected skipped" in line for line in out), out)

    def test_unknown_test_id_fails(self):
        with tempfile.TemporaryDirectory() as d:
            trx = make_trx(
                unit_def("u1", "A.Tests", "A.Tests.SampleTests", "Works"),
                '<UnitTestResult testId="u1" testName="Works" outcome="Passed" />'
                '<UnitTestResult testId="missing-id" testName="Ghost" outcome="Passed" />',
            )
            write_text(os.path.join(d, "a.trx"), trx)
            rc, out = gates.check_results(d, ["A.Tests"])
            self.assertNotEqual(0, rc, out)
            self.assertTrue(any("Unresolved testId" in line for line in out), out)

    def test_unknown_outcome_fails_and_is_not_counted_as_executed(self):
        with tempfile.TemporaryDirectory() as d:
            trx = make_trx(
                unit_def("u1", "A.Tests", "A.Tests.SampleTests", "Weird"),
                '<UnitTestResult testId="u1" testName="Weird" outcome="Warning" />',
            )
            write_text(os.path.join(d, "a.trx"), trx)
            rc, out = gates.check_results(d, ["A.Tests"])
            self.assertNotEqual(0, rc, out)
            self.assertTrue(any("Unrecognized outcome" in line for line in out), out)

    def test_empty_trx_file_fails(self):
        with tempfile.TemporaryDirectory() as d:
            trx = make_trx("", "")
            write_text(os.path.join(d, "empty.trx"), trx)
            rc, out = gates.check_results(d, ["A.Tests"])
            self.assertNotEqual(0, rc, out)
            self.assertTrue(any("0 UnitTestResult" in line for line in out), out)

    def test_all_skipped_project_fails(self):
        with tempfile.TemporaryDirectory() as d:
            trx = make_trx(
                unit_def("u1", "NewSql.Tests", "NewSql.Tests.LiveTests", "NeedsSql"),
                '<UnitTestResult testId="u1" testName="NeedsSql" outcome="NotExecuted" />',
            )
            write_text(os.path.join(d, "sql.trx"), trx)
            rc, out = gates.check_results(d, ["NewSql.Tests"], allow_known_skips=True)
            self.assertNotEqual(0, rc, out)
            self.assertTrue(any("executed 0 tests" in line for line in out), out)

    def test_known_skip_allowed_only_when_flag_enabled_and_executed_exists(self):
        with tempfile.TemporaryDirectory() as d:
            trx = make_trx(
                unit_def("u1", "NimBus.CommandLine.Tests", "NimBus.CommandLine.Tests.DoctorTests", "Ok")
                + unit_def(
                    "u2",
                    "NimBus.CommandLine.Tests",
                    "NimBus.CommandLine.Tests.DoctorTests",
                    "Local_checks_find_an_npm_installed_func_cmd_on_windows",
                ),
                '<UnitTestResult testId="u1" testName="Ok" outcome="Passed" />'
                '<UnitTestResult testId="u2" testName="Local_checks_find_an_npm_installed_func_cmd_on_windows" outcome="NotExecuted" />',
            )
            write_text(os.path.join(d, "cli.trx"), trx)
            rc_strict, _ = gates.check_results(d, ["NimBus.CommandLine.Tests"], allow_known_skips=False)
            self.assertNotEqual(0, rc_strict)
            rc_allow, out = gates.check_results(d, ["NimBus.CommandLine.Tests"], allow_known_skips=True)
            self.assertEqual(0, rc_allow, out)

    def test_split_class_binding_passes_and_catches_prefix_leak_or_rename(self):
        with tempfile.TemporaryDirectory() as d:
            sdir = os.path.join(d, "split")
            rdir = os.path.join(d, "rest")
            os.makedirs(sdir)
            os.makedirs(rdir)
            split_trx = make_trx(
                unit_def("u1", "E.Tests", "E.Tests.TargetClass", "T1"),
                '<UnitTestResult testId="u1" testName="T1" outcome="Passed" />',
            )
            rest_trx = make_trx(
                unit_def("u2", "E.Tests", "E.Tests.OtherClass", "T2"),
                '<UnitTestResult testId="u2" testName="T2" outcome="Passed" />',
            )
            write_text(os.path.join(sdir, "s.trx"), split_trx)
            write_text(os.path.join(rdir, "r.trx"), rest_trx)
            rc_ok, out = gates.check_results(
                d, ["E.Tests"], split_class="E.Tests.TargetClass", split_dir=sdir, rest_dir=rdir
            )
            self.assertEqual(0, rc_ok, out)

            # Prefix-similar class in split directory must fail.
            bad_split = make_trx(
                unit_def("u1", "E.Tests", "E.Tests.TargetClassExtra", "T1"),
                '<UnitTestResult testId="u1" testName="T1" outcome="Passed" />',
            )
            write_text(os.path.join(sdir, "s.trx"), bad_split)
            rc_prefix, out_prefix = gates.check_results(
                d, ["E.Tests"], split_class="E.Tests.TargetClass", split_dir=sdir, rest_dir=rdir
            )
            self.assertNotEqual(0, rc_prefix, out_prefix)
            self.assertTrue(any("unexpected class" in line for line in out_prefix), out_prefix)

            # Target class leaking into rest directory must fail.
            write_text(os.path.join(sdir, "s.trx"), split_trx)
            leaked_rest = make_trx(
                unit_def("u1", "E.Tests", "E.Tests.TargetClass", "T1")
                + unit_def("u2", "E.Tests", "E.Tests.OtherClass", "T2"),
                '<UnitTestResult testId="u1" testName="T1" outcome="Passed" />'
                '<UnitTestResult testId="u2" testName="T2" outcome="Passed" />',
            )
            write_text(os.path.join(rdir, "r.trx"), leaked_rest)
            rc_leak, out_leak = gates.check_results(
                d, ["E.Tests"], split_class="E.Tests.TargetClass", split_dir=sdir, rest_dir=rdir
            )
            self.assertNotEqual(0, rc_leak, out_leak)
            self.assertTrue(any("also ran in rest" in line for line in out_leak), out_leak)

            # Renamed split class: split dir has 0 results while rest dir ran all tests.
            os.remove(os.path.join(sdir, "s.trx"))
            rc_renamed, out_renamed = gates.check_results(
                d, ["E.Tests"], split_class="E.Tests.RenamedTargetClass", split_dir=sdir, rest_dir=rdir
            )
            self.assertNotEqual(0, rc_renamed, out_renamed)
            self.assertTrue(any("executed 0 tests for E.Tests.RenamedTargetClass" in line for line in out_renamed), out_renamed)

    def test_another_assembly_cannot_hide_missing_split_complement(self):
        # Astra pass-2 case: MessageStore timeout in split, Outbox in rest, other three SQL
        # projects in other, while MessageStore's complement is missing -> must fail red.
        with tempfile.TemporaryDirectory() as d:
            sdir, rdir, odir = [os.path.join(d, x) for x in ("split", "rest", "other")]
            for p in (sdir, rdir, odir):
                os.makedirs(p)
            write_text(
                os.path.join(sdir, "s.trx"),
                make_trx(
                    unit_def("u1", "MessageStore.Sql.Tests", "MessageStore.Sql.Tests.TimeoutTests", "T1"),
                    '<UnitTestResult testId="u1" testName="T1" outcome="Passed" />',
                ),
            )
            write_text(
                os.path.join(rdir, "r.trx"),
                make_trx(
                    unit_def("u2", "Outbox.Sql.Tests", "Outbox.Sql.Tests.ClaimTests", "T2"),
                    '<UnitTestResult testId="u2" testName="T2" outcome="Passed" />',
                ),
            )
            write_text(
                os.path.join(odir, "o.trx"),
                make_trx(
                    unit_def("u3", "Inbox.Sql.Tests", "Inbox.Sql.Tests.A", "T3")
                    + unit_def("u4", "Identity.Tests", "Identity.Tests.B", "T4")
                    + unit_def("u5", "AppHost.Tests", "AppHost.Tests.C", "T5"),
                    '<UnitTestResult testId="u3" testName="T3" outcome="Passed" />'
                    '<UnitTestResult testId="u4" testName="T4" outcome="Passed" />'
                    '<UnitTestResult testId="u5" testName="T5" outcome="Passed" />',
                ),
            )
            group = ["MessageStore.Sql.Tests", "Outbox.Sql.Tests", "Inbox.Sql.Tests", "Identity.Tests", "AppHost.Tests"]
            rc, out = gates.check_results(
                d,
                group,
                split_class="MessageStore.Sql.Tests.TimeoutTests",
                split_dir=sdir,
                rest_dir=rdir,
                other_dir=odir,
            )
            self.assertNotEqual(0, rc, out)
            self.assertTrue(any("exact same single assigned assembly" in line for line in out), out)
            self.assertTrue(any("missing executed tests in" in line for line in out), out)

    def test_empty_assemblies_empty_split_class_and_unresolved_parent_id_fail(self):
        with tempfile.TemporaryDirectory() as d:
            trx = make_trx(
                unit_def("u1", "A.Tests", "A.Tests.SampleTests", "Works"),
                '<UnitTestResult testId="u1" testName="Works" outcome="Passed" />',
            )
            write_text(os.path.join(d, "a.trx"), trx)
            rc_empty, _ = gates.check_results(d, [])
            self.assertNotEqual(0, rc_empty)
            rc_blank_cls, _ = gates.check_results(d, ["A.Tests"], split_class="   ", split_dir=d, rest_dir=d)
            self.assertNotEqual(0, rc_blank_cls)

            bad_parent = make_trx(
                unit_def("u1", "A.Tests", "A.Tests.DataTests", "RowTest"),
                '<UnitTestResult testId="missing-parent" testName="RowTest" outcome="Passed">'
                "<InnerResults>"
                '<UnitTestResult testId="u1" testName="RowTest (1)" outcome="Passed" />'
                "</InnerResults>"
                "</UnitTestResult>",
            )
            write_text(os.path.join(d, "a.trx"), bad_parent)
            rc_parent, out_parent = gates.check_results(d, ["A.Tests"])
            self.assertNotEqual(0, rc_parent, out_parent)
            self.assertTrue(any("Unresolved testId/assembly" in line for line in out_parent), out_parent)


if __name__ == "__main__":
    unittest.main()
