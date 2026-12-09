using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.UIA3;
using Oracle.ManagedDataAccess.Client;

namespace FlaUiSmoke;

internal static class ActualTreeInspection
{
	private sealed record Target(string Line, string Host);
	private sealed record Machine(string Name, string[] Modules);
	private sealed record Line(string Name, Machine[]? Machines, string Host);
	internal sealed record UnitSnapshot(
		Dictionary<(string Group, string Unit), bool> Rows,
		Dictionary<(string Group, string Unit), bool?> Units,
		Dictionary<string, (int Count, bool? Selected)> Groups,
		Dictionary<(string Group, string Unit), string> Statuses,
		Dictionary<(string Group, string Unit), string> PreviousVersions);

	internal static int RunDataFailure(string executable, string launchSettings, string logPath, bool locked)
	{
		CheckSafeToStart();
		logPath = Path.GetFullPath(logPath);
		if (File.Exists(logPath))
			throw new IOException("The GUI test log already exists; choose a new path.");
		string temp = Path.Combine(Path.GetDirectoryName(logPath)!, $"gui-data-failure-{Guid.NewGuid():N}");
		string folder = Path.Combine(temp, "data");
		string inf = Path.Combine(folder, "System3", "Program", "Peripheral", "UpdateCommon.inf");
		Directory.CreateDirectory(Path.GetDirectoryName(inf)!);
		FileStream? lockedFile = null;
		Process? process = null;
		bool completed = false;
		try
		{
			if (locked)
			{
				File.WriteAllText(inf, "[A]\nVersion=1\n");
				lockedFile = new FileStream(inf, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
			}
			using var unavailableDatabase = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
			unavailableDatabase.ExclusiveAddressUse = true;
			unavailableDatabase.Bind(new IPEndPoint(IPAddress.Loopback, 0));
			int port = ((IPEndPoint)unavailableDatabase.LocalEndPoint!).Port;
			Dictionary<string, string> options = ReadOptions(launchSettings);
			options["--dataFolder"] = folder;
			options["--dbHost"] = $"127.0.0.1:{port}";
			var start = new ProcessStartInfo(Path.GetFullPath(executable)) { UseShellExecute = false };
			start.Environment["TMP"] = temp;
			start.Environment["TEMP"] = temp;
			start.Environment.Remove("PERIPHERAL_GUI_FAULT_FILE");
			start.Environment["PERIPHERAL_GUI_FAULT_NO_UPDATE"] = "1";
			foreach ((string name, string value) in options)
			{
				start.ArgumentList.Add(name);
				start.ArgumentList.Add(value);
			}
			start.ArgumentList.Add("--gui-log-file");
			start.ArgumentList.Add(logPath);
			process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the application.");
			using var application = FlaUI.Core.Application.Attach(process.Id);
			using var automation = new UIA3Automation();
			AutomationElement window = application.GetMainWindow(automation, TimeSpan.FromSeconds(30))
				?? throw new TimeoutException("The application window did not appear.");
			DateTime deadline = DateTime.UtcNow.AddSeconds(60);
			AutomationElement? error;
			do
			{
				if (process.HasExited)
					throw new InvalidOperationException("Application exited before reporting the update data failure.");
				error = window.FindFirstDescendant(c => c.ByAutomationId("MessageDialogText"));
				if (error is { IsOffscreen: false })
					break;
				Thread.Sleep(250);
			} while (DateTime.UtcNow < deadline);
			string expectedCode = locked ? "ErrorCode=0x0E000001" : "ErrorCode=0x0E000002";
			if (error is not { IsOffscreen: false } || error.Name != expectedCode)
				throw new InvalidOperationException($"Expected {expectedCode}, found: {error?.Name}");
			string detail = RequiredElement(window, "MessageDialogDetail").Name;
			string[] details = locked
				? ["バージョンアップ用のデータが読み込めません", "Can not read Update data.", "UpdateData not found."]
				: ["アップデートデータが見つかりません", "Undefined UpdateData.", "Undefined UpdateData"];
			if (!details.Contains(detail, StringComparer.Ordinal))
				throw new InvalidOperationException($"Unexpected update data error detail: {detail}");
			string log = ReadLog(logPath);
			if (locked && !log.Contains("Read Error:", StringComparison.Ordinal))
				throw new InvalidOperationException("The update data read failure was not logged.");
			if (log.Contains("NeximDB LCU list=", StringComparison.Ordinal)
				|| log.Contains("LoadLineInfo End", StringComparison.Ordinal)
				|| log.Contains("[BACKUP]", StringComparison.Ordinal)
				|| log.Contains("[Transfer]", StringComparison.Ordinal))
				throw new InvalidOperationException("Line loading, backup, or transfer ran despite the update data failure.");
			InvokeButton(window, "MessageDialogOkButton");
			deadline = DateTime.UtcNow.AddSeconds(15);
			while (DateTime.UtcNow < deadline
				&& window.FindFirstDescendant(c => c.ByAutomationId("MessageDialogText")) is { IsOffscreen: false })
				Thread.Sleep(100);
			if (window.FindFirstDescendant(c => c.ByAutomationId("MessageDialogText")) is { IsOffscreen: false }
				|| RequiredElement(window, "TargetTree").AsTree().Items.Length != 0
				|| RequiredElement(window, "StartTransferButton").IsEnabled)
				throw new InvalidOperationException("The startup error was not dismissed or transfer remained enabled.");
			Console.WriteLine($"PASS: {(locked ? "locked" : "missing")} update INF reports {expectedCode}, skips line loading and disables transfer.");
			completed = true;
			return 0;
		}
		finally
		{
			if (process != null)
			{
				if (!process.HasExited)
				{
					process.Kill();
					process.WaitForExit();
				}
				process.Dispose();
			}
			lockedFile?.Dispose();
			if (completed)
				Directory.Delete(temp, recursive: true);
			else
				Console.Error.WriteLine($"GUI test files retained: {temp}");
		}
	}

	internal static int Run(string executable, string launchSettings, string logPath, bool inspectModules = false,
		bool inspectUnits = false, bool inspectParents = false, Dictionary<string, UnitSnapshot>? optionSnapshots = null,
		bool ignoreUnit = false, bool ignoreVersion = true, bool inspectConfirmation = false,
		bool inspectBackupFailure = false, string? liveDataFolder = null, string? liveBackupFolder = null,
		bool inspectLiveMismatch = false, bool inspectBackupCancel = false, bool inspectFolder = false,
		bool inspectLineFailure = false, bool inspectVersions = false, bool inspectVersionFailure = false,
		bool inspectVersionFallback = false, bool inspectRefreshFailure = false, bool inspectRefreshException = false,
		bool inspectLiveVirtual = false, bool inspectVirtualInfMismatch = false, bool inspectVirtualCancel = false,
		bool inspectVirtualProgress = false, bool inspectVirtualPathChange = false, bool inspectVirtualFileMismatch = false,
		bool inspectVirtualPathMismatch = false, bool inspectBackupFailureSecond = false,
		bool inspectBackupFolderFailure = false, string? virtualOptionsFolder = null,
		bool inspectUnsupportedMachine = false, string? virtualInspectionId = null, bool inspectTree = false)
	{
		clickDiagnosticsPath = logPath;
		Dictionary<string, string> options = ReadOptions(launchSettings);
		if (virtualOptionsFolder != null)
		{
			if (optionSnapshots == null)
				throw new ArgumentException("Virtual options data requires option inspection.");
			options["--dataFolder"] = Path.GetFullPath(virtualOptionsFolder);
			options["--config"] = Path.Combine(options["--dataFolder"], "groups.json");
		}
		bool inspectTransfer = liveDataFolder != null && liveBackupFolder != null;
		if ((liveDataFolder == null) != (liveBackupFolder == null))
			throw new ArgumentException("Live transfer requires both a data folder and a backup folder.");
		if (inspectLiveMismatch && !inspectTransfer)
			throw new ArgumentException("Mismatch injection requires a live transfer.");
		bool[] virtualScenarios = [inspectVirtualInfMismatch, inspectVirtualCancel, inspectVirtualProgress,
			inspectVirtualPathChange, inspectVirtualFileMismatch, inspectVirtualPathMismatch];
		if ((inspectLiveVirtual && !inspectTransfer) || (virtualScenarios.Any(value => value) && !inspectLiveVirtual)
			|| virtualScenarios.Count(value => value) > 1)
			throw new ArgumentException("Virtual transfer inspection requires a virtual live fixture.");
		if (inspectTransfer)
			options["--dataFolder"] = Path.GetFullPath(liveDataFolder!);
		if (inspectLiveVirtual)
		{
			string config = Path.Combine(Path.GetFullPath(liveDataFolder!), "groups.json");
			if (!File.Exists(config))
				throw new FileNotFoundException("Virtual group configuration is missing.", config);
			options["--config"] = config;
		}
		string folder = options["--dataFolder"];
		if (File.Exists(Path.Combine(folder, "Peripheral.bin")))
			throw new InvalidOperationException("The update folder contains Peripheral.bin; automatic extraction is not allowed in this test.");
		string[] infCandidates =
		[
			Path.Combine(folder, "UpdateCommon.inf"),
			Path.Combine(folder, "System3", "Program", "Peripheral", "UpdateCommon.inf"),
			Path.Combine(folder, "Fuji", "System3", "Program", "Peripheral", "UpdateCommon.inf")
		];
		string inf = infCandidates.FirstOrDefault(File.Exists)
			?? throw new FileNotFoundException("The update data INF does not exist.", infCandidates[1]);

		int totalLineCount = 0;
		Line[] expected = inspectLineFailure ? [] : LoadExpected(options, out totalLineCount,
			targetLine: inspectTree ? null : "LINE-1");
		if (!inspectLineFailure && expected.Length == 0)
			throw new InvalidOperationException("The database returned no eligible lines; no tree comparison is possible.");
		if (inspectTransfer)
		{
			if (expected.Single(line => line.Name == "LINE-1").Host != "192.168.50.10")
				throw new InvalidOperationException("LINE-1 is not connected to the approved LCU.");
			using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
			XElement root = XDocument.Parse(client.GetStringAsync("http://192.168.50.10/LCUWeb/api/lines").GetAwaiter().GetResult()).Root
				?? throw new InvalidDataException("LCU line information is empty.");
			var bases = root.Descendants("machine").Where(machine => Required(machine, "machineName") == "Machine_1")
				.SelectMany(machine => machine.Descendants("base"))
				.Where(item => item.Descendants("module").Any(module => Required(module, "dispModule") == "1-L"))
				.ToArray();
			if (bases.Length != 1 || Required(bases[0], "ipAddr") != "192.168.50.11")
				throw new InvalidOperationException("Machine_1 / 1-L is not the approved device.");
		}

		CheckSafeToStart();
		using Socket? unavailableDatabase = inspectLineFailure
			? new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) : null;
		if (unavailableDatabase != null)
		{
			unavailableDatabase.ExclusiveAddressUse = true;
			unavailableDatabase.Bind(new IPEndPoint(IPAddress.Loopback, 0));
			int port = ((IPEndPoint)unavailableDatabase.LocalEndPoint!).Port;
			options["--dbHost"] = $"127.0.0.1:{port}";
		}
		logPath = Path.GetFullPath(logPath);
		if (File.Exists(logPath))
			throw new IOException("The GUI test log already exists; choose a new path.");
		var start = new ProcessStartInfo(Path.GetFullPath(executable)) { UseShellExecute = false };
		start.Environment.Remove("PERIPHERAL_GUI_FAULT_FILE");
		start.Environment.Remove("PERIPHERAL_GUI_FAULT_NO_UPDATE");
		string? temp = null;
		if (inspectModules || inspectVersions || inspectVersionFailure || inspectUnits || inspectParents || inspectConfirmation || inspectBackupFailure || inspectBackupCancel || inspectFolder || inspectLineFailure || inspectRefreshFailure || inspectTransfer || optionSnapshots != null || inspectUnsupportedMachine)
		{
			temp = Path.Combine(Path.GetDirectoryName(logPath)!, $"gui-temp-{Guid.NewGuid():N}");
			Directory.CreateDirectory(temp);
			start.Environment["TMP"] = temp;
			start.Environment["TEMP"] = temp;
			start.ArgumentList.Add($"--ignore_version={ignoreVersion.ToString().ToLowerInvariant()}");
			if (optionSnapshots != null)
				start.ArgumentList.Add($"--ignore_unit={ignoreUnit.ToString().ToLowerInvariant()}");
			if (inspectVersions || inspectVersionFallback || inspectUnits || inspectParents || inspectConfirmation || inspectBackupFailure || inspectBackupCancel || inspectFolder || inspectTransfer || optionSnapshots != null)
				start.ArgumentList.Add("--mode=administrator");
			if (inspectConfirmation || inspectBackupFailure || inspectBackupCancel || inspectTransfer)
			{
				start.ArgumentList.Add("--backup");
				start.ArgumentList.Add(inspectTransfer ? Path.GetFullPath(liveBackupFolder!) : Path.Combine(temp, "backup"));
			}
			if (inspectTransfer)
				start.ArgumentList.Add("--inspection=true");
			if (inspectBackupFailure || inspectBackupCancel || inspectVersionFailure || inspectRefreshFailure)
			{
				start.Environment["PERIPHERAL_GUI_FAULT_FILE"] = Path.Combine(temp, "fault.json");
				start.Environment["PERIPHERAL_GUI_FAULT_NO_UPDATE"] = "1";
			}
			if (inspectLiveMismatch || inspectLiveVirtual)
				start.Environment["PERIPHERAL_GUI_FAULT_FILE"] = Path.Combine(temp, "fault.json");
			if (virtualOptionsFolder != null)
			{
				string fault = Path.Combine(temp, "fault.json");
				start.Environment["PERIPHERAL_GUI_FAULT_FILE"] = fault;
				start.Environment["PERIPHERAL_GUI_FAULT_NO_UPDATE"] = "1";
				File.WriteAllText(fault, JsonSerializer.Serialize(new
				{
					Mode = "download-inf-fixture", FileName = "UpdateCommon.inf",
					LocalRoot = Path.Combine(temp, "MCFiles"),
					ReplacementFile = Path.Combine(options["--dataFolder"], "installed.inf")
				}));
			}
			if (inspectUnsupportedMachine)
			{
				string fault = Path.Combine(temp!, "fault.json");
				start.Environment["PERIPHERAL_GUI_FAULT_FILE"] = fault;
				start.Environment["PERIPHERAL_GUI_FAULT_NO_UPDATE"] = "1";
				File.WriteAllText(fault, "{}");
				File.WriteAllText(fault + ".line", "line-info-unsupported-machine");
			}
		}
		foreach ((string name, string value) in options)
		{
			start.ArgumentList.Add(name);
			start.ArgumentList.Add(value);
		}
		start.ArgumentList.Add("--ignore_machineType=true");
		start.ArgumentList.Add("--gui-log-file");
		start.ArgumentList.Add(logPath);
		using Process process = Process.Start(start)
			?? throw new InvalidOperationException("Could not start the application.");
		bool completed = false;
		try
		{
			using var application = FlaUI.Core.Application.Attach(process.Id);
			using var automation = new UIA3Automation();
			var window = application.GetMainWindow(automation, TimeSpan.FromSeconds(30))
				?? throw new TimeoutException("The application window did not appear.");
			if (inspectLineFailure)
			{
				InspectLineFailure(window, process, logPath);
				completed = true;
				return 0;
			}
			var tree = WaitForTree(window, process, totalLineCount, logPath);
			if (expected.Any(line => line.Machines == null))
				throw new InvalidOperationException("Line names match the database, but LCU data was unavailable; machine and module names were not fully verified.");
			if (!inspectVersions && !inspectVersionFailure && !inspectUnits && !inspectParents && !inspectConfirmation && !inspectBackupFailure && !inspectBackupCancel && !inspectFolder && !inspectRefreshFailure && !inspectTransfer && optionSnapshots == null)
			{
				Compare(tree, expected);
				DateTime deadline = DateTime.UtcNow.AddSeconds(15);
				while (DateTime.UtcNow < deadline
					&& RequiredElement(window, "OperationStatus").Name is not ("待機中" or "Ready"))
					Thread.Sleep(100);
				string status = RequiredElement(window, "OperationStatus").Name;
				if (status is not ("待機中" or "Ready"))
					throw new InvalidOperationException($"Unexpected operation status after line information load: {status}");
				Console.WriteLine($"PASS: {expected.Length} lines, {expected.Sum(line => line.Machines!.Length)} machines, "
					+ $"{expected.Sum(line => line.Machines!.Sum(machine => machine.Modules.Length))} modules match the database and LCU; status is {status}.");
			}
			if (inspectModules || inspectVersions || inspectVersionFailure || inspectUnits || inspectParents || inspectConfirmation || inspectBackupFailure || inspectBackupCancel || inspectFolder || inspectRefreshFailure || inspectTransfer || optionSnapshots != null || inspectUnsupportedMachine)
			{
				window.SetForeground();
				window.Focus();
				Thread.Sleep(1500);
				if (inspectRefreshFailure)
					InspectRefreshFailure(window, tree, expected, application, automation, process, logPath, temp!, inspectRefreshException);
				else if (inspectFolder)
					InspectUpdateFolder(window, tree, expected, automation, process, logPath, temp!);
				else if (inspectVersions)
					InspectModuleVersions(window, tree, expected, process, logPath, inf);
				else if (inspectVersionFailure)
					InspectModuleVersionFailure(window, tree, expected, process, logPath, temp!, inspectVersionFallback);
				else if (optionSnapshots != null)
				{
					InspectOptionModules(window, tree, expected, logPath, process, optionSnapshots,
						verifySelectionLinks: virtualInspectionId == null);
					if (virtualOptionsFolder != null)
					{
						string fault = Path.Combine(temp!, "fault.json");
						if (!File.Exists(fault + ".ready") || !File.Exists(fault + ".events")
							|| File.ReadAllLines(fault + ".events").Length != 4)
							throw new InvalidOperationException("The virtual installed INF was not applied to all four modules.");
						VerifyVirtualOptionRows(optionSnapshots, ignoreUnit, ignoreVersion, virtualInspectionId);
					}
				}
				else if (inspectUnsupportedMachine)
					VerifyUnsupportedMachineDisplay(tree, expected, Path.Combine(temp!, "fault.json"));
				else if (inspectLiveVirtual)
					InspectVirtualLiveTransfer(window, tree, expected, application, automation, logPath, process, temp!,
						inspectVirtualInfMismatch, inspectVirtualCancel, inspectVirtualProgress,
						inspectVirtualPathChange, inspectVirtualFileMismatch, inspectVirtualPathMismatch);
				else if (inspectTransfer)
					InspectLiveTransfer(window, tree, expected, logPath, process, inspectLiveMismatch ? temp : null);
				else if (inspectConfirmation)
					InspectConfirmation(window, tree, expected, logPath, process, Path.Combine(temp!, "backup"));
				else if (inspectBackupFailure || inspectBackupCancel)
					InspectConfirmation(window, tree, expected, logPath, process, Path.Combine(temp!, "backup"),
						Path.Combine(temp!, "fault.json"), inspectBackupCancel, inspectBackupFailureSecond, inspectBackupFolderFailure);
				else if (inspectParents)
					InspectParents(window, tree, expected, logPath, process);
				else if (inspectUnits)
					InspectUnits(window, tree, expected, logPath, process);
				else
					InspectModules(window, tree, expected, logPath, process);
			}
			completed = true;
			return 0;
		}
		finally
		{
			if (!process.HasExited)
			{
				process.Kill();
				process.WaitForExit();
			}
			if (temp != null && Directory.Exists(temp))
			{
				if (completed)
					Directory.Delete(temp, recursive: true);
				else
					Console.Error.WriteLine($"Isolated temporary files retained for inspection: {temp}");
			}
		}
	}

	private static void InspectLineFailure(AutomationElement window, Process process, string logPath)
	{
		DateTime deadline = DateTime.UtcNow.AddSeconds(90);
		AutomationElement? error;
		do
		{
			if (process.HasExited)
				throw new InvalidOperationException("The application exited before reporting the line-information failure.");
			error = window.FindFirstDescendant(c => c.ByAutomationId("MessageDialogText"));
			if (error is { IsOffscreen: false })
				break;
			Thread.Sleep(250);
		} while (DateTime.UtcNow < deadline);
		if (error is not { IsOffscreen: false })
			throw new TimeoutException($"The line-information error dialog did not appear in window '{window.Name}' (dialog element found: {error != null}).");
		if (error.Name != "ErrorCode=0x0E000034")
			throw new InvalidOperationException($"Unexpected startup error: {error.Name}");
		string detail = RequiredElement(window, "MessageDialogDetail").Name;
		if (detail is not ("ライン情報が取得できません" or "Unable to get line information."))
			throw new InvalidOperationException($"Unexpected line-information explanation: {detail}");
		string log = ReadLog(logPath);
		if (!log.Contains("[ERROR] NeximDB LCU list=", StringComparison.Ordinal)
			|| log.Contains("LoadLineInfo End", StringComparison.Ordinal))
			throw new InvalidOperationException("The database failure was not logged or was treated as a successful load.");
		InvokeButton(window, "MessageDialogOkButton");
		deadline = DateTime.UtcNow.AddSeconds(15);
		while (DateTime.UtcNow < deadline
			&& window.FindFirstDescendant(c => c.ByAutomationId("MessageDialogText")) is { IsOffscreen: false })
			Thread.Sleep(100);
		if (window.FindFirstDescendant(c => c.ByAutomationId("MessageDialogText")) is { IsOffscreen: false })
			throw new TimeoutException("The startup error dialog did not close.");
		if (RequiredElement(window, "TargetTree").AsTree().Items.Length != 0
			|| RequiredElement(window, "StartTransferButton").IsEnabled)
			throw new InvalidOperationException("A target or enabled transfer button remained after the startup failure.");
		Console.WriteLine("PASS: GUI-001 database failure shows an error, logs the cause, and prevents transfer.");
	}

	private static void InspectRefreshFailure(AutomationElement window, Tree tree, Line[] lines,
		FlaUI.Core.Application application, UIA3Automation automation, Process process, string logPath, string temp,
		bool injectException)
	{
		Line line = lines.Single(item => item.Name == "LINE-1");
		Machine[] machines = line.Machines ?? throw new InvalidOperationException("LCU machine information is unavailable.");
		foreach (TreeItem item in tree.Items)
			SetTreeSelection(tree, item, false);
		TreeItem lineItem = FindUnique(tree.Items, line.Name, "line");
		SetTreeSelection(tree, lineItem, true);
		Expand(lineItem);
		if (WaitForItems(lineItem, machines.Length).Length != machines.Length)
			throw new InvalidOperationException("The initial line tree was not loaded.");
		if (!WaitUntilReady(window, "StartTransferButton"))
			throw new InvalidOperationException("The test line was not selectable before refresh.");

		string faultPath = Path.Combine(temp, "fault.json");
		if (!File.Exists(faultPath + ".ready"))
			throw new InvalidOperationException("The fault-injection build is not enabled.");
		File.WriteAllText(faultPath + ".line", injectException ? "line-info-invalid-xml" : "line-info-failure");
		string before = ReadLog(logPath);
		InvokeLineRefresh(tree, lineItem, application, automation, process);

		DateTime deadline = DateTime.UtcNow.AddSeconds(90);
		AutomationElement? error = null;
		while (DateTime.UtcNow < deadline)
		{
			if (process.HasExited)
				throw new InvalidOperationException("The application exited during line refresh.");
			error = window.FindFirstDescendant(c => c.ByAutomationId("MessageDialogText"));
			if (error is { IsOffscreen: false }) break;
			Thread.Sleep(100);
		}
		if (error is not { IsOffscreen: false } || !File.Exists(faultPath + ".line.applied"))
			throw new TimeoutException("The injected refresh failure was not displayed.");
		string text = error.Name;
		string detail = RequiredElement(window, "MessageDialogDetail").Name;
		if (!(text.Contains("LINE-1", StringComparison.Ordinal)
			&& (detail.Contains("ライン情報", StringComparison.Ordinal) || detail.Contains("line information", StringComparison.OrdinalIgnoreCase))))
			throw new InvalidOperationException($"Unexpected refresh failure message: {text}; {detail}");
		InvokeButton(window, "MessageDialogOkButton");
		deadline = DateTime.UtcNow.AddSeconds(30);
		while (DateTime.UtcNow < deadline && !ReadLog(logPath)[before.Length..].Contains("[ERROR] LINE-1:", StringComparison.Ordinal))
			Thread.Sleep(100);
		if (!ReadLog(logPath)[before.Length..].Contains("[ERROR] LINE-1:", StringComparison.Ordinal))
			throw new InvalidOperationException("Line refresh failure was not logged.");
		deadline = DateTime.UtcNow.AddSeconds(30);
		while (DateTime.UtcNow < deadline && TryFind(window, "StartTransferButton") == null)
			Thread.Sleep(100);
		if (TryFind(window, "StartTransferButton") == null)
		{
			AutomationElement? blocking = window.FindFirstDescendant(c => c.ByAutomationId("MessageDialogText"));
			throw new TimeoutException("The transfer button was not found after dismissing the refresh error; "
				+ $"visible message: {blocking?.Name ?? "(none)"}. {SaveWindowDiagnostics(window, logPath)}");
		}
		lineItem = FindUnique(tree.Items, line.Name, "line after failed refresh");
		if (FindTreeCheckBox(lineItem, line.Name).IsChecked != false || lineItem.Items.Length != 0
			|| RequiredElement(window, "StartTransferButton").IsEnabled)
			throw new InvalidOperationException("The stale line remained selected after its refresh failed.");
		SetTreeSelection(tree, lineItem, true);
		if (lineItem.Items.Length != 0 || RequiredElement(window, "StartTransferButton").IsEnabled)
			throw new InvalidOperationException("The failed line can be selected as a transfer target.");
		InvokeLineRefresh(tree, lineItem, application, automation, process);
		deadline = DateTime.UtcNow.AddSeconds(90);
		do
		{
			if (process.HasExited)
				throw new InvalidOperationException("The application exited during line recovery.");
			lineItem = FindUnique(tree.Items, line.Name, "line during recovery");
			if (lineItem.Items.Length == machines.Length &&
				TryFind(window, "StartTransferButton") is { IsEnabled: true })
				break;
			Thread.Sleep(100);
		} while (DateTime.UtcNow < deadline);
		if (lineItem.Items.Length != machines.Length ||
			TryFind(window, "StartTransferButton") is not { IsEnabled: true })
			throw new TimeoutException("The line did not recover after a successful refresh.");
		Console.WriteLine("PASS: GUI-001 refresh failure is displayed, logged and removes the stale line from selection; a later refresh recovers it.");
	}

	private static void InvokeLineRefresh(Tree tree, TreeItem lineItem, FlaUI.Core.Application application,
		UIA3Automation automation, Process process) =>
		InvokeTreeRefresh(tree, lineItem, application, automation, process, "RefreshLineInformation");

	private static void InvokeTreeRefresh(Tree tree, TreeItem lineItem, FlaUI.Core.Application application,
		UIA3Automation automation, Process process, string automationId)
	{
		AutomationElement label = RequiredElement(lineItem, "TargetTreeItemLabel");
		if (lineItem.Patterns.ScrollItem.IsSupported)
			lineItem.Patterns.ScrollItem.Pattern.ScrollIntoView();
		var point = label.GetClickablePoint();
		AutomationElement hit = automation.FromPoint(point);
		if (label.IsOffscreen || !tree.BoundingRectangle.Contains(point)
			|| hit.Properties.ProcessId.Value != process.Id)
			throw new InvalidOperationException("The line label cannot safely receive a context click.");
		label.RightClick();
		DateTime deadline = DateTime.UtcNow.AddSeconds(15);
		AutomationElement? menuItem = null;
		while (DateTime.UtcNow < deadline && menuItem == null)
		{
			menuItem = application.GetAllTopLevelWindows(automation)
				.Select(top => top.FindFirstDescendant(c => c.ByAutomationId(automationId)))
				.FirstOrDefault(item => item is { IsOffscreen: false });
			if (menuItem == null) Thread.Sleep(100);
		}
		if (menuItem == null)
			throw new TimeoutException($"The {automationId} context menu did not appear.");
		menuItem.Patterns.Invoke.Pattern.Invoke();
	}

	private static void InspectUpdateFolder(AutomationElement window, Tree tree, Line[] lines,
		UIA3Automation automation, Process process, string logPath, string temp)
	{
		string folder = Path.Combine(temp, "update-folder");
		Directory.CreateDirectory(folder);
		File.WriteAllText(Path.Combine(folder, "primary.bin"), "primary.bin");
		File.WriteAllText(Path.Combine(folder, "fuser.bin"), "fuser.bin");
		File.WriteAllText(Path.Combine(folder, "UpdateCommon.inf"),
			"[Palette]\r\nAttribute=0\r\nVersion=2.1\r\nPath=\\primary.bin\r\nFuserPath=\\fuser.bin\r\n"
			+ "[Palette_FPGA]\r\nAttribute=0\r\nVersion=3.1\r\nPath=\\missing.bin\r\n");
		AutomationElement menu = RequiredElement(window, "FileMenu");
		menu.Patterns.ExpandCollapse.Pattern.Expand();
		RequiredElement(window, "ReadUpdateDataMenuItem").AsMenuItem().Invoke();
		DateTime deadline = DateTime.UtcNow.AddSeconds(20);
		AutomationElement? dialog = null;
		do
		{
			if (process.HasExited)
				throw new InvalidOperationException("Application exited while opening the update folder dialog.");
			AutomationElement[] windows = window.AsWindow().ModalWindows
				.Where(item => item.Properties.ProcessId.ValueOrDefault == process.Id
					&& item.Properties.ClassName.ValueOrDefault == "#32770"
					&& !item.Properties.IsOffscreen.ValueOrDefault)
				.ToArray();
			if (windows.Length == 1)
				dialog = windows[0];
			if (dialog != null)
				break;
			Thread.Sleep(100);
		} while (DateTime.UtcNow < deadline);
		if (dialog == null)
		{
			var windows = automation.GetDesktop().FindAllChildren(c => c.ByControlType(ControlType.Window))
				.Where(item => item.Properties.ProcessId.ValueOrDefault == process.Id
					&& !item.Properties.IsOffscreen.ValueOrDefault)
				.Select(item => $"{item.Name} [{item.Properties.ClassName.ValueOrDefault}]");
			throw new TimeoutException($"The update folder dialog did not appear; application windows: {string.Join(", ", windows)}.");
		}
		AutomationElement input = dialog.FindFirstDescendant(c => c.ByAutomationId("1152"))
			?? throw new InvalidOperationException("The folder dialog does not expose its filename input. Dialog: "
				+ $"{dialog.Properties.Name.ValueOrDefault} [{dialog.Properties.ClassName.ValueOrDefault}]; children: "
				+ string.Join(", ", dialog.FindAllChildren().Select(item =>
					$"{item.Properties.Name.ValueOrDefault} [{item.Properties.AutomationId.ValueOrDefault}, {item.Properties.ClassName.ValueOrDefault}]")));
		if (!input.Patterns.Value.IsSupported)
			throw new InvalidOperationException("The folder dialog filename input is not editable.");
		input.Focus();
		input.Patterns.Value.Pattern.SetValue(folder);
		Keyboard.Press(FlaUI.Core.WindowsAPI.VirtualKeyShort.RETURN);
		Thread.Sleep(1500);
		if (!ReadLog(logPath).Contains("FileOpenCommand=", StringComparison.Ordinal))
		{
			AutomationElement? picker = window.AsWindow().ModalWindows
				.FirstOrDefault(item => item.Properties.ProcessId.ValueOrDefault == process.Id
					&& item.Properties.ClassName.ValueOrDefault == "#32770");
			if (picker != null)
			{
				AutomationElement accept = picker.FindFirstDescendant(c => c.ByAutomationId("1"))
					?? throw new InvalidOperationException("The folder dialog does not expose its accept button.");
				accept.AsButton().Invoke();
			}
		}
		deadline = DateTime.UtcNow.AddSeconds(30);
		while (DateTime.UtcNow < deadline)
		{
			if (process.HasExited)
				throw new InvalidOperationException("Application exited while loading update data.");
			if (RequiredElement(window, "UpdateDataFolderStatus").Name == folder
				&& ReadLog(logPath).Contains($"Load BackupData={folder}", StringComparison.Ordinal))
				break;
			Thread.Sleep(100);
		}
		if (RequiredElement(window, "UpdateDataFolderStatus").Name != folder)
			throw new TimeoutException($"The selected update folder did not appear in the status bar: {RequiredElement(window, "UpdateDataFolderStatus").Name}.");
		string log = ReadLog(logPath);
		string warning = $"[WARNING] Update file not found (update data UpdateCommon.inf): {folder}\\missing.bin";
		if (!log.Contains($"Load BackupData={folder}", StringComparison.Ordinal)
			|| !log.Contains(warning, StringComparison.Ordinal))
			throw new InvalidOperationException("Folder load or missing-file warning was not logged.");
		AutomationElement executionLog = RequiredElement(window, "ExecutionLog");
		if (!executionLog.FindAllDescendants().Any(item =>
			(item.Properties.Name.ValueOrDefault ?? "").Contains(warning, StringComparison.Ordinal)))
			throw new InvalidOperationException("The missing-file warning was not found in the GUI execution log.");
		AutomationElement grid = WaitForElement(window, "VersionList", logPath, process);
		if (!grid.Patterns.Grid.IsSupported || grid.Patterns.Grid.Pattern.RowCount.Value != 2)
			throw new InvalidOperationException("Update version list does not contain the two fixture units.");
		var rows = grid.FindAllDescendants(c => c.ByControlType(ControlType.DataItem))
			.Select(row => row.FindAllDescendants(c => c.ByControlType(ControlType.Text))
				.Select(item => item.Name).ToArray()).ToArray();
		foreach ((string unit, string version) in new[] { ("Palette", "2.1"), ("Palette_FPGA", "3.1") })
			if (!rows.Any(row => row.Contains(unit, StringComparer.Ordinal) && row.Contains(version, StringComparer.Ordinal)))
				throw new InvalidOperationException($"Update version list does not show {unit} with version {version}.");

		Line line = lines.Single(item => item.Name == "LINE-1");
		Machine[] machines = line.Machines ?? throw new InvalidOperationException("LINE-1 machine information is unavailable.");
		Machine machine = machines.Single(item => item.Name == "Machine_1");
		TreeItem lineItem = FindUnique(tree.Items, line.Name, "line");
		Expand(lineItem);
		TreeItem machineItem = FindUnique(WaitForItems(lineItem, machines.Length), machine.Name, "machine");
		Expand(machineItem);
		TreeItem module = FindUnique(WaitForItems(machineItem, machine.Modules.Length), "1-L", "module");
		ClickLabel(tree, module);
		AutomationElement unitGrid = WaitForElement(window, "ModuleUnitGrid", logPath, process, module.Name);
		VerifyInformationRead(logPath, 1);
		AutomationElement host = RequiredElement(window, "ModuleGroupHost");
		UnitSnapshot snapshot = ReadUnitSnapshot(unitGrid, host);
		var valid = snapshot.Rows.Single(row => row.Key.Unit == "Palette");
		var missing = snapshot.Rows.Single(row => row.Key.Unit == "Palette_FPGA");
		if (!valid.Value || missing.Value || snapshot.Units.ContainsKey(missing.Key))
			throw new InvalidOperationException("Expected Palette selectable and missing-file Palette_FPGA unselectable.");
		SetChecked(unitGrid, RequiredElement(unitGrid, "UnitSelectAll").AsCheckBox(), true);
		UnitSnapshot selected = ReadUnitSnapshot(unitGrid, host);
		if (selected.Units[valid.Key] != true || selected.Units.ContainsKey(missing.Key))
			throw new InvalidOperationException("Selecting ALL did not select only eligible update units.");
		Console.WriteLine("PASS: GUI-002 folder selection, version display, missing-file warning, and unselectable missing-file unit.");
	}

	public static int RunOptions(string executable, string launchSettings, string logPath, bool virtualFixture = false,
		string? virtualInspectionId = null)
	{
		if (virtualInspectionId != null && (!virtualFixture || virtualInspectionId is not ("GUI-030" or "GUI-031" or "GUI-033")))
			throw new ArgumentException("Unsupported individual virtual inspection ID.", nameof(virtualInspectionId));
		string fullPath = Path.GetFullPath(logPath);
		string directory = Path.GetDirectoryName(fullPath)!;
		string stem = Path.GetFileNameWithoutExtension(fullPath);
		string extension = Path.GetExtension(fullPath);
		string? virtualFolder = virtualFixture ? CreateVirtualOptionsFixture(directory) : null;
		var results = new Dictionary<(bool Unit, bool Version), Dictionary<string, UnitSnapshot>>();
		var paths = new Dictionary<(bool Unit, bool Version), string>();
		foreach (bool unit in new[] { false, true })
			foreach (bool version in new[] { false, true })
			{
				string path = Path.Combine(directory, $"{stem}-unit{(unit ? 1 : 0)}-version{(version ? 1 : 0)}{extension}");
				if (File.Exists(path))
					throw new IOException($"The GUI test log already exists: {path}");
				paths.Add((unit, version), path);
			}
		foreach (var pair in paths)
		{
			Console.WriteLine($"Testing ignore_unit={pair.Key.Unit}, ignore_version={pair.Key.Version}.");
			var snapshots = new Dictionary<string, UnitSnapshot>(StringComparer.Ordinal);
			Run(executable, launchSettings, pair.Value, optionSnapshots: snapshots,
				ignoreUnit: pair.Key.Unit, ignoreVersion: pair.Key.Version, virtualOptionsFolder: virtualFolder,
				virtualInspectionId: virtualInspectionId);
			results.Add(pair.Key, snapshots);
		}
		return virtualInspectionId != null || CompareOptions(results, paths) ? 0 : 3;
	}

	private static string CreateVirtualOptionsFixture(string directory)
	{
		string root = Path.Combine(directory, "options-fixture");
		if (Directory.Exists(root))
			throw new IOException("The virtual options fixture already exists.");
		string peripheral = Path.Combine(root, "Fuji", "System3", "Program", "Peripheral");
		Directory.CreateDirectory(peripheral);
		string[] names = ["same", "different", "unregistered", "ungrouped", "blocked", "missing"];
		foreach (string name in names.Where(name => name != "missing"))
			File.WriteAllText(Path.Combine(peripheral, name + ".bin"), name + ".bin", Encoding.ASCII);
		string coplaDirectory = Path.Combine(peripheral, "Copla");
		Directory.CreateDirectory(coplaDirectory);
		File.WriteAllText(Path.Combine(coplaDirectory, "copla_app.bin"), "copla_app.bin", Encoding.ASCII);
		string trayPlcDirectory = Path.Combine(peripheral, "TrayPLC", "PRG");
		Directory.CreateDirectory(trayPlcDirectory);
		File.WriteAllText(Path.Combine(trayPlcDirectory, "trayplc.bin"), "trayplc.bin", Encoding.ASCII);
		string prefix = "/Fuji/System3/Program/Peripheral/";
		string[] units = ["Same", "Different", "Unregistered", "Ungrouped", "Blocked", "Missing"];
		string Section(string unit, string version, string attribute) =>
			$"[Option{unit}]\nVersion={version}\nAttribute={attribute}\nPath={prefix}{unit.ToLowerInvariant()}.bin\n";
		File.WriteAllText(Path.Combine(peripheral, "UpdateCommon.inf"),
			string.Concat(units.Select(unit => Section(unit, "2", "0")))
			+ $"[TrayPLC]\nVersion=2\nAttribute=0\nPath={prefix}TrayPLC/PRG/trayplc.bin\n"
			+ $"[Copla_App]\nVersion=2\nAttribute=0\nPath={prefix}Copla/copla_app.bin\n");
		File.WriteAllText(Path.Combine(root, "installed.inf"),
			Section("Same", "2", "0") + Section("Different", "1", "0")
			+ Section("Ungrouped", "1", "0") + Section("Blocked", "1", "2") + Section("Missing", "1", "0")
			+ $"[TrayPLC]\nVersion=1\nAttribute=0\nPath={prefix}TrayPLC/PRG/trayplc.bin\n"
			+ $"[Copla_App]\nVersion=1\nAttribute=0\nPath={prefix}Copla/copla_app.bin\n");
		var config = new
		{
			units = units.Where(unit => unit != "Ungrouped").Select(unit => new
			{
				name = new Dictionary<string, string> { ["*"] = "Virtual-" + unit },
				components = new[] { "Option" + unit }, mode = "File", files = Array.Empty<string>()
			}).ToArray()
		};
		File.WriteAllText(Path.Combine(root, "groups.json"), JsonSerializer.Serialize(config));
		return root;
	}

	private static void VerifyVirtualOptionRows(Dictionary<string, UnitSnapshot> snapshots, bool ignoreUnit, bool ignoreVersion,
		string? inspectionId)
	{
		foreach ((string module, UnitSnapshot snapshot) in snapshots)
		{
			void Check(string group, string unit, bool? selectable)
			{
				bool exists = snapshot.Rows.TryGetValue((group, "Option" + unit), out bool actual);
				if (exists != selectable.HasValue || (exists && actual != selectable))
					throw new InvalidOperationException($"{module}: Option{unit} expected {(selectable?.ToString() ?? "absent")}, found {(exists ? actual.ToString() : "absent")}.");
			}
			if (inspectionId == null)
			{
				Check("Virtual-Same", "Same", ignoreVersion ? true : null);
				Check("Virtual-Different", "Different", true);
				Check("Unknown", "Ungrouped", ignoreUnit);
				Check("Virtual-Blocked", "Blocked", false);
				Check("Virtual-Missing", "Missing", false);
			}
			if (inspectionId is null or "GUI-031")
			{
				Check("Virtual-Unregistered", "Unregistered", ignoreUnit);
				var uninstalledKey = ("Virtual-Unregistered", "OptionUnregistered");
				if (!snapshot.PreviousVersions.TryGetValue(uninstalledKey, out string? previousVersion)
					|| previousVersion != "未インストール")
					throw new InvalidOperationException(
						$"{module}: OptionUnregistered previous version must be 未インストール.");
			}
			if (inspectionId is null or "GUI-030")
			{
				var unsupported = snapshot.Rows.Where(row => row.Key.Unit == "Copla_App").ToArray();
				if (unsupported.Length != 1 || unsupported[0].Value)
					throw new InvalidOperationException($"{module}: Copla_App must be visible and unselectable.");
				if (!snapshot.Statuses.TryGetValue(unsupported[0].Key, out string? status) || status != "未サポート")
					throw new InvalidOperationException($"{module}: Copla_App status must be 未サポート; found {status ?? "(status not exposed on row)"}.");
			}
			if (inspectionId is null or "GUI-033")
			{
				var trayPlc = snapshot.Rows.Where(row => row.Key.Unit == "TrayPLC").ToArray();
				if (trayPlc.Length != 1 || trayPlc[0].Value)
					throw new InvalidOperationException($"{module}: TrayPLC must be visible and unselectable.");
				if (!snapshot.Statuses.TryGetValue(trayPlc[0].Key, out string? trayPlcStatus)
					|| trayPlcStatus != "未サポート")
					throw new InvalidOperationException($"{module}: TrayPLC status must be 未サポート; found {trayPlcStatus ?? "(status not exposed on row)"}.");
			}
		}
		if (ignoreUnit && (inspectionId is null or "GUI-031"))
			Console.WriteLine("PASS: GUI-031 uninstalled display and ignore_unit selection behavior.");
		if (inspectionId is null or "GUI-033")
			Console.WriteLine("PASS: GUI-033 TrayPLC is visible, unselectable, and marked 未サポート.");
	}

	private static void VerifyUnsupportedMachineDisplay(Tree tree, Line[] lines, string faultPath)
	{
		if (!File.Exists(faultPath + ".ready") || !File.Exists(faultPath + ".line.applied"))
			throw new InvalidOperationException("The unsupported-machine line-info fixture was not applied.");
		Line line = lines.Single(item => item.Name == "LINE-1");
		Machine machine = line.Machines?.Single(item => item.Name == "Machine_1")
			?? throw new InvalidOperationException("LINE-1 / Machine_1 is unavailable.");
		TreeItem lineItem = FindUnique(tree.Items, line.Name, "line");
		Expand(lineItem);
		TreeItem machineItem = FindUnique(
			WaitForItems(lineItem, line.Machines!.Length),
			machine.Name,
			"machine");
		string? status = machineItem.Properties.ItemStatus.ValueOrDefault;
		if (status != "未サポート")
			throw new InvalidOperationException($"Unexpected unsupported-machine status: {(string.IsNullOrEmpty(status) ? "(not exposed)" : status)}.");

		CheckBox checkBox = FindTreeCheckBox(machineItem, machine.Name);
		if (checkBox.IsChecked != false)
			throw new InvalidOperationException("The unsupported machine was selected on initial display.");
		SetChecked(tree, checkBox, true);
		if (checkBox.IsChecked != false)
			throw new InvalidOperationException("The unsupported machine could be selected.");
		Console.WriteLine("PASS: GUI-032 unsupported machine is visible, marked 未サポート, and unselectable.");
	}

	private static void CheckSafeToStart()
	{
		Process[] running = Process.GetProcessesByName("WpfApp1_cmd");
		try
		{
			if (running.Length != 0)
				throw new InvalidOperationException("An application instance is already running. The test was not started.");
		}
		finally
		{
			foreach (Process process in running)
				process.Dispose();
		}
	}

	private static Dictionary<string, string> ReadOptions(string path)
	{
		using var json = JsonDocument.Parse(File.ReadAllText(path));
		string args = json.RootElement.GetProperty("profiles").GetProperty("WpfApp1_cmd")
			.GetProperty("commandLineArgs").GetString()
			?? throw new InvalidDataException("Launch profile has no command-line arguments.");
		string[] allowed = ["--dataFolder", "--dbName", "--dbHost", "--dbUser", "--dbPass"];
		var options = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (string raw in args.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
		{
			string[] pair = raw.Trim().Split('=', 2);
			if (pair.Length == 2 && allowed.Contains(pair[0], StringComparer.Ordinal))
				options.Add(pair[0], pair[1]);
		}
		foreach (string required in new[] { "--dataFolder", "--dbName", "--dbUser", "--dbPass" })
			if (!options.TryGetValue(required, out string? value) || string.IsNullOrWhiteSpace(value))
				throw new InvalidDataException($"The launch profile must define {required}.");
		return options;
	}

	internal static int ProbeLines(string launchSettings, string outputPath)
	{
		Line[] lines = LoadExpected(ReadOptions(launchSettings), out _);
		if (lines.Length == 0)
			throw new InvalidOperationException("The database returned no eligible lines.");
		using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write);
		JsonSerializer.Serialize(output, lines.Select(line => new { name = line.Name, available = line.Machines != null }));
		return 0;
	}

	private static Line[] LoadExpected(Dictionary<string, string> options, out int totalLineCount, string? targetLine = null)
	{
		var builder = new OracleConnectionStringBuilder
		{
			UserID = options["--dbUser"],
			Password = options["--dbPass"],
			DataSource = $"{options.GetValueOrDefault("--dbHost", "localhost:1521")}/{options["--dbName"]}"
		};
		var targets = new List<Target>();
		try
		{
			using var connection = new OracleConnection(builder.ConnectionString);
			connection.Open();
			var rows = new List<(string Name, int ComputerId)>();
			using (var command = new OracleCommand("select * from LINE WHERE JOBID=0 AND ACTIVEFLG=1", connection))
			using (var reader = command.ExecuteReader())
				while (reader.Read())
					rows.Add((reader.GetString(2), reader.GetInt32(18)));
			foreach (var row in rows)
			{
				using var command = new OracleCommand("select * from COMPUTER WHERE COMPUTERID=:computerId", connection);
				command.Parameters.Add("computerId", row.ComputerId);
				using var reader = command.ExecuteReader();
				while (reader.Read())
					targets.Add(new(row.Name, reader.GetString(1)));
			}
		}
		catch (OracleException error)
		{
			throw new InvalidOperationException($"Nexim database query failed (ORA-{error.Number:D5}).");
		}

		totalLineCount = targets.Count;
		if (targetLine != null)
		{
			if (targets.Count(target => target.Line == targetLine) != 1)
				throw new InvalidOperationException($"The target line is missing or not unique in the database: {targetLine}");
			targets = targets.Where(target => target.Line == targetLine).ToList();
		}

		using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
		var lines = new List<Line>();
		foreach (Target target in targets)
		{
			Console.WriteLine($"Reading LCU information for line: {target.Line}");
			string? xml = LineConnectivityProbe.Read(client, target.Host, target.Line);
			if (xml == null)
			{
				lines.Add(new(target.Line, null, target.Host));
				continue;
			}
			XElement root = XDocument.Parse(xml).Root
				?? throw new InvalidDataException($"LCU line information is empty: {target.Line}");
			XElement line = root.Element("line")
				?? throw new InvalidDataException($"LCU line information is missing: {target.Line}");
			XElement machines = line.Element("machines")
				?? throw new InvalidDataException($"LCU machines are missing: {target.Line}");
			lines.Add(new(target.Line, machines.Elements("machine").Select(machine =>
				new Machine(Required(machine, "machineName"),
					(machine.Element("bases") ?? throw new InvalidDataException("Machine bases are missing."))
						.Elements("base")
						.SelectMany(item => (item.Element("modules")
							?? throw new InvalidDataException("Base modules are missing.")).Elements("module"))
						.Select(module => Required(module, "dispModule"))
						.ToArray())).ToArray(), target.Host));
		}
		return lines.ToArray();
	}

	private static string Required(XElement node, string name) =>
		node.Element(name)?.Value is { Length: > 0 } value
			? value : throw new InvalidDataException($"Missing XML element: {name}");

	private static Tree WaitForTree(AutomationElement window, Process process, int expectedCount, string logPath)
	{
		DateTime deadline = DateTime.UtcNow.AddSeconds(120);
		do
		{
			if (process.HasExited)
				throw new InvalidOperationException($"The application exited before the tree loaded (exit code {process.ExitCode}).");
			AutomationElement? error = window.FindFirstDescendant(c => c.ByAutomationId("MessageDialogText"));
			if (error != null && !error.IsOffscreen)
				throw new InvalidOperationException($"The application displayed an error: {error.Name}");
			AutomationElement? element = window.FindFirstDescendant(c => c.ByAutomationId("TargetTree"));
			if (element != null && element.AsTree().Items.Length == expectedCount
				&& LoadFinished(logPath))
				return element.AsTree();
			Thread.Sleep(250);
		} while (DateTime.UtcNow < deadline);
		throw new TimeoutException("The target tree did not load within 120 seconds.");
	}

	private static bool LoadFinished(string logPath)
	{
		if (!File.Exists(logPath))
			return false;
		return ReadLog(logPath).Contains("LoadLineInfo End", StringComparison.Ordinal);
	}

	private static string ReadLog(string path)
	{
		using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
		using var reader = new StreamReader(stream);
		return reader.ReadToEnd();
	}

	private static void Compare(Tree tree, Line[] expected)
	{
		foreach (Line line in expected)
		{
			TreeItem lineItem = FindUnique(tree.Items, line.Name, "line");
			if (line.Machines == null)
				continue;
			Expand(lineItem);
			TreeItem[] machines = WaitForItems(lineItem, line.Machines.Length);
			CheckCount(machines.Length, line.Machines.Length, line.Name);
			foreach (Machine machine in line.Machines)
			{
				TreeItem machineItem = FindUnique(machines, machine.Name, "machine");
				Expand(machineItem);
				TreeItem[] modules = WaitForItems(machineItem, machine.Modules.Length);
				CheckCount(modules.Length, machine.Modules.Length, $"{line.Name}/{machine.Name}");
				string[] actualNames = modules.Select(module => module.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray();
				string[] expectedNames = machine.Modules.OrderBy(name => name, StringComparer.Ordinal).ToArray();
				if (!actualNames.SequenceEqual(expectedNames))
					throw new InvalidOperationException($"Module names differ: {line.Name}/{machine.Name}.");
			}
		}
	}

	private static TreeItem FindUnique(TreeItem[] items, string name, string kind)
	{
		TreeItem[] matches = items.Where(item => item.Name == name).ToArray();
		return matches.Length == 1 ? matches[0]
			: throw new InvalidOperationException($"Expected one {kind} named {name}, found {matches.Length}.");
	}

	private static void Expand(TreeItem item)
	{
		if (item.ExpandCollapseState == ExpandCollapseState.Collapsed)
			item.Expand();
	}

	private static TreeItem[] WaitForItems(TreeItem parent, int count)
	{
		DateTime deadline = DateTime.UtcNow.AddSeconds(30);
		TreeItem[] items;
		do
		{
			items = parent.Items;
			if (items.Length == count)
				return items;
			Thread.Sleep(200);
		} while (DateTime.UtcNow < deadline);
		return items;
	}

	private static void CheckCount(int actual, int expected, string label)
	{
		if (actual != expected)
			throw new InvalidOperationException($"Tree count differs for {label}: expected {expected}, found {actual}.");
	}

	private static void InspectModules(AutomationElement window, Tree tree, Line[] lines, string logPath, Process process)
	{
		Line line = lines.Single(item => item.Name == "LINE-1");
		Machine[] machines = line.Machines
			?? throw new InvalidOperationException("LCU machine information is unavailable for LINE-1.");
		Machine machine = machines.Single(item => item.Name == "Machine_1");
		CheckCount(machine.Modules.Length, 4, "LINE-1/Machine_1 modules");
		foreach (TreeItem item in tree.Items)
			if (item.ExpandCollapseState == ExpandCollapseState.Expanded)
				item.Collapse();
		if (tree.Patterns.Scroll.IsSupported && tree.Patterns.Scroll.Pattern.VerticallyScrollable.Value)
			tree.Patterns.Scroll.Pattern.SetScrollPercent(-1, 0);
		TreeItem lineItem = FindUnique(tree.Items, line.Name, "line");
		Expand(lineItem);
		TreeItem machineItem = FindUnique(WaitForItems(lineItem, machines.Length), machine.Name, "machine");
		Expand(machineItem);

		int informationReads = 0;
		foreach (string name in machine.Modules)
		{
			ClickLabel(tree, machineItem);
			WaitForElement(window, "MachineModuleGrid", logPath, process);
			TreeItem moduleItem = FindUnique(WaitForItems(machineItem, 4), name, "module");
			ClickLabel(tree, moduleItem);
			AutomationElement grid = WaitForElement(window, "ModuleUnitGrid", logPath, process, name);
			VerifyInformationRead(logPath, ++informationReads);
			AutomationElement[] rows = grid.FindAllDescendants(c => c.ByControlType(ControlType.DataItem));
			if (rows.Length == 0)
				throw new InvalidOperationException($"Module {name}: unit information was empty or not accessible.");
			Console.WriteLine($"PASS: module {name} information displayed ({rows.Length} visible rows).");
		}

		ClickLabel(tree, machineItem);
		AutomationElement machineGrid = WaitForElement(window, "MachineModuleGrid", logPath, process);
		CheckBox all = RequiredElement(machineGrid, "MachineModuleSelectAll").AsCheckBox();
		CheckBox[] modules = machineGrid.FindAllDescendants(c => c.ByAutomationId("MachineModuleSelect"))
			.Select(element => element.AsCheckBox()).ToArray();
		CheckCount(modules.Length, 4, "machine module checkboxes");
		if (!machine.Modules.OrderBy(name => name, StringComparer.Ordinal)
			.SequenceEqual(modules.Select(item => item.Name).OrderBy(name => name, StringComparer.Ordinal)))
			throw new InvalidOperationException("Machine grid module names do not match the LCU.");

		SetChecked(machineGrid, all, false);
		VerifySelection(all, modules, false, false);
		VerifyTreeSelection(machineItem, modules, false);
		SetChecked(machineGrid, all, true);
		VerifySelection(all, modules, true, true);
		VerifyTreeSelection(machineItem, modules, true);
		SetChecked(machineGrid, modules[0], false);
		if (all.IsChecked != null || modules.Count(item => item.IsChecked == true) != 3
			|| modules.Count(item => item.IsChecked == false) != 1)
			throw new InvalidOperationException("Partial selection did not produce three selected modules and an indeterminate ALL checkbox.");
		VerifyTreeSelection(machineItem, modules, null);
		Console.WriteLine("PASS: module ALL select/deselect, partial selection (3/4), and tree synchronization verified.");
	}

	private static void InspectModuleVersions(AutomationElement window, Tree tree, Line[] lines, Process process,
		string logPath, string updateInf)
	{
		Line line = lines.Single(item => item.Name == "LINE-1");
		Machine[] machines = line.Machines ?? throw new InvalidOperationException("LINE-1 machine information is unavailable.");
		Machine machine = machines.Single(item => item.Name == "Machine_1");
		string[] modules = ["1-L", "2-L", "3-L", "4-L"];
		if (!machine.Modules.ToHashSet(StringComparer.Ordinal).SetEquals(modules))
			throw new InvalidOperationException("Machine_1 modules do not match the approved fixture.");
		Dictionary<string, string> updates = ReadInfVersions(updateInf);
		TreeItem lineItem = FindUnique(tree.Items, line.Name, "line");
		Expand(lineItem);
		TreeItem machineItem = FindUnique(WaitForItems(lineItem, machines.Length), machine.Name, "machine");
		Expand(machineItem);
		for (int index = 0; index < modules.Length; index++)
		{
			string name = modules[index];
			string snapshotInf = Path.Combine(Path.GetDirectoryName(logPath)!, $"original-192.168.50.{11 + index}-Fuji",
				"System3", "Program", "Peripheral", "UpdateCommon.inf");
			Dictionary<string, string> installed = ReadInfVersions(snapshotInf);
			TreeItem module = FindUnique(WaitForItems(machineItem, modules.Length), name, "module");
			ClickLabel(tree, module);
			AutomationElement grid = WaitForElement(window, "ModuleUnitGrid", logPath, process, name);
			VerifyInformationRead(logPath, index + 1);
			var displayed = new Dictionary<(string Group, string Unit), (string Previous, string Update)>();
			int installedCount = 0;
			bool scrollable = grid.Patterns.Scroll.IsSupported && grid.Patterns.Scroll.Pattern.VerticallyScrollable.Value;
			foreach (int percent in scrollable ? Enumerable.Range(0, 21).Select(value => value * 5) : [0])
			{
				if (scrollable)
					grid.Patterns.Scroll.Pattern.SetScrollPercent(-1, percent);
				Thread.Sleep(100);
				foreach (AutomationElement row in grid.FindAllDescendants(c => c.ByAutomationId("UnitRow")))
				{
					if (!updates.TryGetValue(row.Name, out string? update))
						throw new InvalidOperationException($"{name}: displayed unit {row.Name} is absent from update INF.");
					string actualPrevious = RequiredElement(row, "UnitPreviousVersion").Name;
					string actualUpdate = RequiredElement(row, "UnitUpdateVersion").Name;
					bool isInstalled = installed.TryGetValue(row.Name, out string? previous);
					bool previousMatches = isInstalled
						? actualPrevious == (string.IsNullOrEmpty(previous) ? "N/A" : previous)
						: actualPrevious is "未インストール" or "Not installed";
					if (!previousMatches || actualUpdate != update)
						throw new InvalidOperationException($"{name}/{row.Name}: displayed versions do not match the saved INF files.");
					var key = (row.HelpText, row.Name);
					if (isInstalled && !displayed.ContainsKey(key))
						installedCount++;
					AddConsistent(displayed, key, (actualPrevious, actualUpdate));
				}
			}
			if (installedCount == 0)
				throw new InvalidOperationException($"{name}: no installed unit versions were available for independent comparison.");
			CheckCount(displayed.Count, grid.Patterns.Grid.Pattern.RowCount.Value, $"{name} version rows");
			ScrollGridToTop(grid);
			Console.WriteLine($"PASS: {name}: {displayed.Count} displayed unit versions ({installedCount} installed) match the device snapshot and update INF.");
		}
	}

	private static Dictionary<string, string> ReadInfVersions(string path)
	{
		Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
		var versions = new Dictionary<string, string>(StringComparer.Ordinal);
		var versionKeys = new HashSet<string>(StringComparer.Ordinal);
		string? section = null;
		foreach (string raw in File.ReadLines(path, Encoding.GetEncoding(932)))
		{
			string line = raw.Trim();
			if (line.StartsWith('[') && line.EndsWith(']'))
			{
				section = line[1..^1];
				if (!versions.TryAdd(section, ""))
					throw new InvalidDataException($"Duplicate INF section in {path}: {section}");
			}
			else if (section != null && line.StartsWith("Version=", StringComparison.OrdinalIgnoreCase))
			{
				if (!versionKeys.Add(section))
					throw new InvalidDataException($"Duplicate version in {path}: {section}");
				versions[section] = line["Version=".Length..].Trim();
			}
		}
		if (versions.Count == 0)
			throw new InvalidDataException($"No INF sections found: {path}");
		return versions;
	}

	private static void InspectModuleVersionFailure(AutomationElement window, Tree tree, Line[] lines,
		Process process, string logPath, string temp, bool inspectFallback)
	{
		string fault = Path.Combine(temp, "fault.json");
		if (!File.Exists(fault + ".ready"))
			throw new InvalidOperationException("The fault-injection test build is not enabled.");
		Line line = lines.Single(item => item.Name == "LINE-1");
		Machine[] machines = line.Machines ?? throw new InvalidOperationException("LINE-1 machine information is unavailable.");
		Machine machine = machines.Single(item => item.Name == "Machine_1");
		TreeItem lineItem = FindUnique(tree.Items, line.Name, "line");
		Expand(lineItem);
		TreeItem machineItem = FindUnique(WaitForItems(lineItem, machines.Length), machine.Name, "machine");
		Expand(machineItem);
		TreeItem module = FindUnique(WaitForItems(machineItem, machine.Modules.Length), "1-L", "module");
		File.WriteAllText(fault, """{"Mode":"download-failure","FileName":"UpdateCommon.inf"}""");
		ClickLabel(tree, module);
		DateTime deadline = DateTime.UtcNow.AddSeconds(90);
		AutomationElement? error;
		do
		{
			if (process.HasExited)
				throw new InvalidOperationException("The application exited during the device INF failure.");
			error = TryFind(window, "MessageDialogText");
			if (error is { IsOffscreen: false })
				break;
			Thread.Sleep(250);
		} while (DateTime.UtcNow < deadline);
		if (error is not { IsOffscreen: false } || error.Name != "ErrorCode=0x0E000004")
			throw new InvalidOperationException($"Expected error code 0E000004, found: {error?.Name}");
		if (!RequiredElement(window, "MessageDialogDetail").Name.Contains("UpdateCommon.inf", StringComparison.Ordinal)
			|| RequiredElement(window, "MessageDialogInfo").Name != "LINE-1:Machine_1:1-L"
			|| !File.Exists(fault + ".applied"))
			throw new InvalidOperationException("The expected INF download failure was not applied or explained.");
		InvokeButton(window, "MessageDialogOkButton");
		deadline = DateTime.UtcNow.AddSeconds(15);
		while (DateTime.UtcNow < deadline
			&& TryFind(window, "MessageDialogText") is { IsOffscreen: false })
			Thread.Sleep(100);
		if (TryFind(window, "MessageDialogText") is { IsOffscreen: false })
			throw new InvalidOperationException("The INF failure dialog did not close.");
		if (inspectFallback)
		{
			AutomationElement grid = WaitForElement(window, "ModuleUnitGrid", logPath, process, module.Name);
			if (!File.Exists(fault + ".applied"))
				throw new InvalidOperationException("The expected INF download failure was not applied.");
			var rows = new HashSet<(string Group, string Unit)>();
			bool scrollable = grid.Patterns.Scroll.IsSupported && grid.Patterns.Scroll.Pattern.VerticallyScrollable.Value;
			foreach (int percent in scrollable ? Enumerable.Range(0, 21).Select(value => value * 5) : [0])
			{
				if (scrollable)
					grid.Patterns.Scroll.Pattern.SetScrollPercent(-1, percent);
				Thread.Sleep(100);
				foreach (AutomationElement row in grid.FindAllDescendants(c => c.ByAutomationId("UnitRow")))
				{
					if (RequiredElement(row, "UnitPreviousVersion").Name != "Undefined")
						throw new InvalidOperationException($"Fallback version for {row.Name} was not displayed as Undefined.");
					rows.Add((row.HelpText, row.Name));
				}
			}
			if (rows.Count == 0)
				throw new InvalidOperationException("No fallback unit versions were displayed.");
			CheckCount(rows.Count, grid.Patterns.Grid.Pattern.RowCount.Value, "fallback version rows");
			string fallbackLog = ReadLog(logPath);
			if (fallbackLog.Split('\n').Any(entry => entry.StartsWith("[FTP]", StringComparison.Ordinal)
				&& entry.Contains(" download ", StringComparison.Ordinal)
				&& entry.Contains("UpdateCommon.inf", StringComparison.OrdinalIgnoreCase)
				&& entry.TrimEnd().EndsWith(": succeeded", StringComparison.Ordinal)))
				throw new InvalidOperationException("The failed device INF download was logged as successful.");
			Console.WriteLine($"PASS: GUI-012 administrator fallback shows Undefined for {rows.Count} rows and is not counted as device retrieval.");
			return;
		}
		string log = ReadLog(logPath);
		if (!log.Contains("[ERROR] LINE-1:Machine_1:1-L=", StringComparison.Ordinal)
			|| log.Contains("[Transfer] LINE-1;Machine_1;1-L=Start", StringComparison.Ordinal))
			throw new InvalidOperationException("The device INF failure was not logged or transfer was started.");
		if (TryFind(window, "ModuleUnitGrid") is { IsOffscreen: false })
			throw new InvalidOperationException("A unit list was presented as successfully loaded.");
		Console.WriteLine("PASS: GUI-012 user-mode device INF failure is reported and no unit list is presented.");
	}

	private static void InspectParents(AutomationElement window, Tree tree, Line[] lines, string logPath, Process process)
	{
		Line line = lines.Single(item => item.Name == "LINE-1");
		Machine[] machines = line.Machines
			?? throw new InvalidOperationException("LCU machine information is unavailable for LINE-1.");
		Machine machine = machines.Single(item => item.Name == "Machine_1");
		CheckCount(machine.Modules.Length, 4, "LINE-1/Machine_1 modules");
		if (!machine.Modules.Contains("1-L", StringComparer.Ordinal))
			throw new InvalidOperationException("Representative module 1-L was not found.");
		foreach (TreeItem item in tree.Items)
			if (item.ExpandCollapseState == ExpandCollapseState.Expanded)
				item.Collapse();
		if (tree.Patterns.Scroll.IsSupported && tree.Patterns.Scroll.Pattern.VerticallyScrollable.Value)
			tree.Patterns.Scroll.Pattern.SetScrollPercent(-1, 0);
		TreeItem lineItem = FindUnique(tree.Items, line.Name, "line");
		Expand(lineItem);
		TreeItem machineItem = FindUnique(WaitForItems(lineItem, machines.Length), machine.Name, "machine");
		Expand(machineItem);
		TreeItem module = FindUnique(WaitForItems(machineItem, 4), "1-L", "module");
		ClickLabel(tree, module);
		AutomationElement grid = WaitForElement(window, "ModuleUnitGrid", logPath, process, module.Name);
		VerifyInformationRead(logPath, 1);
		AutomationElement host = RequiredElement(window, "ModuleGroupHost");
		UnitSnapshot baseline = ReadUnitSnapshot(grid, host);
		if (baseline.Units.Count == 0)
			throw new InvalidOperationException("1-L has no selectable units for the parent-tree inspection.");

		foreach (TreeItem parent in new[] { machineItem, lineItem })
		{
			foreach (bool selected in new[] { false, true })
			{
				SetTreeSelection(tree, parent, selected);
				var expected = baseline.Units.ToDictionary(entry => entry.Key, _ => selected);
				VerifyUnitState(grid, host, lineItem, machineItem, module, baseline, expected,
					$"tree {parent.Name} {(selected ? "on" : "off")} / unit view");
			}
		}

		ClickLabel(tree, machineItem);
		AutomationElement machineGrid = WaitForElement(window, "MachineModuleGrid", logPath, process);
		CheckBox all = RequiredElement(machineGrid, "MachineModuleSelectAll").AsCheckBox();
		CheckBox[] modules = machineGrid.FindAllDescendants(c => c.ByAutomationId("MachineModuleSelect"))
			.Select(element => element.AsCheckBox()).ToArray();
		CheckCount(modules.Length, 4, "machine module checkboxes");
		if (!machine.Modules.ToHashSet(StringComparer.Ordinal).SetEquals(modules.Select(item => item.Name)))
			throw new InvalidOperationException("Machine grid module names do not match the LCU.");
		SetChecked(machineGrid, all, true);
		VerifySelection(all, modules, true, true);

		foreach (bool selected in new[] { false, true })
		{
			SetTreeSelection(tree, module, selected);
			CheckBox target = modules.Single(item => item.Name == module.Name);
			if (target.IsChecked != selected || modules.Any(item => item.Name != module.Name && item.IsChecked != true))
				throw new InvalidOperationException($"Tree module {(selected ? "on" : "off")} did not update only its machine-grid row.");
			bool? expectedAll = selected ? true : null;
			if (all.IsChecked != expectedAll)
				throw new InvalidOperationException("Machine-grid ALL did not reflect the tree module selection.");
			VerifyTreeSelection(machineItem, modules, expectedAll);
			VerifyTreeParent(lineItem, "tree module / machine view");
			Console.WriteLine($"PASS: tree module {(selected ? "on" : "off")} / machine view");
		}

		foreach (TreeItem parent in new[] { machineItem, lineItem })
		{
			foreach (bool selected in new[] { false, true })
			{
				SetTreeSelection(tree, parent, selected);
				VerifySelection(all, modules, selected, selected);
				VerifyTreeSelection(machineItem, modules, selected);
				VerifyTreeParent(lineItem, "tree parent / machine view");
				Console.WriteLine($"PASS: tree {parent.Name} {(selected ? "on" : "off")} / machine view");
			}
		}
		Console.WriteLine($"PASS: representative module {module.Name}, {baseline.Units.Count} selectable units.");
	}

	private static void InspectLiveTransfer(AutomationElement window, Tree tree, Line[] lines, string logPath,
		Process process, string? mismatchTemp)
	{
		Line line = lines.Single(item => item.Name == "LINE-1");
		Machine[] machines = line.Machines ?? throw new InvalidOperationException("LCU machine information is unavailable.");
		Machine machine = machines.Single(item => item.Name == "Machine_1");
		foreach (TreeItem item in tree.Items)
			SetTreeSelection(tree, item, false);
		TreeItem lineItem = FindUnique(tree.Items, line.Name, "line");
		Expand(lineItem);
		TreeItem machineItem = FindUnique(WaitForItems(lineItem, machines.Length), machine.Name, "machine");
		Expand(machineItem);
		TreeItem module = FindUnique(WaitForItems(machineItem, machine.Modules.Length), "1-L", "module");
		ClickLabel(tree, module);
		AutomationElement grid = WaitForElement(window, "ModuleUnitGrid", logPath, process, module.Name);
		VerifyInformationRead(logPath, 1);
		AutomationElement host = RequiredElement(window, "ModuleGroupHost");
		UnitSnapshot baseline = ReadUnitSnapshot(grid, host);
		var wanted = baseline.Units.Keys.Where(key => key.Group == "FM-65").Select(key => key.Unit).ToHashSet(StringComparer.Ordinal);
		if (!wanted.SetEquals(["Palette", "Palette_FPGA"]))
			throw new InvalidOperationException("The selected FM-65 units differ from the approved fixture.");
		SetChecked(grid, RequiredElement(grid, "UnitSelectAll").AsCheckBox(), false);
		SetChecked(grid, FindGroup(grid, host, "FM-65"), true);
		var selected = baseline.Units.ToDictionary(entry => entry.Key, entry => entry.Key.Group == "FM-65");
		VerifyUnitState(grid, host, lineItem, machineItem, module, baseline, selected, "live transfer selection");
		string before = ReadLog(logPath);
		InvokeButton(window, "StartTransferButton");
		AutomationElement confirmation = WaitForElement(window, "ConfirmationDialogMessage", logPath, process);
		if (!confirmation.Name.Contains("1 Module", StringComparison.Ordinal))
			throw new InvalidOperationException($"Unexpected transfer confirmation: {confirmation.Name}");
		string? faultPath = mismatchTemp == null ? null : Path.Combine(mismatchTemp, "fault.json");
		if (faultPath != null)
		{
			if (!File.Exists(faultPath + ".ready"))
				throw new InvalidOperationException("The fault-injection build is not enabled; transfer was not started.");
			File.WriteAllText(faultPath, JsonSerializer.Serialize(new
			{
				Mode = "download-mismatch",
				FileName = "PALETTE.rom",
				LocalRoot = Path.Combine(mismatchTemp!, "MCFiles")
			}));
		}
		InvokeButton(window, "ConfirmationAcceptButton");
		DateTime deadline = DateTime.UtcNow.AddMinutes(5);
		while (DateTime.UtcNow < deadline)
		{
			if (process.HasExited)
				throw new InvalidOperationException($"Application exited during transfer (exit code {process.ExitCode}).");
			AutomationElement? message = window.FindFirstDescendant(c => c.ByAutomationId("MessageDialogText"));
			if (message is { IsOffscreen: false })
			{
				string detail = RequiredElement(window, "MessageDialogDetail").Name;
				string log = ReadLog(logPath);
				if (!log.StartsWith(before, StringComparison.Ordinal))
					throw new InvalidOperationException("The application log changed unexpectedly.");
				string added = log[before.Length..];
				bool expectedMismatch = faultPath != null;
				if (!message.Name.EndsWith("=2", StringComparison.Ordinal)
					|| !detail.EndsWith(expectedMismatch ? "=1" : "=0", StringComparison.Ordinal)
					|| !added.Contains("[BACKUP] LINE-1;Machine_1;1-L=Backup End", StringComparison.Ordinal)
					|| !added.Contains("[Transfer] LINE-1;Machine_1;1-L=End", StringComparison.Ordinal)
					|| added.Contains("[ERROR]", StringComparison.Ordinal)
					|| (expectedMismatch
						? !File.Exists(faultPath + ".applied") || !added.Contains("=NG:DiffFile Inspection Error", StringComparison.Ordinal)
						: added.Contains("=NG:", StringComparison.Ordinal)))
					throw new InvalidOperationException($"Transfer failed or did not complete as expected: {message.Name}; {detail}");
				Console.WriteLine($"PASS: GUI live transfer completed: {message.Name}; {detail}");
				return;
			}
			Thread.Sleep(250);
		}
		throw new TimeoutException("GUI transfer did not complete within five minutes.");
	}

	private static void InspectVirtualLiveTransfer(AutomationElement window, Tree tree, Line[] lines,
		FlaUI.Core.Application application, UIA3Automation automation, string logPath, Process process, string temp,
		bool infMismatch, bool cancelTransfer, bool perFileProgress, bool pathChange, bool fileMismatch, bool pathMismatch)
	{
		Line line = lines.Single(item => item.Name == "LINE-1");
		Machine[] machines = line.Machines ?? throw new InvalidOperationException("LCU machine information is unavailable.");
		Machine machine = machines.Single(item => item.Name == "Machine_1");
		foreach (TreeItem item in tree.Items)
			SetTreeSelection(tree, item, false);
		TreeItem lineItem = FindUnique(tree.Items, line.Name, "line");
		Expand(lineItem);
		TreeItem machineItem = FindUnique(WaitForItems(lineItem, machines.Length), machine.Name, "machine");
		Expand(machineItem);
		TreeItem module = FindUnique(WaitForItems(machineItem, machine.Modules.Length), "1-L", "module");
		ClickLabel(tree, module);
		AutomationElement grid = WaitForElement(window, "ModuleUnitGrid", logPath, process, module.Name);
		VerifyInformationRead(logPath, 1);
		AutomationElement host = RequiredElement(window, "ModuleGroupHost");
		UnitSnapshot baseline = ReadUnitSnapshot(grid, host);
		var expectedUnits = new HashSet<(string Group, string Unit)>
		{
			(pathMismatch ? "MatrixUntouched" : "Virtual-A", "MatrixA"),
			("Virtual-B", "MatrixB"), ("Virtual-Unselected", "MatrixUntouched")
		};
		if (perFileProgress)
			expectedUnits.Add(("Virtual-C", "MatrixC"));
		if (!baseline.Units.Keys.ToHashSet().SetEquals(expectedUnits))
			throw new InvalidOperationException("The selected module does not match the virtual fixture.");
		if (perFileProgress)
		{
			SetChecked(grid, RequiredElement(grid, "UnitSelectAll").AsCheckBox(), true);
			SetChecked(grid, FindGroup(grid, host, "Virtual-Unselected"), false);
		}
		else
		{
			SetChecked(grid, RequiredElement(grid, "UnitSelectAll").AsCheckBox(), false);
			SetChecked(grid, FindUnit(grid, (pathMismatch ? "MatrixUntouched" : "Virtual-A", "MatrixA")), true);
			if (!pathMismatch)
				SetChecked(grid, FindUnit(grid, ("Virtual-B", "MatrixB")), true);
		}
		var selected = baseline.Units.ToDictionary(entry => entry.Key,
			entry => entry.Key.Unit != "MatrixUntouched" && (!pathMismatch || entry.Key.Unit == "MatrixA"));
		VerifyUnitState(grid, host, lineItem, machineItem, module, baseline, selected, "virtual selection");

		string faultPath = Path.Combine(temp, "fault.json");
		if (!File.Exists(faultPath + ".ready"))
			throw new InvalidOperationException("The fault-injection build is not enabled; transfer was not started.");
		string before = ReadLog(logPath);
		InvokeButton(window, "StartTransferButton");
		AutomationElement confirmation = WaitForElement(window, "ConfirmationDialogMessage", logPath, process);
		if (!confirmation.Name.Contains("1 Module", StringComparison.Ordinal))
			throw new InvalidOperationException($"Unexpected transfer confirmation: {confirmation.Name}");
		File.WriteAllText(faultPath, JsonSerializer.Serialize(new
		{
			Mode = "download-wait-for-release", FileName = "UpdateCommon.inf"
		}));
		InvokeButton(window, "ConfirmationAcceptButton");
		DateTime deadline = DateTime.UtcNow.AddSeconds(60);
		while (!File.Exists(faultPath + ".applied"))
		{
			if (process.HasExited || DateTime.UtcNow >= deadline)
				throw new TimeoutException("Backup did not reach the progress checkpoint.");
			Thread.Sleep(100);
		}
		string[] titles = ["ユニットソフトをバックアップしています・・・", "Backup Unit soft ...", "Backup Unit soft"];
		if (!window.FindAllDescendants(c => c.ByControlType(ControlType.Text))
				.Any(item => !item.Properties.IsOffscreen.ValueOrDefault && titles.Contains(item.Name, StringComparer.Ordinal))
			|| !window.FindAllDescendants(c => c.ByControlType(ControlType.ProgressBar))
				.Any(item => !item.Properties.IsOffscreen.ValueOrDefault)
			|| RequiredElement(window, "ExitApplicationButton").IsEnabled)
			throw new InvalidOperationException("Backup progress or exit-button state is incorrect.");
		File.Move(faultPath + ".applied", faultPath + ".backup-applied");
		WriteDownloadCheckpoint(faultPath, temp, "a.bin", mismatchAfterRelease: fileMismatch);
		File.WriteAllText(faultPath + ".release", "");
		WaitForDownloadCheckpoint(faultPath, process, pathMismatch ? "MatrixUntouched" : "Virtual-A");
		AssertGroupProgress(window, pathMismatch ? "MatrixUntouched" : "Virtual-A",
			pathMismatch ? 1000 : perFileProgress ? 500 : 750);
		if (cancelTransfer)
		{
			InspectTransferCancellation(window, process, logPath, before);
			return;
		}
		if (fileMismatch)
		{
			string checkpointLog = ReadLog(logPath);
			File.WriteAllText(faultPath + ".release", "");
			InspectTransferFileMismatch(window, process, logPath, before, checkpointLog, faultPath);
			return;
		}
		File.WriteAllText(faultPath + ".release", "");
		File.Move(faultPath + ".applied", faultPath + ".group-a-applied");
		if (!pathMismatch)
		{
			WriteDownloadCheckpoint(faultPath, temp, "b.bin");
			WaitForDownloadCheckpoint(faultPath, process, "Virtual-B");
			if (perFileProgress)
				AssertGroupProgress(window, "Virtual-B", 750);
			else
				AssertGroupProgress(window, "Virtual-B", 1000);
			File.WriteAllText(faultPath + ".release", "");
			File.Move(faultPath + ".applied", faultPath + ".group-b-applied");
		}
		if (perFileProgress)
		{
			WriteDownloadCheckpoint(faultPath, temp, "c.bin");
			WaitForDownloadCheckpoint(faultPath, process, "Virtual-C");
			AssertGroupProgress(window, "Virtual-C", 1000);
			File.WriteAllText(faultPath + ".release", "");
		}
		if (infMismatch)
			File.WriteAllText(faultPath, JsonSerializer.Serialize(new
			{
				Mode = "download-inf-mismatch", FileName = "UpdateCommon.inf",
				LocalRoot = Path.Combine(temp, "MCFiles"), Section = "MatrixA"
			}));
		File.WriteAllText(faultPath + ".release", "");

		deadline = DateTime.UtcNow.AddMinutes(5);
		while (DateTime.UtcNow < deadline)
		{
			if (process.HasExited)
				throw new InvalidOperationException($"Application exited during transfer (exit code {process.ExitCode}).");
			AutomationElement? message = window.FindFirstDescendant(c => c.ByAutomationId("MessageDialogText"));
			if (message is { IsOffscreen: false })
			{
				string resultText = message.Name;
				string detail = RequiredElement(window, "MessageDialogDetail").Name;
				string log = ReadLog(logPath);
				if (!log.StartsWith(before, StringComparison.Ordinal))
					throw new InvalidOperationException("The application log changed unexpectedly.");
				string added = log[before.Length..];
				int firstGroup = added.IndexOf(";MatrixA=OK:1->2", StringComparison.Ordinal);
				int secondGroup = added.IndexOf(";MatrixB=OK:1->2", StringComparison.Ordinal);
				int thirdGroup = added.IndexOf(";MatrixC=OK:1->2", StringComparison.Ordinal);
				if (!resultText.EndsWith(pathMismatch ? "=2" : "=3", StringComparison.Ordinal)
					|| !detail.EndsWith(infMismatch ? "=1" : "=0", StringComparison.Ordinal)
					|| !added.Contains("[BACKUP] LINE-1;Machine_1;1-L=Backup End", StringComparison.Ordinal)
					|| !added.Contains("[Transfer] LINE-1;Machine_1;1-L=End", StringComparison.Ordinal)
					|| firstGroup < 0 || (pathMismatch ? secondGroup >= 0 : secondGroup <= firstGroup)
					|| (perFileProgress && thirdGroup <= secondGroup)
					|| (pathMismatch && !added.Contains(@"a-fuser.bin=OK:Inspection Success", StringComparison.Ordinal))
					|| (pathChange && (!added.Contains("[INFO] MatrixA Path=", StringComparison.Ordinal)
						|| !added.Contains("FuserPath=", StringComparison.Ordinal)
						|| added.Contains("a-old.bin", StringComparison.Ordinal)
						|| added.Contains("a-fuser-old.bin", StringComparison.Ordinal)
						|| added.Contains("b-old.bin", StringComparison.Ordinal)))
					|| added.Contains(";MatrixUntouched=OK:", StringComparison.Ordinal)
					|| (infMismatch
						? !File.Exists(faultPath + ".applied") || !added.Contains("MatrixA version mismatch:", StringComparison.Ordinal)
						: added.Contains("[ERROR]", StringComparison.Ordinal) || added.Contains("=NG:", StringComparison.Ordinal)))
					throw new InvalidOperationException($"Virtual transfer failed or did not complete as expected: {resultText}; {detail}");
				if (!WaitUntilReady(window, "MessageDialogNoButton"))
					throw new InvalidOperationException("The transfer result No button is not available.");
				InvokeButton(window, "MessageDialogNoButton");
				deadline = DateTime.UtcNow.AddSeconds(30);
				bool controlsRestored = false;
				AutomationElement? remaining = null;
				AutomationElement? startButton = null;
				AutomationElement? exitButton = null;
				do
				{
					if (process.HasExited)
						throw new InvalidOperationException($"Application exited while closing the transfer result (exit code {process.ExitCode}).");
					remaining = window.FindFirstDescendant(c => c.ByAutomationId("MessageDialogText"));
					startButton = TryFind(window, "StartTransferButton");
					exitButton = TryFind(window, "ExitApplicationButton");
					if (remaining is not { IsOffscreen: false }
						&& startButton is { IsOffscreen: false }
						&& exitButton is { IsOffscreen: false, IsEnabled: true })
					{
						controlsRestored = true;
						break;
					}
					Thread.Sleep(100);
				} while (DateTime.UtcNow < deadline);
				if (!controlsRestored)
				{
					throw new TimeoutException("The main controls were not restored after closing the transfer result; "
						+ $"visible dialog: {remaining is { IsOffscreen: false }}; text: {remaining?.Name}; "
						+ $"start visible: {startButton is { IsOffscreen: false }}; "
						+ $"exit visible/enabled: {exitButton is { IsOffscreen: false, IsEnabled: true }}. "
						+ SaveWindowDiagnostics(window, logPath));
				}
				AssertBackupProgressClosed(window);
				VerifyUnitState(grid, host, lineItem, machineItem, module, baseline, selected, "after virtual transfer");
				string beforeRefresh = ReadLog(logPath);
				InvokeTreeRefresh(tree, module, application, automation, process, "RefreshModuleInformation");
				deadline = DateTime.UtcNow.AddSeconds(90);
				bool refreshed = false;
				do
				{
					if (process.HasExited)
						throw new InvalidOperationException("Application exited while refreshing the module.");
					string currentLog = ReadLog(logPath);
					if (!currentLog.StartsWith(beforeRefresh, StringComparison.Ordinal))
						throw new InvalidOperationException("The application log changed unexpectedly during module refresh.");
					string refreshLog = currentLog[beforeRefresh.Length..];
					if (refreshLog.Contains("API=GetMCFile completed: 200 OK", StringComparison.Ordinal)
						&& refreshLog.Contains("UpdateCommon.inf", StringComparison.OrdinalIgnoreCase)
						&& window.FindFirstDescendant(c => c.ByAutomationId("ModuleUnitGrid")) is { } refreshedGrid)
					{
						var versions = new Dictionary<string, (string Previous, string Update)>(StringComparer.Ordinal);
						foreach (AutomationElement row in refreshedGrid.FindAllDescendants(c => c.ByAutomationId("UnitRow")))
						{
							AutomationElement? previous = row.FindFirstDescendant(c => c.ByAutomationId("UnitPreviousVersion"));
							AutomationElement? update = row.FindFirstDescendant(c => c.ByAutomationId("UnitUpdateVersion"));
							if (previous != null && update != null)
								AddConsistent(versions, row.Name, (previous.Name, update.Name));
						}
						bool versionsMatch = versions.TryGetValue("MatrixA", out var a) && a == ("2", "2")
							&& versions.TryGetValue("MatrixB", out var b) && b == (pathMismatch ? ("1", "2") : ("2", "2"))
							&& versions.TryGetValue("MatrixUntouched", out var untouched) && untouched == ("1", "2")
							&& versions.Count == (perFileProgress ? 4 : 3);
						if (perFileProgress)
							versionsMatch &= versions.TryGetValue("MatrixC", out var c) && c == ("2", "2");
						if (versionsMatch)
						{
							refreshed = true;
							break;
						}
					}
					Thread.Sleep(100);
				} while (DateTime.UtcNow < deadline);
				if (!refreshed)
					throw new TimeoutException("The refreshed GUI versions did not match the virtual device and update INFs.");
				Console.WriteLine("PASS: refreshed GUI versions match the transferred and unselected unit versions.");
				Console.WriteLine($"PASS: virtual backup progress and GUI transfer: {resultText}; {detail}");
				return;
			}
			Thread.Sleep(100);
		}
		throw new TimeoutException("GUI virtual transfer did not complete within five minutes.");
	}

	private static void InspectTransferFileMismatch(
		AutomationElement window, Process process, string logPath, string before, string checkpointLog, string faultPath)
	{
		DateTime deadline = DateTime.UtcNow.AddMinutes(2);
		AutomationElement? message = null;
		while (DateTime.UtcNow < deadline)
		{
			if (process.HasExited)
				throw new InvalidOperationException($"Application exited after the file inspection mismatch (exit code {process.ExitCode}).");
			message = window.FindFirstDescendant(c => c.ByAutomationId("MessageDialogText"));
			if (message is { IsOffscreen: false })
				break;
			Thread.Sleep(100);
		}
		if (message is not { IsOffscreen: false })
			throw new TimeoutException("The transfer failure result did not appear after a file inspection mismatch.");

		string log = ReadLog(logPath);
		string added = log.StartsWith(before, StringComparison.Ordinal) ? log[before.Length..] : "";
		string detail = RequiredElement(window, "MessageDialogDetail").Name;
		if (added.Length == 0
			|| !log.StartsWith(checkpointLog, StringComparison.Ordinal)
			|| !added.Contains("[INSPECTION] LINE-1;Machine_1;1-L;=NG:DiffFile Inspection Error(", StringComparison.Ordinal)
			|| !added.Contains("=NG:DiffFile Inspection Error(", StringComparison.Ordinal)
			|| !added.Contains("a.bin)", StringComparison.Ordinal)
			|| !added.Contains("Virtual-B=NG:Previous group inspection failed", StringComparison.Ordinal)
			|| added.Contains(";MatrixA=OK:", StringComparison.Ordinal)
			|| added.Contains(";MatrixB=OK:", StringComparison.Ordinal)
			|| added.Contains("NG:Inspection Error(UpdateCommon.inf)", StringComparison.Ordinal)
			|| !message.Name.EndsWith("=1", StringComparison.Ordinal)
			|| !detail.EndsWith("=1", StringComparison.Ordinal)
			|| !File.Exists(faultPath + ".applied"))
			throw new InvalidOperationException($"The inspection mismatch was not reported or the next group was not stopped: {message.Name}; {detail}");
		if (!WaitUntilReady(window, "StartTransferButton", "ExitApplicationButton"))
			throw new InvalidOperationException("Buttons did not recover after the inspection mismatch.");
		AssertBackupProgressClosed(window);
		if (RequiredElement(window, "OperationStatus").Name is not ("待機中" or "Ready")
			|| window.FindAllDescendants(c => c.ByControlType(ControlType.Text))
				.Any(item => !item.Properties.IsOffscreen.ValueOrDefault
					&& item.Name is "ユニットソフト転送中・・・" or "Unit Soft Transfer..."))
			throw new InvalidOperationException("Transfer status or progress remained after the inspection mismatch.");
		InvokeButton(window, "MessageDialogNoButton");
		deadline = DateTime.UtcNow.AddSeconds(15);
		while (DateTime.UtcNow < deadline
			&& window.FindFirstDescendant(c => c.ByAutomationId("MessageDialogText")) is { IsOffscreen: false })
			Thread.Sleep(100);
		Console.WriteLine($"PASS: file inspection mismatch reported as failure, did not mark the unit successful, and stopped the next group and INF deployment: {message.Name}; {detail}.");
	}

	private static void InspectTransferCancellation(AutomationElement window, Process process, string logPath, string before)
	{
		// With inspection enabled, a group's success log is written only after its inspection succeeds,
		// so at the inspection-download checkpoint Virtual-A has been sent but not yet marked successful.
		string checkpointLog = ReadLog(logPath);
		if (!checkpointLog.StartsWith(before, StringComparison.Ordinal)
			|| !checkpointLog.Contains("[Transfer] LINE-1;Machine_1;1-L=UploadFiles End", StringComparison.Ordinal)
			|| !checkpointLog.Contains("API=unknown completed: 200 OK", StringComparison.Ordinal)
			|| checkpointLog.Contains(";MatrixA=OK:", StringComparison.Ordinal)
			|| checkpointLog.Contains(";MatrixB=OK:", StringComparison.Ordinal))
			throw new InvalidOperationException("The first group did not reach the expected cancellation checkpoint.");
		AutomationElement[] buttons = [];
		DateTime buttonDeadline = DateTime.UtcNow + ElementTimeout;
		while (true)
		{
			try
			{
				buttons = window.FindAllDescendants(c => c.ByControlType(ControlType.Button))
					.Where(button => !button.IsOffscreen && button.IsEnabled
						&& button.Name is "Cancel" or "キャンセル").ToArray();
			}
			catch (Exception ex) when (IsTransientAutomationError(ex))
			{
				buttons = [];
			}
			if (buttons.Length == 1 || DateTime.UtcNow >= buttonDeadline)
				break;
			Thread.Sleep(PollMilliseconds);
		}
		if (buttons.Length != 1)
			throw new InvalidOperationException($"Expected one transfer cancellation button; found {buttons.Length}.");
		Thread.Sleep(ActionSettleMilliseconds);
		buttons[0].AsButton().Invoke();
		AutomationElement confirmation = WaitForElement(window, "ConfirmationDialogMessage", logPath, process);
		if (confirmation.Name is not ("転送を中止しますか？" or "Stop Transfer ?"))
			throw new InvalidOperationException($"Unexpected cancellation confirmation: {confirmation.Name}");
		InvokeButton(window, "ConfirmationAcceptButton");
		DateTime deadline = DateTime.UtcNow.AddSeconds(90);
		string log;
		do
		{
			if (process.HasExited)
				throw new InvalidOperationException("Application exited during transfer cancellation.");
			log = ReadLog(logPath);
			if (log.Contains("[Transfer] Cancelled; success result will not be shown.", StringComparison.Ordinal))
				break;
			Thread.Sleep(100);
		} while (DateTime.UtcNow < deadline);
		if (!log.Contains("[Transfer] Cancelled; success result will not be shown.", StringComparison.Ordinal)
			|| !log.StartsWith(checkpointLog, StringComparison.Ordinal)
			|| !checkpointLog.Contains("[Transfer] LINE-1;Machine_1;1-L=UploadFiles End", StringComparison.Ordinal)
			|| !checkpointLog.Contains("API=unknown completed: 200 OK", StringComparison.Ordinal)
			|| log[checkpointLog.Length..].Contains("API=unknown started", StringComparison.Ordinal)
			|| log.Contains(";MatrixA=OK:", StringComparison.Ordinal)
			|| log.Contains(";MatrixB=OK:", StringComparison.Ordinal)
			|| log.Contains("API=PostMCFile started", StringComparison.Ordinal))
			throw new InvalidOperationException("Cancellation did not stop the inspection, the next group, and INF deployment.");
		if (!WaitUntilReady(window, "StartTransferButton", "ExitApplicationButton"))
			throw new InvalidOperationException("Buttons did not recover after transfer cancellation.");
		AssertBackupProgressClosed(window);
		if (window.FindFirstDescendant(c => c.ByAutomationId("MessageDialogText")) is { IsOffscreen: false }
			|| RequiredElement(window, "OperationStatus").Name is not ("待機中" or "Ready")
			|| window.FindAllDescendants(c => c.ByControlType(ControlType.Text))
				.Any(item => !item.Properties.IsOffscreen.ValueOrDefault
					&& item.Name is "ユニットソフト転送中・・・" or "Unit Soft Transfer..."))
			throw new InvalidOperationException("The transfer result or progress remained after cancellation.");
		Console.WriteLine("PASS: the first group was sent; cancellation stopped inspection and the next group, closed progress, and restored buttons.");
	}

	private static void WriteDownloadCheckpoint(string faultPath, string temp, string fileName, bool mismatchAfterRelease = false) =>
		File.WriteAllText(faultPath, JsonSerializer.Serialize(new
		{
			Mode = "download-wait-for-release", FileName = fileName,
			LocalRoot = Path.Combine(temp, "MCFiles"), MismatchAfterRelease = mismatchAfterRelease
		}));

	private static void WaitForDownloadCheckpoint(string faultPath, Process process, string group)
	{
		DateTime deadline = DateTime.UtcNow.AddSeconds(90);
		while (!File.Exists(faultPath + ".applied"))
		{
			if (process.HasExited || DateTime.UtcNow >= deadline)
				throw new TimeoutException($"Transfer did not reach the {group} checkpoint.");
			Thread.Sleep(100);
		}
	}

	private static void AssertGroupProgress(AutomationElement window, string group, double expectedProgress)
	{
		DateTime deadline = DateTime.UtcNow.AddSeconds(10);
		double? actualProgress = null;
		string? status = null;
		do
		{
			bool messageVisible = window.FindAllDescendants(c => c.ByControlType(ControlType.Text))
				.Any(item => !item.Properties.IsOffscreen.ValueOrDefault && item.Name == $"Transfering {group}");
			var bars = window.FindAllDescendants(c => c.ByControlType(ControlType.ProgressBar))
				.Where(item => !item.Properties.IsOffscreen.ValueOrDefault && item.Patterns.RangeValue.IsSupported)
				.ToArray();
			if (bars.Length == 1)
				actualProgress = bars[0].Patterns.RangeValue.Pattern.Value.Value;
			status = RequiredElement(window, "OperationStatus").Name;
			if (messageVisible && actualProgress is double value && Math.Abs(value - expectedProgress) < 0.1
				&& status is "ユニットソフト転送中・・・" or "Unit Soft Transfer...")
			{
				Console.WriteLine($"PASS: {group} progress {value}/1000 and transfer operation status.");
				return;
			}
			Thread.Sleep(100);
		} while (DateTime.UtcNow < deadline);
		throw new InvalidOperationException($"Unexpected progress for {group}: expected {expectedProgress}, actual {actualProgress}, status {status}.");
	}

	private static void InspectConfirmation(AutomationElement window, Tree tree, Line[] lines, string logPath,
		Process process, string backupPath, string? faultPath = null, bool cancelBackup = false, bool failSecond = false,
		bool failFolders = false)
	{
		Line line = lines.Single(item => item.Name == "LINE-1");
		Machine[] machines = line.Machines
			?? throw new InvalidOperationException("LCU machine information is unavailable for LINE-1.");
		Machine machine = machines.Single(item => item.Name == "Machine_1");
		foreach (TreeItem item in tree.Items)
			SetTreeSelection(tree, item, false);

		TreeItem lineItem = FindUnique(tree.Items, line.Name, "line");
		Expand(lineItem);
		TreeItem machineItem = FindUnique(WaitForItems(lineItem, machines.Length), machine.Name, "machine");
		Expand(machineItem);
		TreeItem module = FindUnique(WaitForItems(machineItem, machine.Modules.Length), "1-L", "module");
		ClickLabel(tree, module);
		AutomationElement grid = WaitForElement(window, "ModuleUnitGrid", logPath, process, module.Name);
		VerifyInformationRead(logPath, 1);
		AutomationElement host = RequiredElement(window, "ModuleGroupHost");
		UnitSnapshot baseline = ReadUnitSnapshot(grid, host);
		if (baseline.Units.Count == 0)
			throw new InvalidOperationException("1-L has no selectable units for the confirmation inspection.");

		CheckBox all = RequiredElement(grid, "UnitSelectAll").AsCheckBox();
		SetChecked(grid, all, false);
		AutomationElement start = RequiredElement(window, "StartTransferButton");
		if (start.IsEnabled)
			throw new InvalidOperationException("Transfer start is enabled without a selected target.");
		if (window.FindFirstDescendant(c => c.ByAutomationId("ConfirmationDialogMessage")) != null)
			throw new InvalidOperationException("A confirmation is visible without a selected target.");

		var unit = baseline.Units.Keys.First();
		SetChecked(grid, FindUnit(grid, unit), true);
		var selected = baseline.Units.ToDictionary(entry => entry.Key, entry => entry.Key == unit);
		VerifyUnitState(grid, host, lineItem, machineItem, module, baseline, selected, "confirmation selection");
		if (failSecond)
		{
			string[] additionalModules = ["2-L", "3-L"];
			for (int index = 0; index < additionalModules.Length; index++)
			{
				TreeItem next = FindUnique(WaitForItems(machineItem, machine.Modules.Length), additionalModules[index], "additional module");
				ClickLabel(tree, next);
				AutomationElement nextGrid = WaitForElement(window, "ModuleUnitGrid", logPath, process, next.Name);
				VerifyInformationRead(logPath, index + 2);
				UnitSnapshot nextBaseline = ReadUnitSnapshot(nextGrid, RequiredElement(window, "ModuleGroupHost"));
				if (nextBaseline.Units.Count == 0)
					throw new InvalidOperationException($"{next.Name} has no selectable units for the backup-failure inspection.");
				SetChecked(nextGrid, RequiredElement(nextGrid, "UnitSelectAll").AsCheckBox(), false);
				SetChecked(nextGrid, FindUnit(nextGrid, nextBaseline.Units.Keys.First()), true);
			}
		}
		if (!WaitUntilReady(window, "StartTransferButton"))
			throw new InvalidOperationException("Transfer start is disabled with a selected unit.");
		string selectionStatus = RequiredElement(window, "SelectionStatus").Name;
		string selectedCount = RequiredElement(window, "SelectedUnitCount").Name;
		if (selectedCount != (failSecond ? "3" : "1"))
			throw new InvalidOperationException($"Unexpected selected unit count: {selectedCount}.");
		string beforeLog = ReadLog(logPath);
		InvokeButton(window, "StartTransferButton");
		AutomationElement message = WaitForElement(window, "ConfirmationDialogMessage", logPath, process);
		if (!message.Name.Contains(failSecond ? "3 Module" : "1 Module", StringComparison.Ordinal))
			throw new InvalidOperationException($"Unexpected transfer confirmation: {message.Name}");
		if (faultPath != null)
		{
			if (cancelBackup)
				InspectBackupCancellation(window, process, logPath, faultPath);
			else
				InspectBackupFailure(window, process, logPath, faultPath, failSecond, failFolders);
			return;
		}
		InvokeButton(window, "ConfirmationCancelButton");
		DateTime deadline = DateTime.UtcNow.AddSeconds(15);
		while (window.FindFirstDescendant(c => c.ByAutomationId("ConfirmationDialogMessage")) is { IsOffscreen: false })
		{
			if (DateTime.UtcNow >= deadline)
				throw new TimeoutException("The transfer confirmation did not close after cancellation.");
			Thread.Sleep(100);
		}
		Thread.Sleep(500);
		VerifyUnitState(grid, host, lineItem, machineItem, module, baseline, selected, "after confirmation cancel");
		if (!WaitUntilReady(window, "StartTransferButton") || RequiredElement(window, "SelectionStatus").Name != selectionStatus
			|| RequiredElement(window, "SelectedUnitCount").Name != selectedCount)
			throw new InvalidOperationException("Selection or start-button state changed after cancellation.");
		if (Directory.Exists(backupPath))
			throw new InvalidOperationException("A backup directory was created after cancellation.");
		string afterLog = ReadLog(logPath);
		if (!afterLog.StartsWith(beforeLog, StringComparison.Ordinal))
			throw new InvalidOperationException("The application log changed unexpectedly.");
		string added = afterLog[beforeLog.Length..];
		if (added.Contains("[BACKUP]", StringComparison.Ordinal) || added.Contains("[Transfer]", StringComparison.Ordinal))
			throw new InvalidOperationException("Backup or transfer activity was logged after cancellation.");
		Console.WriteLine("PASS: GUI-003/004: no-target button, single-module confirmation, cancellation and selection restoration.");
		Console.WriteLine("NOTE: the PowerShell runner independently checks device files and INF.");
	}

	private static void InspectBackupCancellation(AutomationElement window, Process process, string logPath, string faultPath)
	{
		if (!File.Exists(faultPath + ".ready"))
			throw new InvalidOperationException("The fault-injection test build is not enabled.");
		File.WriteAllText(faultPath, """{"Mode":"download-wait-for-cancellation","FileName":"UpdateCommon.inf"}""");
		InvokeButton(window, "ConfirmationAcceptButton");
		DateTime deadline = DateTime.UtcNow.AddSeconds(60);
		while (!File.Exists(faultPath + ".applied"))
		{
			if (process.HasExited || DateTime.UtcNow >= deadline)
				throw new TimeoutException("Backup did not reach the cancellation checkpoint.");
			Thread.Sleep(100);
		}
		string[] backupTitles = [
			"ユニットソフトをバックアップしています・・・",
			"Backup Unit soft ...",
			"Backup Unit soft"
		];
		if (!window.FindAllDescendants(c => c.ByControlType(ControlType.Text))
			.Any(item => !item.Properties.IsOffscreen.ValueOrDefault
				&& backupTitles.Contains(item.Name, StringComparer.Ordinal))
			|| !window.FindAllDescendants(c => c.ByControlType(ControlType.ProgressBar))
				.Any(item => !item.Properties.IsOffscreen.ValueOrDefault))
			throw new InvalidOperationException("The backup title and progress bar are not visible during the backup.");
		if (RequiredElement(window, "ExitApplicationButton").IsEnabled)
			throw new InvalidOperationException("Application exit is enabled during the backup.");
		var buttons = window.FindAllDescendants(c => c.ByControlType(ControlType.Button))
			.Where(button => !button.IsOffscreen && button.IsEnabled
				&& (button.Name == "Cancel" || button.Name == "キャンセル"))
			.ToArray();
		if (buttons.Length != 1)
			throw new InvalidOperationException($"Expected one progress cancellation button; found {buttons.Length}.");
		buttons[0].AsButton().Invoke();
		AutomationElement confirmation = WaitForElement(window, "ConfirmationDialogMessage", logPath, process);
		if (confirmation.Name is not ("転送を中止しますか？" or "Stop Transfer ?"))
			throw new InvalidOperationException($"Unexpected cancellation confirmation: {confirmation.Name}");
		InvokeButton(window, "ConfirmationAcceptButton");
		deadline = DateTime.UtcNow.AddSeconds(60);
		AutomationElement? message;
		do
		{
			if (process.HasExited)
				throw new InvalidOperationException("Application exited during backup cancellation.");
			message = window.FindFirstDescendant(c => c.ByAutomationId("MessageDialogText"));
			if (message is { IsOffscreen: false })
				break;
			Thread.Sleep(100);
		} while (DateTime.UtcNow < deadline);
		if (message is not { IsOffscreen: false }
			|| message.Name is not ("バックアップが中止されました" or "Backup Canceled"))
			throw new InvalidOperationException($"Expected the backup cancellation message, found: {message?.Name}");
		InvokeButton(window, "MessageDialogOkButton");
		deadline = DateTime.UtcNow.AddSeconds(15);
		while (DateTime.UtcNow < deadline && !ReadLog(logPath).Contains("[Transfer] Cancelled before update transfer started.", StringComparison.Ordinal))
			Thread.Sleep(100);
		string log = ReadLog(logPath);
		if (!log.Contains("[Transfer] Cancelled before update transfer started.", StringComparison.Ordinal)
			|| log.Contains("[Transfer] LINE-1;Machine_1;1-L=Start", StringComparison.Ordinal)
			|| log.Contains("[GUI-TEST] Update blocked by fault test guard.", StringComparison.Ordinal))
			throw new InvalidOperationException("Backup cancellation did not stop the update.");
		if (!WaitUntilReady(window, "StartTransferButton", "ExitApplicationButton"))
			throw new InvalidOperationException("Buttons were not restored after backup cancellation.");
		AssertBackupProgressClosed(window);
		QuitAfterBackup(window, process, logPath);
		Console.WriteLine("PASS: GUI-005 backup progress is displayed; GUI-006 cancellation stops the update and restores the buttons.");
	}

	private static void InspectBackupFailure(AutomationElement window, Process process, string logPath, string faultPath, bool failSecond, bool failFolders)
	{
		if (!File.Exists(faultPath + ".ready"))
			throw new InvalidOperationException("The application does not have the fault-injection test build enabled; transfer was not started.");
		File.WriteAllText(faultPath, failSecond
			? """{"Mode":"download-wait-for-release","FileName":"UpdateCommon.inf"}"""
			: """{"Mode":"download-failure","FileName":"UpdateCommon.inf"}""");
		InvokeButton(window, "ConfirmationAcceptButton");
		if (failSecond)
		{
			WaitForDownloadCheckpoint(faultPath, process, "first backup");
			File.Move(faultPath + ".applied", faultPath + ".first-backup-applied");
			File.WriteAllText(faultPath, failFolders
				? """{"Mode":"directory-failure","FileName":"CHPalette"}"""
				: """{"Mode":"download-failure","FileName":"UpdateCommon.inf"}""");
			File.WriteAllText(faultPath + ".release", "");
		}
		DateTime deadline = DateTime.UtcNow.AddSeconds(120);
		AutomationElement? error;
		do
		{
			if (process.HasExited)
				throw new InvalidOperationException($"Application exited during backup (exit code {process.ExitCode}).");
			error = window.FindFirstDescendant(c => c.ByAutomationId("MessageDialogText"));
			if (error != null && !error.IsOffscreen)
				break;
			Thread.Sleep(250);
		} while (DateTime.UtcNow < deadline);
		if (error == null || error.IsOffscreen)
			throw new TimeoutException("Backup failure dialog did not appear.");
		string detail = RequiredElement(window, "MessageDialogDetail").Name;
		string message = error.Name;
		string expectedCode = failFolders ? "ErrorCode=0x0E000021" : "ErrorCode=0x0E000032";
		string code = RequiredElement(window, "MessageDialogInfo").Name;
		if (code != expectedCode)
			throw new InvalidOperationException($"Expected {expectedCode}, found: {code}");
		string[] expectedMessages = [
			"バックアップが完了しなかったため、復元可能性を保つため更新を中止しました。",
			"The backup did not complete. The update was canceled to preserve recoverability."
		];
		if (!expectedMessages.Contains(message, StringComparer.Ordinal))
			throw new InvalidOperationException($"Unexpected backup failure message: {message}");
		if (!File.Exists(faultPath + ".applied"))
			throw new InvalidOperationException($"The expected fault was not applied. Dialog: {message}; {detail}");
		string log = ReadLog(logPath);
		if (!log.Contains("[BACKUP] LINE-1;Machine_1;1-L=Backup Start", StringComparison.Ordinal)
			|| !log.Contains(failFolders ? "[BACKUP] Error: GUI test: injected FTP directory creation failure."
				: "GetMachineFiles Error", StringComparison.Ordinal))
			throw new InvalidOperationException("The backup start and injected failure were not both recorded.");
		if (failFolders && !detail.Contains("GUI test: injected FTP directory creation failure.", StringComparison.Ordinal))
			throw new InvalidOperationException($"The folder failure detail was not displayed: {detail}");
		if (failSecond && (!log.Contains("[BACKUP] LINE-1;Machine_1;1-L=Backup End", StringComparison.Ordinal)
			|| !log.Contains("[BACKUP] LINE-1;Machine_1;2-L=Backup Start", StringComparison.Ordinal)
			|| log.Contains("[BACKUP] LINE-1;Machine_1;2-L=Backup End", StringComparison.Ordinal)
			|| log.Contains("[BACKUP] LINE-1;Machine_1;3-L=Backup Start", StringComparison.Ordinal)))
			throw new InvalidOperationException("The first backup did not complete before the second backup failed.");
		if (log.Contains("[Transfer] LINE-1;Machine_1;1-L=Start", StringComparison.Ordinal)
			|| log.Contains("[Transfer] LINE-1;Machine_1;2-L=Start", StringComparison.Ordinal)
			|| log.Contains("[Transfer] LINE-1;Machine_1;3-L=Start", StringComparison.Ordinal))
			throw new InvalidOperationException("Update transfer started despite backup failure.");
		InvokeButton(window, "MessageDialogOkButton");
		deadline = DateTime.UtcNow.AddSeconds(15);
		while (window.FindFirstDescendant(c => c.ByAutomationId("MessageDialogText")) is { IsOffscreen: false })
		{
			if (DateTime.UtcNow >= deadline)
				throw new TimeoutException("Backup error dialog did not close.");
			Thread.Sleep(100);
		}
		if (!WaitUntilReady(window, "StartTransferButton"))
			throw new InvalidOperationException("Start button was not restored after backup failure.");
		Thread.Sleep(500);
		if (ReadLog(logPath).Contains("[GUI-TEST] Update blocked by fault test guard.", StringComparison.Ordinal))
			throw new InvalidOperationException("Backup failure did not prevent the update before the test guard.");
		AssertBackupProgressClosed(window);
		QuitAfterBackup(window, process, logPath);
		Console.WriteLine(failSecond
			? $"PASS: the first backup completed, the second {(failFolders ? "folder creation" : "download")} failed, the third was skipped, and no update started. Dialog: {message}; {detail}"
			: $"PASS: GUI-006 backup download failure was injected, reported, and did not start update. Dialog: {message}; {detail}");
	}

	private static void AssertBackupProgressClosed(AutomationElement window)
	{
		string[] titles = ["ユニットソフトをバックアップしています・・・", "Backup Unit soft ...", "Backup Unit soft"];
		if (window.FindAllDescendants(c => c.ByControlType(ControlType.Text))
			.Any(item => !item.Properties.IsOffscreen.ValueOrDefault && titles.Contains(item.Name, StringComparer.Ordinal)))
			throw new InvalidOperationException("The backup progress title is still visible.");
		if (window.FindAllDescendants(c => c.ByControlType(ControlType.Button))
			.Any(button => !button.IsOffscreen && button.IsEnabled
				&& (button.Name == "Cancel" || button.Name == "キャンセル")))
			throw new InvalidOperationException("The backup progress cancellation button is still visible.");
	}

	private static void QuitAfterBackup(AutomationElement window, Process process, string logPath)
	{
		if (Directory.Exists(@"C:\DecompBin"))
			throw new InvalidOperationException("Cannot test application exit: C:\\DecompBin exists and application shutdown would delete it.");
		if (!WaitUntilReady(window, "ExitApplicationButton"))
			throw new InvalidOperationException("Exit button was not restored after backup failure.");
		InvokeButton(window, "ExitApplicationButton");
		WaitForElement(window, "ConfirmationDialogMessage", logPath, process);
		InvokeButton(window, "ConfirmationAcceptButton");
		if (!process.WaitForExit(15000))
			throw new TimeoutException("Application did not exit after backup failure.");
	}

	private static void SetTreeSelection(Tree tree, TreeItem item, bool selected)
	{
		if (item.Patterns.ScrollItem.IsSupported)
			item.Patterns.ScrollItem.Pattern.ScrollIntoView();
		CheckBox box = FindTreeCheckBox(item, item.Name);
		for (int attempt = 0; attempt < 2 && box.IsChecked != selected; attempt++)
			SetChecked(tree, box, selected);
		if (box.IsChecked != selected)
			throw new InvalidOperationException($"Tree checkbox {item.Name} did not become {selected}.");
	}

	private static void InspectUnits(AutomationElement window, Tree tree, Line[] lines, string logPath, Process process)
	{
		Line line = lines.Single(item => item.Name == "LINE-1");
		Machine[] machines = line.Machines
			?? throw new InvalidOperationException("LCU machine information is unavailable for LINE-1.");
		Machine machine = machines.Single(item => item.Name == "Machine_1");
		CheckCount(machine.Modules.Length, 4, "LINE-1/Machine_1 modules");
		foreach (TreeItem item in tree.Items)
			if (item.ExpandCollapseState == ExpandCollapseState.Expanded)
				item.Collapse();
		TreeItem lineItem = FindUnique(tree.Items, line.Name, "line");
		Expand(lineItem);
		TreeItem machineItem = FindUnique(WaitForItems(lineItem, machines.Length), machine.Name, "machine");
		Expand(machineItem);
		int informationReads = 0;
		foreach (string name in machine.Modules)
		{
			TreeItem module = FindUnique(WaitForItems(machineItem, 4), name, "module");
			ClickLabel(tree, module);
			AutomationElement grid = WaitForElement(window, "ModuleUnitGrid", logPath, process, name);
			VerifyInformationRead(logPath, ++informationReads);
			AutomationElement host = RequiredElement(window, "ModuleGroupHost");
			CheckBox all = RequiredElement(grid, "UnitSelectAll").AsCheckBox();
			UnitSnapshot baseline = ReadUnitSnapshot(grid, host);
			var expected = baseline.Units.ToDictionary(entry => entry.Key, _ => false);
			var largestGroup = expected.Keys.GroupBy(key => key.Group)
				.OrderByDescending(group => group.Count()).FirstOrDefault()
				?? throw new InvalidOperationException($"{name}: no selectable units are available.");
			string groupName = largestGroup.Key;
			var selectedUnit = largestGroup.First();
			bool canTestPartialGroup = largestGroup.Count() >= 2;
			Console.WriteLine($"Testing group {groupName}: {largestGroup.Count()} selectable units.");

			ScrollGridToTop(grid);
			SetChecked(grid, all, false);
			VerifyUnitState(grid, host, lineItem, machineItem, module, baseline, expected, "ALL off");

			CheckBox group = FindGroup(grid, host, groupName);
			SetChecked(grid, group, true);
			foreach (var key in expected.Keys.Where(key => key.Group == groupName).ToArray())
				expected[key] = true;
			VerifyUnitState(grid, host, lineItem, machineItem, module, baseline, expected, "group on");

			CheckBox unit = FindUnit(grid, selectedUnit);
			SetChecked(grid, unit, false);
			expected[selectedUnit] = false;
			VerifyUnitState(grid, host, lineItem, machineItem, module, baseline, expected, "unit off");

			group = FindGroup(grid, host, groupName);
			SetChecked(grid, group, false);
			foreach (var key in expected.Keys.Where(key => key.Group == groupName).ToArray())
				expected[key] = false;
			if (canTestPartialGroup)
				VerifyUnitState(grid, host, lineItem, machineItem, module, baseline, expected, "partial group off");
			else
				Console.WriteLine($"SKIP: {name} has no group with multiple selectable units; partial group selection cannot be tested.");

			SetChecked(grid, all, true);
			foreach (var key in expected.Keys.ToArray())
				expected[key] = true;
			VerifyUnitState(grid, host, lineItem, machineItem, module, baseline, expected, "ALL on");

			unit = FindUnit(grid, selectedUnit);
			SetChecked(grid, unit, false);
			expected[selectedUnit] = false;
			VerifyUnitState(grid, host, lineItem, machineItem, module, baseline, expected, "unit off from ALL");

			CheckBox treeModule = FindTreeCheckBox(module, name);
			SetChecked(tree, treeModule, false);
			foreach (var key in expected.Keys.ToArray())
				expected[key] = false;
			VerifyUnitState(grid, host, lineItem, machineItem, module, baseline, expected, "tree off");

			SetChecked(tree, treeModule, true);
			foreach (var key in expected.Keys.ToArray())
				expected[key] = true;
			VerifyUnitState(grid, host, lineItem, machineItem, module, baseline, expected, "tree on");

			Console.WriteLine($"PASS: {name}: {baseline.Rows.Count} unit rows, {baseline.Units.Count} selectable units, {baseline.Groups.Count} groups.");
		}
	}

	private static void InspectOptionModules(AutomationElement window, Tree tree, Line[] lines, string logPath,
		Process process, Dictionary<string, UnitSnapshot> snapshots, bool verifySelectionLinks)
	{
		Line line = lines.Single(item => item.Name == "LINE-1");
		Machine[] machines = line.Machines
			?? throw new InvalidOperationException("LCU machine information is unavailable for LINE-1.");
		Machine machine = machines.Single(item => item.Name == "Machine_1");
		CheckCount(machine.Modules.Length, 4, "LINE-1/Machine_1 modules");
		foreach (TreeItem item in tree.Items)
			if (item.ExpandCollapseState == ExpandCollapseState.Expanded)
				item.Collapse();
		TreeItem lineItem = FindUnique(tree.Items, line.Name, "line");
		Expand(lineItem);
		TreeItem machineItem = FindUnique(WaitForItems(lineItem, machines.Length), machine.Name, "machine");
		Expand(machineItem);

		int informationReads = 0;
		foreach (string name in machine.Modules)
		{
			TreeItem module = FindUnique(WaitForItems(machineItem, 4), name, "module");
			ClickLabel(tree, module);
			AutomationElement grid = WaitForElement(window, "ModuleUnitGrid", logPath, process, name);
			VerifyInformationRead(logPath, ++informationReads);
			AutomationElement host = RequiredElement(window, "ModuleGroupHost");
			UnitSnapshot baseline = ReadUnitSnapshot(grid, host);
			snapshots.Add(name, baseline);
			if (!verifySelectionLinks)
				continue;
			var expected = baseline.Units.ToDictionary(entry => entry.Key, _ => false);
			CheckBox all = RequiredElement(grid, "UnitSelectAll").AsCheckBox();
			SetChecked(grid, all, false);
			VerifyUnitState(grid, host, lineItem, machineItem, module, baseline, expected, "options ALL off");
			if (expected.Count > 0)
			{
				SetChecked(grid, all, true);
				foreach (var key in expected.Keys.ToArray())
					expected[key] = true;
				VerifyUnitState(grid, host, lineItem, machineItem, module, baseline, expected, "options ALL on");
				var selectedUnit = expected.Keys.First();
				SetChecked(grid, FindUnit(grid, selectedUnit), false);
				expected[selectedUnit] = false;
				VerifyUnitState(grid, host, lineItem, machineItem, module, baseline, expected, "options unit off");
			}
			else
				Console.WriteLine($"SKIP: {name} has no selectable units for ALL on or unit selection.");
			Console.WriteLine($"PASS: {name}: {baseline.Rows.Count} rows, {baseline.Units.Count} selectable units.");
		}
	}

	private static bool CompareOptions(
		Dictionary<(bool Unit, bool Version), Dictionary<string, UnitSnapshot>> results,
		Dictionary<(bool Unit, bool Version), string> paths)
	{
		int sameVersionRows = 0;
		int newlySelectable = 0;
		foreach (bool unit in new[] { false, true })
		{
			string[] log = File.ReadAllLines(paths[(unit, false)]);
			foreach (var (module, withoutVersion) in results[(unit, false)])
			{
				UnitSnapshot withVersion = results[(unit, true)][module];
				if (withoutVersion.Rows.Any(row => !withVersion.Rows.TryGetValue(row.Key, out bool selectable)
					|| selectable != row.Value))
					throw new InvalidOperationException($"{module}: existing rows changed unexpectedly with ignore_version.");
				var added = withVersion.Rows.Keys.Except(withoutVersion.Rows.Keys).ToArray();
				string marker = $";Machine_1;{module}:";
				HashSet<string> skipped = log.Where(line => line.Contains(marker, StringComparison.Ordinal)
					&& line.TrimEnd().EndsWith("=sameVersion", StringComparison.Ordinal))
					.Select(line => line[(line.IndexOf(marker, StringComparison.Ordinal) + marker.Length)..]
						.TrimEnd()[..^"=sameVersion".Length])
					.ToHashSet(StringComparer.Ordinal);
				if (added.Any(row => !skipped.Contains(row.Unit)))
					throw new InvalidOperationException($"{module}: rows added by ignore_version are not reported as same-version units.");
				sameVersionRows += added.Length;
			}
		}
		foreach (bool version in new[] { false, true })
			foreach (var (module, withoutUnit) in results[(false, version)])
			{
				UnitSnapshot withUnit = results[(true, version)][module];
				if (!withoutUnit.Rows.Keys.ToHashSet().SetEquals(withUnit.Rows.Keys)
					|| withoutUnit.Rows.Any(row => row.Value && !withUnit.Rows[row.Key]))
					throw new InvalidOperationException($"{module}: ignore_unit removed a row or made a selectable row unselectable.");
				if (withoutUnit.Rows.Any(row => row.Key.Group == "Unknown" && row.Value))
					throw new InvalidOperationException($"{module}: an Unknown unit is selectable with ignore_unit=false.");
				newlySelectable += withUnit.Rows.Count(row => row.Value && !withoutUnit.Rows[row.Key]);
			}
		if (sameVersionRows == 0)
			Console.WriteLine("INCONCLUSIVE: no same-version rows were available to demonstrate an ignore_version difference.");
		else
			Console.WriteLine($"PASS: ignore_version added {sameVersionRows} same-version rows across both ignore_unit settings.");
		if (newlySelectable == 0)
			Console.WriteLine("INCONCLUSIVE: no eligible uninstalled or Unknown units were available to demonstrate an ignore_unit difference.");
		else
			Console.WriteLine($"PASS: ignore_unit enabled {newlySelectable} additional rows across both ignore_version settings.");
		return sameVersionRows > 0 && newlySelectable > 0;
	}

	private static void VerifyInformationRead(string logPath, int expected)
	{
		string[] lines = ReadLog(logPath).Split('\n');
		CheckCount(lines.Count(line => line.Contains("API=GetMCFile completed: 200 OK", StringComparison.Ordinal)),
			expected, "successful GetMCFile requests");
		CheckCount(lines.Count(line => line.StartsWith("[FTP]", StringComparison.Ordinal)
			&& line.Contains(" download ", StringComparison.Ordinal)
			&& line.Contains("UpdateCommon.inf", StringComparison.OrdinalIgnoreCase)
			&& line.TrimEnd().EndsWith(": succeeded", StringComparison.Ordinal)),
			expected, "successful UpdateCommon.inf downloads");
	}

	private static UnitSnapshot ReadUnitSnapshot(AutomationElement grid, AutomationElement host)
	{
		if (!grid.Patterns.Grid.IsSupported)
			throw new InvalidOperationException("The unit grid does not expose its row count.");
		var rows = new Dictionary<(string, string), bool>();
		var units = new Dictionary<(string, string), bool?>();
		var groups = new Dictionary<string, (int, bool?)>();
		var statuses = new Dictionary<(string, string), string>();
		var previousVersions = new Dictionary<(string, string), string>();
		bool scrollable = grid.Patterns.Scroll.IsSupported && grid.Patterns.Scroll.Pattern.VerticallyScrollable.Value;
		foreach (int percent in scrollable ? Enumerable.Range(0, 21).Select(index => index * 5) : [0])
		{
			if (scrollable)
				grid.Patterns.Scroll.Pattern.SetScrollPercent(-1, percent);
			Thread.Sleep(100);
			foreach (var row in grid.FindAllDescendants(c => c.ByAutomationId("UnitRow")))
			{
				string[] itemStatus = (row.Properties.ItemStatus.ValueOrDefault ?? "").Split('|', 2);
				if (!bool.TryParse(itemStatus[0], out bool selectable))
					throw new InvalidOperationException($"Unit selectability is unavailable: {row.Name}.");
				var key = (row.HelpText, row.Name);
				AddConsistent(rows, key, selectable);
				if (!selectable && itemStatus.Length == 2 && itemStatus[1].Length > 0)
					AddConsistent(statuses, key, itemStatus[1]);
				AutomationElement? previousVersion = TryFind(row, "UnitPreviousVersion");
				if (previousVersion != null)
					AddConsistent(previousVersions, key, previousVersion.Name);
			}
			foreach (var unit in grid.FindAllDescendants(c => c.ByAutomationId("UnitSelect")))
				AddConsistent(units, (unit.HelpText, unit.Name), unit.AsCheckBox().IsChecked);
			foreach (var group in host.FindAllDescendants(c => c.ByAutomationId("UnitGroupSelect")))
			{
				if (!int.TryParse(group.HelpText, out int count))
					throw new InvalidOperationException($"Group item count is unavailable: {group.Name}.");
				AddConsistent(groups, group.Name, (count, group.AsCheckBox().IsChecked));
			}
		}
		CheckCount(rows.Count, grid.Patterns.Grid.Pattern.RowCount.Value, "visible and virtualized unit rows");
		CheckCount(groups.Values.Sum(group => group.Item1), rows.Count, "group membership");
		if (!rows.Where(row => row.Value).Select(row => row.Key).ToHashSet().SetEquals(units.Keys))
			throw new InvalidOperationException("Selectable unit checkboxes do not cover all selectable rows.");
		ScrollGridToTop(grid);
		return new(rows, units, groups, statuses, previousVersions);
	}

	private static void AddConsistent<TKey, TValue>(Dictionary<TKey, TValue> values, TKey key, TValue value) where TKey : notnull
	{
		if (values.TryGetValue(key, out TValue? previous) && !EqualityComparer<TValue>.Default.Equals(previous, value))
			throw new InvalidOperationException($"Conflicting UI states for {key}.");
		values[key] = value;
	}

	private static void VerifyUnitState(AutomationElement grid, AutomationElement host, TreeItem line,
		TreeItem machine, TreeItem module, UnitSnapshot baseline, Dictionary<(string Group, string Unit), bool> expected, string scenario)
	{
		UnitSnapshot actual = ReadUnitSnapshot(grid, host);
		if (!actual.Rows.OrderBy(item => item.Key).SequenceEqual(baseline.Rows.OrderBy(item => item.Key))
			|| !actual.Groups.Keys.ToHashSet().SetEquals(baseline.Groups.Keys)
			|| !actual.Units.Keys.ToHashSet().SetEquals(expected.Keys))
			throw new InvalidOperationException($"{scenario}: unit or group inventory changed.");
		foreach (var entry in expected)
			if (actual.Units[entry.Key] != entry.Value)
				throw new InvalidOperationException($"{scenario}: unit {entry.Key} selection differs.");
		foreach (var group in actual.Groups)
		{
			bool? expectedGroup = Aggregate(expected.Where(entry => entry.Key.Group == group.Key).Select(entry => (bool?)entry.Value));
			if (group.Value.Selected != expectedGroup)
				throw new InvalidOperationException($"{scenario}: group {group.Key} expected {expectedGroup}, found {group.Value.Selected}.");
		}
		bool? expectedAll = Aggregate(expected.Values.Select(value => (bool?)value));
		bool? actualAll = RequiredElement(grid, "UnitSelectAll").AsCheckBox().IsChecked;
		bool? actualModule = FindTreeCheckBox(module, module.Name).IsChecked;
		if (actualAll != expectedAll || actualModule != expectedAll)
			throw new InvalidOperationException($"{scenario}: expected ALL and tree module {expectedAll}, found {actualAll}/{actualModule}.");
		VerifyTreeParent(machine, scenario);
		VerifyTreeParent(line, scenario);
		Console.WriteLine($"PASS: {module.Name} / {scenario}");
	}

	private static bool? Aggregate(IEnumerable<bool?> source)
	{
		bool?[] values = source.ToArray();
		if (values.Length == 0 || values.All(value => value == false))
			return false;
		return values.All(value => value == true) ? true : null;
	}

	private static void VerifyTreeParent(TreeItem parent, string scenario)
	{
		bool? expected = Aggregate(parent.Items.Select(item => FindTreeCheckBox(item, item.Name).IsChecked));
		bool? actual = FindTreeCheckBox(parent, parent.Name).IsChecked;
		if (actual != expected)
			throw new InvalidOperationException($"{scenario}: tree parent {parent.Name} expected {expected}, found {actual}.");
	}

	private static void ScrollGridToTop(AutomationElement grid)
	{
		if (grid.Patterns.Scroll.IsSupported && grid.Patterns.Scroll.Pattern.VerticallyScrollable.Value)
			grid.Patterns.Scroll.Pattern.SetScrollPercent(-1, 0);
		Thread.Sleep(200);
	}

	private static CheckBox FindGroup(AutomationElement grid, AutomationElement host, string name) =>
		FindVisibleCheckBox(grid, host, "UnitGroupSelect", item => item.Name == name);

	private static CheckBox FindUnit(AutomationElement grid, (string Group, string Unit) key) =>
		FindVisibleCheckBox(grid, grid, "UnitSelect", item => item.HelpText == key.Group && item.Name == key.Unit);

	private static CheckBox FindVisibleCheckBox(AutomationElement grid, AutomationElement parent, string id,
		Func<AutomationElement, bool> matches)
	{
		bool scrollable = grid.Patterns.Scroll.IsSupported && grid.Patterns.Scroll.Pattern.VerticallyScrollable.Value;
		foreach (int percent in scrollable ? Enumerable.Range(0, 21).Select(index => index * 5) : [0])
		{
			if (scrollable)
				grid.Patterns.Scroll.Pattern.SetScrollPercent(-1, percent);
			Thread.Sleep(100);
			AutomationElement? match = parent.FindAllDescendants(c => c.ByAutomationId(id))
				.SingleOrDefault(item => !item.IsOffscreen && matches(item));
			if (match != null)
			{
				var point = match.GetClickablePoint();
				AutomationElement hit = match.Automation.FromPoint(point);
				if (grid.BoundingRectangle.Contains(point) && hit.Properties.ProcessId.Value == match.Properties.ProcessId.Value)
					return match.AsCheckBox();
			}
		}
		throw new InvalidOperationException($"Visible selection checkbox not found: {id}.");
	}

	// Another process's window (for example an input-capture overlay) can cover the click point; raise the
	// application's top-level window at most once per second while waiting for the point to become clear.
	private static void BringWindowToFront(AutomationElement element, ref DateTime lastRaise)
	{
		if (DateTime.UtcNow - lastRaise < TimeSpan.FromSeconds(1))
			return;
		lastRaise = DateTime.UtcNow;
		try
		{
			TopLevelWindow(element).SetForeground();
		}
		catch (Exception ex) when (IsTransientAutomationError(ex) || ex is InvalidOperationException)
		{
		}
	}

	private static string? clickDiagnosticsPath;

	// A checkbox inside a scrolled tree or grid can report a point outside the visible area (for example
	// LINE-1 items after LINE-2 was expanded); scroll the nearest item that supports ScrollItem into view.
	private static bool ScrollIntoViewFromAncestor(AutomationElement element, AutomationElement container)
	{
		var walker = element.Automation.TreeWalkerFactory.GetControlViewWalker();
		for (AutomationElement? current = element; current != null && !current.Equals(container); current = walker.GetParent(current))
		{
			if (current.Patterns.ScrollItem.IsSupported)
			{
				current.Patterns.ScrollItem.Pattern.ScrollIntoView();
				return true;
			}
		}
		return false;
	}

	private static AutomationElement TopLevelWindow(AutomationElement element)
	{
		var walker = element.Automation.TreeWalkerFactory.GetControlViewWalker();
		AutomationElement desktop = element.Automation.GetDesktop();
		AutomationElement current = element;
		while (walker.GetParent(current) is AutomationElement parent && !parent.Equals(desktop))
			current = parent;
		return current;
	}

	// Records where the target and its window really are, plus a full-screen screenshot, when a click is refused.
	private static string DescribeClickTarget(AutomationElement element)
	{
		string result = "";
		try
		{
			result += $" Target rectangle: {element.BoundingRectangle}, offscreen={element.IsOffscreen}.";
			AutomationElement window = TopLevelWindow(element);
			result += $" Window: {window.Name}, rectangle={window.BoundingRectangle}, offscreen={window.IsOffscreen}";
			if (window.Patterns.Window.IsSupported)
				result += $", state={window.Patterns.Window.Pattern.WindowVisualState.Value}";
			result += ".";
			if (clickDiagnosticsPath != null)
			{
				string screenPath = Path.ChangeExtension(clickDiagnosticsPath, ".click-screen.png");
				FlaUI.Core.Capturing.Capture.Screen().ToFile(screenPath);
				result += $" Screen: {screenPath}.";
			}
		}
		catch (Exception ex)
		{
			result += $" (click diagnostics failed: {ex.GetType().Name}: {ex.Message})";
		}
		return result;
	}

	private static string ProcessName(int processId)
	{
		try
		{
			return Process.GetProcessById(processId).ProcessName;
		}
		catch (ArgumentException)
		{
			return "exited";
		}
		catch (InvalidOperationException)
		{
			return "unknown";
		}
	}

	private static void ClickLabel(Tree tree, TreeItem item)
	{
		if (item.Patterns.ScrollItem.IsSupported)
			item.Patterns.ScrollItem.Pattern.ScrollIntoView();
		AutomationElement label = RequiredElement(item, "TargetTreeItemLabel");
		DateTime deadline = DateTime.UtcNow + ElementTimeout;
		DateTime lastRaise = DateTime.MinValue;
		while (true)
		{
			string? problem = null;
			try
			{
				if (label.IsOffscreen)
					problem = $"Tree label is off screen: {item.Name}.";
				else
				{
					var point = label.GetClickablePoint();
					AutomationElement hit = label.Automation.FromPoint(point);
					if (!tree.BoundingRectangle.Contains(point) || hit.Properties.ProcessId.Value != label.Properties.ProcessId.Value)
					{
						problem = $"Cannot safely click {item.Name}: hit {hit.ControlType}/{hit.Name}/{hit.AutomationId}, PID={hit.Properties.ProcessId.Value} ({ProcessName(hit.Properties.ProcessId.Value)}) at {point}, label PID={label.Properties.ProcessId.Value}.";
						BringWindowToFront(label, ref lastRaise);
					}
				}
			}
			catch (Exception ex) when (IsTransientAutomationError(ex) || ex is FlaUI.Core.Exceptions.NoClickablePointException)
			{
				problem = $"Tree label is not clickable yet: {item.Name} ({ex.GetType().Name}).";
			}
			if (problem == null)
				break;
			if (DateTime.UtcNow >= deadline)
				throw new InvalidOperationException(problem + DescribeClickTarget(label));
			Thread.Sleep(PollMilliseconds);
		}
		Thread.Sleep(ActionSettleMilliseconds);
		Console.WriteLine($"Opening: {item.Name}");
		label.Click();
	}

	private static string SaveWindowDiagnostics(AutomationElement window, string logPath)
	{
		string treePath = Path.ChangeExtension(logPath, ".uia.txt");
		string screenshotPath = Path.ChangeExtension(logPath, ".png");
		File.WriteAllText(treePath, FlaUI.Core.Debug.Details(window));
		window.CaptureToFile(screenshotPath);
		return $"UI tree: {treePath}; screenshot: {screenshotPath}.";
	}

	// UI Automation can briefly lose WPF controls while MahApps/MaterialDesign overlays animate.
	private static readonly TimeSpan ElementTimeout = TimeSpan.FromSeconds(
		ReadPositiveSetting("FLAUI_ELEMENT_TIMEOUT_SECONDS", 15));
	private static readonly int ActionSettleMilliseconds = ReadPositiveSetting("FLAUI_ACTION_SETTLE_MS", 300);
	private const int PollMilliseconds = 200;

	private static int ReadPositiveSetting(string name, int defaultValue) =>
		int.TryParse(Environment.GetEnvironmentVariable(name), out int value) && value > 0 ? value : defaultValue;

	private static bool IsTransientAutomationError(Exception ex) =>
		ex is System.Runtime.InteropServices.COMException
			or FlaUI.Core.Exceptions.ElementNotAvailableException
			or FlaUI.Core.Exceptions.PropertyNotSupportedException
			or TimeoutException;

	private static AutomationElement? TryFind(AutomationElement parent, string automationId)
	{
		try
		{
			AutomationElement? element = parent.FindFirstDescendant(c => c.ByAutomationId(automationId));
			if (element != null)
				return element;
		}
		catch (Exception ex) when (IsTransientAutomationError(ex))
		{
		}
		// A descendant query can keep returning nothing after WPF rebuilds part of the tree
		// (seen after a failed line refresh), while a child-by-child walk still finds the control.
		AutomationElement? walked = FindByWalkingChildren(parent, automationId);
		if (walked != null)
			Console.WriteLine($"NOTE: {automationId} was found only by walking child elements.");
		return walked;
	}

	private static AutomationElement? FindByWalkingChildren(AutomationElement root, string automationId)
	{
		var pending = new Stack<AutomationElement>();
		pending.Push(root);
		while (pending.Count > 0)
		{
			AutomationElement[] children;
			try
			{
				children = pending.Pop().FindAllChildren();
			}
			catch (Exception ex) when (IsTransientAutomationError(ex))
			{
				continue;
			}
			foreach (AutomationElement child in children)
			{
				try
				{
					if (child.Properties.AutomationId.ValueOrDefault == automationId)
						return child;
				}
				catch (Exception ex) when (IsTransientAutomationError(ex))
				{
					continue;
				}
				pending.Push(child);
			}
		}
		return null;
	}

	private static bool IsReady(AutomationElement element)
	{
		try
		{
			return !element.IsOffscreen && element.IsEnabled;
		}
		catch (Exception ex) when (IsTransientAutomationError(ex))
		{
			return false;
		}
	}

	private static AutomationElement RequiredElement(AutomationElement parent, string automationId)
	{
		DateTime deadline = DateTime.UtcNow + ElementTimeout;
		while (true)
		{
			AutomationElement? element = TryFind(parent, automationId);
			if (element != null)
				return element;
			if (DateTime.UtcNow >= deadline)
				throw new InvalidOperationException($"Automation element not found within {ElementTimeout.TotalSeconds:0}s: {automationId}.");
			Thread.Sleep(PollMilliseconds);
		}
	}

	private static AutomationElement WaitForReadyElement(AutomationElement parent, string automationId)
	{
		DateTime deadline = DateTime.UtcNow + ElementTimeout;
		while (true)
		{
			AutomationElement? element = TryFind(parent, automationId);
			if (element != null && IsReady(element))
				return element;
			if (DateTime.UtcNow >= deadline)
				throw new TimeoutException(element == null
					? $"Automation element not found within {ElementTimeout.TotalSeconds:0}s: {automationId}."
					: $"Automation element was not visible and enabled within {ElementTimeout.TotalSeconds:0}s: {automationId}.");
			Thread.Sleep(PollMilliseconds);
		}
	}

	private static bool WaitUntilReady(AutomationElement parent, params string[] automationIds)
	{
		DateTime deadline = DateTime.UtcNow + ElementTimeout;
		while (true)
		{
			if (automationIds.All(id => TryFind(parent, id) is { } element && IsReady(element)))
				return true;
			if (DateTime.UtcNow >= deadline)
				return false;
			Thread.Sleep(PollMilliseconds);
		}
	}

	private static void InvokeButton(AutomationElement parent, string automationId)
	{
		DateTime deadline = DateTime.UtcNow + ElementTimeout;
		while (true)
		{
			AutomationElement element = WaitForReadyElement(parent, automationId);
			Thread.Sleep(ActionSettleMilliseconds);
			try
			{
				if (IsReady(element))
				{
					element.AsButton().Invoke();
					return;
				}
			}
			catch (Exception ex) when (IsTransientAutomationError(ex) && DateTime.UtcNow < deadline)
			{
			}
			if (DateTime.UtcNow >= deadline)
				throw new TimeoutException($"Could not invoke {automationId} within {ElementTimeout.TotalSeconds:0}s.");
			Thread.Sleep(PollMilliseconds);
		}
	}

	private static AutomationElement WaitForElement(AutomationElement window, string automationId, string logPath,
		Process process, string? expectedName = null)
	{
		DateTime deadline = DateTime.UtcNow.AddSeconds(automationId == "MachineModuleGrid" ? 15 : 90);
		do
		{
			if (process.HasExited)
				throw new InvalidOperationException($"The application exited while waiting for {automationId} (exit code {process.ExitCode}).");
			AutomationElement? error = window.FindFirstDescendant(c => c.ByAutomationId("MessageDialogText"));
			if (error != null && !error.IsOffscreen)
				throw new InvalidOperationException($"The application displayed an error: {error.Name}");
			AutomationElement? element = TryFind(window, automationId);
			if (element != null && !element.IsOffscreen && (expectedName == null || element.Name == expectedName))
				return element;
			Thread.Sleep(250);
		} while (DateTime.UtcNow < deadline);
		throw new TimeoutException($"The application did not show {automationId}; see the isolated test log: {logPath}");
	}

	private static void SetChecked(AutomationElement grid, CheckBox box, bool expected)
	{
		if (box.IsChecked != expected)
		{
			DateTime deadline = DateTime.UtcNow + ElementTimeout;
			DateTime lastRaise = DateTime.MinValue;
			while (true)
			{
				string? problem = null;
				try
				{
					var point = box.GetClickablePoint();
					if (!grid.BoundingRectangle.Contains(point) && ScrollIntoViewFromAncestor(box, grid))
					{
						Thread.Sleep(ActionSettleMilliseconds);
						point = box.GetClickablePoint();
					}
					AutomationElement hit = box.Automation.FromPoint(point);
					if (!grid.BoundingRectangle.Contains(point) || hit.Properties.ProcessId.Value != box.Properties.ProcessId.Value)
					{
						problem = $"Cannot safely click the selection checkbox: {box.Name}, hit {hit.Properties.ControlType.ValueOrDefault}/{hit.Properties.Name.ValueOrDefault}/{hit.Properties.AutomationId.ValueOrDefault}, PID={hit.Properties.ProcessId.ValueOrDefault} ({ProcessName(hit.Properties.ProcessId.ValueOrDefault)}) at {point}, checkbox PID={box.Properties.ProcessId.Value}.";
						BringWindowToFront(box, ref lastRaise);
					}
				}
				catch (Exception ex) when (IsTransientAutomationError(ex) || ex is FlaUI.Core.Exceptions.NoClickablePointException)
				{
					problem = $"The selection checkbox is not clickable yet: {box.Name} ({ex.GetType().Name}).";
				}
				if (problem == null)
					break;
				if (DateTime.UtcNow >= deadline)
					throw new InvalidOperationException(problem + DescribeClickTarget(box));
				Thread.Sleep(PollMilliseconds);
			}
			Thread.Sleep(ActionSettleMilliseconds);
			box.Click();
			DateTime applied = DateTime.UtcNow.AddSeconds(3);
			while (DateTime.UtcNow < applied && box.IsChecked != expected)
				Thread.Sleep(100);
		}
		Thread.Sleep(300);
	}

	private static void VerifySelection(CheckBox all, CheckBox[] modules, bool allValue, bool moduleValue)
	{
		if (all.IsChecked != allValue || modules.Any(module => module.IsChecked != moduleValue))
			throw new InvalidOperationException($"ALL selection did not set all four modules to {moduleValue}.");
	}

	private static void VerifyTreeSelection(TreeItem machine, CheckBox[] modules, bool? expectedMachine)
	{
		CheckBox machineBox = FindTreeCheckBox(machine, machine.Name);
		if (machineBox.IsChecked != expectedMachine)
			throw new InvalidOperationException($"Tree machine selection differs: expected {expectedMachine}, found {machineBox.IsChecked}.");
		foreach (CheckBox module in modules)
		{
			TreeItem item = FindUnique(machine.Items, module.Name, "module");
			if (FindTreeCheckBox(item, module.Name).IsChecked != module.IsChecked)
				throw new InvalidOperationException($"Tree and grid selection differ for module {module.Name}.");
		}
	}

	private static CheckBox FindTreeCheckBox(TreeItem item, string name) =>
		(item.FindFirstDescendant(c => c.ByControlType(ControlType.CheckBox).And(c.ByName(name)))
			?? throw new InvalidOperationException($"Tree checkbox not found: {name}.")).AsCheckBox();
}
