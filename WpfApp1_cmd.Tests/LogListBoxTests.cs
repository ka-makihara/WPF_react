using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using WpfApp1_cmd.Models;
using Xunit;

namespace WpfApp1_cmd.Tests;

public sealed class LogListBoxTests
{
	[Fact]
	public void LargeLog_RealizesOnlyViewportAndCanScrollBackToFirstLine()
	{
		RunSta(() =>
		{
			LogLineCollection lines = new();
			for (int i = 0; i < 100_000; i++)
			{
				lines.Append($"line {i}");
			}
			LogListBox log = CreateLog(lines);
			Layout(log);

			ScrollViewer scroll = FindVisual<ScrollViewer>(log);
			scroll.ScrollToEnd();
			Layout(log);

			VirtualizingStackPanel panel = FindVisual<VirtualizingStackPanel>(log);
			Assert.InRange(panel.Children.Count, 1, 100);
			Assert.NotNull(log.ItemContainerGenerator.ContainerFromIndex(lines.Count - 1));
			Assert.Null(log.ItemContainerGenerator.ContainerFromIndex(0));

			scroll.ScrollToHome();
			Layout(log);
			Assert.InRange(panel.Children.Count, 1, 100);
			Assert.NotNull(log.ItemContainerGenerator.ContainerFromIndex(0));

			double offset = scroll.VerticalOffset;
			lines.Append("new while reading history");
			Layout(log);
			Assert.Equal(offset, scroll.VerticalOffset);
			Assert.Equal("line 0", lines[0].Text);
			Assert.Equal(100_001, lines.Count);

			scroll.ScrollToEnd();
			Layout(log);
			lines.Append("follow new tail");
			Layout(log);
			Assert.NotNull(log.ItemContainerGenerator.ContainerFromIndex(lines.Count - 1));
			Assert.InRange(panel.Children.Count, 1, 100);
		});
	}

	[Fact]
	public void Copy_PreservesLogOrderAndDoesNotIncludeUnselectedDuplicateLines()
	{
		RunSta(() =>
		{
			LogLineCollection lines = new();
			lines.Append("repeat\nmiddle\nrepeat\nlast");
			LogListBox log = CreateLog(lines);
			Layout(log);

			log.SelectedItems.Add(lines[3]);
			log.SelectedItems.Add(lines[0]);
			Assert.Equal($"repeat{Environment.NewLine}last", log.GetSelectedText());

			ApplicationCommands.SelectAll.Execute(null, log);
			Assert.Equal(
				string.Join(Environment.NewLine, "repeat", "middle", "repeat", "last"),
				log.GetSelectedText());

			lines.Clear();
			Layout(log);
			Assert.Empty(log.SelectedItems);
			Assert.False(ApplicationCommands.Copy.CanExecute(null, log));
		});
	}

	[Fact]
	public void RealizedRows_KeepSeverityColorsAndRespondToThemeChanges()
	{
		RunSta(() =>
		{
			LogLineCollection lines = new();
			lines.Append("[ERROR] failure\n[WARNING] warning\n[Transfer] unit=OK:1\nplain");
			LogListBox log = CreateLog(lines);
			log.Resources["App.Log.ErrorBrush"] = Brushes.Red;
			log.Resources["App.Log.WarningBrush"] = Brushes.Orange;
			log.Resources["App.Log.SuccessBrush"] = Brushes.Green;
			log.Resources["App.Log.TextBrush"] = Brushes.Black;
			Layout(log);

			Brush[] expected = [Brushes.Red, Brushes.Orange, Brushes.Green, Brushes.Black];
			for (int i = 0; i < expected.Length; i++)
			{
				ListBoxItem row = Assert.IsType<ListBoxItem>(
					log.ItemContainerGenerator.ContainerFromIndex(i));
				Assert.Same(expected[i], row.Foreground);
			}

			log.Resources["App.Log.ErrorBrush"] = Brushes.Pink;
			Layout(log);
			ListBoxItem error = Assert.IsType<ListBoxItem>(
				log.ItemContainerGenerator.ContainerFromIndex(0));
			Assert.Same(Brushes.Pink, error.Foreground);

			for (int i = 0; i < 500; i++)
			{
				lines.Append($"plain {i}");
			}
			Layout(log);
			ScrollViewer scroll = FindVisual<ScrollViewer>(log);
			scroll.ScrollToEnd();
			Layout(log);
			ListBoxItem last = Assert.IsType<ListBoxItem>(
				log.ItemContainerGenerator.ContainerFromIndex(lines.Count - 1));
			Assert.Same(Brushes.Black, last.Foreground);

			scroll.ScrollToHome();
			Layout(log);
			error = Assert.IsType<ListBoxItem>(log.ItemContainerGenerator.ContainerFromIndex(0));
			Assert.Same(Brushes.Pink, error.Foreground);
		});
	}

	[Fact]
	public void FtpRows_UseWhiteTextOnDarkBackground()
	{
		RunSta(() =>
		{
			LogLineCollection lines = new();
			lines.Append("[FTP] connected");
			LogListBox log = CreateLog(lines);
			log.Resources["App.Log.FtpBrush"] = Brushes.White;
			log.Resources["App.Log.FtpBackgroundBrush"] = Brushes.DarkSlateGray;
			log.Resources["App.Log.FtpSelectedBackgroundBrush"] = Brushes.DarkBlue;
			Layout(log);

			ListBoxItem row = Assert.IsType<ListBoxItem>(
				log.ItemContainerGenerator.ContainerFromIndex(0));
			Assert.Same(Brushes.White, row.Foreground);
			Assert.Same(Brushes.DarkSlateGray, row.Background);
		});
	}

	private static LogListBox CreateLog(LogLineCollection lines)
	{
		return new LogListBox { Width = 800, Height = 240, ItemsSource = lines };
	}

	private static void Layout(LogListBox log)
	{
		log.Measure(new Size(800, 240));
		log.Arrange(new Rect(0, 0, 800, 240));
		log.UpdateLayout();
		Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
		log.UpdateLayout();
	}

	private static T FindVisual<T>(DependencyObject root) where T : DependencyObject
	{
		return FindVisualOrNull<T>(root)
			?? throw new InvalidOperationException($"Missing visual: {typeof(T).Name}");
	}

	private static T? FindVisualOrNull<T>(DependencyObject root) where T : DependencyObject
	{
		for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
		{
			DependencyObject child = VisualTreeHelper.GetChild(root, i);
			if (child is T found)
			{
				return found;
			}
			if (FindVisualOrNull<T>(child) is T descendant)
			{
				return descendant;
			}
		}
		return null;
	}

	private static void RunSta(Action action)
	{
		Exception? failure = null;
		Thread thread = new(() =>
		{
			try
			{
				action();
			}
			catch (Exception exception)
			{
				failure = exception;
			}
			finally
			{
				Dispatcher.CurrentDispatcher.InvokeShutdown();
			}
		}) { IsBackground = true };
		thread.SetApartmentState(ApartmentState.STA);
		thread.Start();
		Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "WPF log test timed out.");
		if (failure != null)
		{
			ExceptionDispatchInfo.Capture(failure).Throw();
		}
	}
}
