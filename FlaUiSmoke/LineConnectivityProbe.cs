using System.Net.Http;

namespace FlaUiSmoke;

internal static class LineConnectivityProbe
{
	internal static string? Read(HttpClient client, string host, string line)
	{
		try
		{
			return client.GetStringAsync($"http://{host}/LCUWeb/api/lines").GetAwaiter().GetResult();
		}
		catch (HttpRequestException error) when (error.StatusCode == null
			&& error.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError)
		{
			Console.Error.WriteLine($"LCU information could not be retrieved for line {line}: {error.Message}");
			return null;
		}
		catch (TaskCanceledException)
		{
			Console.Error.WriteLine($"LCU information timed out for line {line}.");
			return null;
		}
	}
}
