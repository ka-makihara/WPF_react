using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;

namespace WpfApp1_cmd.View;

internal sealed class AutomationGroupHost : UserControl
{
	protected override AutomationPeer OnCreateAutomationPeer() => new AutomationGroupHostPeer(this);
}

internal sealed class AutomationGroupHostPeer(AutomationGroupHost owner) : UserControlAutomationPeer(owner)
{
	protected override List<AutomationPeer> GetChildrenCore()
	{
		List<AutomationPeer> children = base.GetChildrenCore() ?? [];
		AddGroupCheckboxPeers(owner, children);
		return children;
	}

	private static void AddGroupCheckboxPeers(DependencyObject parent, List<AutomationPeer> peers)
	{
		for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
		{
			DependencyObject child = VisualTreeHelper.GetChild(parent, index);
			if (child is CheckBox checkbox && checkbox.IsVisible
				&& AutomationProperties.GetAutomationId(checkbox) == "UnitGroupSelect")
			{
				AutomationPeer? peer = FrameworkElementAutomationPeer.CreatePeerForElement(checkbox);
				if (peer != null && !peers.Contains(peer))
					peers.Add(peer);
			}
			else
			{
				AddGroupCheckboxPeers(child, peers);
			}
		}
	}
}
