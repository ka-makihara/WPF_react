using System.Diagnostics;
using Xunit;

namespace WpfApp1_cmd.Tests;

public sealed class HeadlessStartupTests
{
    [Theory]
    [InlineData("Include this group in the plan? Y (Yes) / N (No) / Q (Quit)")]
    [InlineData("Start transfer? Y (Yes) / N (No)")]
    public void PromptPlacesInputOnSameLineAndLogsTheQuestion(string prompt)
    {
        using var output = new StringWriter();
        using var log = new StringWriter();

        WpfApp1_cmd.Program.WritePrompt(prompt, output, log);
        output.Write("y");

        Assert.Equal($"{prompt} : y", output.ToString());
        Assert.Equal($"{prompt} : {Environment.NewLine}", log.ToString());
    }

    [Theory]
    [InlineData("--help", 0)]
    [InlineData("--unknown", 2)]
    public async Task HeadlessStartupReturnsOutputAndExitCode(string option, int expectedExitCode)
    {
        var (exitCode, stdout, stderr) = await RunAsync("--nogui", option);
        Assert.Equal(expectedExitCode, exitCode);
        if (expectedExitCode == 0)
        {
            Assert.Contains("Usage:", stdout);
            Assert.Empty(stderr);
        }
        else
        {
            Assert.Empty(stdout);
            Assert.Contains("--nogui --help", stderr);
        }
    }

    [Fact]
    public async Task MissingLocalUpdateDataIsReportedToConsoleAndLogBeforeConnecting()
    {
        var directory = Directory.CreateTempSubdirectory("headless-preview-");
        string logPath = Path.Combine(directory.FullName, "preview.log");
        try
        {
            var (exitCode, _, stderr) = await RunAsync("--nogui", "--dry-run",
                "--line=L1", "--machine=all", "--module=all",
                "--dataFolder", directory.FullName, "--log-file", logPath);

            Assert.Equal(4, exitCode);
            Assert.Contains("Could not read the local UpdateCommon.inf", stderr);
            Assert.Contains(stderr.Trim(), File.ReadAllText(logPath));
        }
        finally
        {
            File.Delete(logPath);
            directory.Delete();
        }
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunAsync(params string[] args)
    {
        var startInfo = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "WpfApp1_cmd.exe"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start WpfApp1_cmd.exe.");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
                await process.WaitForExitAsync();
            }
        }

        return (process.ExitCode, await stdout, await stderr);
    }
}
