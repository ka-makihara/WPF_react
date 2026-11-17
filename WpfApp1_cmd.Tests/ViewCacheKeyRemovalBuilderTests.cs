using WpfApp1_cmd.Services;
using WpfApp1_cmd.Models;
using Xunit;

namespace WpfApp1_cmd.Tests;

public sealed class ViewCacheKeyRemovalBuilderTests
{
	[Fact]
	public void BuildForLine_RemovesOnlyExactLineAndDescendantViewKeys()
	{
		LcuInfo lcu = new("test") { Name = "LineA" };
		MachineInfo machine = new() { Name = "MachineA" };
		lcu.Children.Add(machine);
		ModuleInfo module = new() { Name = "ModuleA" };
		machine.Children.Add(module);
		string[] keys =
		[
			"UpdateVersionView",
			lcu.GetViewName(),
			machine.GetViewName(),
			module.GetViewName(),
			"LcuView_LineAB",
			"MachineView_LineAB_MachineA",
			"ModuleView_MachineAB_ModuleA",
			"ModuleView_MachineA_ModuleAB"
		];

		IReadOnlyList<string> result = new ViewCacheKeyRemovalBuilder().BuildForLine(keys, lcu);

		Assert.Equal([lcu.GetViewName(), machine.GetViewName(), module.GetViewName()], result);
	}

	[Fact]
	public void BuildForLine_HandlesPreviouslyFailedLineWithNoChildrenOrCachedView()
	{
		LcuInfo lcu = new("test") { Name = "LineA" };

		IReadOnlyList<string> result = new ViewCacheKeyRemovalBuilder().BuildForLine(
			["UpdateVersionView", "LcuView_LineB"], lcu);

		Assert.Empty(result);
	}

	[Fact]
	public void Build_ReturnsKeysContainingViewNameInOriginalOrder()
	{
		IReadOnlyList<string> result = new ViewCacheKeyRemovalBuilder().Build(
			[
				"UpdateVersionView",
				"LineA;MachineA;ModuleView",
				"LineA;ModuleView;ModuleB",
				"MachineView",
				"linea;moduleview"
			],
			"ModuleView");

		Assert.Equal(
			[
				"LineA;MachineA;ModuleView",
				"LineA;ModuleView;ModuleB"
			],
			result);
	}

	[Fact]
	public void Build_UsesSubstringMatchLikeExistingCacheClear()
	{
		IReadOnlyList<string> result = new ViewCacheKeyRemovalBuilder().Build(
			["PrefixModuleViewSuffix", "OtherView"],
			"ModuleView");

		Assert.Equal(["PrefixModuleViewSuffix"], result);
	}

	[Fact]
	public void Build_ThrowsWhenCancellationIsRequested()
	{
		using CancellationTokenSource cancellation = new();
		cancellation.Cancel();

		Assert.Throws<OperationCanceledException>(() =>
			new ViewCacheKeyRemovalBuilder().Build(
				["ModuleView"],
				"ModuleView",
				cancellation.Token));
	}
}
