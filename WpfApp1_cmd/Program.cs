using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using WpfApp1_cmd.Services;

namespace WpfApp1_cmd;

internal static class Program
{
    private const int AttachParentProcess = -1;
    private const int StdInputHandle = -10;
    private const int StdOutputHandle = -11;
    private const int StdErrorHandle = -12;

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(int processId);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int standardHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlushConsoleInputBuffer(IntPtr consoleInput);

    [STAThread]
    private static int Main(string[] args)
    {
        int headlessIndex = Array.IndexOf(args, "--nogui");
        return headlessIndex >= 0 ? RunHeadless(args, headlessIndex) : RunGui();
    }

    private static int RunHeadless(string[] args, int headlessIndex)
    {
        // A WinExe started directly from a terminal may not inherit a console.
        // Leave inherited output and error handles intact for redirected runs.
        if (!HasStandardHandle(StdOutputHandle) && !HasStandardHandle(StdErrorHandle))
            AttachConsole(AttachParentProcess);

        if (args.Length == 2 && args[1 - headlessIndex] == "--help")
        {
            Console.Out.WriteLine("Usage: WpfApp1_cmd.exe --nogui (--dry-run | --execute) --line NAME --machine NAME|all --module NAME|all");
            Console.Out.WriteLine("Repeat target options for multiple names, or use --params FILE.");
            Console.Out.WriteLine("Options: --config FILE --dataFolder DIR --log-file FILE --step[=machine|module|unit] --ftp");
            Console.Out.WriteLine("By default, SFTP is tried first and FTP is used if the connection fails. --ftp forces FTP.");
            Console.Out.WriteLine("--step=unit asks Y/N/Q after each plan group. With --execute, any --step asks before starting transfer.");
            Console.Out.WriteLine("Live options: --backup DIR --inspection[=true|false]. Do not run other updates against the same LCU.");
            Console.Out.WriteLine("For keyboard input in PowerShell, launch with Start-Process -NoNewWindow -Wait (no pipeline).");
            Console.Out.WriteLine("Nexim options: --dbHost HOST:PORT --dbName SERVICE --dbUser USER --dbPass PASSWORD (also via --params).");
            Console.Out.WriteLine("Dry run reads installed versions via LCU temporary storage without updating devices.");
            return 0;
        }

        try
        {
            var options = HeadlessOptions.Parse(args.Where((_, index) => index != headlessIndex));
            if (options.Get("step") is string step && (step == "unit" || options.Execute) &&
                !HasStandardHandle(StdInputHandle))
                throw new HeadlessArgumentException("Interactive --step requires standard input. In PowerShell, use Start-Process -NoNewWindow -Wait without a pipeline.");
            using var cancellation = new CancellationTokenSource();
            ConsoleCancelEventHandler cancel = (_, e) =>
            {
                e.Cancel = true;
                cancellation.Cancel();
            };
            Console.CancelKeyPress += cancel;
            try
            {
                return RunHeadlessWithLog(options, cancellation.Token);
            }
            finally
            {
                Console.CancelKeyPress -= cancel;
            }
        }
        catch (HeadlessArgumentException ex)
        {
            Console.Error.WriteLine($"{ex.Message} Use --nogui --help.");
            return 2;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine($"Could not open or write the headless log ({ex.GetType().Name}).");
            return 4;
        }
    }

    private static bool HasStandardHandle(int standardHandle)
    {
        IntPtr handle = GetStdHandle(standardHandle);
        return handle != IntPtr.Zero && handle != new IntPtr(-1);
    }

    internal static void WritePrompt(string prompt, TextWriter output, TextWriter log)
    {
        string text = $"{prompt} : ";
        output.Write(text);
        output.Flush();
        log.WriteLine(text);
    }

    private static async Task<string?> ReadAnswerAsync(
        string prompt, Action<string> writePrompt, Action<string> logInput, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool interactive = !Console.IsInputRedirected;
        if (interactive && !FlushConsoleInputBuffer(GetStdHandle(StdInputHandle)))
            throw new HeadlessArgumentException("Could not clear pending console input for --step. Use Start-Process -NoNewWindow -Wait without a pipeline.");

        writePrompt(prompt);
        long started = Stopwatch.GetTimestamp();
        string? answer;
        try
        {
            answer = await Task.Run(() =>
            {
                if (!interactive)
                    return Console.ReadLine();

                // Do not carry buffered characters from a previous console answer into this prompt.
                using var input = new StreamReader(Console.OpenStandardInput(), Console.InputEncoding, detectEncodingFromByteOrderMarks: false);
                return input.ReadLine();
            }, cancellationToken).WaitAsync(cancellationToken);
        }
        finally
        {
            if (!interactive || Console.IsOutputRedirected)
                Console.Out.WriteLine();
        }
        logInput($"[Input] {(answer is null ? "End of input" : "Answer received")} after {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms.");
        return answer;
    }

    private static int RunHeadlessWithLog(HeadlessOptions options, CancellationToken cancellationToken)
    {
        string mode = options.Execute ? "Transfer" : "Preview";
        string logPath = Path.GetFullPath(options.Get("log-file") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Fuji", "UnitSoftTransferTool", "Logs", $"{mode.ToLowerInvariant()}-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}-{Environment.ProcessId}.log"));
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        using var file = new StreamWriter(new FileStream(logPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            { AutoFlush = true };
        void Write(string message, TextWriter console)
        {
            console.WriteLine(message);
            file.WriteLine(message);
        }

        try
        {
            void Log(string message) => Write(message, Console.Out);
            Task<string?> ReadAnswer(string prompt, CancellationToken token) =>
                ReadAnswerAsync(prompt, message => WritePrompt(message, Console.Out, file), file.WriteLine, token);
            Log($"[{mode}] Log: {logPath}");
            if (options.Get("step") is string step && (step == "unit" || options.Execute))
            {
                file.WriteLine($"[Input] Executable: {Environment.ProcessPath}");
                file.WriteLine($"[Input] Source: {(Console.IsInputRedirected ? "redirected stdin" : "Windows console")}");
            }
            var plan = HeadlessPreview.RunAsync(options, Log, cancellationToken,
                    options.Get("step") == "unit" ? ReadAnswer : null)
                .GetAwaiter().GetResult();
            if (!options.Execute)
                return 0;
            bool completed = HeadlessTransferStart.ExecuteAsync(plan,
                (approved, token) => HeadlessTransfer.ExecuteAsync(approved, options, Log, token),
                Log, options.Get("step") != null ? ReadAnswer : null, cancellationToken)
                .GetAwaiter().GetResult();
            return completed ? 0 : 5;
        }
        catch (HeadlessTargetException ex)
        {
            Write(ex.Message, Console.Error);
            return 3;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Write($"{mode} cancelled.", Console.Error);
            return 5;
        }
        catch (Exception ex) when (ex is EndOfStreamException or HeadlessPreviewQuitException)
        {
            Write(ex.Message, Console.Error);
            return 5;
        }
        catch (Exception ex) when (ex is HeadlessPreviewException or HeadlessTransferException)
        {
            Write(ex.Message, Console.Error);
            return 4;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or UnauthorizedAccessException
            or ArgumentException or InvalidDataException or JsonException or FormatException or OperationCanceledException
            or FluentFTP.Exceptions.FtpException or Renci.SshNet.Common.SshException
            or System.Net.Sockets.SocketException or InvalidOperationException)
        {
            Write($"{mode} failed ({ex.GetType().Name}). Check the input files and database/LCU connectivity.",
                Console.Error);
            return 4;
        }
    }

    private static int RunGui()
    {
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
