using WpfLcuCtrlLib;
using Xunit;

namespace WpfApp1_cmd.Tests;

public sealed class LcuCtrlDownloadTests
{
	[Theory]
	[InlineData(@"\Fuji\System3\file.bin")]
	[InlineData("/Fuji/System3/file.bin")]
	[InlineData(@"Fuji\System3\file.bin")]
	public async Task DownloadKeepsMachinePathsUnderDestination(string machinePath)
	{
		var client = new FakeClient();
		using var lcu = new LcuCtrl("localhost", 1, client);
		string root = Path.Combine(Path.GetTempPath(), "inspection");

		await lcu.DownLoadFiles("localhost", "user", "password",
			[(machinePath, "id/file.bin")], root, CancellationToken.None);

		Assert.Equal(Path.Combine(root, "Fuji", "System3", "file.bin"), Assert.Single(client.Requests).LocalPath);
	}

	[Theory]
	[InlineData(@"..\outside.bin")]
	[InlineData(@"C:\outside.bin")]
	public async Task DownloadRejectsPathsOutsideDestination(string machinePath)
	{
		var client = new FakeClient();
		using var lcu = new LcuCtrl("localhost", 1, client);
		await Assert.ThrowsAsync<InvalidDataException>(() => lcu.DownLoadFiles("localhost", "user", "password",
			[(machinePath, "id/file.bin")], Path.GetTempPath(), CancellationToken.None));
		Assert.Empty(client.Requests);
	}

	private sealed class FakeClient : IFileTransferClient, IFileTransferSession
	{
		public List<FileTransferRequest> Requests { get; } = [];
		public Task<IFileTransferSession> ConnectAsync(string host, string user, string password, CancellationToken token) =>
			Task.FromResult<IFileTransferSession>(this);
		public Task CreateDirectoryAsync(string path, CancellationToken token) => Task.CompletedTask;
		public Task DeleteDirectoryAsync(string path, CancellationToken token) => Task.CompletedTask;
		public Task ClearStagingDirectoryAsync(CancellationToken token) => Task.CompletedTask;
		public Task DisconnectAsync(CancellationToken token) => Task.CompletedTask;
		public Task<FileTransferResult> UploadFileAsync(string local, string remote, CancellationToken token) =>
			throw new NotSupportedException();
		public Task<IReadOnlyList<FileTransferResult>> UploadDirectoryAsync(string local, string remote, CancellationToken token) =>
			throw new NotSupportedException();
		public Task<IReadOnlyList<FileTransferResult>> DownloadFilesAsync(IReadOnlyList<FileTransferRequest> files, CancellationToken token)
		{
			Requests.AddRange(files);
			return Task.FromResult<IReadOnlyList<FileTransferResult>>(
				files.Select(file => new FileTransferResult(file.LocalPath, file.RemotePath, true, false)).ToArray());
		}
	}
}
