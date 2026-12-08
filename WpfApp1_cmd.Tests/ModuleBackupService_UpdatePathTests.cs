using WpfApp1_cmd.Services;
using Xunit;

namespace WpfApp1_cmd.Tests;

public sealed class ModuleBackupService_UpdatePathTests
{
	[Fact]
	public void Build_IncludesPathsAndNonEmptyFuserPathsInSectionOrder()
	{
		IReadOnlyList<string> paths = new ModuleBackupService().BuildUpdatePaths(
			[
				new UpdateCommonPathEntry("UnitA", "/a.bin", "/fuser/a.bin"),
				new UpdateCommonPathEntry("UnitB", "/b.bin", ""),
				new UpdateCommonPathEntry("UnitC", "", "/fuser/c.bin")
			]);

		Assert.Equal(
			["/a.bin", "/fuser/a.bin", "/b.bin", "", "/fuser/c.bin"],
			paths);
	}

	[Fact]
	public void Build_ThrowsWhenCancellationIsRequested()
	{
		using CancellationTokenSource cancellation = new();
		cancellation.Cancel();

		Assert.Throws<OperationCanceledException>(() =>
			new ModuleBackupService().BuildUpdatePaths([], cancellation.Token));
	}

	[Fact]
	public void SelectOverwrittenPaths_OnlyKeepsTransferredPathFields()
	{
		ModuleBackupService service = new();

		IReadOnlyList<UpdateCommonPathEntry> result = service.SelectOverwrittenPaths(
			[
				new("UnitA", "/a.bin", "/fuser/a.bin"),
				new("UnitB", "/b.bin", "/fuser/b.bin"),
				new("UnitC", "/c.bin", "")
			],
			[
				@"A.BIN",
				@"\FUSER\B.BIN"
			]);

		Assert.Collection(
			result,
			entry =>
			{
				Assert.Equal("UnitA", entry.Name);
				Assert.Equal("/a.bin", entry.Path);
				Assert.Equal("", entry.FuserPath);
			},
			entry =>
			{
				Assert.Equal("UnitB", entry.Name);
				Assert.Equal("", entry.Path);
				Assert.Equal("/fuser/b.bin", entry.FuserPath);
			});
	}

	[Fact]
	public void SelectOverwrittenPaths_MatchesLegacyAndCurrentPeripheralPaths()
	{
		var result = new ModuleBackupService().SelectOverwrittenPaths(
			[new("Unit", @"/Fuji/System3/Program/Peripheral/unit.bin",
				@"/System3/Program/Peripheral/unit.fus")],
			[@"\System3\Program\Peripheral\unit.bin",
				@"\Fuji\System3\Program\Peripheral\unit.fus"]);

		UpdateCommonPathEntry entry = Assert.Single(result);
		Assert.Equal("/System3/Program/Peripheral/unit.bin", entry.Path);
		Assert.Equal("/System3/Program/Peripheral/unit.fus", entry.FuserPath);
	}

	[Fact]
	public void SelectOverwrittenPaths_ThrowsWhenCancellationIsRequested()
	{
		using CancellationTokenSource cancellation = new();
		cancellation.Cancel();

		Assert.Throws<OperationCanceledException>(() =>
			new ModuleBackupService().SelectOverwrittenPaths([], [], cancellation.Token));
	}
}
