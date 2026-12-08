using System.Collections.ObjectModel;
using System.Globalization;

namespace WpfApp1_cmd.Models;

[Flags]
public enum LogCategory
{
	None = 0,
	Error = 1,
	Warning = 2,
	Ftp = 4,
	Lcu = 8,
	Transfer = 16,
	Inspection = 32,
	Info = 64
}

public sealed class LogLineCollection : ObservableCollection<LogLine>
{
	public void Append(string message)
	{
		foreach (string line in message.Split(["\r\n", "\n", "\r"], StringSplitOptions.None))
		{
			Add(new LogLine(line));
		}
	}
}

public sealed class LogLine(string text)
{
	public string Text { get; } = text;
	public bool IsFtp => Text.StartsWith("[FTP]", StringComparison.OrdinalIgnoreCase);

	public static string NormalizeForOutput(string line)
	{
		if (string.IsNullOrWhiteSpace(line))
		{
			return line;
		}

		if (line.StartsWith("[LineInfo]", StringComparison.OrdinalIgnoreCase))
		{
			line = "[INFO]" + line["[LineInfo]".Length..];
		}
		else if (line.StartsWith("[File]", StringComparison.OrdinalIgnoreCase))
		{
			line = "[INFO]" + line["[File]".Length..];
		}

		if (line.StartsWith("[INFO]", StringComparison.OrdinalIgnoreCase))
		{
			string info = line["[INFO]".Length..].TrimStart();
			if (HasTimestamp(info))
			{
				info = info[23..].TrimStart();
			}
			return string.IsNullOrEmpty(info) ? "[INFO]" : $"[INFO] {info}";
		}

		if (GetCategories(line) != LogCategory.None)
		{
			return line;
		}

		return NormalizeForOutput($"[INFO] {line}");
	}

	public static LogCategory GetCategories(string line)
	{
		if (line.StartsWith("[INFO]", StringComparison.OrdinalIgnoreCase))
		{
			return LogCategory.Info;
		}

		LogCategory categories = LogCategory.None;
		if (line.Contains("[ERROR]", StringComparison.OrdinalIgnoreCase)
			|| line.Contains("=NG", StringComparison.OrdinalIgnoreCase)
			|| line.Contains("Error", StringComparison.OrdinalIgnoreCase)
			|| line.Contains("fail", StringComparison.OrdinalIgnoreCase))
		{
			categories |= LogCategory.Error;
		}

		if (line.Contains("[WARNING]", StringComparison.OrdinalIgnoreCase)
			|| line.Contains(" Warning", StringComparison.OrdinalIgnoreCase))
		{
			categories |= LogCategory.Warning;
		}

		if (line.Contains("[FTP]", StringComparison.OrdinalIgnoreCase)
			|| line.Contains("[SFTP]", StringComparison.OrdinalIgnoreCase))
		{
			categories |= LogCategory.Ftp;
		}

		if (line.Contains("[LCU]", StringComparison.OrdinalIgnoreCase))
		{
			categories |= LogCategory.Lcu;
		}

		if (line.Contains("[Transfer]", StringComparison.OrdinalIgnoreCase))
		{
			categories |= LogCategory.Transfer;
		}

		if (line.Contains("[INSPECTION]", StringComparison.OrdinalIgnoreCase))
		{
			categories |= LogCategory.Inspection;
		}

		return categories;
	}

	public static bool IsVisibleWhen(LogLine line, LogCategory enabledCategories)
	{
		LogCategory categories = GetCategories(line.Text);
		return categories == LogCategory.None || (categories & enabledCategories) != LogCategory.None;
	}

	public static string GetBrushResourceKey(string line)
	{
		if (line.StartsWith("[INFO]", StringComparison.OrdinalIgnoreCase))
		{
			return "App.Log.InfoBrush";
		}

		if (line.StartsWith("[FTP]", StringComparison.OrdinalIgnoreCase)
			|| line.StartsWith("[SFTP]", StringComparison.OrdinalIgnoreCase))
		{
			return "App.Log.FtpBrush";
		}

		if (line.StartsWith("[INSPECTION]", StringComparison.OrdinalIgnoreCase))
		{
			return "App.Log.InspectionBrush";
		}

		LogCategory categories = GetCategories(line);
		if ((categories & LogCategory.Error) != LogCategory.None)
		{
			return "App.Log.ErrorBrush";
		}

		if ((categories & LogCategory.Warning) != LogCategory.None)
		{
			return "App.Log.WarningBrush";
		}

		if (line.Contains("=OK:", StringComparison.OrdinalIgnoreCase)
			|| line.Contains(" Success", StringComparison.OrdinalIgnoreCase))
		{
			return "App.Log.SuccessBrush";
		}

		if ((categories & LogCategory.Lcu) != LogCategory.None)
		{
			return "App.Log.LcuBrush";
		}

		if ((categories & LogCategory.Transfer) != LogCategory.None)
		{
			return "App.Log.TransferBrush";
		}

		return "App.Log.TextBrush";
	}

	private static bool HasTimestamp(string value) =>
		value.Length >= 23
		&& DateTime.TryParseExact(
			value[..23],
			"yyyy-MM-dd HH:mm:ss.fff",
			CultureInfo.InvariantCulture,
			DateTimeStyles.None,
			out _);
}
