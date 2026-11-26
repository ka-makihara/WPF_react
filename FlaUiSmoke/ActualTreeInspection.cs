using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Xml.Linq;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;
using Oracle.ManagedDataAccess.Client;

namespace FlaUiSmoke;

internal static class ActualTreeInspection
{
	private sealed record Target(string Line, string Host);
	private sealed record Machine(string Name, string[] Modules);
	private sealed record Line(string Name, Machine[]? Machines);
	internal sealed record UnitSnapshot(
		Dictionary<(string Group, string Unit), bool> Rows,
		Dictionary<(string Group, string Unit), bool?> Units,
		Dictionary<string, (int Count, bool? Selected)> Groups);

	internal static int Run(string executable, string launchSettings, string logPath, bool inspectModules = false,
		bool inspectUnits = false, bool inspectParents = false, Dictionary<string, UnitSnapshot>? optionSnapshots = null,
		bool ignoreUnit = false, bool ignoreVersion = true, bool inspectConfirmation = false,
		bool inspectBackupFailure = false)
	{
		Dictionary<string, string> options = ReadOptions(launchSettings);
		string folder = options["--dataFolder"];
		if (File.Exists(Path.Combine(folder, "Peripheral.bin")))
			throw new InvalidOperationException("The update folder contains Peripheral.bin; automatic extraction is not allowed in this test.");
		string inf = Path.Combine(folder, "Fuji", "System3", "Program", "Peripheral", "UpdateCommon.inf");
		if (!File.Exists(inf))
			throw new FileNotFoundException("The update data INF does not exist.", inf);

		Line[] expected = LoadExpected(options);
		if (expected.Length == 0)
			throw new InvalidOperationException("The database returned no eligible lines; no tree comparison is possible.");

		CheckSafeToStart();
		logPath = Path.GetFullPath(logPath);
		if (File.Exists(logPath))
			throw new IOException("The GUI test log already exists; choose a new path.");
		var start = new ProcessStartInfo(Path.GetFullPath(executable)) { UseShellExecute = false };
		start.Environment.Remove("PERIPHERAL_GUI_FAULT_FILE");
		start.Environment.Remove("PERIPHERAL_GUI_FAULT_NO_UPDATE");
		string? temp = null;
		if (inspectModules || inspectUnits || inspectParents || inspectConfirmation || inspectBackupFailure || optionSnapshots != null)
		{
			temp = Path.Combine(Path.GetDirectoryName(logPath)!, $"gui-temp-{Guid.NewGuid():N}");
			Directory.CreateDirectory(temp);
			start.Environment["TMP"] = temp;
			start.Environment["TEMP"] = temp;
			start.ArgumentList.Add($"--ignore_version={ignoreVersion.ToString().ToLowerInvariant()}");
			if (optionSnapshots != null)
				start.ArgumentList.Add($"--ignore_unit={ignoreUnit.ToString().ToLowerInvariant()}");
			if (inspectUnits || inspectParents || inspectConfirmation || inspectBackupFailure || optionSnapshots != null)
				start.ArgumentList.Add("--mode=administrator");
			if (inspectConfirmation || inspectBackupFailure)
			{
				start.ArgumentList.Add("--backup");
				start.ArgumentList.Add(Path.Combine(temp, "backup"));
			}
			if (inspectBackupFailure)
			{
				start.Environment["PERIPHERAL_GUI_FAULT_FILE"] = Path.Combine(temp, "fault.json");
				start.Environment["PERIPHERAL_GUI_FAULT_NO_UPDATE"] = "1";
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
			var tree = WaitForTree(window, process, expected.Length, logPath);
			if (expected.Any(line => line.Machines == null))
				throw new InvalidOperationException("Line names match the database, but LCU data was unavailable; machine and module names were not fully verified.");
			if (!inspectUnits && !inspectParents && !inspectConfirmation && !inspectBackupFailure && optionSnapshots == null)
			{
				Compare(tree, expected);
				Console.WriteLine($"PASS: {expected.Length} lines, {expected.Sum(line => line.Machines!.Length)} machines, "
					+ $"{expected.Sum(line => line.Machines!.Sum(machine => machine.Modules.Length))} modules match the database and LCU.");
			}
			if (inspectModules || inspectUnits || inspectParents || inspectConfirmation || inspectBackupFailure || optionSnapshots != null)
			{
				window.SetForeground();
				window.Focus();
				Thread.Sleep(1500);
				if (optionSnapshots != null)
					InspectOptionModules(window, tree, expected, logPath, process, optionSnapshots);
				else if (inspectConfirmation)
					InspectConfirmation(window, tree, expected, logPath, process, Path.Combine(temp!, "backup"));
				else if (inspectBackupFailure)
					InspectConfirmation(window, tree, expected, logPath, process, Path.Combine(temp!, "backup"),
						Path.Combine(temp!, "fault.json"));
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

	public static int RunOptions(string executable, string launchSettings, string logPath)
	{
		string fullPath = Path.GetFullPath(logPath);
		string directory = Path.GetDirectoryName(fullPath)!;
		string stem = Path.GetFileNameWithoutExtension(fullPath);
		string extension = Path.GetExtension(fullPath);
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
				ignoreUnit: pair.Key.Unit, ignoreVersion: pair.Key.Version);
			results.Add(pair.Key, snapshots);
		}
		return CompareOptions(results, paths) ? 0 : 3;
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

	private static Line[] LoadExpected(Dictionary<string, string> options)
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

		using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
		var lines = new List<Line>();
		foreach (Target target in targets)
		{
			Console.WriteLine($"Reading LCU information for line: {target.Line}");
			string xml;
			try
			{
				xml = client.GetStringAsync($"http://{target.Host}/LCUWeb/api/lines").GetAwaiter().GetResult();
			}
			catch (HttpRequestException error)
			{
				Console.Error.WriteLine($"LCU information could not be retrieved for line {target.Line}: {error.Message}");
				lines.Add(new(target.Line, null));
				continue;
			}
			catch (TaskCanceledException)
			{
				Console.Error.WriteLine($"LCU information timed out for line {target.Line}.");
				lines.Add(new(target.Line, null));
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
						.ToArray())).ToArray()));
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

	private static void InspectConfirmation(AutomationElement window, Tree tree, Line[] lines, string logPath,
		Process process, string backupPath, string? faultPath = null)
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
		if (!start.IsEnabled)
			throw new InvalidOperationException("Transfer start is disabled with a selected unit.");
		string selectionStatus = RequiredElement(window, "SelectionStatus").Name;
		string selectedCount = RequiredElement(window, "SelectedUnitCount").Name;
		if (selectedCount != "1")
			throw new InvalidOperationException($"Expected one selected unit, found {selectedCount}.");
		string beforeLog = ReadLog(logPath);
		start.AsButton().Invoke();
		AutomationElement message = WaitForElement(window, "ConfirmationDialogMessage", logPath, process);
		if (!message.Name.Contains("1 Module", StringComparison.Ordinal))
			throw new InvalidOperationException($"Unexpected transfer confirmation: {message.Name}");
		if (faultPath != null)
		{
			InspectBackupFailure(window, process, logPath, faultPath);
			return;
		}
		RequiredElement(window, "ConfirmationCancelButton").AsButton().Invoke();
		DateTime deadline = DateTime.UtcNow.AddSeconds(15);
		while (window.FindFirstDescendant(c => c.ByAutomationId("ConfirmationDialogMessage")) is { IsOffscreen: false })
		{
			if (DateTime.UtcNow >= deadline)
				throw new TimeoutException("The transfer confirmation did not close after cancellation.");
			Thread.Sleep(100);
		}
		Thread.Sleep(500);
		VerifyUnitState(grid, host, lineItem, machineItem, module, baseline, selected, "after confirmation cancel");
		if (!start.IsEnabled || RequiredElement(window, "SelectionStatus").Name != selectionStatus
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
		Console.WriteLine("NOTE: remote file/INF state is not independently checked by this scenario.");
	}

	private static void InspectBackupFailure(AutomationElement window, Process process, string logPath, string faultPath)
	{
		if (!File.Exists(faultPath + ".ready"))
			throw new InvalidOperationException("The application does not have the fault-injection test build enabled; transfer was not started.");
		File.WriteAllText(faultPath, """{"Mode":"download-failure","FileName":"UpdateCommon.inf"}""");
		RequiredElement(window, "ConfirmationAcceptButton").AsButton().Invoke();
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
		string[] expectedMessages = [
			"バックアップが完了しなかったため、復元可能性を保つため更新を中止しました。",
			"The backup did not complete. The update was canceled to preserve recoverability."
		];
		if (!expectedMessages.Contains(message, StringComparer.Ordinal))
			throw new InvalidOperationException($"Unexpected backup failure message: {message}");
		if (!File.Exists(faultPath + ".applied"))
			throw new InvalidOperationException($"The expected download fault was not applied. Dialog: {message}; {detail}");
		string log = ReadLog(logPath);
		if (!log.Contains("[BACKUP] LINE-1;Machine_1;1-L=Backup Start", StringComparison.Ordinal)
			|| !log.Contains("GetMachineFiles Error", StringComparison.Ordinal))
			throw new InvalidOperationException("The backup start and download failure were not both recorded.");
		if (log.Contains("[Transfer] LINE-1;Machine_1;1-L=Start", StringComparison.Ordinal))
			throw new InvalidOperationException("Update transfer started despite backup failure.");
		RequiredElement(window, "MessageDialogOkButton").AsButton().Invoke();
		deadline = DateTime.UtcNow.AddSeconds(15);
		while (window.FindFirstDescendant(c => c.ByAutomationId("MessageDialogText")) is { IsOffscreen: false })
		{
			if (DateTime.UtcNow >= deadline)
				throw new TimeoutException("Backup error dialog did not close.");
			Thread.Sleep(100);
		}
		if (!RequiredElement(window, "StartTransferButton").IsEnabled)
			throw new InvalidOperationException("Start button was not restored after backup failure.");
		Thread.Sleep(500);
		if (ReadLog(logPath).Contains("[GUI-TEST] Update blocked by fault test guard.", StringComparison.Ordinal))
			throw new InvalidOperationException("Backup failure did not prevent the update before the test guard.");
		Console.WriteLine($"PASS: GUI-006 backup download failure was injected, reported, and did not start update. Dialog: {message}; {detail}");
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
		Process process, Dictionary<string, UnitSnapshot> snapshots)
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
		bool scrollable = grid.Patterns.Scroll.IsSupported && grid.Patterns.Scroll.Pattern.VerticallyScrollable.Value;
		foreach (int percent in scrollable ? Enumerable.Range(0, 21).Select(index => index * 5) : [0])
		{
			if (scrollable)
				grid.Patterns.Scroll.Pattern.SetScrollPercent(-1, percent);
			Thread.Sleep(100);
			foreach (var row in grid.FindAllDescendants(c => c.ByAutomationId("UnitRow")))
			{
				string status = row.Properties.ItemStatus.ValueOrDefault ?? "";
				if (!bool.TryParse(status, out bool selectable))
					throw new InvalidOperationException($"Unit selectability is unavailable: {row.Name}.");
				AddConsistent(rows, (row.HelpText, row.Name), selectable);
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
		return new(rows, units, groups);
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

	private static void ClickLabel(Tree tree, TreeItem item)
	{
		if (item.Patterns.ScrollItem.IsSupported)
			item.Patterns.ScrollItem.Pattern.ScrollIntoView();
		AutomationElement label = RequiredElement(item, "TargetTreeItemLabel");
		if (label.IsOffscreen)
			throw new InvalidOperationException($"Tree label is off screen: {item.Name}.");
		var point = label.GetClickablePoint();
		AutomationElement hit = label.Automation.FromPoint(point);
		if (!tree.BoundingRectangle.Contains(point) || hit.Properties.ProcessId.Value != label.Properties.ProcessId.Value)
			throw new InvalidOperationException($"Cannot safely click {item.Name}: hit {hit.ControlType}/{hit.Name}/{hit.AutomationId}, PID={hit.Properties.ProcessId.Value} at {point}, label PID={label.Properties.ProcessId.Value}.");
		Console.WriteLine($"Opening: {item.Name}");
		label.Click();
	}

	private static AutomationElement RequiredElement(AutomationElement parent, string automationId) =>
		parent.FindFirstDescendant(c => c.ByAutomationId(automationId))
		?? throw new InvalidOperationException($"Automation element not found: {automationId}.");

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
			AutomationElement? element = window.FindFirstDescendant(c => c.ByAutomationId(automationId));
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
			var point = box.GetClickablePoint();
			AutomationElement hit = box.Automation.FromPoint(point);
			if (!grid.BoundingRectangle.Contains(point) || hit.Properties.ProcessId.Value != box.Properties.ProcessId.Value)
				throw new InvalidOperationException($"Cannot safely click the selection checkbox: {box.Name}, hit {hit.Properties.ControlType.ValueOrDefault}/{hit.Properties.Name.ValueOrDefault}/{hit.Properties.AutomationId.ValueOrDefault}, PID={hit.Properties.ProcessId.ValueOrDefault} at {point}, checkbox PID={box.Properties.ProcessId.Value}.");
			box.Click();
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
