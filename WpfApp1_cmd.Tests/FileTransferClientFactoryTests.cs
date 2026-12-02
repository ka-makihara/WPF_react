using WpfLcuCtrlLib;
using Xunit;

namespace WpfApp1_cmd.Tests;

public sealed class FileTransferClientFactoryTests
{
	[Fact]
	public void SelectsSftpFallbackByDefaultAndFtpWhenRequested()
	{
		Assert.IsType<SftpFallbackFileTransferClient>(FileTransferClientFactory.Create());
		Assert.IsType<FluentFtpFileTransferClient>(FileTransferClientFactory.Create(useSftp: false));
	}
}
