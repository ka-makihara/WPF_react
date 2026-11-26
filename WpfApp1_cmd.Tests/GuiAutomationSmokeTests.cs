using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Threading;
using WpfApp1_cmd.Models;
using Xunit;

namespace WpfApp1_cmd.Tests;

public sealed class GuiAutomationSmokeTests
{
	[InteractiveDesktopFact]
	[Trait("Category", "GuiAutomation")]
	public void LogRow_CanBeReadAndSelectedThroughAutomationPeer()
	{
		using var host = new LogWindow();
		(string name, string selected) = host.ReadAndSelect();

		Assert.Equal("[Transfer] Test unit completed", name);
		Assert.Equal(name, selected);
	}

	private sealed class LogWindow : IDisposable
	{
		private readonly TaskCompletionSource<bool> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private readonly Thread thread;
		private Dispatcher? dispatcher;
		private Window? window;
		private LogListBox? log;

		public LogWindow()
		{
			thread = new Thread(Run) { IsBackground = true };
			thread.SetApartmentState(ApartmentState.STA);
			thread.Start();
			try
			{
				ready.Task.WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
			}
			catch
			{
				Dispose();
				throw;
			}
		}

		public (string Name, string Selected) ReadAndSelect() =>
			dispatcher!.InvokeAsync(() =>
			{
				log!.UpdateLayout();
				var listPeer = UIElementAutomationPeer.CreatePeerForElement(log)
					?? throw new InvalidOperationException("The log list has no automation peer.");
				var peer = listPeer.GetChildren()?.Single()
					?? throw new InvalidOperationException("The log row has no automation peer.");
				string name = peer.GetName();
				var selection = peer.GetPattern(PatternInterface.SelectionItem) as ISelectionItemProvider
					?? throw new InvalidOperationException("The log row does not support SelectionItem.");
				selection.Select();
				return (name, log.GetSelectedText());
			}).Task.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();

		private void Run()
		{
			try
			{
				dispatcher = Dispatcher.CurrentDispatcher;
				var lines = new LogLineCollection();
				lines.Append("[Transfer] Test unit completed");
				log = new LogListBox { ItemsSource = lines };
				window = new Window
				{
					Title = "UI automation smoke test",
					Width = 500,
					Height = 250,
					Content = log
				};
				window.Show();
				window.UpdateLayout();
				ready.TrySetResult(true);
				Dispatcher.Run();
			}
			catch (Exception exception)
			{
				ready.TrySetException(exception);
			}
			finally
			{
				window?.Close();
			}
		}

		public void Dispose()
		{
			if (dispatcher is { HasShutdownStarted: false })
				dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
			if (!thread.Join(TimeSpan.FromSeconds(10)))
				throw new TimeoutException("The UI automation test window did not stop.");
		}
	}

	private sealed class InteractiveDesktopFactAttribute : FactAttribute
	{
		public InteractiveDesktopFactAttribute()
		{
			if (Environment.GetEnvironmentVariable("RUN_GUI_AUTOMATION") != "1")
				Skip = "Set RUN_GUI_AUTOMATION=1 on an interactive Windows desktop to run this test.";
		}
	}
}
