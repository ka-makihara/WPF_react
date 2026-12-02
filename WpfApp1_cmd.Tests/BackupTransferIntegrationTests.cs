using System.Text;
using WpfApp1_cmd.Services;
using Xunit;

namespace WpfApp1_cmd.Tests;

public sealed class BackupTransferIntegrationTests
{
	[Theory]
	[InlineData("folders")]
	[InlineData("download")]
	[InlineData("information")]
	public async Task BackupFailureStopsBatchAndClosesGuiUpdateGate(string failure)
	{
		DirectoryInfo root = Directory.CreateTempSubdirectory("backup-gate-");
		try
		{
			var service = new ModuleBackupService(() => new DateTime(2026, 11, 27));
			var gateway = new BackupGateway(failure);
			ModuleBackupWorkItem<int>[] work =
			[
				new("Line", "Machine", "First", "127.0.0.1", 1),
				new("Line", "Machine", "Second", "127.0.0.2", 2),
				new("Line", "Machine", "Third", "127.0.0.3", 3)
			];
			var started = new List<int>();
			var completed = new List<int>();
			var batch = await service.ExecuteBatchAsync(
				work, root.FullName,
				async (item, path, token) =>
				{
					gateway.CurrentModule = item.Context;
					ModuleBackupExecutionOutcome outcome = await service.ExecuteModuleAsync(
						_ => Task.FromResult(failure != "information" || item.Context != 2),
						() => new("Line", "Machine", item.ModuleName, item.IpAddress, item.Context, path,
							["a.bin"], "/Peripheral/UpdateCommon.inf", "/MCFiles/", "utf-8"),
						gateway, token);
					return outcome == ModuleBackupExecutionOutcome.Succeeded;
				},
				(_, _) => Task.FromResult(true),
				item => started.Add(item.Context),
				item => completed.Add(item.Context),
				CancellationToken.None);

			BackupExecutionResult result = service.ResolveResult(
				batch.Outcome == ModuleBackupBatchOutcome.Succeeded, false, null, "backup required");
			BackupResultPresentation presentation = service.CreateResultPresentation(
				result.Outcome, "error", "cancelled", "backup required", result.FailureMessage);
			int transferCalls = 0;
			Func<Task<bool>>? update = UpdateExecutionGate.CreateUpdateOperation(result.Outcome, () =>
			{
				transferCalls++;
				return Task.FromResult(true);
			});

			Assert.Equal(ModuleBackupBatchOutcome.Failed, batch.Outcome);
			Assert.Equal(2, batch.StoppedAt?.Context);
			Assert.Equal([1, 2], started);
			Assert.Equal([1], completed);
			Assert.Equal(BackupOutcome.Failed, result.Outcome);
			Assert.True(presentation.ShowDialog);
			Assert.Equal("backup required", presentation.Message);
			Assert.Null(update);
			Assert.Equal(0, transferCalls);
			Assert.DoesNotContain(3, gateway.FolderModules);
			Assert.DoesNotContain(3, gateway.DownloadModules);
			Assert.Equal(failure == "information" ? [1] : [1, 2], gateway.FolderModules);
			Assert.Equal(failure == "download" ? [1, 2] : [1], gateway.DownloadModules);
		}
		finally
		{
			root.Delete(recursive: true);
		}
	}

	private sealed class BackupGateway(string failure) : IModuleBackupGateway
	{
		public int CurrentModule { get; set; }
		public List<int> FolderModules { get; } = [];
		public List<int> DownloadModules { get; } = [];

		public Task<bool> CreateFoldersAsync(IReadOnlyList<string> folders, string lcuRoot, CancellationToken token)
		{
			FolderModules.Add(CurrentModule);
			return Task.FromResult(failure != "folders" || CurrentModule != 2);
		}

		public async Task<bool> DownloadFilesAsync(string machineName, string ipAddress, int position,
			IReadOnlyList<string> files, string localPath, CancellationToken token)
		{
			DownloadModules.Add(CurrentModule);
			if (failure == "download" && CurrentModule == 2)
				return false;
			foreach (string file in files)
			{
				string path = Path.Combine(localPath, file.Replace('/', Path.DirectorySeparatorChar));
				Directory.CreateDirectory(Path.GetDirectoryName(path)!);
				await File.WriteAllTextAsync(path, file.EndsWith("UpdateCommon.inf", StringComparison.Ordinal)
					? "[Unit]\nPath=a.bin\nVersion=1\n" : "a.bin", Encoding.UTF8, token);
			}
			return true;
		}
	}
}
