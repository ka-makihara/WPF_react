using System.Text;
using WpfApp1_cmd;
using WpfApp1_cmd.Services;
using Xunit;

namespace WpfApp1_cmd.Tests;

public sealed class InfBackupTransferIntegrationTests
{
	[Theory]
	[InlineData("stage")]
	[InlineData("transfer")]
	public async Task PreparedExecutionWithoutBackupStopsAfterFirstTransferFailure(string failingStep)
	{
		var plans = Enumerable.Range(1, 2).Select(index => new HeadlessModulePlan(
			new("Line", "LCU", 1), new("Line", "Machine", $"Module{index}", "Type", "127.0.0.1", index),
			[], new([], []), [])).ToArray();
		var work = plans.Select(plan => (Plan: plan, Files: Array.Empty<WpfLcuCtrlLib.FileTransferRequest>())).ToArray();
		var events = new List<string>();
		await Assert.ThrowsAsync<IOException>(() => HeadlessTransfer.ExecutePreparedAsync(work, null,
			_ => throw new InvalidOperationException("Backup must be skipped."),
			(item, _, _) =>
			{
				events.Add("stage " + item.Module.Module);
				if (failingStep == "stage") throw new IOException("staging failed");
				return Task.CompletedTask;
			},
			(item, _) =>
			{
				events.Add("transfer " + item.Module.Module);
				throw new IOException("transfer failed");
			},
			_ => { }, CancellationToken.None));

		Assert.Equal(failingStep == "stage" ? ["stage Module1"] : ["stage Module1", "transfer Module1"], events);
	}

	[Fact]
	public async Task PreparedExecutionWithoutBackupOptionTransfersWithoutBackingUp()
	{
		HeadlessModulePlan plan = new(
			new("Line", "LCU", 1),
			new("Line", "Machine", "Module", "Type", "127.0.0.1", 1),
			[],
			new([], []),
			[]);
		(HeadlessModulePlan Plan, WpfLcuCtrlLib.FileTransferRequest[] Files)[] work =
			[(plan, [])];
		int backupCalls = 0;
		int stageCalls = 0;
		int transferCalls = 0;

		await HeadlessTransfer.ExecutePreparedAsync(
			work,
			null,
			_ =>
			{
				backupCalls++;
				return new DeviceGateway("", "");
			},
			(_, _, _) =>
			{
				stageCalls++;
				return Task.CompletedTask;
			},
			(_, _) =>
			{
				transferCalls++;
				return Task.CompletedTask;
			},
			_ => { },
			CancellationToken.None);

		Assert.Equal(0, backupCalls);
		Assert.Equal(1, stageCalls);
		Assert.Equal(1, transferCalls);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task PreparedExecutionStopsBeforeAnyTransferWhenSecondBackupFails(bool failFolders)
	{
		DirectoryInfo root = Directory.CreateTempSubdirectory("headless-backup-stop-");
		try
		{
			Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
			string source = Path.Combine(root.FullName, "source");
			string device = Path.Combine(root.FullName, "device");
			WriteFixture(device, "/System3/Program/Peripheral/UpdateCommon.inf",
				"[A]\nVersion=1\nPath=/a.bin\n");
			var gateways = Enumerable.Range(1, 3).Select(index => new DeviceGateway(source, device)
			{
				FailFolders = index == 2 && failFolders,
				FailDownload = index == 2 && !failFolders
			}).ToArray();
			var plans = Enumerable.Range(1, 3).Select(index => new HeadlessModulePlan(
				new("Line", "LCU", 1), new("Line", "Machine", $"Module{index}", "Type", "127.0.0.1", index),
				["[A]", "Version=1", "Path=/a.bin"], new([], []), [new("A", "1")])).ToArray();
			var work = plans.Select(plan => (Plan: plan, Files: Array.Empty<WpfLcuCtrlLib.FileTransferRequest>())).ToArray();
			var logs = new List<string>();
			int stageCalls = 0;
			int transferCalls = 0;

			HeadlessTransferException error = await Assert.ThrowsAsync<HeadlessTransferException>(() =>
				HeadlessTransfer.ExecutePreparedAsync(work, Path.Combine(root.FullName, "backup"),
					item => gateways[item.Module.Position - 1],
					(_, _, _) => { stageCalls++; return Task.CompletedTask; },
					(_, _) => { transferCalls++; return Task.CompletedTask; },
					logs.Add, CancellationToken.None));

			Assert.Contains("Module2", error.Message);
			Assert.Contains(failFolders ? "FolderCreationFailed" : "DownloadFailed", error.Message);
			Assert.Equal(["backup-folders", "backup-download"], gateways[0].Events);
			Assert.Equal(failFolders ? ["backup-folders"] : ["backup-folders", "backup-download"], gateways[1].Events);
			Assert.Empty(gateways[2].Events);
			Assert.Equal(0, stageCalls);
			Assert.Equal(0, transferCalls);
			Assert.DoesNotContain(logs, entry => entry.StartsWith("[Transfer]", StringComparison.Ordinal));
		}
		finally
		{
			root.Delete(recursive: true);
		}
	}

	[Fact]
	public async Task SelectedInfPathsAreBackedUpTransferredAndDeployedWithoutChangingOtherUnits()
	{
		DirectoryInfo root = Directory.CreateTempSubdirectory("inf-backup-transfer-");
		try
		{
			Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
			string source = Path.Combine(root.FullName, "source");
			string device = Path.Combine(root.FullName, "device");
			string backupPath = Path.Combine(root.FullName, "backup");
			const string peripheral = "Fuji/System3/Program/Peripheral";
			string a = $"/{peripheral}/a.bin";
			string fuser = $"/{peripheral}/fuser.bin";
			string b = $"/{peripheral}/b.bin";
			string extra = $"/{peripheral}/extra.bin";
			string inf = $"/{peripheral}/UpdateCommon.inf";
			string machineInf = MachinePath.ToMachinePath(inf);
			string installedInf = $"[A]\nVersion=1\nPath={a}\nFuserPath={fuser}\n[B]\nVersion=1\nPath={b}\n";
			string updateInf = $"[A]\nVersion=2\nPath={a}\nFuserPath={fuser}\n[B]\nVersion=2\nPath={b}\n";
			WriteFixture(device, machineInf, installedInf);
			WriteFixture(source, inf, updateInf);
			foreach (string name in new[] { a, fuser, b, extra })
				WriteFixture(device, MachinePath.ToMachinePath(name), Path.GetFileName(name));
			foreach (string name in new[] { a, fuser, b })
				WriteFixture(source, name, Path.GetFileName(name));

			var dataService = new UpdateDataLoadService();
			UpdateDataLoadResult update = dataService.Load(Local(source, inf), source,
				[new(["A"], "Selected", ["Selected"], "File"), new(["B"], "Unselected", ["Unselected"], "File")]);
			Assert.True(update.UpdateCommonExists);
			Assert.Null(update.ReadError);
			Assert.Empty(update.MissingFiles);
			Assert.Equal(2, update.Entries.Count);
			UpdateCommonInfoReadResult installed = dataService.ReadUpdateCommon(Local(device, machineInf), device, _ => null);
			Assert.Null(installed.ErrorMessage);

			UpdatePathGroup selected = Assert.Single(update.PathGroups, group => group.GroupName == "Selected");
			UpdatePathFile selectedFile = Assert.Single(selected.Files);
			Assert.Equal("A", selectedFile.Name);
			Assert.NotNull(selectedFile.Path);
			Assert.NotNull(selectedFile.FusePath);
			ModuleUpdateVersion[] versions = update.Entries.Select(entry =>
				new ModuleUpdateVersion(entry.Name, entry.Path, entry.FuserPath, "1", entry.Version)).ToArray();
			var moduleService = new ModuleUpdateService();
			var transfer = moduleService.BuildTransferPreparation(
				[new(selected.GroupName, [new(selectedFile.Name, Local(source, selectedFile.Path), Local(source, selectedFile.FusePath))])],
				versions,
				source, "/MCFiles");
			var gateway = new DeviceGateway(source, device);
			var plan = new HeadlessModulePlan(new("Line", "LCU", 1),
				new("Line", "Machine", "Module", "Type", "127.0.0.1", 1),
				File.ReadAllLines(Local(device, machineInf)), transfer, [new("A", "1"), new("B", "1")])
				{ InstalledPaths = installed.PathEntries };
			var logs = new List<string>();
			var stagingFiles = ModuleUpdateService.CreateStagingFiles(transfer, source, "/MCFiles");
			await HeadlessTransfer.ExecutePreparedAsync([(plan, stagingFiles)], backupPath,
				_ => gateway,
				(_, files, _) =>
				{
					gateway.Events.Add("stage");
					Assert.Equal(new[] { Local(source, a), Local(source, fuser) }.Order(),
						files.Select(file => file.LocalPath).Order());
					Assert.Equal(installedInf, File.ReadAllText(Local(device, machineInf)));
					return Task.CompletedTask;
				},
				(item, token) => HeadlessTransfer.ExecuteModuleAsync(item, source, new("user", "pass"), true,
					gateway, gateway, gateway,
					_ => { gateway.Events.Add("clear"); return Task.CompletedTask; }, logs.Add, token),
				logs.Add, CancellationToken.None);

			string backupFolder = Assert.Single(Directory.GetDirectories(Assert.Single(Directory.GetDirectories(backupPath))));
			Assert.Equal(new[] { a, fuser, inf }.Select(MachinePath.ToMachinePath).Select(Normalize).Order(), gateway.BackupFiles.Order());
			Assert.Equal("a.bin", File.ReadAllText(Local(backupFolder, MachinePath.ToMachinePath(a))));
			Assert.Equal("fuser.bin", File.ReadAllText(Local(backupFolder, MachinePath.ToMachinePath(fuser))));
			string backupInf = File.ReadAllText(Local(backupFolder, machineInf));
			Assert.Contains("#UpdateInfo=Line;Machine;Module;", backupInf);
			Assert.Contains("Path=" + a, backupInf);
			Assert.Contains("FuserPath=" + fuser, backupInf);
			Assert.DoesNotContain("[B]", backupInf);
			Assert.Equal("a.bin", File.ReadAllText(Local(backupFolder, a)));
			Assert.Equal("fuser.bin", File.ReadAllText(Local(backupFolder, fuser)));
			UpdateCommonInfoReadResult backupInfo = dataService.ReadUpdateCommon(
				Local(backupFolder, machineInf), backupFolder, _ => null);
			Assert.Null(backupInfo.ErrorMessage);
			Assert.Empty(backupInfo.MissingFiles);
			UpdateDataLoadResult restored = dataService.Load(Local(backupFolder, machineInf), backupFolder,
				[new(["A"], "Selected", ["Selected"], "File")]);
			Assert.Null(restored.ReadError);
			Assert.Empty(restored.MissingFiles);
			UpdatePathFile restoredFile = Assert.Single(Assert.Single(restored.PathGroups).Files);
			Assert.Equal(a, restoredFile.Path);
			Assert.Equal(fuser, restoredFile.FusePath);
			Assert.Equal(new[] { a, fuser }.Select(MachinePath.ToMachinePath).Select(Normalize).Order(), gateway.TransferredFiles.Order());
			PostMcFileTransferRequest request = Assert.Single(gateway.TransferRequests);
			Assert.Equal("Machine", request.MachineName);
			Assert.Equal(1, request.ModulePosition);
			Assert.Equal(["backup-folders", "backup-download", "stage", "send", "inspect", "deploy", "inspect-inf", "clear"], gateway.Events);
			var actual = new UpdateCommonService().Read(Local(device, machineInf), Define.TXT_ENCODING).Parser;
			Assert.NotNull(actual);
			Assert.Equal("2", actual.GetValue("A", "Version"));
			Assert.Equal(MachinePath.ToMachinePath(a), actual.GetValue("A", "Path"));
			Assert.Equal(MachinePath.ToMachinePath(fuser), actual.GetValue("A", "FuserPath"));
			Assert.Equal("1", actual.GetValue("B", "Version"));
			Assert.Equal(b, actual.GetValue("B", "Path"));
			Assert.Equal("b.bin", File.ReadAllText(Local(device, MachinePath.ToMachinePath(b))));
			Assert.Equal("extra.bin", File.ReadAllText(Local(device, MachinePath.ToMachinePath(extra))));
			Assert.Equal(updateInf, File.ReadAllText(Local(source, inf)));
		}
		finally
		{
			root.Delete(recursive: true);
		}
	}

	private static string Normalize(string path) => path.Replace('\\', '/').TrimStart('/');
	private static string Local(string root, string path) =>
		Path.Combine(root, Normalize(path).Replace('/', Path.DirectorySeparatorChar));

	private static void WriteFixture(string root, string path, string content)
	{
		string file = Local(root, path);
		Directory.CreateDirectory(Path.GetDirectoryName(file)!);
		File.WriteAllText(file, content);
	}

	private sealed class DeviceGateway(string source, string device) :
		IModuleBackupGateway, IPostMcFileTransferGateway, IModuleTransferInspectionGateway, IUpdateCommonDeploymentGateway
	{
		public List<string> Events { get; } = [];
		public List<string> BackupFiles { get; } = [];
		public List<string> TransferredFiles { get; } = [];
		public List<PostMcFileTransferRequest> TransferRequests { get; } = [];
		public bool FailFolders { get; init; }
		public bool FailDownload { get; init; }

		public Task<bool> CreateFoldersAsync(IReadOnlyList<string> folders, string lcuRoot, CancellationToken token)
		{
			Events.Add("backup-folders");
			return Task.FromResult(!FailFolders);
		}

		public Task<bool> DownloadFilesAsync(string machineName, string ipAddress, int position,
			IReadOnlyList<string> files, string localPath, CancellationToken token)
		{
			Events.Add("backup-download");
			if (FailDownload)
				return Task.FromResult(false);
			foreach (string file in files)
			{
				BackupFiles.Add(Normalize(file));
				Copy(device, localPath, file);
			}
			return Task.FromResult(true);
		}

		public Task<string> SendAsync(PostMcFileTransferRequest request, CancellationToken token)
		{
			Events.Add("send");
			TransferRequests.Add(request);
			for (int index = 0; index < request.MachineFiles.Count; index++)
			{
				string file = request.MachineFiles[index];
				TransferredFiles.Add(Normalize(file));
				string sourcePath = request.LcuFiles[index].Replace('\\', '/');
				Assert.StartsWith("/MCFiles/", sourcePath);
				string target = Local(device, file);
				Directory.CreateDirectory(Path.GetDirectoryName(target)!);
				File.Copy(Local(source, sourcePath["/MCFiles/".Length..]), target, true);
			}
			return Task.FromResult("""{"ftp":{"data":[{"errorCode":"","errorMessage":""}]}}""");
		}

		public Task<bool> DownloadFilesAsync(string machineName, string ipAddress, int position,
			IReadOnlyList<string> machineFiles, IReadOnlyList<string> lcuFiles, string targetDirectory,
			CancellationToken token)
		{
			Events.Add("inspect");
			foreach (string file in machineFiles)
				Copy(device, targetDirectory, file);
			return Task.FromResult(true);
		}

		public Task<bool> UploadAsync(string machineName, string ipAddress, int position, string machineRelativePath,
			string lcuRelativePath, string localDirectory, CancellationToken token)
		{
			Events.Add("deploy");
			string target = Local(device, machineRelativePath);
			File.Copy(Path.Combine(localDirectory, lcuRelativePath), target, true);
			return Task.FromResult(true);
		}

		public Task<bool> DownloadAsync(string machineName, string ipAddress, int position, string machineRelativePath,
			string lcuRelativePath, string localDirectory, CancellationToken token)
		{
			Events.Add("inspect-inf");
			Copy(device, localDirectory, machineRelativePath);
			return Task.FromResult(true);
		}

		private static void Copy(string from, string to, string path)
		{
			string target = Local(to, path);
			Directory.CreateDirectory(Path.GetDirectoryName(target)!);
			File.Copy(Local(from, path), target, true);
		}
	}
}
