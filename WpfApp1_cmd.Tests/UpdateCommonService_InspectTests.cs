using WpfApp1_cmd.Services;
using WpfLcuCtrlLib;
using Xunit;

namespace WpfApp1_cmd.Tests;

public sealed class UpdateCommonService_InspectTests
{
	[Theory]
	[InlineData("[A]\nVersion=2\n[B]\nVersion=1\n[New]\nVersion=3\n", true)]
	[InlineData("[A]\nVersion=2\n[B]\nVersion=9\n[New]\nVersion=3\n", false)]
	[InlineData("[B]\nVersion=1\n[New]\nVersion=3\n", false)]
	[InlineData("[A]\nVersion=2\n[New]\nVersion=3\n", false)]
	[InlineData("[A]\nVersion=2\n[B]\nVersion=1\n", false)]
	public void TransferInspectionChecksInstalledAndNewSections(string actual, bool expectedMatch)
	{
		string root = CreateTemporaryDirectory();
		try
		{
			string installedPath = Path.Combine(root, "installed.inf");
			string actualPath = Path.Combine(root, "actual.inf");
			File.WriteAllText(installedPath, "[A]\nVersion=1\n[B]\nVersion=1\n");
			File.WriteAllText(actualPath, actual);
			var installed = UpdateCommonService.CaptureVersions(new IniFileParser(installedPath));
			var expected = UpdateCommonService.CreateExpectedVersions(installed,
				[new("A", "a", null, "1", "2"), new("New", "new", null, null, "3")]);
			var result = new UpdateCommonService().Inspect(actualPath, expected);

			Assert.Equal(expectedMatch, UpdateCommonService.VersionsMatch(result, expected));
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	[Fact]
	public void TransferInspectionRejectsMissingOrUnreadableInf()
	{
		var expected = new[] { new UpdateCommonVersionUnit("A", "1") };
		Assert.False(UpdateCommonService.VersionsMatch(null, expected));
		Assert.False(UpdateCommonService.VersionsMatch(new(false, null, []), expected));
		Assert.False(UpdateCommonService.VersionsMatch(new(true, "read error", []), expected));
	}

	[Fact]
	public void Inspect_ClassifiesVersionMatchesMismatchesAndUnknownUnits()
	{
		string root = CreateTemporaryDirectory();
		try
		{
			string infoPath = Path.Combine(root, "UpdateCommon.inf");
			File.WriteAllText(
				infoPath,
				"[Matched]\nVersion=1.0\n[Mismatched]\nVersion=2.0\n[Unknown]\nVersion=3.0\n");
			UpdateCommonVersionUnit[] units =
			[
				new("Matched", "1.0"),
				new("Mismatched", "1.1")
			];

			UpdateCommonVersionInspectionResult result =
				new UpdateCommonService().Inspect(infoPath, units);

			Assert.True(result.FileExists);
			Assert.Null(result.ReadError);
			Assert.Collection(
				result.Entries,
				entry =>
				{
					Assert.Equal("Matched", entry.Section);
					Assert.Equal(UpdateCommonVersionStatus.Matched, entry.Status);
				},
				entry =>
				{
					Assert.Equal("Mismatched", entry.Section);
					Assert.Equal(UpdateCommonVersionStatus.Mismatched, entry.Status);
					Assert.Equal("1.1", entry.CurrentVersion);
				},
				entry =>
				{
					Assert.Equal("Unknown", entry.Section);
					Assert.Equal(UpdateCommonVersionStatus.UnitNotFound, entry.Status);
				});
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	[Fact]
	public void Inspect_ReportsMissingFile()
	{
		string root = CreateTemporaryDirectory();
		try
		{
			UpdateCommonVersionInspectionResult result =
				new UpdateCommonService().Inspect(
					Path.Combine(root, "missing.inf"),
					[]);

			Assert.False(result.FileExists);
			Assert.Null(result.ReadError);
			Assert.Empty(result.Entries);
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	[Fact]
	public void Inspect_ReportsMalformedIniReadError()
	{
		string root = CreateTemporaryDirectory();
		try
		{
			string infoPath = Path.Combine(root, "UpdateCommon.inf");
			File.WriteAllText(infoPath, "Version=1.0\n");

			UpdateCommonVersionInspectionResult result =
				new UpdateCommonService().Inspect(infoPath, []);

			Assert.True(result.FileExists);
			Assert.NotNull(result.ReadError);
			Assert.Empty(result.Entries);
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	[Fact]
	public void Inspect_UsesFirstUnitWhenNamesAreDuplicated()
	{
		string root = CreateTemporaryDirectory();
		try
		{
			string infoPath = Path.Combine(root, "UpdateCommon.inf");
			File.WriteAllText(infoPath, "[UnitA]\nVersion=1.0\n");
			UpdateCommonVersionUnit[] units =
			[
				new("UnitA", "1.0"),
				new("UnitA", "2.0")
			];

			UpdateCommonVersionInspectionResult result =
				new UpdateCommonService().Inspect(infoPath, units);

			Assert.Equal(UpdateCommonVersionStatus.Matched, Assert.Single(result.Entries).Status);
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	[Fact]
	public void Inspect_ThrowsWhenCancelledBeforeInspecting()
	{
		using CancellationTokenSource cancellation = new();
		cancellation.Cancel();

		Assert.Throws<OperationCanceledException>(() =>
			new UpdateCommonService().Inspect(
				"UpdateCommon.inf",
				[],
				cancellation.Token));
	}

	private static string CreateTemporaryDirectory()
	{
		string path = Path.Combine(Path.GetTempPath(), $"UpdateCommonVersionInspectorTests-{Guid.NewGuid():N}");
		Directory.CreateDirectory(path);
		return path;
	}
}
