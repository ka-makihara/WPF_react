using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WpfLcuCtrlLib;

namespace WpfApp1_cmd.Services;

internal sealed record GuiTransferFault(
	string Mode, string FileName, string? LocalRoot = null, string? Section = null, string? ReplacementFile = null,
	bool MismatchAfterRelease = false);

internal sealed class GuiFaultTransferClient(IFileTransferClient inner, string controlPath) : IFileTransferClient
{
	public async Task<IFileTransferSession> ConnectAsync(string host, string user, string password, CancellationToken cancellationToken) =>
		new Session(await inner.ConnectAsync(host, user, password, cancellationToken), controlPath);

	private sealed class Session(IFileTransferSession inner, string controlPath) : IFileTransferSession
	{
		public Task CreateDirectoryAsync(string path, CancellationToken token)
		{
			token.ThrowIfCancellationRequested();
			if (System.IO.File.Exists(controlPath))
			{
				GuiTransferFault fault = JsonSerializer.Deserialize<GuiTransferFault>(System.IO.File.ReadAllText(controlPath))
					?? throw new InvalidDataException("GUI fault control is empty.");
				if (fault.Mode == "directory-failure")
				{
					if (string.IsNullOrWhiteSpace(fault.FileName) || Path.GetFileName(fault.FileName) != fault.FileName
						|| fault.LocalRoot != null || fault.Section != null)
						throw new InvalidDataException("Invalid GUI directory fault control.");
					if (string.Equals(Path.GetFileName(path.TrimEnd('/', '\\')), fault.FileName, StringComparison.OrdinalIgnoreCase))
					{
						System.IO.File.Move(controlPath, controlPath + ".applied");
						throw new IOException("GUI test: injected FTP directory creation failure.");
					}
				}
			}
			return inner.CreateDirectoryAsync(path, token);
		}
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
			if (fault.Mode == "download-inf-fixture")
			{
				if (fault.FileName != "UpdateCommon.inf" || fault.LocalRoot == null || fault.ReplacementFile == null
					|| !Path.IsPathFullyQualified(fault.LocalRoot) || !Path.IsPathFullyQualified(fault.ReplacementFile)
					|| fault.Section != null)
					throw new InvalidDataException("Invalid GUI INF fixture control.");
				string fixtureRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fault.LocalRoot)) + Path.DirectorySeparatorChar;
				FileTransferRequest[] targets = files.Where(file =>
					string.Equals(Path.GetFileName(file.LocalPath), fault.FileName, StringComparison.OrdinalIgnoreCase)
					&& Path.GetFullPath(file.LocalPath).StartsWith(fixtureRoot, StringComparison.OrdinalIgnoreCase)).ToArray();
				if (targets.Length == 0)
					return await inner.DownloadFilesAsync(files, token);
				if (targets.Length != 1)
					throw new InvalidDataException("GUI INF fixture target is ambiguous.");
				IReadOnlyList<FileTransferResult> downloaded = await inner.DownloadFilesAsync(files, token);
				FileTransferResult target = downloaded.Single(result => result.LocalPath == targets[0].LocalPath);
				if (!target.IsSuccess || target.IsSkipped)
					throw new IOException("GUI INF fixture requires a successful device INF download.");
				System.IO.File.Copy(fault.ReplacementFile, target.LocalPath, overwrite: true);
				System.IO.File.AppendAllText(controlPath + ".events", "applied\n");
				return downloaded;
			}
			if (fault.Mode is not ("download-failure" or "download-mismatch" or "download-inf-mismatch" or "download-wait-for-cancellation" or "download-wait-for-release")
				|| string.IsNullOrWhiteSpace(fault.FileName)
				|| Path.GetFileName(fault.FileName) != fault.FileName
				|| (fault.LocalRoot != null && !Path.IsPathFullyQualified(fault.LocalRoot))
				|| (fault.MismatchAfterRelease && (fault.Mode != "download-wait-for-release" || fault.LocalRoot == null))
				|| (fault.Mode == "download-inf-mismatch"
					&& (fault.LocalRoot == null || string.IsNullOrWhiteSpace(fault.Section)
						|| fault.Section.IndexOfAny(['[', ']', '\r', '\n']) >= 0)))
				throw new InvalidDataException("Invalid GUI fault control.");
			string? root = fault.LocalRoot == null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(fault.LocalRoot)) + Path.DirectorySeparatorChar;
			FileTransferRequest[] matches = files.Where(file =>
				string.Equals(Path.GetFileName(file.LocalPath), fault.FileName, StringComparison.OrdinalIgnoreCase)
				&& (root == null || Path.GetFullPath(file.LocalPath).StartsWith(root, StringComparison.OrdinalIgnoreCase))).ToArray();
			if (matches.Length == 0)
				return await inner.DownloadFilesAsync(files, token);
			if (matches.Length != 1)
				throw new InvalidDataException("GUI fault target is ambiguous.");

			string claimed = controlPath + ".claimed";
			System.IO.File.Move(controlPath, claimed);
			if (fault.Mode == "download-wait-for-cancellation")
			{
				System.IO.File.Move(claimed, controlPath + ".applied");
				await Task.Delay(TimeSpan.FromSeconds(90), token);
				throw new TimeoutException("GUI cancellation was not requested within 90 seconds.");
			}
			if (fault.Mode == "download-wait-for-release")
			{
				System.IO.File.Move(claimed, controlPath + ".applied");
				DateTime deadline = DateTime.UtcNow.AddSeconds(90);
				while (!System.IO.File.Exists(controlPath + ".release"))
				{
					if (DateTime.UtcNow >= deadline)
						throw new TimeoutException("GUI download was not released within 90 seconds.");
					await Task.Delay(100, token);
				}
				System.IO.File.Delete(controlPath + ".release");
				IReadOnlyList<FileTransferResult> releasedResults = await inner.DownloadFilesAsync(files, token);
				if (fault.MismatchAfterRelease)
				{
					FileTransferResult releasedTarget = releasedResults.Single(result => result.LocalPath == matches[0].LocalPath);
					if (!releasedTarget.IsSuccess || releasedTarget.IsSkipped)
						throw new IOException("GUI mismatch injection requires a successfully downloaded file.");
					byte[] releasedContent = await System.IO.File.ReadAllBytesAsync(releasedTarget.LocalPath, token);
					if (releasedContent.Length == 0)
						throw new InvalidDataException("GUI mismatch injection requires a nonempty file.");
					releasedContent[0] ^= 0x01;
					await System.IO.File.WriteAllBytesAsync(releasedTarget.LocalPath, releasedContent, token);
				}
				return releasedResults;
			}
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
				if (fault.Mode == "download-inf-mismatch")
				{
					Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
					Encoding encoding = Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
					string content = await System.IO.File.ReadAllTextAsync(result.LocalPath, encoding, token);
					MatchCollection sections = Regex.Matches(content, @"(?m)^\[" + Regex.Escape(fault.Section!) + @"\][ \t]*\r?$");
					if (sections.Count != 1)
						throw new InvalidDataException("GUI INF mismatch requires exactly one target section.");
					int start = sections[0].Index + sections[0].Length;
					Match nextSection = Regex.Match(content[start..], @"(?m)^\[[^\r\n]*\][ \t]*\r?$");
					int end = nextSection.Success ? start + nextSection.Index : content.Length;
					string section = content[start..end];
					MatchCollection versions = Regex.Matches(section, @"(?m)^Version=([^\r\n]*)");
					if (versions.Count != 1 || versions[0].Groups[1].Value == "GUI_TEST_MISMATCH")
						throw new InvalidDataException("GUI INF mismatch requires exactly one different Version.");
					Group version = versions[0].Groups[1];
					content = content.Remove(start + version.Index, version.Length)
						.Insert(start + version.Index, "GUI_TEST_MISMATCH");
					await System.IO.File.WriteAllTextAsync(result.LocalPath, content, encoding, token);
				}
				else
				{
					byte[] content = await System.IO.File.ReadAllBytesAsync(result.LocalPath, token);
					if (content.Length == 0)
						throw new InvalidDataException("GUI mismatch injection requires a nonempty file.");
					content[0] ^= 0x01;
					await System.IO.File.WriteAllBytesAsync(result.LocalPath, content, token);
				}
			}
			System.IO.File.Move(claimed, controlPath + ".applied");
			return results;
		}
	}
}
