using System.Net;
using FlaUiSmoke;
using Xunit;

namespace WpfApp1_cmd.Tests;

public sealed class LineConnectivityProbeTests
{
	private sealed class Handler(Func<HttpResponseMessage> respond) : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
			=> Task.FromResult(respond());
	}

	[Fact]
	public void Read_ReturnsResponseForAvailableLine()
	{
		using var client = new HttpClient(new Handler(() => new HttpResponseMessage(HttpStatusCode.OK)
		{
			Content = new StringContent("<lines />")
		}));
		Assert.Equal("<lines />", LineConnectivityProbe.Read(client, "example.test", "LINE-1"));
	}

	[Fact]
	public void Read_ReportsConnectionFailureAndTimeoutAsUnavailable()
	{
		using var refused = new HttpClient(new Handler(() =>
			throw new HttpRequestException(HttpRequestError.ConnectionError, "connection failed")));
		using var timeout = new HttpClient(new Handler(() => throw new TaskCanceledException("timed out")));
		Assert.Null(LineConnectivityProbe.Read(refused, "example.test", "LINE-1"));
		Assert.Null(LineConnectivityProbe.Read(timeout, "example.test", "LINE-2"));
	}

	[Fact]
	public void Read_DoesNotTreatHttpErrorResponseAsOffline()
	{
		using var client = new HttpClient(new Handler(() => new HttpResponseMessage(HttpStatusCode.InternalServerError)));
		HttpRequestException error = Assert.Throws<HttpRequestException>(() =>
			LineConnectivityProbe.Read(client, "example.test", "LINE-1"));
		Assert.Equal(HttpStatusCode.InternalServerError, error.StatusCode);
		using var invalid = new HttpClient(new Handler(() =>
			throw new HttpRequestException(HttpRequestError.InvalidResponse, "invalid response")));
		Assert.Throws<HttpRequestException>(() => LineConnectivityProbe.Read(invalid, "example.test", "LINE-1"));
	}
}
