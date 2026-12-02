using WpfApp1_cmd.Models;
using WpfApp1_cmd.Resources;
using Xunit;

namespace WpfApp1_cmd.Tests;

public sealed class ConfigSupportTests
{
	[Fact]
	public void ReadConfig_DeserializesSupportFlags()
	{
		Assert.True(Config.ReadConfig());

		Assert.NotEmpty(Config.units);
		Assert.False(Config.Options.GetDefaultOption("ignore_unit"));
		Assert.Contains("NXTR", Config.Options.machineType);
		Assert.Contains("AIMEXR", Config.Options.machineType);
		Assert.False(Config.units.Single(unit => unit.GetName() == "Copla").support);
		Assert.False(Config.units.Single(unit => unit.GetName() == "TrayPLC").support);
		Assert.True(Config.units.Single(unit => unit.GetName() == "FM-65").support);
	}

	[Fact]
	public async Task ReadWithUnitLinkAdditionsAsync_PreservesBuiltInGroupAndAddsMembersAndGroups()
	{
		string path = Path.GetTempFileName();
		try
		{
			File.WriteAllText(path, """
				{
				  "units": [
				    {
				      "name": {"*": "FM-65"},
				      "components": ["Palette", "ExtraPalette", "ExtraPalette"],
				      "mode": "Folder",
				      "files": ["extra/*.bin"]
				    },
				    {
				      "name": {"*": "Extra Group"},
				      "components": ["ExtraUnit"],
				      "mode": "File",
				      "files": ["unit/*.bin"]
				    }
				  ]
				}
				""");

			await Config.ReadWithUnitLinkAdditionsAsync(path);

			UnitLink existing = Config.units.Single(unit => unit.GetName() == "FM-65");
			Assert.Equal(["Palette", "Palette_FPGA", "Palette_FPGA_GOWIN", "ExtraPalette"], existing.components);
			Assert.Equal("File", existing.mode);
			Assert.Contains("CHPalette/*.rom", existing.files);
			Assert.DoesNotContain("extra/*.bin", existing.files);
			UnitLink added = Config.units.Single(unit => unit.GetName() == "Extra Group");
			Assert.Equal(["ExtraUnit"], added.components);
			Assert.Equal(["unit/*.bin"], added.files);
		}
		finally
		{
			Config.ReadConfig();
			File.Delete(path);
		}
	}

	[Fact]
	public void IsUnitSupported_ReturnsConfiguredSupportFlag()
	{
		Assert.True(Config.ReadConfig());
		List<UnitLink> originalUnits = Config.units;
		Config.units =
		[
			CreateUnitLink("supported-unit", support: true),
			CreateUnitLink("unsupported-unit", support: false)
		];

		try
		{
			Assert.True(Config.IsUnitSupported("supported-unit"));
			Assert.False(Config.IsUnitSupported("unsupported-unit"));
			Assert.True(Config.IsUnitSupported("unconfigured-unit"));
		}
		finally
		{
			Config.units = originalUnits;
		}
	}

	[Fact]
	public void SupportDefaultsToTrue_ForConfigurationsWithoutFlag()
	{
		Assert.True(new UnitLink().support);
	}

	[Fact]
	public void UnsupportedUnit_CannotBeSelectedAndShowsUnsupportedStatus()
	{
		UnitVersion unit = new(sel: true)
		{
			IsSupported = false
		};

		unit.IsSelected.Value = true;

		Assert.False(unit.IsSelected.Value);
		Assert.False(unit.IsUpdatable);
		Assert.Equal(Resource.NotApplicable, unit.UpdateStatus);
	}

	[Theory]
	[InlineData("Copla_App")]
	[InlineData("Copla_FW_FPGA")]
	[InlineData("Copla_FW_FPGA_VER3")]
	[InlineData("TrayPLC")]
	public void ConfiguredUnsupportedComponents_CannotBeSelected(string componentName)
	{
		Assert.True(Config.ReadConfig());
		UnitVersion unit = new(true)
		{
			IsSupported = Config.IsUnitSupported(componentName)
		};

		unit.IsSelected.Value = true;

		Assert.False(unit.IsSupported);
		Assert.False(unit.IsSelected.Value);
		Assert.False(unit.IsUpdatable);
		Assert.Equal(Resource.NotApplicable, unit.UpdateStatus);
	}

	private static UnitLink CreateUnitLink(string component, bool support) => new()
	{
		name = new Dictionary<string, object>(),
		components = [component],
		files = [],
		support = support
	};
}
