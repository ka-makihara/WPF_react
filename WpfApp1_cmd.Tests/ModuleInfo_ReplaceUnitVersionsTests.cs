using WpfApp1_cmd.Models;
using Xunit;

namespace WpfApp1_cmd.Tests;

public sealed class ModuleInfo_ReplaceUnitVersionsTests
{
	[Theory]
	[InlineData(true, false)]
	[InlineData(false, false)]
	[InlineData(true, true)]
	[InlineData(null, false)]
	public void Replacement_PreservesSelectionByNameDespiteReordering(bool? first, bool? second)
	{
		ModuleInfo module = new();
		UnitVersion oldFirst = new(false) { Name = "First" };
		oldFirst.IsSelected.Value = first;
		UnitVersion oldSecond = new(false) { Name = "Second" };
		oldSecond.IsSelected.Value = second;
		module.UnitVersions.Add(oldFirst);
		module.UnitVersions.Add(oldSecond);
		var collection = module.UnitVersions;
		UnitVersion newSecond = new(true) { Name = "Second", CurVersion = "2.0" };
		UnitVersion newFirst = new(true) { Name = "First", CurVersion = "3.0" };

		module.ReplaceUnitVersions([newSecond, newFirst]);

		Assert.Same(collection, module.UnitVersions);
		Assert.Equal([newSecond, newFirst], module.UnitVersions);
		Assert.Equal(first, newFirst.IsSelected.Value);
		Assert.Equal(second, newSecond.IsSelected.Value);
		Assert.Equal("3.0", newFirst.CurVersion);
		Assert.Same(module, newFirst.Parent);
		Assert.Same(module, newSecond.Parent);
	}

	[Fact]
	public void Replacement_RemovesOldUnitsAndKeepsInitialSelectionForNewUnits()
	{
		ModuleInfo module = new();
		module.UnitVersions.Add(new UnitVersion(false) { Name = "Removed" });
		UnitVersion selected = new(true) { Name = "NewSelected" };
		UnitVersion unselected = new(false) { Name = "NewUnselected" };

		module.ReplaceUnitVersions([selected, unselected]);

		Assert.Equal([selected, unselected], module.UnitVersions);
		Assert.True(selected.IsSelected.Value);
		Assert.False(unselected.IsSelected.Value);
		Assert.Null(module.IsSelected.Value);
	}

	[Theory]
	[InlineData("unsupported")]
	[InlineData("missing")]
	[InlineData("prohibited")]
	public void Replacement_DoesNotReselectUnitsThatAreNoLongerUpdatable(string reason)
	{
		ModuleInfo module = new();
		module.UnitVersions.Add(new UnitVersion(true) { Name = "Unit" });
		UnitVersion replacement = new(true)
		{
			Name = "Unit",
			IsSupported = reason != "unsupported",
			IsUpdateFileMissing = reason == "missing",
			Attribute = reason == "prohibited" ? Define.NOT_UPDATE : 0
		};

		module.ReplaceUnitVersions([replacement]);

		Assert.False(replacement.IsSelected.Value);
		Assert.False(module.IsSelected.Value);
	}

	[Fact]
	public void RepeatedReplacement_PreservesLatestSelectionAndUpdatesParentState()
	{
		LcuInfo lcu = new("test");
		MachineInfo machine = new();
		lcu.Children.Add(machine);
		ModuleInfo module = new();
		machine.Children.Add(module);
		module.UnitVersions.Add(new UnitVersion(true) { Name = "Unit" });
		UnitVersion firstReplacement = new(true) { Name = "Unit" };
		module.ReplaceUnitVersions([firstReplacement]);
		firstReplacement.IsSelected.Value = false;
		UnitVersion secondReplacement = new(true) { Name = "Unit" };

		module.ReplaceUnitVersions([secondReplacement]);

		Assert.Single(module.UnitVersions);
		Assert.False(secondReplacement.IsSelected.Value);
		Assert.False(module.IsSelected.Value);
		Assert.False(machine.IsSelected.Value);
		Assert.False(lcu.IsSelected.Value);
	}
}
