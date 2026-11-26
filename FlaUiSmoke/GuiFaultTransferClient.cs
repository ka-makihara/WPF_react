using System.IO;
using System.Text.Json;
using WpfLcuCtrlLib;

namespace WpfApp1_cmd.Services;

internal sealed record GuiTransferFault(string Mode, string FileName);

internal sealed class GuiFaultTransferClient(IFileTransferClient inner, string controlPath) : IFileTransferClient
{
	public async Task<IFileTransferSession> ConnectAsync(string host, string user, string password, CancellationToken cancellationToken) =>
		new Session(await inner.ConnectAsync(host, user, password, cancellationToken), controlPath);

	private sealed class Session(IFileTransferSession inner, string controlPath) : IFileTransferSession
	{
		public Task CreateDirectoryAsync(string path, CancellationToken token) => inner.CreateDirectoryAsync(path, token);
		public Task DeleteDirectoryAsync(string path, CancellationToken token) => inner.DeleteDirectoryAsync(path, token);
		public Task ClearStagingDirectoryAsync(CancellationToken token) => inner.ClearStagingDirectoryAsync(token);
		public Task<FileTransferResult> UploadFileAsync(string local, string remote, CancellationToken token) =>
			inner.UploadFileAsync(local, remote, token);
		public Task<IReadOnlyList<FileTransferResult>> UploadDirectoryAsync(string local, string remote, CancellationToken token) =>
			inner.UploadDirectoryAsync(local, remote, token);
		public Task DisconnectAsync(CancellationToken token) => inner.DisconnectAsync(token);

		public async Task<IReadOnlyList<FileTransferResult>> DownloadFilesAsync(
			IReadOnlyList<FileTransferRequest> files, CancellationToken token)
		{
			token.ThrowIfCancellationRequested();
			if (!System.IO.File.Exists(controlPath))
				return await inner.DownloadFilesAsync(files, token);

			GuiTransferFault fault = JsonSerializer.Deserialize<GuiTransferFault>(System.IO.File.ReadAllText(controlPath))
				?? throw new InvalidDataException("GUI fault control is empty.");
			if (fault.Mode is not ("download-failure" or "download-mismatch")
				|| string.IsNullOrWhiteSpace(fault.FileName)
				|| Path.GetFileName(fault.FileName) != fault.FileName)
				throw new InvalidDataException("Invalid GUI fault control.");
			FileTransferRequest[] matches = files.Where(file =>
				string.Equals(Path.GetFileName(file.LocalPath), fault.FileName, StringComparison.OrdinalIgnoreCase)).ToArray();
			if (matches.Length == 0)
				return await inner.DownloadFilesAsync(files, token);
			if (matches.Length != 1)
				throw new InvalidDataException("GUI fault target is ambiguous.");

			string claimed = controlPath + ".claimed";
			System.IO.File.Move(controlPath, claimed);
			IReadOnlyList<FileTransferResult> results;
			if (fault.Mode == "download-failure")
			{
				results = files.Select(file => new FileTransferResult(file.LocalPath, file.RemotePath, false, false)).ToArray();
			}
			else
			{
				results = await inner.DownloadFilesAsync(files, token);
				FileTransferResult result = results.Single(item => item.LocalPath == matches[0].LocalPath);
				if (!result.IsSuccess || result.IsSkipped)
					throw new IOException("GUI mismatch injection requires a successfully downloaded file.");
				byte[] content = await System.IO.File.ReadAllBytesAsync(result.LocalPath, token);
				if (content.Length == 0)
					throw new InvalidDataException("GUI mismatch injection requires a nonempty file.");
				content[0] ^= 0x01;
				await System.IO.File.WriteAllBytesAsync(result.LocalPath, content, token);
			}
			System.IO.File.Move(claimed, controlPath + ".applied");
			return results;
		}
	}
}
