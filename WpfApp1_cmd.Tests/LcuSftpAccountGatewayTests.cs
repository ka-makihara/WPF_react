using WpfApp1_cmd.Services;
using WpfLcuCtrlLib;
using Xunit;

namespace WpfApp1_cmd.Tests;

public sealed class LcuSftpAccountGatewayTests
{
	[Fact]
	public async Task RequestsSftpAccountWhenSftpIsSelected()
	{
		var webApi = new FakeWebApiClient("Internal Server Error");
		using var lcu = new LcuCtrl("lcu", 1, webApiClient: webApi);

		LcuFtpAccount? result = await new LcuCtrlInformationGateway(lcu, useSftp: true)
			.GetFtpAccountAsync(CancellationToken.None);

		Assert.Null(result);
		string payload = Assert.IsType<string>(webApi.Payload);
		Assert.Contains("\"cmd\":\"GetSFTPAccount\"", payload);
		Assert.Contains("\"accountType\":0", payload);
	}

	private sealed class FakeWebApiClient(string response) : ILcuWebApiClient
	{
		public string? Payload { get; private set; }

		public Task<string> SendCommandAsync(string payload, CancellationToken cancellationToken)
		{
			Payload = payload;
			return Task.FromResult(response);
		}

		public Task<string> GetAsync(string command, CancellationToken cancellationToken) =>
			throw new NotSupportedException();
	}
}
