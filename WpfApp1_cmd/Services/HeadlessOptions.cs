using System.IO;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace WpfApp1_cmd.Services;

internal sealed class HeadlessArgumentException(string message) : Exception(message);

internal sealed class HeadlessOptions
{
    private static readonly HashSet<string> Lists = ["line", "machine", "module"];
    private static readonly HashSet<string> Switches = ["dry-run", "execute", "inspection", "ignore_machineType", "ignore_unit", "ignore_version", "ftp"];
    private static readonly HashSet<string> Values =
        ["params", "config", "dataFolder", "log-file", "dbName", "dbHost", "dbUser", "dbPass", "step", "backup"];

    private readonly Dictionary<string, List<string>> options;

    private HeadlessOptions(Dictionary<string, List<string>> options) => this.options = options;

    public string? Get(string name) =>
        options.TryGetValue(name, out var values) ? values[0] : null;

    public IReadOnlyList<string> Lines => options["line"];
    public IReadOnlyList<string> Machines => options["machine"];
    public IReadOnlyList<string> Modules => options["module"];
    public bool Execute => bool.TryParse(Get("execute"), out bool execute) && execute;
    public bool UseSftp => Get("ftp") is not string ftp || !bool.Parse(ftp);

    public static HeadlessOptions Parse(IEnumerable<string> arguments)
    {
        var args = arguments.ToArray();
        var cli = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
                throw new HeadlessArgumentException("Expected a headless option.");

            var parts = arg[2..].Split('=', 2);
            string key = parts[0];
            ValidateKey(key, fromFile: false);
            string value;
            if (parts.Length == 2)
                value = parts[1];
            else if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                value = args[++i];
            else if (Switches.Contains(key))
                value = "true";
            else if (key == "step")
                value = "module";
            else
                throw new HeadlessArgumentException($"--{key} requires a value.");

            if (!cli.TryGetValue(key, out var entries))
                cli.Add(key, entries = []);
            else if (!Lists.Contains(key))
                throw new HeadlessArgumentException($"--{key} cannot be repeated.");
            entries.Add(RequireValue(key, value));
        }

        var merged = cli.Remove("params", out var paths) ? ReadFile(paths[0]) : new(StringComparer.Ordinal);
        foreach (var (key, values) in cli)
            merged[key] = values;

        foreach (string key in Lists)
        {
            if (!merged.TryGetValue(key, out var values))
                throw new HeadlessArgumentException($"--{key} is required.");
            var names = values.Distinct(StringComparer.Ordinal).ToList();
            if (names.Contains("all") && (key == "line" || names.Count != 1))
                throw new HeadlessArgumentException($"Invalid use of all for --{key}.");
            merged[key] = names;
        }

        var options = new HeadlessOptions(merged);
        foreach (string key in Switches)
            if (options.Get(key) is string value && !bool.TryParse(value, out _))
                throw new HeadlessArgumentException($"--{key} must be true or false.");
        bool dryRun = bool.TryParse(options.Get("dry-run"), out bool preview) && preview;
        if (dryRun == options.Execute)
            throw new HeadlessArgumentException("Specify exactly one of --dry-run or --execute as true.");
        if (options.Get("step") is string step && step is not ("machine" or "module" or "unit"))
            throw new HeadlessArgumentException("--step must be machine, module, or unit.");
        return options;
    }

    private static Dictionary<string, List<string>> ReadFile(string path)
    {
        try
        {
            using var reader = File.OpenText(path);
            var yaml = new YamlStream();
            yaml.Load(reader);
            if (yaml.Documents.Count != 1 || yaml.Documents[0].RootNode is not YamlMappingNode mapping)
                throw new HeadlessArgumentException("--params must contain one YAML mapping.");

            var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var (name, node) in mapping.Children)
            {
                if (name is not YamlScalarNode { Value: string key })
                    throw new HeadlessArgumentException("--params option names must be scalars.");
                ValidateKey(key, fromFile: true);
                var values = node switch
                {
                    YamlScalarNode scalar => new List<string> { RequireValue(key, scalar.Value) },
                    YamlSequenceNode sequence when Lists.Contains(key) && sequence.Children.Count != 0 =>
                        sequence.Children.Select(child => RequireValue(key, (child as YamlScalarNode)?.Value)).ToList(),
                    _ => throw new HeadlessArgumentException($"Invalid --params value for {key}.")
                };
                if (!result.TryAdd(key, values))
                    throw new HeadlessArgumentException($"Duplicate --params option: {key}.");
            }
            return result;
        }
        catch (YamlException)
        {
            throw new HeadlessArgumentException("Invalid YAML in --params.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new HeadlessArgumentException("Could not read the --params file.");
        }
    }

    private static void ValidateKey(string key, bool fromFile)
    {
        if ((!Lists.Contains(key) && !Switches.Contains(key) && !Values.Contains(key)) ||
            (fromFile && key == "params"))
            throw new HeadlessArgumentException("Unknown or unsupported headless option.");
    }

    private static string RequireValue(string key, string? value) =>
        !string.IsNullOrWhiteSpace(value) ? value : throw new HeadlessArgumentException($"--{key} requires a value.");
}
