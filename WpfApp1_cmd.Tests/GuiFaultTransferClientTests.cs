using System.Text.Json;
using System.Text;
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
	public async Task Mismatch_OnlyTargetsDownloadsUnderSpecifiedRoot()
	{
		string inspection = Path.Combine(directory, "inspection");
		Directory.CreateDirectory(inspection);
		string control = Path.Combine(directory, "fault.json");
		File.WriteAllText(control, JsonSerializer.Serialize(new GuiTransferFault("download-mismatch", "target.bin", inspection)));
		var inner = new FakeSession();
		IFileTransferSession session = await new GuiFaultTransferClient(new FakeClient(inner), control)
			.ConnectAsync("host", "user", "password", CancellationToken.None);
		var backup = new FileTransferRequest(Path.Combine(directory, "target.bin"), "/target.bin");
		var target = new FileTransferRequest(Path.Combine(inspection, "target.bin"), "/target.bin");

		Assert.True((await session.DownloadFilesAsync([backup], CancellationToken.None)).Single().IsSuccess);
		Assert.Equal(new byte[] { 0x10, 0x20 }, File.ReadAllBytes(backup.LocalPath));
		Assert.True(File.Exists(control));
		Assert.True((await session.DownloadFilesAsync([target], CancellationToken.None)).Single().IsSuccess);
		Assert.Equal(new byte[] { 0x11, 0x20 }, File.ReadAllBytes(target.LocalPath));
		Assert.True(File.Exists(control + ".applied"));
	}

	[Fact]
	public async Task InfMismatch_ChangesOnlyTargetSectionInInspectionCopy()
	{
		string inspection = Path.Combine(directory, "inspection");
		Directory.CreateDirectory(inspection);
		string control = Path.Combine(directory, "fault.json");
		File.WriteAllText(control, JsonSerializer.Serialize(new GuiTransferFault("download-inf-mismatch", "UpdateCommon.inf", inspection, "Palette")));
		const string inf = "[Palette]\r\nVersion=2\r\n[Other]\r\nVersion=3\r\n";
		var inner = new FakeSession { Content = Encoding.ASCII.GetBytes(inf) };
		IFileTransferSession session = await new GuiFaultTransferClient(new FakeClient(inner), control)
			.ConnectAsync("host", "user", "password", CancellationToken.None);
		var backup = new FileTransferRequest(Path.Combine(directory, "UpdateCommon.inf"), "/UpdateCommon.inf");
		var target = new FileTransferRequest(Path.Combine(inspection, "UpdateCommon.inf"), "/UpdateCommon.inf");

		await session.DownloadFilesAsync([backup], CancellationToken.None);
		Assert.Equal(inf, File.ReadAllText(backup.LocalPath));
		Assert.True(File.Exists(control));
		await session.DownloadFilesAsync([target], CancellationToken.None);
		Assert.Equal("[Palette]\r\nVersion=GUI_TEST_MISMATCH\r\n[Other]\r\nVersion=3\r\n", File.ReadAllText(target.LocalPath));
		Assert.True(File.Exists(control + ".applied"));
	}

	[Theory]
	[InlineData("[Other]\nVersion=1\n")]
	[InlineData("[Palette]\nVersion=1\nVersion=2\n")]
	[InlineData("[Palette]\nVersion=1\n[Palette]\nVersion=2\n")]
	[InlineData("[Palette]\nVersion=GUI_TEST_MISMATCH\n")]
	public async Task InfMismatch_RejectsAmbiguousInputWithoutChangingDownload(string content)
	{
		string control = Path.Combine(directory, "fault.json");
		File.WriteAllText(control, JsonSerializer.Serialize(new GuiTransferFault("download-inf-mismatch", "UpdateCommon.inf", directory, "Palette")));
		var inner = new FakeSession { Content = Encoding.ASCII.GetBytes(content) };
		IFileTransferSession session = await new GuiFaultTransferClient(new FakeClient(inner), control)
			.ConnectAsync("host", "user", "password", CancellationToken.None);
		var target = new FileTransferRequest(Path.Combine(directory, "UpdateCommon.inf"), "/UpdateCommon.inf");

		await Assert.ThrowsAsync<InvalidDataException>(() => session.DownloadFilesAsync([target], CancellationToken.None));
		Assert.Equal(content, File.ReadAllText(target.LocalPath));
		Assert.False(File.Exists(control + ".applied"));
	}

	[Fact]
	public async Task WaitForRelease_PausesMatchingDownloadAndThenCompletes()
	{
		string control = Path.Combine(directory, "fault.json");
		File.WriteAllText(control, JsonSerializer.Serialize(new GuiTransferFault("download-wait-for-release", "target.bin")));
		var inner = new FakeSession();
		IFileTransferSession session = await new GuiFaultTransferClient(new FakeClient(inner), control)
			.ConnectAsync("host", "user", "password", CancellationToken.None);
		var target = new FileTransferRequest(Path.Combine(directory, "target.bin"), "/target.bin");

		Task<IReadOnlyList<FileTransferResult>> download = session.DownloadFilesAsync([target], CancellationToken.None);
		Assert.True(File.Exists(control + ".applied"));
		Assert.False(download.IsCompleted);
		Assert.Equal(0, inner.DownloadCount);
		File.WriteAllText(control + ".release", "");
		Assert.True((await download.WaitAsync(TimeSpan.FromSeconds(5))).Single().IsSuccess);
		Assert.Equal(1, inner.DownloadCount);
		Assert.False(File.Exists(control + ".release"));

		File.Delete(control + ".applied");
		File.WriteAllText(control, JsonSerializer.Serialize(new GuiTransferFault("download-wait-for-release", "target.bin")));
		Task<IReadOnlyList<FileTransferResult>> nextDownload = session.DownloadFilesAsync([target], CancellationToken.None);
		Assert.True(File.Exists(control + ".applied"));
		Assert.False(nextDownload.IsCompleted);
		Assert.Equal(1, inner.DownloadCount);
		File.WriteAllText(control + ".release", "");
		Assert.True((await nextDownload.WaitAsync(TimeSpan.FromSeconds(5))).Single().IsSuccess);
		Assert.Equal(2, inner.DownloadCount);
		Assert.False(File.Exists(control + ".release"));
	}

	[Fact]
	public async Task WaitForRelease_CanMismatchOnlyTheReleasedInspectionCopy()
	{
		string inspection = Path.Combine(directory, "inspection");
		Directory.CreateDirectory(inspection);
		string control = Path.Combine(directory, "fault.json");
		File.WriteAllText(control, JsonSerializer.Serialize(new GuiTransferFault(
			"download-wait-for-release", "target.bin", inspection, MismatchAfterRelease: true)));
		var inner = new FakeSession();
		IFileTransferSession session = await new GuiFaultTransferClient(new FakeClient(inner), control)
			.ConnectAsync("host", "user", "password", CancellationToken.None);
		var backup = new FileTransferRequest(Path.Combine(directory, "target.bin"), "/target.bin");
		var target = new FileTransferRequest(Path.Combine(inspection, "target.bin"), "/target.bin");

		Assert.True((await session.DownloadFilesAsync([backup], CancellationToken.None)).Single().IsSuccess);
		Assert.Equal(new byte[] { 0x10, 0x20 }, File.ReadAllBytes(backup.LocalPath));
		Assert.True(File.Exists(control));
		Task<IReadOnlyList<FileTransferResult>> download = session.DownloadFilesAsync([target], CancellationToken.None);
		Assert.True(File.Exists(control + ".applied"));
		Assert.False(download.IsCompleted);

		File.WriteAllText(control + ".release", "");
		Assert.True((await download.WaitAsync(TimeSpan.FromSeconds(5))).Single().IsSuccess);
		Assert.Equal(new byte[] { 0x11, 0x20 }, File.ReadAllBytes(target.LocalPath));
		Assert.Equal(new byte[] { 0x10, 0x20 }, File.ReadAllBytes(backup.LocalPath));
		Assert.Equal(2, inner.DownloadCount);
	}

	[Fact]
	public async Task WaitForCancellation_InterruptsOnlyMatchingDownload()
	{
		string control = Path.Combine(directory, "fault.json");
		File.WriteAllText(control, JsonSerializer.Serialize(new GuiTransferFault("download-wait-for-cancellation", "target.bin")));
		var inner = new FakeSession();
		IFileTransferSession session = await new GuiFaultTransferClient(new FakeClient(inner), control)
			.ConnectAsync("host", "user", "password", CancellationToken.None);
		var target = new FileTransferRequest(Path.Combine(directory, "target.bin"), "/target.bin");
		using var cancellation = new CancellationTokenSource();
		Task<IReadOnlyList<FileTransferResult>> download = session.DownloadFilesAsync([target], cancellation.Token);

		Assert.True(File.Exists(control + ".applied"));
		Assert.False(download.IsCompleted);
		cancellation.Cancel();
		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
		Assert.Equal(0, inner.DownloadCount);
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
		public byte[] Content { get; init; } = [0x10, 0x20];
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
				File.WriteAllBytes(file.LocalPath, Content);
			return Task.FromResult<IReadOnlyList<FileTransferResult>>(
				files.Select(file => new FileTransferResult(file.LocalPath, file.RemotePath, true, false)).ToArray());
		}
	}
}
