using System.Collections.Specialized;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using WpfApp1_cmd.Models;

namespace WpfApp1_cmd;

public partial class LogListBox : ListBox
{
	private ScrollViewer? _scrollViewer;
	private bool _followTail = true;
	private bool _scrollPending;

	public LogListBox()
	{
		InitializeComponent();
	}

	public override void OnApplyTemplate()
	{
		base.OnApplyTemplate();
		_scrollViewer = GetTemplateChild("PART_ScrollViewer") as ScrollViewer;
	}

	protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
	{
		base.PrepareContainerForItemOverride(element, item);
		if (element is ListBoxItem container && item is LogLine line)
		{
			container.SetResourceReference(ForegroundProperty, LogLine.GetBrushResourceKey(line.Text));
			AutomationProperties.SetName(container, line.Text);
		}
	}

	protected override void OnItemsChanged(NotifyCollectionChangedEventArgs e)
	{
		base.OnItemsChanged(e);
		if (e.Action == NotifyCollectionChangedAction.Reset)
		{
			_followTail = true;
		}
		if (_scrollPending || !_followTail)
		{
			return;
		}

		_scrollPending = true;
		Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
		{
			_scrollPending = false;
			if (_followTail)
			{
				_scrollViewer?.ScrollToEnd();
			}
		}));
	}

	private void LogScrollChanged(object sender, ScrollChangedEventArgs e)
	{
		if (ReferenceEquals(e.OriginalSource, _scrollViewer)
			&& e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0
			&& e.VerticalChange != 0)
		{
			_followTail = e.VerticalOffset >= e.ExtentHeight - e.ViewportHeight - 0.1;
		}
	}

	public string GetSelectedText()
	{
		HashSet<LogLine> selected = SelectedItems.Cast<LogLine>().ToHashSet();
		return string.Join(Environment.NewLine,
			Items.Cast<LogLine>().Where(selected.Contains).Select(line => line.Text));
	}

	private void CopyCanExecute(object sender, CanExecuteRoutedEventArgs e)
	{
		e.CanExecute = SelectedItems.Count > 0;
		e.Handled = true;
	}

	private void CopyExecuted(object sender, ExecutedRoutedEventArgs e)
	{
		Clipboard.SetData(DataFormats.UnicodeText, GetSelectedText());
		e.Handled = true;
	}

	private void SelectAllCanExecute(object sender, CanExecuteRoutedEventArgs e)
	{
		e.CanExecute = Items.Count > 0;
		e.Handled = true;
	}

	private void SelectAllExecuted(object sender, ExecutedRoutedEventArgs e)
	{
		SelectAll();
		e.Handled = true;
	}
}
