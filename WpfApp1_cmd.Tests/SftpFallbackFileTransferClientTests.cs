using WpfLcuCtrlLib;
using Xunit;

namespace WpfApp1_cmd.Tests;

public sealed class SftpFallbackFileTransferClientTests
{
	[Fact]
	public async Task UsesFtpAfterSftpConnectionFailureAndCachesTheFallback()
	{
		List<string> attempts = [];
		var sftp = new FakeClient("SFTP", attempts, new IOException("SFTP unavailable"));
		var ftp = new FakeClient("FTP", attempts);
		int credentialRequests = 0;
		var client = new SftpFallbackFileTransferClient(
			sftp,
			ftp,
			(host, _) =>
			{
				Assert.Equal("192.168.50.10", host);
				credentialRequests++;
				return Task.FromResult(("ftp-user", "ftp-password"));
			});

		IFileTransferSession first = await client.ConnectAsync(
			"192.168.50.10", "sftp-user", "private-key", CancellationToken.None);
		IFileTransferSession second = await client.ConnectAsync(
			"192.168.50.10", "sftp-user", "private-key", CancellationToken.None);

		Assert.Same(ftp.Session, first);
		Assert.Same(ftp.Session, second);
		Assert.Equal(new[] { "SFTP", "FTP", "FTP" }, attempts);
		Assert.Equal(1, credentialRequests);
		Assert.Equal(("ftp-user", "ftp-password"), ftp.Credentials[0]);
	}

	[Fact]
	public async Task DoesNotFetchFtpCredentialsWhenSftpConnects()
	{
		List<string> attempts = [];
		var sftp = new FakeClient("SFTP", attempts);
		var ftp = new FakeClient("FTP", attempts);
		var client = new SftpFallbackFileTransferClient(
			sftp,
			ftp,
			(_, _) => throw new InvalidOperationException("Unexpected fallback"));

		IFileTransferSession session = await client.ConnectAsync(
			"192.168.50.10", "sftp-user", "private-key", CancellationToken.None);

		Assert.Same(sftp.Session, session);
		Assert.Equal(new[] { "SFTP" }, attempts);
	}

	[Fact]
	public async Task DoesNotFallBackWhenSftpConnectionIsCancelled()
	{
		using CancellationTokenSource cancellation = new();
		List<string> attempts = [];
		var sftp = new FakeClient(
			"SFTP",
			attempts,
			new OperationCanceledException(cancellation.Token),
			cancellation.Cancel);
		var ftp = new FakeClient("FTP", attempts);
		int credentialRequests = 0;
		var client = new SftpFallbackFileTransferClient(
			sftp,
			ftp,
			(_, _) =>
			{
				credentialRequests++;
				return Task.FromResult(("ftp-user", "ftp-password"));
			});

		await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
			client.ConnectAsync("192.168.50.10", "sftp-user", "private-key", cancellation.Token));

		Assert.Equal(new[] { "SFTP" }, attempts);
		Assert.Equal(0, credentialRequests);
	}

	[Fact]
	public async Task ReportsBothConnectionFailures()
	{
		List<string> attempts = [];
		var sftp = new FakeClient("SFTP", attempts, new IOException("SFTP unavailable"));
		var ftp = new FakeClient("FTP", attempts, new IOException("FTP unavailable"));
		var client = new SftpFallbackFileTransferClient(
			sftp,
			ftp,
			(_, _) => Task.FromResult(("ftp-user", "ftp-password")));

		AggregateException exception = await Assert.ThrowsAsync<AggregateException>(() =>
			client.ConnectAsync("192.168.50.10", "sftp-user", "private-key", CancellationToken.None));

		Assert.Equal(2, exception.InnerExceptions.Count);
		Assert.Equal(new[] { "SFTP", "FTP" }, attempts);
	}

	private sealed class FakeClient(
		string name,
		List<string> attempts,
		Exception? connectionException = null,
		Action? onConnect = null) : IFileTransferClient
	{
		public FakeSession Session { get; } = new();
		public List<(string Username, string Password)> Credentials { get; } = [];

		public Task<IFileTransferSession> ConnectAsync(
			string host,
			string user,
			string password,
			CancellationToken cancellationToken)
		{
			attempts.Add(name);
			Credentials.Add((user, password));
			onConnect?.Invoke();
			return connectionException is null
				? Task.FromResult<IFileTransferSession>(Session)
				: Task.FromException<IFileTransferSession>(connectionException);
		}
	}

	private sealed class FakeSession : IFileTransferSession
	{
		public Task CreateDirectoryAsync(string remoteDirectory, CancellationToken cancellationToken) =>
			Task.CompletedTask;

		public Task DeleteDirectoryAsync(string remoteDirectory, CancellationToken cancellationToken) =>
			Task.CompletedTask;

		public Task ClearStagingDirectoryAsync(CancellationToken cancellationToken) =>
			Task.CompletedTask;

		public Task<FileTransferResult> UploadFileAsync(
			string localFile,
			string remoteFile,
			CancellationToken cancellationToken) =>
			Task.FromResult(new FileTransferResult(localFile, remoteFile, true, false));

		public Task<IReadOnlyList<FileTransferResult>> UploadDirectoryAsync(
			string localDirectory,
			string remoteDirectory,
			CancellationToken cancellationToken) =>
			Task.FromResult<IReadOnlyList<FileTransferResult>>([]);

		public Task<IReadOnlyList<FileTransferResult>> DownloadFilesAsync(
			IReadOnlyList<FileTransferRequest> files,
			CancellationToken cancellationToken) =>
			Task.FromResult<IReadOnlyList<FileTransferResult>>([]);

		public Task DisconnectAsync(CancellationToken cancellationToken) =>
			Task.CompletedTask;
	}
}
