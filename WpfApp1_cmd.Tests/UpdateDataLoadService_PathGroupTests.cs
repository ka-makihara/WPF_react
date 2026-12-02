using WpfApp1_cmd.Services;
using Xunit;

namespace WpfApp1_cmd.Tests;

public sealed class UpdateDataLoadService_PathGroupTests
{
	[Fact]
	public void FolderGroup_UnlistedFileWithUnitNameDoesNotUpdateThatUnitsInf()
	{
		string root = CreateTemporaryDirectory();
		try
		{
			File.WriteAllText(Path.Combine(root, "a.bin"), "a");
			File.WriteAllText(Path.Combine(root, "a-fuser.bin"), "fuser");
			File.WriteAllText(Path.Combine(root, "untouched.bin"), "untouched");
			UpdateCommonPathEntry[] entries =
			[
				new("MatrixA", "/a.bin", "/a-fuser.bin"),
				new("MatrixUntouched", "/untouched.bin", "")
			];
			IReadOnlyList<UpdatePathGroup> paths = new UpdateDataLoadService().BuildPathGroups(
				entries, root,
				[
					new(["MatrixA"], "MatrixUntouched", ["MatrixUntouched"], "Folder"),
					new(["MatrixUntouched"], "Virtual-Unselected", ["Virtual-Unselected"], "File")
				]);
			UpdateFileGroup[] groups =
			[
				new("MatrixUntouched", ["MatrixUntouched"], ["MatrixA"], "Folder"),
				new("Virtual-Unselected", ["Virtual-Unselected"], ["MatrixUntouched"], "File")
			];
			UpdateFileVersion[] versions =
			[
				new("MatrixA", true, "/a.bin", "/a-fuser.bin", "MatrixUntouched"),
				new("MatrixUntouched", false, "/untouched.bin", "", "Virtual-Unselected")
			];
			UpdateFilePath[] updatePaths = paths.Select(group => new UpdateFilePath(
				group.GroupName, group.Files.Select(file => new UpdateFileEntry(file.Name, file.Path, file.FusePath)).ToArray())).ToArray();
			UpdateFileGroupResult planned = Assert.Single(UpdateFileListBuilder.Create(groups, versions, updatePaths, root));
			UpdateFileListEntry mismatch = Assert.Single(planned.Units.Where(unit => unit.Name == "MatrixUntouched"));
			Assert.NotNull(mismatch.Path);
			Assert.Equal(Path.Combine(root, "a-fuser.bin"), Path.GetFullPath(mismatch.Path));
			string[] lines = ["[MatrixA]", "Version=1", "[MatrixUntouched]", "Version=1"];
			IReadOnlyList<ModuleUpdateStateChange> changes = new ModuleUpdateService().ApplyTransferredGroup(
				planned.Units.Select(unit => new ModuleUpdateUnit(unit.Name, unit.Path, unit.FusePath)).ToArray(),
				[
					new("MatrixA", "/a.bin", "/a-fuser.bin", "1", "2"),
					new("MatrixUntouched", "/untouched.bin", "", "1", "2")
				], root, lines);
			Assert.False(Assert.Single(changes.Where(change => change.Name == "MatrixUntouched")).IsUpdateCommonVersionChanged);
			Assert.Equal("Version=1", lines[3]);
			Assert.Equal("Version=2", lines[1]);
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	[Fact]
	public void Build_GroupsFileEntriesAndRetainsFusePath()
	{
		string root = CreateTemporaryDirectory();
		try
		{
			File.WriteAllText(Path.Combine(root, "first.bin"), "one");
			File.WriteAllText(Path.Combine(root, "second.bin"), "two");
			string infoPath = Path.Combine(root, "UpdateCommon.inf");
			File.WriteAllText(infoPath,
				"[First]\nPath=\\first.bin\nFuserPath=\\fuser.bin\n" +
				"[Second]\nPath=\\second.bin\n");

			IReadOnlyList<UpdatePathGroup> result = new UpdateDataLoadService().BuildPathGroups(
				infoPath,
				root,
				[
					new(["First"], "Group", ["Group", "Alias"], "File"),
					new(["Second"], "Group", ["Group", "Alias"], "File")
				]);

			UpdatePathGroup group = Assert.Single(result);
			Assert.Equal("Group", group.GroupName);
			Assert.Equal(
				[
					new UpdatePathFile("First", "\\first.bin", "\\fuser.bin"),
					new UpdatePathFile("Second", "\\second.bin", "")
				],
				group.Files);
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	[Fact]
	public void Build_ExpandsFolderAndSkipsMissingAndDirectoryEntries()
	{
		string root = CreateTemporaryDirectory();
		try
		{
			Directory.CreateDirectory(Path.Combine(root, "folder", "nested"));
			Directory.CreateDirectory(Path.Combine(root, "directory-entry"));
			File.WriteAllText(Path.Combine(root, "folder", "nested", "anchor.bin"), "anchor");
			File.WriteAllText(Path.Combine(root, "folder", "nested", "included.bin"), "one");
			File.WriteAllText(Path.Combine(root, "folder", "extra.bin"), "two");
			string infoPath = Path.Combine(root, "UpdateCommon.inf");
			File.WriteAllText(infoPath,
				"[Folder]\nPath=/folder/nested/anchor.bin\n" +
				"[NamedFile]\nPath=/folder/nested/included.bin\n" +
				"[Directory]\nPath=/directory-entry\n" +
				"[Missing]\nPath=/missing.bin\n");

			IReadOnlyList<UpdatePathGroup> result = new UpdateDataLoadService().BuildPathGroups(
				infoPath,
				root,
				[
					new(["Folder"], "FolderGroup", ["FolderGroup"], "Folder"),
					new(["NamedFile"], "FolderGroup", ["FolderGroup"], "File"),
					new(["Directory"], "DirectoryGroup", ["DirectoryGroup"], "File"),
					new(["Missing"], "MissingGroup", ["MissingGroup"], "File")
				]);

			UpdatePathGroup group = Assert.Single(result);
			Assert.Equal("FolderGroup", group.GroupName);
			Assert.Equal(2, group.Files.Count);
			Assert.Contains(group.Files, file =>
				file.Name == "NamedFile" &&
				file.Path == "/folder/nested/included.bin");
			Assert.Contains(group.Files, file =>
				file.Name == "Folder" &&
				file.Path == "/folder/nested/anchor.bin");
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	[Fact]
	public void Build_ExpandsFolderWhenDataFolderUsesDifferentCasing()
	{
		string root = CreateTemporaryDirectory();
		try
		{
			Directory.CreateDirectory(Path.Combine(root, "folder"));
			File.WriteAllText(Path.Combine(root, "folder", "included.bin"), "payload");
			string infoPath = Path.Combine(root, "UpdateCommon.inf");
			File.WriteAllText(infoPath, "[Folder]\nPath=/folder/included.bin\n");
			string differentCasingRoot = root.ToUpperInvariant();

			IReadOnlyList<UpdatePathGroup> result = new UpdateDataLoadService().BuildPathGroups(
				infoPath,
				differentCasingRoot,
				[new(["Folder"], "FolderGroup", ["FolderGroup"], "Folder")]);

			UpdatePathGroup group = Assert.Single(result);
			Assert.Equal(
				new UpdatePathFile("Folder", "/folder/included.bin", ""),
				Assert.Single(group.Files));
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	[Fact]
	public void Build_UsesFirstUnitLinkForDuplicateComponents()
	{
		string root = CreateTemporaryDirectory();
		try
		{
			File.WriteAllText(Path.Combine(root, "first.bin"), "one");
			string infoPath = Path.Combine(root, "UpdateCommon.inf");
			File.WriteAllText(infoPath, "[Update]\nPath=/first.bin\n");

			IReadOnlyList<UpdatePathGroup> result = new UpdateDataLoadService().BuildPathGroups(
				infoPath,
				root,
				[
					new(["Update"], "FirstGroup", ["FirstGroup"], "File"),
					new(["Update"], "SecondGroup", ["SecondGroup"], "Folder")
				]);

			UpdatePathGroup group = Assert.Single(result);
			Assert.Equal("FirstGroup", group.GroupName);
			Assert.Equal(
				new UpdatePathFile("Update", "/first.bin", ""),
				Assert.Single(group.Files));
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	[Fact]
	public void Build_MergesGroupsWhenCurrentAliasesContainPreviousGroupName()
	{
		string root = CreateTemporaryDirectory();
		try
		{
			File.WriteAllText(Path.Combine(root, "first.bin"), "one");
			File.WriteAllText(Path.Combine(root, "second.bin"), "two");
			string infoPath = Path.Combine(root, "UpdateCommon.inf");
			File.WriteAllText(infoPath,
				"[First]\nPath=/first.bin\n[Second]\nPath=/second.bin\n");

			IReadOnlyList<UpdatePathGroup> result = new UpdateDataLoadService().BuildPathGroups(
				infoPath,
				root,
				[
					new(["First"], "FirstGroup", ["Alias"], "File"),
					new(["Second"], "SecondGroup", ["firstgroup"], "File")
				]);

			UpdatePathGroup group = Assert.Single(result);
			Assert.Equal("FirstGroup", group.GroupName);
			Assert.Equal(2, group.Files.Count);
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	[Fact]
	public void Build_ThrowsWhenCancelledBeforeBuilding()
	{
		using CancellationTokenSource cancellation = new();
		cancellation.Cancel();

		Assert.Throws<OperationCanceledException>(() =>
			new UpdateDataLoadService().BuildPathGroups(
				"UpdateCommon.inf",
				@"C:\data",
				[],
				cancellation.Token));
	}

	private static string CreateTemporaryDirectory()
	{
		string path = Path.Combine(Path.GetTempPath(), $"UpdatePathGroupBuilderTests-{Guid.NewGuid():N}");
		Directory.CreateDirectory(path);
		return path;
	}
}
