using WpfApp1_cmd.Models;
using WpfApp1_cmd.ViewModel;
using Xunit;

namespace WpfApp1_cmd.Tests;

public sealed class LogLineCollectionTests
{
	[Fact]
	public void Append_KeepsMultilineMessagesAndBlankLinesInOrder()
	{
		LogLineCollection lines = new();

		lines.Append("first\r\nsecond\n\nthird\rfourth");
		lines.Append("");
		lines.Append("last\n");

		Assert.Equal(
			["first", "second", "", "third", "fourth", "", "last", ""],
			lines.Select(line => line.Text));
	}

	[Fact]
	public void Append_PreservesExistingEntriesWithoutRebuildingThem()
	{
		LogLineCollection lines = new();
		lines.Append("same");
		LogLine first = lines[0];

		lines.Append("same");

		Assert.Same(first, lines[0]);
		Assert.NotSame(lines[0], lines[1]);
		Assert.Equal(lines[0].Text, lines[1].Text);
	}

	[Fact]
	public void Clear_AllowsLoggingToContinueWithoutRetainingOldEntries()
	{
		LogLineCollection lines = new();
		lines.Append("old");
		lines.Clear();

		lines.Append("new");

		Assert.Equal("new", Assert.Single(lines).Text);
	}

	[Fact]
	public void IsVisibleWhen_FiltersInfoAndOtherEnabledCategories()
	{
		LogLine ftpError = new("[FTP] upload Error");
		LogLine lcuFailure = new("[LCU] HTTP GET failed");
		LogLine transfer = new("[Transfer] unit started");
		LogLine unclassified = new(LogLine.NormalizeForOutput("Loading update data"));
		LogLine file = new(LogLine.NormalizeForOutput("[File] Firmware.bin"));

		Assert.True(LogLine.IsVisibleWhen(ftpError, LogCategory.Ftp));
		Assert.True(LogLine.IsVisibleWhen(ftpError, LogCategory.Error));
		Assert.False(LogLine.IsVisibleWhen(ftpError, LogCategory.Lcu));
		Assert.True(LogLine.IsVisibleWhen(lcuFailure, LogCategory.Error));
		Assert.True(LogLine.IsVisibleWhen(lcuFailure, LogCategory.Lcu));
		Assert.True(LogLine.IsVisibleWhen(transfer, LogCategory.Transfer));
		Assert.False(LogLine.IsVisibleWhen(transfer, LogCategory.Inspection));
		Assert.False(LogLine.IsVisibleWhen(unclassified, LogCategory.None));
		Assert.True(LogLine.IsVisibleWhen(unclassified, LogCategory.Info));
		Assert.False(LogLine.IsVisibleWhen(file, LogCategory.None));
		Assert.True(LogLine.IsVisibleWhen(file, LogCategory.Info));
	}

	[Fact]
	public void NormalizeForOutput_UnifiesLineInfoAndFileWithoutTimestamps()
	{
		Assert.Equal(
			"[INFO] Loading update data",
			LogLine.NormalizeForOutput("Loading update data"));
		Assert.Equal(
			"[INFO] line information loaded",
			LogLine.NormalizeForOutput("[LineInfo] line information loaded"));
		Assert.Equal(
			"[INFO] Firmware.bin Path=C:\\files\\Firmware.bin",
			LogLine.NormalizeForOutput("[File] Firmware.bin Path=C:\\files\\Firmware.bin"));
		Assert.Equal(
			"[ERROR] failure",
			LogLine.NormalizeForOutput("[ERROR] failure"));
		Assert.Equal(
			"[INFO] [BACKUP] Backup Start",
			LogLine.NormalizeForOutput("[BACKUP] Backup Start"));
		Assert.Equal(
			"[INFO] already logged",
			LogLine.NormalizeForOutput("[INFO] 2026-11-17 16:30:05.042 already logged"));
	}

	[Theory]
	[InlineData("FTP upload file started", "[FTP] 2026-12-07 14:30:00.123 upload file started")]
	[InlineData("SFTP connect to host started", "[SFTP] 2026-12-07 14:30:00.123 connect to host started")]
	[InlineData("HTTP GET /lines started", "[LCU] 2026-12-07 14:30:00.123 HTTP GET /lines started")]
	[InlineData("Unexpected communication message", "[INFO] 2026-12-07 14:30:00.123 Unexpected communication message")]
	public void FormatCommunicationLog_UsesRecognizedLogCategories(string message, string expected)
	{
		DateTime timestamp = new(2026, 12, 7, 14, 30, 0, 123);

		Assert.Equal(expected, MainWindowViewModel.FormatCommunicationLog(message, timestamp));
	}

	[Theory]
	[InlineData("[FTP] connected", "App.Log.FtpBrush")]
	[InlineData("[SFTP] connected", "App.Log.FtpBrush")]
	[InlineData("[INFO] loaded", "App.Log.InfoBrush")]
	[InlineData("[LCU] HTTP GET /lines", "App.Log.LcuBrush")]
	[InlineData("[Transfer] started", "App.Log.TransferBrush")]
	[InlineData("[INSPECTION] complete=NG:inspection failed", "App.Log.InspectionBrush")]
	public void GetBrushResourceKey_UsesExplicitCategoryColors(string line, string expectedResource)
	{
		Assert.Equal(expectedResource, LogLine.GetBrushResourceKey(line));
	}

	[Fact]
	public void SftpCommunicationLog_UsesFtpLogFilter()
	{
		LogLine line = new(MainWindowViewModel.FormatCommunicationLog(
			"SFTP connect to host started",
			new DateTime(2026, 12, 7, 14, 30, 0, 123)));

		Assert.True(LogLine.IsVisibleWhen(line, LogCategory.Ftp));
		Assert.False(LogLine.IsVisibleWhen(line, LogCategory.Info));
	}
}
