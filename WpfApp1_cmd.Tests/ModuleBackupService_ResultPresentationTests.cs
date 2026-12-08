using WpfApp1_cmd.Services;
using Xunit;

namespace WpfApp1_cmd.Tests;

public sealed class ModuleBackupService_ResultPresentationTests
{
	private readonly ModuleBackupService _presenter = new();

	[Fact]
	public void Create_SucceededDoesNotShowDialog()
	{
		BackupResultPresentation presentation = Create(
			BackupOutcome.Succeeded,
			"unused");

		Assert.False(presentation.ShowDialog);
		Assert.Null(presentation.DialogTitle);
		Assert.Null(presentation.Message);
		Assert.Null(presentation.Detail);
		Assert.Null(presentation.Information);
	}

	[Fact]
	public void Create_CancelledShowsCautionMessageAndRetainsFailureDetail()
	{
		BackupResultPresentation presentation = Create(
			BackupOutcome.Cancelled,
			"Backup stopped");

		Assert.True(presentation.ShowDialog);
		Assert.Equal("Error", presentation.DialogTitle);
		Assert.Equal("Backup canceled", presentation.Message);
		Assert.Equal("Backup stopped", presentation.Detail);
		Assert.True(presentation.IsCancelled);
		Assert.Null(presentation.Information);
	}

	[Fact]
	public void Create_FailedUsesRequiredMessageAndFailureDetail()
	{
		BackupResultPresentation presentation = Create(
			BackupOutcome.Failed,
			"Disk error");

		Assert.True(presentation.ShowDialog);
		Assert.Equal("Backup required", presentation.Message);
		Assert.Equal("Disk error", presentation.Detail);
		Assert.False(presentation.IsCancelled);
		Assert.Equal("ErrorCode=0x0E000021", presentation.Information);
	}

	[Theory]
	[InlineData(ErrorCode.LCU_DOWNLOAD_ERROR, "ErrorCode=0x0E000032")]
	[InlineData(ErrorCode.LCU_CREATE_FOLDER_ERROR, "ErrorCode=0x0E000036")]
	[InlineData(ErrorCode.MACHINE_UPDATE_INFO_ERROR, "ErrorCode=0x0E000004")]
	public void Create_FailureDisplaysActualErrorCode(ErrorCode code, string expected)
	{
		BackupResultPresentation presentation = _presenter.CreateResultPresentation(
			BackupOutcome.Failed, "Error", "Backup canceled", "Backup required", "detail", code);

		Assert.Equal(expected, presentation.Information);
		Assert.Equal("detail", presentation.Detail);
	}

	[Fact]
	public void Create_UsesRequiredMessageWhenFailureDetailIsMissing()
	{
		BackupResultPresentation presentation = Create(
			BackupOutcome.Failed,
			null);

		Assert.Equal("Backup required", presentation.Detail);
	}

	private BackupResultPresentation Create(BackupOutcome outcome, string? failureMessage) =>
		_presenter.CreateResultPresentation(
			outcome,
			"Error",
			"Backup canceled",
			"Backup required",
			failureMessage);
}
