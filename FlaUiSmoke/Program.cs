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
			if (args.Length == 4 && args[0] == "--actual-tree")
				return ActualTreeInspection.Run(args[1], args[2], args[3]);
			if (args.Length == 4 && args[0] == "--actual-modules")
				return ActualTreeInspection.Run(args[1], args[2], args[3], inspectModules: true);
			if (args.Length == 4 && args[0] == "--actual-units")
				return ActualTreeInspection.Run(args[1], args[2], args[3], inspectUnits: true);
			if (args.Length == 4 && args[0] == "--actual-parents")
				return ActualTreeInspection.Run(args[1], args[2], args[3], inspectParents: true);
			if (args.Length == 4 && args[0] == "--actual-confirmation")
				return ActualTreeInspection.Run(args[1], args[2], args[3], inspectConfirmation: true);
			if (args.Length == 4 && args[0] == "--actual-backupfailure")
				return ActualTreeInspection.Run(args[1], args[2], args[3], inspectBackupFailure: true);
			if (args.Length == 4 && args[0] == "--actual-options")
				return ActualTreeInspection.RunOptions(args[1], args[2], args[3]);
			Console.Error.WriteLine("Usage: FlaUiSmoke.exe [--actual-tree|--actual-modules|--actual-units|--actual-parents|--actual-confirmation|--actual-backupfailure|--actual-options APP_EXE LAUNCH_SETTINGS_JSON NEW_LOG_FILE]");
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
