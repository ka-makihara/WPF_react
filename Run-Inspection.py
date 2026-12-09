#!/usr/bin/env python
"""Run inspection workbook cases by ID."""

import argparse
import datetime
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import uuid
import xml.etree.ElementTree as ET
import zipfile


ROOT = Path(__file__).resolve().parent
WORKBOOK = ROOT / "検査仕様書.xlsx"
PROJECT = ROOT / "WpfApp1_cmd.Tests" / "WpfApp1_cmd.Tests.csproj"
SHEETS = {"service": "機能検査", "gui": "GUI検査", "other": "その他"}

# 機能検査No.と、実行するxUnitのクラス名・メソッド名を対応付ける。
SERVICE = {
    "DATA-001": ["UpdateDataLoadService_ReadUpdateCommonTests.Read_ReturnsFileEntriesAndSkipsDirectories"],
    "DATA-002": ["UpdateDataLoadService_ReadUpdateCommonTests.Read_ReturnsFileEntriesAndSkipsDirectories", "UpdateDataLoadService_ReadUpdateCommonTests.Read_ChecksUpdateDataFuserPathEvenWhenPathIsDirectory", "UpdateDataLoadService_LoadTests.Load_IncludesMetadataForMissingFilesWithoutAddingTransferPaths", "UpdateCommonService_FuserPathTests.ClearMissingFuserPaths_ClearsAllSpecifiedValues"],
    "DATA-003": ["UpdateDataLoadService_LoadTests.Load_ReportsResolverFailureWithoutPartialData", "UpdateDataLoadService_LoadTests.Load_ReportsMissingOrUnreadableInfToGui", "HeadlessPreviewTests.ExecutePlanRejectsResolverFailureBeforeConnecting"],
    "PLAN-001": ["UpdateFileListBuilderTests.Create_FileModeIncludesSelectedFilesAndFirmwarePathsOnly"],
    "PLAN-002": ["UpdateFileListBuilderTests.Create_FolderModeIncludesSelectedKnownFilesAndUnlistedFilesInSelectedGroup", "UpdateFileListBuilderTests.Create_DoesNotAddUnlistedFolderFilesWhenNoVersionInGroupIsSelected"],
    "PLAN-003": ["UpdateFileListBuilderTests.Create_FileModeDoesNotAddTheSameFileTwice", "UpdateFileListBuilderTests.Create_IgnoresVersionsWithoutAConfiguredGroup", "UpdateFileListBuilderTests.Create_UsesFirstConfiguredGroupForDuplicateComponents", "UpdateFileListBuilderTests.Create_ReusesFirstResultMatchingAnyConfiguredAlias", "UpdateFileListBuilderTests.Create_UsesFirstUpdatePathByListOrderAcrossAliases"],
    "PLAN-004": ["UpdateFileListBuilderTests.CountFiles_CountsPrimaryAndFuserPathsOnlyWhenPresent"],
    "BAK-001": ["ModuleBackupService_UpdatePathTests.SelectOverwrittenPaths_OnlyKeepsTransferredPathFields", "ModuleBackupService_UpdatePathTests.SelectOverwrittenPaths_MatchesLegacyAndCurrentPeripheralPaths"],
    "BAK-002": ["ModuleBackupService_UpdatePathTests.SelectOverwrittenPaths_OnlyKeepsTransferredPathFields", "ModuleBackupService_UpdatePathTests.Build_IncludesPathsAndNonEmptyFuserPathsInSectionOrder"],
    "BAK-003": ["ModuleBackupService_BackupFileTests.Create_IncludesUpdateCommonPathsFuserPathsAndMetadataFile", "ModuleBackupService_BackupTests.BackupAsync_CreatesPlanDownloadsFilesAndAddsBackupMetadata", "ModuleBackupService_BackupTests.BackupAsync_PreservesOriginalPathLinesAndCopiesReferencedFiles"],
    "BAK-004": ["ModuleBackupService_BackupTests.BackupAsync_FiltersUnselectedReferencesWithoutModifyingSource", "ModuleBackupService_BackupTests.BackupAsync_CreatesPlanDownloadsFilesAndAddsBackupMetadata", "InfBackupTransferIntegrationTests.SelectedInfPathsAreBackedUpTransferredAndDeployedWithoutChangingOtherUnits"],
    "BAK-005": ["ModuleBackupService_BackupFileTests.Create_NormalizesSeparatorsAndRemovesDuplicatePathsWithoutCaseSensitivity"],
    "BAK-006": ["BackupTransferIntegrationTests.BackupFailureStopsBatchAndClosesGuiUpdateGate", "InfBackupTransferIntegrationTests.PreparedExecutionStopsBeforeAnyTransferWhenSecondBackupFails"],
    "BAK-007": ["InfBackupTransferIntegrationTests.PreparedExecutionWithoutBackupOptionTransfersWithoutBackingUp"],
    "XFER-001": ["ModuleUpdateService_TransferPlanTests.Create_BuildsMachineAndLcuPathsFromUnitAndFuserFiles", "ModuleUpdateService_TransferPlanTests.Create_UsesCurrentMachinePathAndKeepsLegacyStagingPath", "ModuleUpdateService_TransferPreparationTests.Build_PreparesTransferPlansAndPreservesVersionData"],
    "XFER-002": ["ModuleUpdateService_ExecuteTests.ExecuteAsync_SendsBatchesAndReportsProgressBeforeGroupCompletion"],
    "XFER-003": ["ModuleUpdateService_ExecuteTests.ExecuteAsync_StopsAfterFailureAndDoesNotCompleteFailedGroup"],
    "XFER-004": ["ModuleUpdateService_ApplyTransferredGroupTests"],
    "XFER-005": ["ModuleUpdateService_ExecuteTests.ExecuteAsync_DoesNotSendGroupWhenStartIsDeclined", "ModuleUpdateService_ExecuteTests.ExecuteAsync_PropagatesCancellationWhenStartCallbackReturnsFalseAfterCancellation", "ModuleUpdateService_ExecuteTests.ExecuteAsync_StopsWhenCancelledWhileCreatingStateUnits"],
    "INF-001": ["ModuleUpdateService_ExecuteTests.ExecuteAsync_InspectionUsesNewVersionOnlyForSuccessfullyUpdatedInf"],
    "INF-002": ["UpdateCommonService_TransferredPathsTests.SetTransferredFilePaths_UpdatesOnlySuccessfulUnitAndAddsFuserPath", "UpdateCommonService_TransferredPathsTests.SetTransferredFilePaths_ClearsOldFuserAndAddsMissingPathWithinSection"],
    "INF-003": ["UpdateCommonService_TransferredPathsTests.SetTransferredFilePaths_AddsDefinitionOnlyForSuccessfullyTransferredNewUnit"],
    "INF-004": ["UpdateCommonService_DeployIfNeededTests", "HeadlessPreviewTests.LiveModuleRejectsInfUploadOrInspectionDownloadFailure", "HeadlessPreviewTests.LiveModuleRejectsChangedOrMissingInstalledSections"],
    "VERIFY-001": ["ModuleTransferInspectionService_InspectFilesTests.Inspect_IdenticalFile_ReturnsSuccessAndMatchingUnit", "ModuleTransferInspectionService_InspectFilesTests.Inspect_DifferentOrMissingFile_ReturnsFailure"],
    "VERIFY-002": ["UpdateCommonService_InspectTests.TransferInspectionChecksInstalledAndNewSections", "UpdateCommonService_InspectTests.TransferInspectionRejectsMissingOrUnreadableInf", "HeadlessPreviewTests.LiveModuleRejectsChangedOrMissingInstalledSections"],
    "SEL-001": ["UnitVersionListService_PrepareTests.Prepare_IncludesSameVersionWhenUpdatePathDiffers", "UnitVersionListService_PrepareTests.Prepare_SelectsCandidatesBuildsUnitsAndUnifiesGroups", "UnitVersionListService_SelectCandidatesTests.Select_TreatsLegacyAndCurrentMachinePathsAsEquivalent"],
    "SEL-002": ["UnitVersionListService_PrepareTests.Prepare_TreatsVersionNumbersAsExactStrings", "UnitVersionListService_PrepareTests.Prepare_SelectsCandidatesBuildsUnitsAndUnifiesGroups"],
    "SEL-003": ["ConfigSupportTests.ReadConfig_DeserializesSupportFlags", "ConfigSupportTests.ConfiguredUnsupportedComponents_CannotBeSelected", "LcuLineTreeService_PlanTests.Create_UsesConfiguredMachineTypesAndKeepsOtherModelsUnselectable"],
    "SEL-004": ["UnitVersionListService_SelectCandidatesTests.Select_ExcludesDeviceOnlyUnitAbsentFromUpdateSource"],
    "E2E-001": ["InfBackupTransferIntegrationTests.SelectedInfPathsAreBackedUpTransferredAndDeployedWithoutChangingOtherUnits"],
    "E2E-002": ["BackupTransferIntegrationTests.BackupFailureStopsBatchAndClosesGuiUpdateGate", "InfBackupTransferIntegrationTests.PreparedExecutionStopsBeforeAnyTransferWhenSecondBackupFails"],
}

# GUI・実転送のシナリオは複数No.で共有する場合がある。
# 共有シナリオは一度だけ実行し、選択されたNo.だけに結果を記録する。
GUI = {
    "GUI-001": [("gui", s) for s in ("Tree", "TreeFailure", "RefreshFailure", "RefreshException")],
    "GUI-002": [("gui", "Folder")],
    "GUI-003": [("gui", "Confirmation")],
    "GUI-004": [("gui", "Confirmation")],
    "GUI-005": [("virtual", "Success")],
    "GUI-006": [("gui", s) for s in ("BackupFailure", "BackupCancel", "BackupFailureSecond", "BackupFolderFailure")],
    "GUI-007": [("virtual", "Progress")],
    "GUI-008": [("virtual", "PathChange"), ("virtual", "PathMismatch")],
    "GUI-009": [("virtual", "FileMismatch"), ("virtual", "InfMismatch")],
    "GUI-010": [("live", "Gui")],
    "GUI-011": [("virtual", "Cancel")],
    "GUI-012": [("gui", s) for s in ("Versions", "VersionFailure", "VersionFallback")],
    **{f"GUI-{i:03d}": [("gui", "Modules")] for i in range(13, 15)},
    **{f"GUI-{i:03d}": [("gui", "Units")] for i in range(15, 23)},
    **{f"GUI-{i:03d}": [("gui", "OptionsVirtual")] for i in (23, 24)},
    **{f"GUI-{i:03d}": [("gui", f"OptionsVirtual:GUI-{i:03d}")] for i in (30, 31, 33)},
    **{f"GUI-{i:03d}": [("gui", "Parents")] for i in range(25, 30)},
    "GUI-032": [("gui", "MachineSupport")],
}
LIVE = {f"LIVE-{i:03d}": [("matrix", "all")] for i in range(1, 9)}
OTHER = {"E2E-003": [("comparison", "all")]}
MAPPINGS = {"service": {**SERVICE, **LIVE}, "gui": GUI, "other": OTHER}
LIVE_KINDS = {"virtual", "live", "matrix", "comparison"}
LINE_INDEPENDENT_GUI_JOBS = {("gui", "Tree"), ("gui", "TreeFailure")}
NS = {"m": "http://schemas.openxmlformats.org/spreadsheetml/2006/main",
      "r": "http://schemas.openxmlformats.org/officeDocument/2006/relationships",
      "p": "http://schemas.openxmlformats.org/package/2006/relationships"}


def workbook_inspections(path):
    # xlsxをZIP/XMLとして読み、各シートの見出しからNo.と表示内容の列を探す。
    with zipfile.ZipFile(path) as archive:
        workbook = ET.fromstring(archive.read("xl/workbook.xml"))
        rels = ET.fromstring(archive.read("xl/_rels/workbook.xml.rels"))
        targets = {r.attrib["Id"]: r.attrib["Target"] for r in rels}
        strings = []
        if "xl/sharedStrings.xml" in archive.namelist():
            shared = ET.fromstring(archive.read("xl/sharedStrings.xml"))
            strings = ["".join(t.text or "" for t in si.findall(".//m:t", NS))
                       for si in shared.findall("m:si", NS)]
        result = {}
        for sheet in workbook.findall("m:sheets/m:sheet", NS):
            name = sheet.attrib["name"]
            if name not in SHEETS.values():
                continue
            target = targets[sheet.attrib[f"{{{NS['r']}}}id"]].lstrip("/")
            target = target if target.startswith("xl/") else "xl/" + target
            xml = ET.fromstring(archive.read(target))
            def cell_text(cell):
                if cell.attrib.get("t") == "inlineStr":
                    return "".join(t.text or "" for t in cell.findall(".//m:t", NS))
                value = cell.findtext("m:v", default="", namespaces=NS)
                return strings[int(value)] if cell.attrib.get("t") == "s" else value

            rows = xml.findall("m:sheetData/m:row", NS)
            header = next((row for row in rows if row.attrib["r"] == "1"), None)
            if header is None:
                raise ValueError(f"{name}: 見出し行がありません")
            columns = {cell_text(cell): cell.attrib["r"].rstrip("0123456789")
                       for cell in header.findall("m:c", NS)}
            title_header = "確認内容" if name == "GUI検査" else "検査観点"
            expected_header = "想定される操作・表示" if name == "GUI検査" else "期待結果"
            for heading in ("No.", title_header, expected_header):
                if heading not in columns:
                    raise ValueError(f"{name}: 見出しがありません: {heading}")
            inspections = {}
            for row in rows:
                cells = {cell.attrib["r"].rstrip("0123456789"): cell_text(cell)
                         for cell in row.findall("m:c", NS)}
                ident = cells.get(columns["No."], "")
                if "-" not in ident or not ident.rsplit("-", 1)[-1].isdigit():
                    continue
                if ident in inspections:
                    raise ValueError(f"{name}: duplicate inspection ID: {ident}")
                title = cells.get(columns[title_header], "").strip()
                expected = cells.get(columns[expected_header], "").strip()
                inspections[ident] = (title, expected)
            result[name] = inspections
        if set(result) != set(SHEETS.values()):
            raise ValueError("Inspection workbook is missing a required sheet")
        return result


def select_ids(args, ids_by_sheet):
    # シート指定とNo.指定を組み合わせる。無指定時は機能・GUIを対象とする。
    scopes = [key for key in SHEETS if getattr(args, key)]
    if not scopes:
        scopes = list(SHEETS) if args.no else ["service", "gui"]
    selected = []
    for scope in scopes:
        for ident in ids_by_sheet[SHEETS[scope]]:
            if not args.no or any(ident == n or ident.startswith(n + "-") for n in args.no):
                selected.append((scope, ident))
    if args.no:
        for requested in args.no:
            if not any(ident == requested or ident.startswith(requested + "-") for _, ident in selected):
                raise ValueError(f"指定範囲に検査No.がありません: {requested}")
    if not selected:
        raise ValueError("実行対象の検査No.がありません")
    for scope, ident in selected:
        if ident not in MAPPINGS[scope]:
            raise ValueError(f"実行方法が未定義です: {SHEETS[scope]} {ident}")
    return selected


def jobs_for(selected):
    jobs = {}
    # GUI-023/024の全体シナリオにはGUI-030/031/033の個別検査も含まれる。
    full_options = any(scope == "gui" and ident in ("GUI-023", "GUI-024") for scope, ident in selected)
    for scope, ident in selected:
        mapping = MAPPINGS[scope][ident]
        entries = [("service", ident)] if scope == "service" and ident in SERVICE else mapping
        if full_options and scope == "gui" and ident in ("GUI-030", "GUI-031", "GUI-033"):
            entries = [("gui", "OptionsVirtual")]
        for job in entries:
            jobs.setdefault(job, []).append((scope, ident))
    return jobs


def requires_line_one(job):
    return job[0] != "service" and job not in LINE_INDEPENDENT_GUI_JOBS


def quote_ps(value):
    return "'" + str(value).replace("'", "''") + "'"


def run_command(command, log):
    with log.open("w", encoding="utf-8") as output:
        output.write("実行コマンド: " + subprocess.list2cmdline([str(x) for x in command]) + "\n")
        output.flush()
        with subprocess.Popen([str(x) for x in command], cwd=ROOT, stdout=subprocess.PIPE,
                              stderr=subprocess.STDOUT, text=True, encoding="utf-8", errors="replace") as process:
            for line in process.stdout:
                print(line, end="", flush=True)
                output.write(line)
            return process.wait()


def powershell():
    executable = shutil.which("pwsh")
    if not executable:
        raise RuntimeError("PowerShell 7 (pwsh) が必要です")
    return executable


def update_workbook(run, scope, ident, passed, evidence):
    script = ROOT / "Update-InspectionWorkbook.ps1"
    command = (f"& {quote_ps(script)} -Action Update -RunDirectory {quote_ps(run)} "
               f"-Sheet {quote_ps(SHEETS[scope])} -InspectionIds {quote_ps(ident)} "
               f"-Passed ${str(passed).lower()} -EvidencePath {quote_ps(evidence)}")
    subprocess.run([powershell(), "-NoProfile", "-NonInteractive", "-Command", command],
                   cwd=ROOT, check=True)


def clear_results(run, ids_by_sheet):
    script = ROOT / "Update-InspectionWorkbook.ps1"
    for sheet, ids in ids_by_sheet.items():
        if not ids:
            continue
        id_array = "@(" + ",".join(quote_ps(ident) for ident in ids) + ")"
        command = (f"& {quote_ps(script)} -Action Clear -RunDirectory {quote_ps(run)} "
                   f"-Sheet {quote_ps(sheet)} -InspectionIds {id_array}")
        subprocess.run([powershell(), "-NoProfile", "-NonInteractive", "-Command", command],
                       cwd=ROOT, check=True)


def build_service(run):
    program_files = os.environ.get("ProgramFiles(x86)")
    if not program_files:
        raise RuntimeError("Visual Studio インストーラーの場所が見つかりません")
    vswhere = Path(program_files) / "Microsoft Visual Studio" / "Installer" / "vswhere.exe"
    result = subprocess.run([str(vswhere), "-latest", "-products", "*", "-requires",
                             "Microsoft.Component.MSBuild", "-property", "installationPath"],
                            capture_output=True, text=True, check=True)
    vs = result.stdout.strip()
    if not vs:
        raise RuntimeError("Visual Studio MSBuild が見つかりません")
    msbuild = Path(vs) / "MSBuild" / "Current" / "Bin" / "MSBuild.exe"
    return run_command([msbuild, PROJECT, "/t:Build", "/p:Configuration=Debug", "/p:Platform=x64",
                        f"/p:SolutionDir={ROOT}{os.sep}", "/v:quiet", "/clp:ErrorsOnly"],
                       run / "service-build.log")


def run_service(ident, run):
    directory = run / ident
    directory.mkdir()
    filter_expr = "(" + "|".join("FullyQualifiedName~" + name for name in SERVICE[ident]) + ")&Category!=GuiAutomation"
    trx = directory / "result.trx"
    code = run_command(["dotnet", "test", PROJECT, "--no-build", "--no-restore", "-p:Platform=x64",
                        "--filter", filter_expr, "--results-directory", directory,
                        "--logger", "trx;LogFileName=result.trx"], directory / "console.log")
    if not trx.exists():
        return None, directory / "console.log"
    root = ET.parse(trx).getroot()
    counters = root.find(".//{*}ResultSummary/{*}Counters")
    if counters is None:
        raise RuntimeError(f"TRX結果の集計がありません: {trx}")
    # 実行漏れやスキップは、テスト成功ではなく未判定として扱う。
    total = int(counters.attrib["total"])
    executed = int(counters.attrib["executed"])
    passed = int(counters.attrib["passed"])
    methods = [method.attrib.get("className", "") + "." + method.attrib.get("name", "")
               for method in root.findall(".//{*}TestDefinitions/{*}UnitTest/{*}TestMethod")]
    unmatched = [selector for selector in SERVICE[ident] if not any(selector in name for name in methods)]
    if unmatched:
        print(f"未実行のテスト指定: {ident}: {', '.join(unmatched)}", flush=True)
    if total == 0 or executed != total or unmatched:
        return None, trx
    return code == 0 and passed == total, trx


def run_scenario(job, run, args):
    # シナリオ種別ごとにPowerShellへ委譲し、仕様書の更新は親ランナーに集約する。
    kind, scenario = job
    directory = run / f"{kind}-{scenario.replace(':', '-')}"
    directory.mkdir()
    if kind == "gui":
        script = ROOT / "FlaUiSmoke" / "Run-GuiTests.ps1"
        scenario, separator, inspection_id = scenario.partition(":")
        options = ["-Scenario", scenario]
        if separator:
            options += ["-InspectionId", inspection_id]
    elif kind == "virtual":
        script = ROOT / "Run-GuiVirtualTransferTests.ps1"
        options = ["-AllowLiveTransfer", "-Scenario", scenario]
    elif kind == "live":
        script = ROOT / "Run-LiveFunctionalTests.ps1"
        options = ["-AllowLiveTransfer", "-Mode", scenario]
    elif kind == "matrix":
        script = ROOT / "Run-LiveInfMatrixTests.ps1"
        options = ["-AllowLiveTransfer"]
    elif kind == "comparison":
        script = ROOT / "Run-LiveComparison.ps1"
        options = ["-AllowLiveTransfer"]
    else:
        raise ValueError(f"Unknown job: {job}")
    options += ["-ResultsRoot", str(directory), "-SkipInspectionWorkbook"]
    if args.launch_settings:
        options += ["-LaunchSettings", str(args.launch_settings.resolve())]
    log = directory / "console.log"
    code = run_command([powershell(), "-NoProfile", "-NonInteractive", "-File", script, *options], log)
    return (True if code == 0 else None), log


def probe_lines(run, args):
    project = ROOT / "FlaUiSmoke" / "FlaUiSmoke.csproj"
    if run_command(["dotnet", "build", project, "--no-restore"], run / "line-probe-build.log") != 0:
        raise RuntimeError("ライン稼働確認のビルドに失敗しました")
    harness = ROOT / "FlaUiSmoke" / "bin" / "Debug" / "net9.0-windows8.0" / "FlaUiSmoke.dll"
    settings = args.launch_settings or ROOT / "WpfApp1_cmd" / "Properties" / "launchSettings.json"
    output = run / "line-status.json"
    if run_command(["dotnet", harness, "--probe-lines", settings.resolve(), output],
                   run / "line-probe.log") != 0:
        raise RuntimeError("ライン稼働確認に失敗しました。line-probe.log を確認してください")
    statuses = json.loads(output.read_text(encoding="utf-8"))
    if not isinstance(statuses, list) or not statuses:
        raise ValueError("ライン稼働確認の結果が空または不正です")
    result = {}
    for status in statuses:
        if (not isinstance(status, dict) or not isinstance(status.get("name"), str)
                or not status["name"] or not isinstance(status.get("available"), bool)
                or status["name"] in result):
            raise ValueError("ライン稼働確認の結果が不正または重複しています")
        result[status["name"]] = status["available"]
    return result


def unavailable_jobs(jobs, statuses):
    offline = [name for name, available in statuses.items() if not available]
    if any(requires_line_one(job) for job in jobs) and "LINE-1" not in statuses:
        raise ValueError("固定対象 LINE-1 がDBに存在しないか、LCUが未登録です")
    skipped = {}
    for job in jobs:
        if job == ("gui", "Tree") and offline:
            skipped[job] = "ライン未稼働: " + ", ".join(offline)
        elif requires_line_one(job) and not statuses["LINE-1"]:
            skipped[job] = "ライン未稼働: LINE-1"
    return skipped


def main(argv=None):
    parser = argparse.ArgumentParser(description="検査仕様書のNo.または分類を指定して自動検査を実行します。")
    parser.add_argument("--no", action="append", type=str.upper, metavar="NO", help="検査No.または接頭辞。複数回指定可")
    for key in SHEETS:
        parser.add_argument("--" + key, action="store_true", help=SHEETS[key])
    parser.add_argument("--allow-live-transfer", action="store_true", help="装置とLCUの専有を確認し、実転送を許可")
    parser.add_argument("--launch-settings", type=Path, help="GUI・実転送用 launchSettings.json")
    parser.add_argument("--output", "--results-root", dest="results_root", type=Path,
                        default=ROOT / "Logs", metavar="DIR",
                        help="検査結果の保存先フォルダー（既定: Logs）")
    parser.add_argument("--list", action="store_true", help="対象No.と実行方法を表示し、実行しない")
    args = parser.parse_args(argv)
    try:
        inspections_by_sheet = workbook_inspections(WORKBOOK)
        ids_by_sheet = {sheet: list(inspections) for sheet, inspections in inspections_by_sheet.items()}
        selected = select_ids(args, ids_by_sheet)
        for scope, ident in selected:
            title, expected = inspections_by_sheet[SHEETS[scope]][ident]
            if not title or not expected:
                raise ValueError(f"{SHEETS[scope]} {ident}: 検査内容または期待結果がありません")
        jobs = jobs_for(selected)
        print("対象:", ", ".join(ident for _, ident in selected), flush=True)
        for job, members in jobs.items():
            if job[0] != "service":
                shared = [ident for scope, mapping in MAPPINGS.items()
                          for ident, entries in mapping.items()
                          if scope != "service" or ident not in SERVICE
                          if job in entries and (scope, ident) not in selected]
                if job == ("gui", "OptionsVirtual"):
                    shared.extend(ident for ident in ("GUI-030", "GUI-031", "GUI-033")
                                  if ("gui", ident) not in selected)
                if shared:
                    print(f"共通シナリオ（{', '.join(ident for _, ident in members)}）: "
                          f"実行する場合は {', '.join(shared)} の操作も含みます（結果は記録しません）", flush=True)
        if args.list:
            for scope, ident in selected:
                title, expected = inspections_by_sheet[SHEETS[scope]][ident]
                print(f"{ident}: {title}\n  期待結果: {expected}", flush=True)
            return 0
        if any(kind in LIVE_KINDS for kind, _ in jobs) and not args.allow_live_transfer:
            raise ValueError("実転送を含みます。装置とLCUを専有し、--allow-live-transfer を指定してください。")
        if sys.platform != "win32":
            raise RuntimeError("検査の実行にはWindowsが必要です")
        # 元の仕様書を変更せず、実行別フォルダーのコピーに今回の結果だけを記録する。
        run = args.results_root.resolve() / (datetime.datetime.now().strftime("%Y%m%d-%H%M%S") + "-" + uuid.uuid4().hex)
        run.mkdir(parents=True)
        print(f"結果: {run}", flush=True)
        subprocess.run([powershell(), "-NoProfile", "-NonInteractive", "-File",
                        str(ROOT / "Update-InspectionWorkbook.ps1"), "-Action", "Copy",
                        "-RunDirectory", str(run)], cwd=ROOT, check=True)
        clear_results(run, ids_by_sheet)
        skipped_jobs = {}
        if any(requires_line_one(job) or job == ("gui", "Tree") for job in jobs):
            statuses = probe_lines(run, args)
            offline = [name for name, available in statuses.items() if not available]
            for name in offline:
                print(f"ライン未稼働: {name}（LCU接続不可）", flush=True)
            skipped_jobs = unavailable_jobs(jobs, statuses)
            for job, reason in skipped_jobs.items():
                print(f"未実行: {job[0]}/{job[1]}（{reason}）: "
                      + ", ".join(ident for _, ident in jobs[job]), flush=True)
            if skipped_jobs:
                (run / "skipped-scenarios.txt").write_text(
                    "".join(f"{kind}/{scenario}: {reason}: "
                            + ", ".join(ident for _, ident in jobs[(kind, scenario)]) + "\n"
                            for (kind, scenario), reason in skipped_jobs.items()),
                    encoding="utf-8")
        runnable_jobs = {job: members for job, members in jobs.items() if job not in skipped_jobs}
        if any(kind == "service" for kind, _ in runnable_jobs):
            print("機能検査の準備（ビルド）を実行しています。", flush=True)
            if build_service(run) != 0:
                raise RuntimeError(f"機能検査のビルドに失敗しました: {run / 'service-build.log'}")
        outcomes = {item: [] for item in selected}
        expected = {item: sum(item in members for members in jobs.values()) for item in selected}
        failed = False
        # 1つのNo.に複数シナリオがある場合は、全シナリオの終了後に合否を記録する。
        for job, members in jobs.items():
            for scope, ident in members:
                title, expected_result = inspections_by_sheet[SHEETS[scope]][ident]
                action = "未実行" if job in skipped_jobs else "検査中"
                print(f"{action}: {ident} - {title}\n  期待結果: {expected_result}", flush=True)
            if job in skipped_jobs:
                result, evidence = None, run / "line-probe.log"
            elif job[0] == "service":
                result, evidence = run_service(job[1], run)
            else:
                result, evidence = run_scenario(job, run, args)
            for item in members:
                outcomes[item].append((result, evidence))
                results = outcomes[item]
                if len(results) != expected[item]:
                    continue
                scope, ident = item
                if any(value is None for value, _ in results):
                    print(f"未判定: {ident}（実行エラーまたは未実行。ログを確認）", flush=True)
                    failed = True
                    continue
                passed = all(value for value, _ in results)
                evidence = run / f"{ident}-evidence.txt"
                evidence.write_text("\n".join(str(path.relative_to(run)) for _, path in results) + "\n",
                                    encoding="utf-8")
                update_workbook(run, scope, ident, passed, evidence)
                print(f"{'合格' if passed else '失敗'}: {ident}", flush=True)
                failed |= not passed
            if result is None and job not in skipped_jobs and job[0] != "service":
                # GUI・実転送で環境に変更が残った可能性があるため、後続を実行しない。
                print("GUI・実転送シナリオが正常終了しなかったため、後続の検査を中止します。", file=sys.stderr)
                return 1
        return 1 if failed else 0
    except (OSError, ValueError, RuntimeError, subprocess.SubprocessError, zipfile.BadZipFile, ET.ParseError) as error:
        print(f"エラー: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
