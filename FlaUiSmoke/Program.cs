using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using FlaUI.Core.AutomationElements;
using FlaUI.UIA3;
using WpfApp1_cmd;
using WpfApp1_cmd.Models;
using AutomationProperties = System.Windows.Automation.AutomationProperties;

namespace FlaUiSmoke;

internal static class Program
{
	private const string LogText = "[Transfer] Test unit completed";
	private const string EmptySelection = "(none)";

	[STAThread]
	private static int Main(string[] args)
	{
		if (args.Length == 1 && args[0] == "--host")
			return RunHost();
		try
		{
			if (args.Length == 0)
				return RunTest();
			if (args.Length == 3 && args[0] == "--probe-lines")
				return ActualTreeInspection.ProbeLines(args[1], args[2]);
			if (args.Length == 4 && args[0] == "--actual-tree")
				return ActualTreeInspection.Run(args[1], args[2], args[3], inspectTree: true);
			if (args.Length == 4 && args[0] == "--actual-treefailure")
				return ActualTreeInspection.Run(args[1], args[2], args[3], inspectLineFailure: true);
			if (args.Length == 4 && args[0] == "--actual-machinesupport")
				return ActualTreeInspection.Run(args[1], args[2], args[3], inspectUnsupportedMachine: true);
			if (args.Length == 4 && args[0] is "--actual-datamissing" or "--actual-datalocked")
				return ActualTreeInspection.RunDataFailure(args[1], args[2], args[3], args[0] == "--actual-datalocked");
			if (args.Length == 4 && args[0] == "--actual-refreshfailure")
				return ActualTreeInspection.Run(args[1], args[2], args[3], inspectRefreshFailure: true);
			if (args.Length == 4 && args[0] == "--actual-refreshexception")
				return ActualTreeInspection.Run(args[1], args[2], args[3], inspectRefreshFailure: true, inspectRefreshException: true);
			if (args.Length == 4 && args[0] == "--actual-folder")
				return ActualTreeInspection.Run(args[1], args[2], args[3], inspectFolder: true);
			if (args.Length == 4 && args[0] == "--actual-modules")
				return ActualTreeInspection.Run(args[1], args[2], args[3], inspectModules: true);
			if (args.Length == 4 && args[0] == "--actual-versions")
				return ActualTreeInspection.Run(args[1], args[2], args[3], inspectVersions: true);
			if (args.Length == 4 && args[0] == "--actual-versionfailure")
				return ActualTreeInspection.Run(args[1], args[2], args[3], inspectVersionFailure: true);
			if (args.Length == 4 && args[0] == "--actual-versionfallback")
				return ActualTreeInspection.Run(args[1], args[2], args[3], inspectVersionFailure: true, inspectVersionFallback: true);
			if (args.Length == 4 && args[0] == "--actual-units")
				return ActualTreeInspection.Run(args[1], args[2], args[3], inspectUnits: true);
			if (args.Length == 4 && args[0] == "--actual-parents")
				return ActualTreeInspection.Run(args[1], args[2], args[3], inspectParents: true);
			if (args.Length == 4 && args[0] == "--actual-confirmation")
				return ActualTreeInspection.Run(args[1], args[2], args[3], inspectConfirmation: true);
			if (args.Length == 4 && args[0] == "--actual-backupfailure")
				return ActualTreeInspection.Run(args[1], args[2], args[3], inspectBackupFailure: true);
			if (args.Length == 4 && args[0] == "--actual-backupfailuresecond")
				return ActualTreeInspection.Run(args[1], args[2], args[3], inspectBackupFailure: true, inspectBackupFailureSecond: true);
			if (args.Length == 4 && args[0] == "--actual-backupfolderfailure")
				return ActualTreeInspection.Run(args[1], args[2], args[3], inspectBackupFailure: true, inspectBackupFailureSecond: true, inspectBackupFolderFailure: true);
			if (args.Length == 4 && args[0] == "--actual-backupcancel")
				return ActualTreeInspection.Run(args[1], args[2], args[3], inspectBackupCancel: true);
			if (args.Length == 6 && args[0] == "--actual-live-transfer"
				&& Environment.GetEnvironmentVariable("PERIPHERAL_LIVE_TEST") == "1")
				return ActualTreeInspection.Run(args[1], args[2], args[3],
					liveDataFolder: args[4], liveBackupFolder: args[5]);
			if (args.Length == 6 && args[0] == "--actual-live-mismatch"
				&& Environment.GetEnvironmentVariable("PERIPHERAL_LIVE_TEST") == "1")
				return ActualTreeInspection.Run(args[1], args[2], args[3],
					liveDataFolder: args[4], liveBackupFolder: args[5], inspectLiveMismatch: true);
			if (args.Length == 6 && (args[0] is "--actual-live-virtual" or "--actual-live-virtual-inf-mismatch" or "--actual-live-virtual-cancel"
				or "--actual-live-virtual-progress" or "--actual-live-virtual-path-change" or "--actual-live-virtual-file-mismatch"
				or "--actual-live-virtual-path-mismatch")
				&& Environment.GetEnvironmentVariable("PERIPHERAL_LIVE_TEST") == "1")
				return ActualTreeInspection.Run(args[1], args[2], args[3],
					liveDataFolder: args[4], liveBackupFolder: args[5],
					inspectLiveVirtual: true, inspectVirtualInfMismatch: args[0] == "--actual-live-virtual-inf-mismatch",
					inspectVirtualCancel: args[0] == "--actual-live-virtual-cancel",
					inspectVirtualProgress: args[0] == "--actual-live-virtual-progress",
					inspectVirtualPathChange: args[0] == "--actual-live-virtual-path-change",
					inspectVirtualFileMismatch: args[0] == "--actual-live-virtual-file-mismatch",
					inspectVirtualPathMismatch: args[0] == "--actual-live-virtual-path-mismatch");
			if (args.Length == 4 && args[0] == "--actual-options")
				return ActualTreeInspection.RunOptions(args[1], args[2], args[3]);
			if (args.Length == 4 && args[0] == "--actual-optionsvirtual")
				return ActualTreeInspection.RunOptions(args[1], args[2], args[3], virtualFixture: true);
			if (args.Length == 5 && args[0] == "--actual-optionsvirtual")
				return ActualTreeInspection.RunOptions(args[1], args[2], args[3], virtualFixture: true,
					virtualInspectionId: args[4]);
			Console.Error.WriteLine("Usage: FlaUiSmoke.exe [--actual-tree|--actual-treefailure|--actual-machinesupport|--actual-datamissing|--actual-datalocked|--actual-refreshfailure|--actual-refreshexception|--actual-folder|--actual-modules|--actual-versions|--actual-versionfailure|--actual-versionfallback|--actual-units|--actual-parents|--actual-confirmation|--actual-backupfailure|--actual-backupfailuresecond|--actual-backupfolderfailure|--actual-backupcancel|--actual-options|--actual-optionsvirtual APP_EXE LAUNCH_SETTINGS_JSON NEW_LOG_FILE [GUI-030|GUI-031|GUI-033]]");
			return 2;
		}
		catch (Exception exception)
		{
			Console.Error.WriteLine($"FAIL: {exception.GetType().Name}: {exception.Message}");
			Console.Error.WriteLine(exception.StackTrace);
			return 1;
		}
	}

	private static int RunHost()
	{
		var lines = new LogLineCollection();
		lines.Append(LogText);
		var log = new LogListBox { ItemsSource = lines, Height = 140 };
		AutomationProperties.SetAutomationId(log, "ExecutionLog");
		var selected = new TextBlock { Text = EmptySelection, Margin = new Thickness(8) };
		AutomationProperties.SetAutomationId(selected, "SelectedLogText");
		log.SelectionChanged += (_, _) => selected.Text = log.GetSelectedText();

		var layout = new StackPanel();
		layout.Children.Add(log);
		layout.Children.Add(selected);
		var window = new System.Windows.Window
		{
			Title = "FlaUI smoke test",
			Width = 500,
			Height = 250,
			Content = layout
		};
		return new System.Windows.Application().Run(window);
	}

	private static int RunTest()
	{
		string executable = Environment.ProcessPath
			?? throw new InvalidOperationException("Cannot locate the test executable.");
		using Process process = Process.Start(new ProcessStartInfo(executable, "--host")
		{
			UseShellExecute = false
		}) ?? throw new InvalidOperationException("Cannot start the test window.");
		try
		{
			using var application = FlaUI.Core.Application.Attach(process.Id);
			using var automation = new UIA3Automation();
			var window = application.GetMainWindow(automation, TimeSpan.FromSeconds(20))
				?? throw new TimeoutException("Test window did not appear.");
			var log = Find(window, "ExecutionLog");
			var selected = Find(window, "SelectedLogText");
			if (selected.Name != EmptySelection)
				throw new InvalidOperationException($"Unexpected initial selection: {selected.Name}");

			AutomationElement row = WaitFor(() => log.FindFirstDescendant(
				condition => condition.ByName(LogText)), "log row");
			row.Patterns.SelectionItem.Pattern.Select();
			WaitFor(() => selected.Name == LogText ? selected : null, "selection result");
			Console.WriteLine($"PASS: FlaUI read and selected log row: {LogText}");
			return 0;
		}
		finally
		{
			if (!process.HasExited)
			{
				process.Kill();
				process.WaitForExit();
			}
		}
	}

	private static AutomationElement Find(AutomationElement root, string id) =>
		WaitFor(() => root.FindFirstDescendant(condition => condition.ByAutomationId(id)), id);

	private static AutomationElement WaitFor(Func<AutomationElement?> find, string description)
	{
		DateTime deadline = DateTime.UtcNow.AddSeconds(15);
		do
		{
			AutomationElement? element = find();
			if (element != null)
				return element;
			Thread.Sleep(100);
		} while (DateTime.UtcNow < deadline);
		throw new TimeoutException($"Could not find {description}.");
	}
}
