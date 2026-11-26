using System.Text.Json;
using WpfApp1_cmd.Services;
using WpfLcuCtrlLib;
using Xunit;

namespace WpfApp1_cmd.Tests;

public sealed class GuiFaultTransferClientTests : IDisposable
{
	private readonly string directory = Path.Combine(Path.GetTempPath(), $"gui-fault-{Guid.NewGuid():N}");

	public GuiFaultTransferClientTests() => Directory.CreateDirectory(directory);

	[Fact]
	public async Task Failure_OnlyAffectsMatchingDownloadAndIsConsumedOnce()
	{
		string control = Path.Combine(directory, "fault.json");
		File.WriteAllText(control, JsonSerializer.Serialize(new GuiTransferFault("download-failure", "target.bin")));
		var inner = new FakeSession();
		IFileTransferSession session = await new GuiFaultTransferClient(new FakeClient(inner), control)
			.ConnectAsync("host", "user", "password", CancellationToken.None);
		var other = new FileTransferRequest(Path.Combine(directory, "other.bin"), "/other.bin");
		var target = new FileTransferRequest(Path.Combine(directory, "target.bin"), "/target.bin");

		Assert.True((await session.DownloadFilesAsync([other], CancellationToken.None)).Single().IsSuccess);
		Assert.True(File.Exists(control));
		Assert.False((await session.DownloadFilesAsync([target], CancellationToken.None)).Single().IsSuccess);
		Assert.False(File.Exists(control));
		Assert.True(File.Exists(control + ".applied"));
		Assert.True((await session.DownloadFilesAsync([target], CancellationToken.None)).Single().IsSuccess);
		Assert.Equal(2, inner.DownloadCount);
	}

	[Fact]
	public async Task Mismatch_ChangesOnlyDownloadedLocalCopy()
	{
		string control = Path.Combine(directory, "fault.json");
		File.WriteAllText(control, JsonSerializer.Serialize(new GuiTransferFault("download-mismatch", "target.bin")));
		var inner = new FakeSession();
		IFileTransferSession session = await new GuiFaultTransferClient(new FakeClient(inner), control)
			.ConnectAsync("host", "user", "password", CancellationToken.None);
		var target = new FileTransferRequest(Path.Combine(directory, "target.bin"), "/target.bin");

		Assert.True((await session.DownloadFilesAsync([target], CancellationToken.None)).Single().IsSuccess);
		Assert.Equal(new byte[] { 0x11, 0x20 }, File.ReadAllBytes(target.LocalPath));
		Assert.True(File.Exists(control + ".applied"));
		Assert.Equal(1, inner.DownloadCount);
	}

	[Fact]
	public async Task InvalidFault_IsNotSilentlyIgnored()
	{
		string control = Path.Combine(directory, "fault.json");
		File.WriteAllText(control, JsonSerializer.Serialize(new GuiTransferFault("unknown", "target.bin")));
		var inner = new FakeSession();
		IFileTransferSession session = await new GuiFaultTransferClient(new FakeClient(inner), control)
			.ConnectAsync("host", "user", "password", CancellationToken.None);
		var target = new FileTransferRequest(Path.Combine(directory, "target.bin"), "/target.bin");

		await Assert.ThrowsAsync<InvalidDataException>(() => session.DownloadFilesAsync([target], CancellationToken.None));
		Assert.Equal(0, inner.DownloadCount);
	}

	public void Dispose() => Directory.Delete(directory, recursive: true);

	private sealed class FakeClient(FakeSession session) : IFileTransferClient
	{
		public Task<IFileTransferSession> ConnectAsync(string host, string user, string password, CancellationToken token) =>
			Task.FromResult<IFileTransferSession>(session);
	}

	private sealed class FakeSession : IFileTransferSession
	{
		public int DownloadCount { get; private set; }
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
			DownloadCount++;
			foreach (FileTransferRequest file in files)
				File.WriteAllBytes(file.LocalPath, [0x10, 0x20]);
			return Task.FromResult<IReadOnlyList<FileTransferResult>>(
				files.Select(file => new FileTransferResult(file.LocalPath, file.RemotePath, true, false)).ToArray());
		}
	}
}
