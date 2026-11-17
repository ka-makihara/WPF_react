using System.IO;
using WpfApp1_cmd.Services;
using WpfLcuCtrlLib;
using Xunit;

namespace WpfApp1_cmd.Tests;

public sealed class UnitVersionListService_CreateTests
{
	[Theory]
	[InlineData(null, false, true, true, 0, false)]
	[InlineData(false, false, true, true, 0, false)]
	[InlineData(false, true, true, true, 0, false)]
	[InlineData(true, false, true, true, 0, true)]
	[InlineData(true, true, true, true, 0, true)]
	[InlineData(true, false, false, true, 0, false)]
	[InlineData(true, false, true, false, 0, false)]
	[InlineData(true, false, true, true, 2, false)]
	public void Create_NotInstalledUnitIsListedButTransferRequiresIgnoreUnit(
		bool? ignoreUnit, bool ignoreVersion, bool fileExists, bool fuserExists,
		int attribute, bool expectedSelected)
	{
		string root = Path.Combine(Path.GetTempPath(), $"UnitVersionList-{Guid.NewGuid():N}");
		Directory.CreateDirectory(root);
		try
		{
			File.WriteAllText(Path.Combine(root, "installed.bin"), "installed");
			if (fileExists)
			{
				File.WriteAllText(Path.Combine(root, "new.bin"), "new");
			}
			if (fuserExists)
			{
				File.WriteAllText(Path.Combine(root, "fuser.bin"), "fuser");
			}
			string iniPath = Path.Combine(root, "UpdateCommon.inf");
			File.WriteAllText(iniPath, "[Installed]\nPath=\\installed.bin\nAttribute=0\nVersion=1.0\n");
			UnitVersionListRequest request = new(
				[
					new("Installed", "2.0", "\\installed.bin", Attribute: "0"),
					new("New", "2.0", "\\new.bin", "\\fuser.bin", attribute.ToString())
				],
				[new UnitVersionGroupInputSnapshot(
					["Installed", "New"],
					[new("*", "GroupA")])],
				new IniFileParser(iniPath),
				[],
				"MachineA",
				root,
				IgnoreVersion: ignoreVersion,
				IsModuleSelected: true,
				IsBackupData: false,
				IsBaseUpdateInfo: false,
				UnifyGroupSelection: false,
				NotUpdateAttribute: 2,
				MissingFileMode: UnitVersionMissingFileMode.ListOnly,
				LcuName: "LCU",
				MachineName: "Machine",
				ModuleName: "Module");
			if (ignoreUnit.HasValue)
			{
				request = request with { IgnoreUnit = ignoreUnit.Value };
			}

			UnitVersionListResult result = new UnitVersionListService().Create(request);

			UnitVersionPreparedDefinition unit = Assert.Single(result.ItemsToCreate, item => item.Name == "New");
			Assert.Equal(WpfApp1_cmd.Resources.Resource.UnitNotInstalled, unit.CurrentVersion);
			Assert.Equal("\\new.bin", unit.Path);
			Assert.Equal(attribute, unit.Attribute);
			Assert.Equal(expectedSelected, unit.IsSelected);
			Assert.Equal(ignoreUnit != true, unit.IsBlockedByNotInstalled);
			Assert.True(Assert.Single(result.ItemsToCreate, item => item.Name == "Installed").IsSelected);
			Assert.DoesNotContain(result.FuserPathsToClear, entry => entry.Name == "New");
			foreach (string mode in new[] { "File", "Folder" })
			{
				List<UpdateFileGroupResult> files = UpdateFileListBuilder.Create(
					[new("GroupA", ["GroupA"], ["Installed", "New"], mode)],
					result.ItemsToCreate.Select(item => new UpdateFileVersion(
						item.Name, item.IsSelected, item.Path, item.FuserPath, item.UnitGroup)).ToArray(),
					[new("GroupA",
					[
						new("Installed", "\\installed.bin", ""),
						new("New", "\\new.bin", "\\fuser.bin")
					])],
					root);
				Assert.Equal(expectedSelected, files.SelectMany(group => group.Units)
					.Any(file => file.Name == "New"));
			}
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	[Theory]
	[InlineData(true, true, true)]
	[InlineData(false, true, false)]
	[InlineData(true, false, false)]
	public void Create_ChecksUpdateDataPathsInsteadOfMachinePaths(
		bool updateExists, bool fuserExists, bool expectedSelected)
	{
		string root = Path.Combine(Path.GetTempPath(), $"UnitVersionList-{Guid.NewGuid():N}");
		Directory.CreateDirectory(root);
		try
		{
			if (updateExists)
			{
				File.WriteAllText(Path.Combine(root, "update.bin"), "payload");
			}
			if (fuserExists)
			{
				File.WriteAllText(Path.Combine(root, "fuser.bin"), "payload");
			}
			string iniPath = Path.Combine(root, "UpdateCommon.inf");
			File.WriteAllText(iniPath,
				"[Palette_MFU63_FPGA]\nPath=\\machine-only.jam\nAttribute=0\nVersion=1.0\n");

			UnitVersionListResult result = new UnitVersionListService().Create(
				new UnitVersionListRequest(
					[new("Palette_MFU63_FPGA", "2.0", "\\update.bin", "\\fuser.bin")],
					[],
					new IniFileParser(iniPath),
					[],
					"MachineA",
					root,
					IgnoreVersion: true,
					IsModuleSelected: true,
					IsBackupData: false,
					IsBaseUpdateInfo: false,
					UnifyGroupSelection: false,
					NotUpdateAttribute: 2,
					MissingFileMode: UnitVersionMissingFileMode.ListOnly,
					LcuName: "LCU",
					MachineName: "Machine_1",
					ModuleName: "1-L"));

			UnitVersionPreparedDefinition unit = Assert.Single(result.ItemsToCreate);
			Assert.Equal(expectedSelected, unit.IsSelected);
			Assert.Equal(!expectedSelected, unit.IsUpdateFileMissing);
			Assert.Equal("\\update.bin", unit.Path);
			Assert.Equal(fuserExists ? "\\fuser.bin" : "", unit.FuserPath);
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	[Theory]
	[InlineData(UnitVersionMissingFileMode.Exclude, 0)]
	[InlineData(UnitVersionMissingFileMode.ListOnly, 1)]
	[InlineData(UnitVersionMissingFileMode.Selectable, 1)]
	public void Create_RunsAllStepsAndHandlesMissingUpdateFile(
		UnitVersionMissingFileMode mode,
		int expectedMissingItems)
	{
		string root = Path.Combine(Path.GetTempPath(), $"UnitVersionList-{Guid.NewGuid():N}");
		Directory.CreateDirectory(root);
		string iniPath = Path.Combine(root, "UpdateCommon.inf");
		File.WriteAllText(Path.Combine(root, "exists.bin"), "payload");
		File.WriteAllText(
			iniPath,
			"[UnitA]\r\nPath=exists.bin\r\nAttribute=0\r\nVersion=1.0\r\n" +
			"[UnitB]\r\nPath=missing.bin\r\nAttribute=0\r\nVersion=1.0\r\n" +
			"[UnitC]\r\nPath=exists.bin\r\nAttribute=0\r\nVersion=3.0\r\n");
		try
		{
			UnitVersionListResult result = new UnitVersionListService().Create(
				new UnitVersionListRequest(
					[
						new UpdateVersionInputSnapshot("UnitA", "2.0"),
						new UpdateVersionInputSnapshot("UnitB", "2.0"),
						new UpdateVersionInputSnapshot("UnitC", "3.0"),
						new UpdateVersionInputSnapshot("NotOnMachine", "4.0", "exists.bin", Attribute: "0")
					],
					[],
					new IniFileParser(iniPath),
					[],
					"MachineA",
					root + Path.DirectorySeparatorChar,
					IgnoreVersion: false,
					IsModuleSelected: true,
					IsBackupData: false,
					IsBaseUpdateInfo: false,
					UnifyGroupSelection: false,
					NotUpdateAttribute: 2,
					MissingFileMode: mode,
					LcuName: "LCU",
					MachineName: "Machine",
					ModuleName: "Module"));

			UnitVersionPreparedDefinition unitA = Assert.Single(result.ItemsToCreate, item => item.Name == "UnitA");
			Assert.True(unitA.IsSelected);
			Assert.False(unitA.IsUpdateFileMissing);
			Assert.Equal(expectedMissingItems, result.ItemsToCreate.Count(item => item.Name == "UnitB"));
			Assert.All(
				result.ItemsToCreate.Where(item => item.Name == "UnitB"),
				item => Assert.False(item.IsSelected));
			Assert.DoesNotContain(result.ItemsToCreate, item => item.Name == "UnitC");
			Assert.Contains(result.Diagnostics, d => d.Message == "[INFO] LCU;Machine;Module:UnitC=sameVersion");
			UnitVersionPreparedDefinition notInstalled = Assert.Single(
				result.ItemsToCreate, item => item.Name == "NotOnMachine");
			Assert.Equal(WpfApp1_cmd.Resources.Resource.UnitNotInstalled, notInstalled.CurrentVersion);
			Assert.True(notInstalled.IsBlockedByNotInstalled);
			Assert.False(notInstalled.IsSelected);
			Assert.DoesNotContain(result.Diagnostics, d => d.Message.Contains("Update file not found"));
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}
}
