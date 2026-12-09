import argparse
from contextlib import redirect_stdout
import importlib.util
import io
import json
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch


path = Path(__file__).resolve().parents[1] / "Run-Inspection.py"
spec = importlib.util.spec_from_file_location("run_inspection", path)
runner = importlib.util.module_from_spec(spec)
spec.loader.exec_module(runner)


class SelectionTests(unittest.TestCase):
    def setUp(self):
        self.ids = {
            "機能検査": ["BAK-001", "BAK-002", "BAK-007", "LIVE-001", "E2E-001"],
            "GUI検査": ["GUI-023", "GUI-030", "GUI-031", "GUI-033"],
            "その他": ["E2E-003"],
        }
        self.inspections = {
            sheet: {ident: (f"内容 {ident}", f"期待 {ident}") for ident in ids}
            for sheet, ids in self.ids.items()
        }

    def args(self, **kwargs):
        values = dict(service=False, gui=False, other=False, no=None)
        values.update(kwargs)
        return argparse.Namespace(**values)

    def test_default_excludes_other(self):
        result = runner.select_ids(self.args(), self.ids)
        self.assertIn(("service", "LIVE-001"), result)
        self.assertIn(("gui", "GUI-033"), result)
        self.assertNotIn(("other", "E2E-003"), result)

    def test_single_prefix_and_scope_filter(self):
        self.assertEqual([("service", "BAK-001")],
                         runner.select_ids(self.args(no=["BAK-001"]), self.ids))
        self.assertEqual([("service", x) for x in ("BAK-001", "BAK-002", "BAK-007")],
                         runner.select_ids(self.args(service=True, no=["BAK"]), self.ids))
        with self.assertRaisesRegex(ValueError, "BAK"):
            runner.select_ids(self.args(gui=True, no=["BAK"]), self.ids)

    def test_explicit_other_and_multiple_prefixes(self):
        self.assertEqual([("service", "E2E-001"), ("other", "E2E-003")],
                         runner.select_ids(self.args(no=["E2E"]), self.ids))
        self.assertEqual([("other", "E2E-003")],
                         runner.select_ids(self.args(other=True, no=["E2E"]), self.ids))
        with self.assertRaisesRegex(ValueError, "UNKNOWN"):
            runner.select_ids(self.args(no=["BAK", "UNKNOWN"]), self.ids)

    def test_missing_mapping_fails_instead_of_skipping(self):
        self.ids["GUI検査"].append("GUI-999")
        with self.assertRaisesRegex(ValueError, "GUI-999"):
            runner.select_ids(self.args(no=["GUI-999"]), self.ids)

    def test_individual_gui_jobs_and_shared_options(self):
        selected = runner.select_ids(self.args(no=["GUI-030", "GUI-033"]), self.ids)
        self.assertEqual({("gui", "OptionsVirtual:GUI-030"): [("gui", "GUI-030")],
                          ("gui", "OptionsVirtual:GUI-033"): [("gui", "GUI-033")]},
                         runner.jobs_for(selected))
        selected = runner.select_ids(self.args(no=["GUI-023", "GUI-033"]), self.ids)
        self.assertEqual({("gui", "OptionsVirtual"): selected}, runner.jobs_for(selected))

    def test_live_requires_permission_before_starting_any_work(self):
        with patch.object(runner, "workbook_inspections", return_value=self.inspections), \
             patch.object(runner, "build_service") as build, \
             patch.object(runner, "run_scenario") as run:
            self.assertEqual(1, runner.main(["--no=LIVE-001"]))
            build.assert_not_called()
            run.assert_not_called()

    def test_shared_gui_records_only_requested_id(self):
        with tempfile.TemporaryDirectory() as temp, \
             patch.object(runner, "workbook_inspections", return_value=self.inspections), \
             patch.object(runner.sys, "platform", "win32"), \
             patch.object(runner.subprocess, "run"), \
             patch.object(runner, "clear_results"), \
             patch.object(runner, "powershell", return_value="pwsh"), \
             patch.object(runner, "probe_lines", return_value={"LINE-1": True}), \
             patch.object(runner, "run_scenario", side_effect=lambda job, run, args: (True, run / "scenario.log")) as scenario, \
             patch.object(runner, "update_workbook") as update:
            self.assertEqual(0, runner.main(["--no=GUI-033", "--results-root", temp]))
            self.assertEqual(1, scenario.call_count)
            self.assertEqual(("gui", "GUI-033"), update.call_args.args[1:3])
            self.assertEqual(1, update.call_count)

    def test_failed_or_incomplete_gui_is_not_recorded_as_pass(self):
        with tempfile.TemporaryDirectory() as temp, \
             patch.object(runner, "workbook_inspections", return_value=self.inspections), \
             patch.object(runner.sys, "platform", "win32"), \
             patch.object(runner.subprocess, "run"), \
             patch.object(runner, "clear_results"), \
             patch.object(runner, "powershell", return_value="pwsh"), \
             patch.object(runner, "probe_lines", return_value={"LINE-1": True}), \
             patch.object(runner, "run_scenario", side_effect=lambda job, run, args: (None, run / "scenario.log")), \
             patch.object(runner, "update_workbook") as update:
            self.assertEqual(1, runner.main(["--no=GUI-033", "--results-root", temp]))
            update.assert_not_called()

    def test_failed_gui_stops_later_scenarios(self):
        with tempfile.TemporaryDirectory() as temp, \
             patch.object(runner, "workbook_inspections", return_value=self.inspections), \
             patch.object(runner.sys, "platform", "win32"), \
             patch.object(runner.subprocess, "run"), \
             patch.object(runner, "clear_results"), \
             patch.object(runner, "powershell", return_value="pwsh"), \
             patch.object(runner, "probe_lines", return_value={"LINE-1": True}), \
             patch.object(runner, "run_scenario", side_effect=lambda job, run, args: (None, run / "scenario.log")) as scenario:
            self.assertEqual(1, runner.main(["--no=GUI-030", "--no=GUI-033", "--results-root", temp]))
            self.assertEqual(1, scenario.call_count)

    def test_individual_gui_id_is_passed_to_runner(self):
        with tempfile.TemporaryDirectory() as temp, \
             patch.object(runner, "powershell", return_value="pwsh"), \
             patch.object(runner, "run_command", return_value=0) as run:
            result, _ = runner.run_scenario(("gui", "OptionsVirtual:GUI-033"), Path(temp),
                                            argparse.Namespace(launch_settings=None))
            self.assertTrue(result)
            command = run.call_args.args[0]
            self.assertEqual("OptionsVirtual", command[command.index("-Scenario") + 1])
            self.assertEqual("GUI-033", command[command.index("-InspectionId") + 1])
            self.assertIn("-SkipInspectionWorkbook", command)

    def test_selected_inspection_is_described_before_execution(self):
        output = io.StringIO()
        with tempfile.TemporaryDirectory() as temp, redirect_stdout(output), \
             patch.object(runner, "workbook_inspections", return_value=self.inspections), \
             patch.object(runner.sys, "platform", "win32"), \
             patch.object(runner.subprocess, "run"), \
             patch.object(runner, "clear_results"), \
             patch.object(runner, "powershell", return_value="pwsh"), \
             patch.object(runner, "build_service", return_value=0), \
             patch.object(runner, "run_service", side_effect=lambda ident, run: (True, run / "test.trx")), \
             patch.object(runner, "update_workbook"):
            self.assertEqual(0, runner.main(["--no=BAK-001", "--results-root", temp]))
        self.assertIn("検査中: BAK-001 - 内容 BAK-001", output.getvalue())
        self.assertIn("期待結果: 期待 BAK-001", output.getvalue())
        self.assertLess(output.getvalue().index("検査中:"), output.getvalue().index("合格:"))

    def test_list_describes_selected_inspection(self):
        output = io.StringIO()
        with redirect_stdout(output), \
             patch.object(runner, "workbook_inspections", return_value=self.inspections):
            self.assertEqual(0, runner.main(["--no=BAK-001", "--list"]))
        self.assertIn("BAK-001: 内容 BAK-001", output.getvalue())
        self.assertIn("期待結果: 期待 BAK-001", output.getvalue())

    def test_shared_scenario_describes_each_selected_inspection(self):
        output = io.StringIO()
        with tempfile.TemporaryDirectory() as temp, redirect_stdout(output), \
             patch.object(runner, "workbook_inspections", return_value=self.inspections), \
             patch.object(runner.sys, "platform", "win32"), \
             patch.object(runner.subprocess, "run"), \
             patch.object(runner, "clear_results"), \
             patch.object(runner, "powershell", return_value="pwsh"), \
             patch.object(runner, "probe_lines", return_value={"LINE-1": True}), \
             patch.object(runner, "run_scenario", side_effect=lambda job, run, args: (True, run / "scenario.log")) as scenario, \
             patch.object(runner, "update_workbook"):
            self.assertEqual(0, runner.main(["--no=GUI-023", "--no=GUI-033", "--results-root", temp]))
            self.assertEqual(1, scenario.call_count)
        for ident in ("GUI-023", "GUI-033"):
            self.assertIn(f"検査中: {ident} - 内容 {ident}", output.getvalue())
            self.assertIn(f"期待結果: 期待 {ident}", output.getvalue())

    def test_missing_selected_description_reports_error(self):
        self.inspections["機能検査"]["BAK-001"] = ("内容", "")
        with patch.object(runner, "workbook_inspections", return_value=self.inspections), \
             patch("sys.stderr", new_callable=io.StringIO) as errors:
            self.assertEqual(1, runner.main(["--no=BAK-001", "--list"]))
            self.assertIn("BAK-001", errors.getvalue())
        with redirect_stdout(io.StringIO()), \
             patch.object(runner, "workbook_inspections", return_value=self.inspections):
            self.assertEqual(0, runner.main(["--no=BAK-002", "--list"]))

    def test_output_directory_and_existing_default(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            for option, target in ((None, root / "Logs"),
                                   ("--output", root / "検査 結果"),
                                   ("--results-root", root / "従来")):
                with self.subTest(option=option), redirect_stdout(io.StringIO()), \
                     patch.object(runner, "ROOT", root), \
                     patch.object(runner, "workbook_inspections", return_value=self.inspections), \
                     patch.object(runner.sys, "platform", "win32"), \
                     patch.object(runner.subprocess, "run") as copy, \
                     patch.object(runner, "clear_results"), \
                     patch.object(runner, "powershell", return_value="pwsh"), \
                     patch.object(runner, "build_service", return_value=0), \
                     patch.object(runner, "run_service", side_effect=lambda ident, run: (True, run / "test.trx")), \
                     patch.object(runner, "update_workbook") as update:
                    args = ["--no=BAK-001"]
                    if option:
                        args += [option, os.path.relpath(target)]
                    self.assertEqual(0, runner.main(args))
                    run = update.call_args.args[0]
                    self.assertEqual(target.resolve(), run.parent)
                    self.assertTrue(run.is_dir())
                    self.assertEqual(str(run), copy.call_args.args[0][-1])
                    self.assertTrue((run / "BAK-001-evidence.txt").is_file())

    def test_line_option_is_not_supported(self):
        with patch("sys.stderr", new_callable=io.StringIO):
            with self.assertRaises(SystemExit):
                runner.main(["--line=LINE-1", "--list"])

    def test_offline_fixed_scenarios_do_not_run_or_record_a_pass(self):
        output = io.StringIO()
        with tempfile.TemporaryDirectory() as temp, redirect_stdout(output), \
             patch.object(runner, "workbook_inspections", return_value=self.inspections), \
             patch.object(runner.sys, "platform", "win32"), \
             patch.object(runner.subprocess, "run"), \
             patch.object(runner, "clear_results"), \
             patch.object(runner, "powershell", return_value="pwsh"), \
             patch.object(runner, "probe_lines", return_value={"LINE-1": False, "LINE-2": True}), \
             patch.object(runner, "run_scenario") as scenario, \
             patch.object(runner, "update_workbook") as update:
            self.assertEqual(1, runner.main(["--no=GUI-033", "--results-root", temp]))
            scenario.assert_not_called()
            update.assert_not_called()
            skipped = next(Path(temp).glob("*")) / "skipped-scenarios.txt"
            self.assertIn("GUI-033", skipped.read_text(encoding="utf-8"))
        self.assertIn("未判定: GUI-033", output.getvalue())
        self.assertIn("ライン未稼働: LINE-1", output.getvalue())

    def test_partial_scenario_is_unjudged_and_independent_tests_continue(self):
        self.inspections["GUI検査"]["GUI-001"] = ("内容", "期待")
        with tempfile.TemporaryDirectory() as temp, \
             patch.object(runner, "workbook_inspections", return_value=self.inspections), \
             patch.object(runner.sys, "platform", "win32"), \
             patch.object(runner.subprocess, "run"), \
             patch.object(runner, "clear_results"), \
             patch.object(runner, "powershell", return_value="pwsh"), \
             patch.object(runner, "probe_lines", return_value={"LINE-1": False, "LINE-2": True}), \
             patch.object(runner, "run_scenario", side_effect=lambda job, run, args: (True, run / "scenario.log")) as scenario, \
             patch.object(runner, "update_workbook") as update:
            self.assertEqual(1, runner.main(["--no=GUI-033", "--no=GUI-001", "--results-root", temp]))
            self.assertEqual([("gui", "TreeFailure")],
                             [call.args[0] for call in scenario.call_args_list])
            update.assert_not_called()

    def test_offline_other_line_skips_full_tree_but_not_line_one_jobs(self):
        jobs = {("gui", "Tree"): [], ("gui", "TreeFailure"): [], ("gui", "Modules"): [],
                ("matrix", "all"): []}
        self.assertEqual({("gui", "Tree"): "ライン未稼働: LINE-3"},
                         runner.unavailable_jobs(jobs, {"LINE-1": True, "LINE-3": False}))
        with self.assertRaisesRegex(ValueError, "LINE-1"):
            runner.unavailable_jobs(jobs, {"LINE-3": False})

    def test_offline_line_skips_live_transfer_but_runs_unit_tests(self):
        with tempfile.TemporaryDirectory() as temp, \
             patch.object(runner, "workbook_inspections", return_value=self.inspections), \
             patch.object(runner.sys, "platform", "win32"), \
             patch.object(runner.subprocess, "run"), \
             patch.object(runner, "clear_results"), \
             patch.object(runner, "powershell", return_value="pwsh"), \
             patch.object(runner, "probe_lines", return_value={"LINE-1": False}), \
             patch.object(runner, "build_service", return_value=0), \
             patch.object(runner, "run_service", side_effect=lambda ident, run: (True, run / "test.trx")) as service, \
             patch.object(runner, "run_scenario") as scenario, \
             patch.object(runner, "update_workbook") as update:
            self.assertEqual(1, runner.main(["--no=BAK-001", "--no=LIVE-001",
                                             "--allow-live-transfer", "--results-root", temp]))
            service.assert_called_once()
            scenario.assert_not_called()
            self.assertEqual(("service", "BAK-001"), update.call_args.args[1:3])
            self.assertEqual(1, update.call_count)

    def test_failed_probe_does_not_run_scenarios(self):
        with tempfile.TemporaryDirectory() as temp, \
             patch.object(runner, "workbook_inspections", return_value=self.inspections), \
             patch.object(runner.sys, "platform", "win32"), \
             patch.object(runner.subprocess, "run"), \
             patch.object(runner, "clear_results"), \
             patch.object(runner, "powershell", return_value="pwsh"), \
             patch.object(runner, "probe_lines", side_effect=RuntimeError("DB error")), \
             patch.object(runner, "run_scenario") as scenario:
            self.assertEqual(1, runner.main(["--no=GUI-033", "--results-root", temp]))
            scenario.assert_not_called()

    def test_probe_validates_status_file(self):
        with tempfile.TemporaryDirectory() as temp:
            run = Path(temp)
            def execute(command, log):
                if "--probe-lines" in command:
                    command[-1].write_text(json.dumps([
                        {"name": "LINE-1", "available": True},
                        {"name": "LINE-3", "available": False}]), encoding="utf-8")
                return 0
            with patch.object(runner, "run_command", side_effect=execute):
                self.assertEqual({"LINE-1": True, "LINE-3": False},
                                 runner.probe_lines(run, argparse.Namespace(launch_settings=None)))
            def invalid(command, log):
                if "--probe-lines" in command:
                    command[-1].write_text('[{"name":"LINE-1","available":"false"}]', encoding="utf-8")
                return 0
            with patch.object(runner, "run_command", side_effect=invalid), self.assertRaises(ValueError):
                runner.probe_lines(run, argparse.Namespace(launch_settings=None))


class WorkbookDescriptionTests(unittest.TestCase):
    def test_reads_descriptions_from_each_sheet(self):
        inspections = runner.workbook_inspections(runner.WORKBOOK)
        self.assertEqual("上書き対象の選別", inspections["機能検査"]["BAK-001"][0])
        self.assertEqual("TrayPLCの表示・選択不可", inspections["GUI検査"]["GUI-033"][0])
        for sheet, ident in (("機能検査", "BAK-001"), ("GUI検査", "GUI-033"), ("その他", "E2E-003")):
            title, expected = inspections[sheet][ident]
            self.assertTrue(title)
            self.assertTrue(expected)


class ServiceResultTests(unittest.TestCase):
    def execute(self, total, executed, passed, method="Check", code=0):
        xml = (
            '<TestRun><TestDefinitions><UnitTest><TestMethod '
            f'className="Example.FakeTests" name="{method}"/>'
            '</UnitTest></TestDefinitions><ResultSummary>'
            f'<Counters total="{total}" executed="{executed}" passed="{passed}"/>'
            '</ResultSummary></TestRun>'
        )
        with tempfile.TemporaryDirectory() as temp, \
             patch.dict(runner.SERVICE, {"TEST-001": ["FakeTests.Check"]}):
            def fake_run(command, log):
                (log.parent / "result.trx").write_text(xml, encoding="utf-8")
                return code
            with patch.object(runner, "run_command", side_effect=fake_run):
                return runner.run_service("TEST-001", Path(temp))[0]

    def test_failure_is_recordable_but_unexecuted_or_unmatched_is_not(self):
        self.assertTrue(self.execute(1, 1, 1))
        self.assertFalse(self.execute(1, 1, 0, code=1))
        self.assertIsNone(self.execute(1, 0, 0))
        self.assertIsNone(self.execute(1, 1, 1, method="Other"))


class CommandOutputTests(unittest.TestCase):
    def test_command_is_logged_without_being_printed(self):
        output = io.StringIO()
        with tempfile.TemporaryDirectory() as temp, redirect_stdout(output):
            log = Path(temp) / "console.log"
            command = [sys.executable, "-c", "print('child output')"]
            self.assertEqual(0, runner.run_command(command, log))
            self.assertEqual("child output\n", output.getvalue())
            text = log.read_text(encoding="utf-8")
            self.assertIn("実行コマンド:", text)
            self.assertIn("child output", text)


if __name__ == "__main__":
    unittest.main()
