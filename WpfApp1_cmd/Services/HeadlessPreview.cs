using System.IO;
using System.Text;
using WpfApp1_cmd.Models;
using WpfLcuCtrlLib;
using File = System.IO.File;

namespace WpfApp1_cmd.Services;

internal sealed class HeadlessTargetException(string message) : Exception(message);
internal sealed class HeadlessPreviewException(string message) : Exception(message);
internal sealed class HeadlessPreviewQuitException() : OperationCanceledException("Preview stopped by user (Quit).");
internal sealed record HeadlessModule(string Line, string Machine, string Module, string MachineType, string IpAddress, int Position);
internal sealed record HeadlessModulePlan(
    NeximLcuTarget Lcu, HeadlessModule Module, IReadOnlyList<string> InstalledInfLines,
    ModuleUpdateTransferPreparation Transfer, IReadOnlyList<UpdateCommonVersionUnit> InstalledVersions)
{
    public IReadOnlyList<UpdateCommonPathEntry> InstalledPaths { get; init; } = [];
}
internal sealed record HeadlessTransferPlan(string DataFolder, IReadOnlyList<HeadlessModulePlan> Modules);

internal static class HeadlessPreview
{
    public static async Task<HeadlessTransferPlan> RunAsync(
        HeadlessOptions options, Action<string> log, CancellationToken cancellationToken,
        Func<string, CancellationToken, Task<string?>>? readAnswer = null,
        Func<string, string?>? resolveUnitGroup = null)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        bool useSftp = options.UseSftp;
        IFileTransferClient fileTransferClient = FileTransferClientFactory.Create(useSftp, log);
        if (options.Get("config") is string config && !File.Exists(config))
            throw new HeadlessPreviewException("The --config unit-link file does not exist or is inaccessible.");
        await Config.ReadWithUnitLinkAdditionsAsync(options.Get("config"), cancellationToken);
        string folder = Path.GetFullPath(options.Get("dataFolder") ?? Path.Combine(AppContext.BaseDirectory, "Data"));
        string inf = Path.Combine(folder, Define.MC_PERIPHERAL_PATH, Define.UPDATE_INFO_FILE);
        var dataService = new UpdateDataLoadService();
        var definitions = dataService.BuildPathGroupDefinitions(
            Config.CreateUpdatePathGroupInputs(cancellationToken), cancellationToken);
        var data = dataService.Load(inf, folder, definitions, resolveUnitGroup, cancellationToken);
        if (!data.UpdateCommonExists || data.ReadError != null)
            throw new HeadlessPreviewException("Could not read the local UpdateCommon.inf. Use an extracted update data folder.");

        var settings = new McAccountProvider().GetNeximDatabaseSettings(
            (key, fallback) => options.Get(key[2..]) ?? fallback);
        var directory = await new NeximLcuDirectoryService(new OracleNeximLcuRepository())
            .LoadActiveLcusAsync(settings, _ => { }, _ => { }, cancellationToken);
        if (directory.ErrorMessage != null)
            throw new HeadlessPreviewException(DescribeDirectoryFailure(directory.OracleErrorNumber));

        var targets = Select(directory.Targets, target => target.LineName, options.Lines, "line");
        RequireMatches(targets.Select(target => target.LineName), options.Lines, "line");
        var lineService = new LcuLineInfoService();
        var treeBuilder = new LcuLineTreeItemBuilder(new LcuLineTreeService());
        var plans = new List<(string Line, LcuLineTreePlan Plan)>();
        bool ignoreMachineType = options.Get("ignore_machineType") is string flag
            ? bool.Parse(flag)
            : Config.Options.GetDefaultOption("ignore_machineType");
        foreach (var target in targets)
        {
            using var lcu = new LcuCtrl(target.LcuName, target.ComputerId, fileTransferClient);
            var response = await lineService.GetLineInfoAsync<LineInfo>(
                new LcuCtrlLineInfoGateway(lcu), line => line?.Line?.Machines != null, cancellationToken);
            if (response.Data is not LineInfo line)
                throw new HeadlessPreviewException($"Could not read line information: {target.LineName} ({response.Outcome}).");
            plans.Add((target.LineName, treeBuilder.CreateTreePlan(
                line, Config.Options.machineType, ignoreMachineType, cancellationToken)));
        }

        var selected = SelectModules(plans, options, cancellationToken);
        log("[Preview] Target modules (LCU temporary staging only; no device updates):");
        foreach (var target in selected)
            log($"  {target.Line} / {target.Machine} / {target.Module}");
        foreach (var missing in data.MissingFiles)
            log($"[WARNING] Missing source file: {missing}");

        var versions = data.Entries.Select(entry => new UpdateVersionInputSnapshot(
            entry.Name, entry.Version, entry.Path, entry.FuserPath, entry.Attribute)).ToArray();
        var links = Config.CreateUpdatePathGroupInputs(cancellationToken)
            .Select(link => new UnitVersionGroupInputSnapshot(link.Components, link.Names)).ToArray();
        var groups = Config.units.Select(link => new UpdateFileGroup(
            link.GetName(), link.name.Values.Select(name => name.ToString()!).ToArray(),
            link.components, link.mode)).ToArray();
        var paths = data.PathGroups.Select(group => new UpdateFilePath(group.GroupName, group.Files
            .Select(file => new UpdateFileEntry(file.Name, file.Path, file.FusePath)).ToArray())).ToArray();
        bool ignoreVersion = ReadFlag(options, "ignore_version");
        bool ignoreUnit = ReadFlag(options, "ignore_unit");
        string? step = options.Get("step");
        var acceptedModules = new List<HeadlessModulePlan>();
        DirectoryInfo temp = Directory.CreateTempSubdirectory("unit-transfer-preview-");
        try
        {
            var downloadService = new LcuPeripheralFileDownloadService();
            var moduleService = new ModuleUpdateService();
            var unitService = new UnitVersionListService();
            foreach (var target in targets.Where(line => selected.Any(module => module.Line == line.LineName)))
            {
                using var lcu = new LcuCtrl(target.LcuName, target.ComputerId, fileTransferClient);
                var account = await new LcuInformationService(new LcuCtrlInformationGateway(lcu, useSftp))
                    .GetFtpAccountAsync(cancellationToken);
                if (account.Status != LcuFtpAccountStatus.Available)
                    throw new HeadlessPreviewException($"Could not obtain staging credentials for {target.LineName}.");
                lcu.FtpUser = account.Username!;
                lcu.FtpPassword = account.Password!;
                var gateway = new LcuPeripheralFileDownloadGateway(lcu);
                string? previousMachine = null;
                foreach (var module in selected.Where(module => module.Line == target.LineName))
                {
                    if (step == "machine" && module.Machine != previousMachine)
                        log($"[Step:machine] {module.Line} / {module.Machine}");
                    previousMachine = module.Machine;
                    string label = $"{module.Line} / {module.Machine} / {module.Module}";
                    if (step == "module")
                        log($"[Step:module] {label}");
                    var installed = await moduleService.LoadUpdateInfoAsync(
                        true, temp.FullName, Define.MC_PERIPHERAL_PATH, Define.UPDATE_INFO_FILE, Define.TXT_ENCODING,
                        (local, token) => downloadService.DownloadAsync(
                            new(target.ComputerId, module.Machine, module.IpAddress, module.Position,
                                Define.MC_PERIPHERAL_PATH, Define.UPDATE_INFO_FILE, local), gateway, token),
                        cancellationToken);
                    if (installed.Outcome != ModuleUpdateInfoLoadOutcome.Loaded || installed.Parser == null || installed.Lines == null)
                        throw new HeadlessPreviewException($"Could not read the installed INF for {label} ({installed.Outcome}).");

                    var units = unitService.Create(new(
                        versions, links, installed.Parser, [], module.MachineType, folder, ignoreVersion,
                        true, false, false, true, Define.NOT_UPDATE, UnitVersionMissingFileMode.ListOnly,
                        module.Line, module.Machine, module.Module, ignoreUnit), cancellationToken);
                    var unitFiles = UpdateFileListBuilder.Create(groups,
                        units.ItemsToCreate.Select(unit => new UpdateFileVersion(unit.Name,
                            unit.IsSelected && Config.IsUnitSupported(unit.Name), unit.Path,
                            unit.FuserPath, unit.UnitGroup)).ToArray(), paths, folder, cancellationToken,
                        includeUnknown: ignoreUnit);
                    log($"#################### Plan {label}: {UpdateFileListBuilder.CountFiles(unitFiles, cancellationToken)} file(s)");
                    var versionsByName = units.ItemsToCreate.ToLookup(unit => unit.Name, StringComparer.Ordinal);
                    var accepted = await ShowPlanGroupsAsync(label, unitFiles, versionsByName, log,
                        step == "unit" ? readAnswer ?? throw new InvalidOperationException("Unit confirmation requires an input reader.") : null,
                        cancellationToken);
                    if (accepted.Count == 0)
                        continue;

                    var updateVersions = units.ItemsToCreate.Select(unit => new ModuleUpdateVersion(
                        unit.Name, unit.Path, unit.FuserPath, unit.CurrentVersion, unit.NewVersion, unit.Attribute)).ToArray();
                    var transfer = moduleService.BuildTransferPreparation(
                        accepted, updateVersions, folder, Define.LCU_ROOT_PATH.Replace('\\', '/'), cancellationToken);
                    acceptedModules.Add(new(target, module, installed.Lines, transfer,
                        UpdateCommonService.CaptureVersions(installed.Parser))
                    {
                        InstalledPaths = options.Execute && options.Get("backup") != null
                            ? installed.Parser.GetPathList().Select(path => new UpdateCommonPathEntry(
                                path.name, path.path, path.fuserPath)).ToArray()
                            : []
                    });
                }
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
        return new(folder, acceptedModules.ToArray());
    }

    internal static async Task<IReadOnlyList<UpdateFileGroupResult>> ShowPlanGroupsAsync(
        string label, IReadOnlyList<UpdateFileGroupResult> groups,
        ILookup<string, UnitVersionPreparedDefinition> versionsByName,
        Action<string> log, Func<string, CancellationToken, Task<string?>>? readAnswer,
        CancellationToken cancellationToken)
    {
        var accepted = new List<UpdateFileGroupResult>();
        for (int index = 0; index < groups.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var group = groups[index];
            string stepLabel = $"[Step:unit  {index + 1}/{groups.Count}]";
            if (readAnswer != null)
                log($"-------------------- {stepLabel} {label} / {group.GroupName}");
            foreach (var line in FormatPlanGroup(group, versionsByName))
                log(line);
            if (readAnswer == null)
            {
                accepted.Add(group);
                continue;
            }

            while (true)
            {
                string? answer = await readAnswer("Include this group in the plan? Y (Yes) / N (No) / Q (Quit)", cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (answer == null)
                    throw new EndOfStreamException("Preview cancelled: no more input for --step=unit.");
                string choice = answer.Trim().ToUpperInvariant();
                if (choice is "Y" or "YES")
                {
                    accepted.Add(group);
                    log($"{stepLabel} Accepted: {group.GroupName}");
                    break;
                }
                if (choice is "N" or "NO")
                {
                    log($"{stepLabel} Skipped: {group.GroupName}");
                    break;
                }
                if (choice is "Q" or "QUIT")
                    throw new HeadlessPreviewQuitException();
                log("Enter Y, N, or Q.");
            }
        }

        if (readAnswer != null)
        {
            log($"[Plan result] {label}: {UpdateFileListBuilder.CountFiles(accepted, cancellationToken)} file(s) accepted");
            foreach (var group in accepted)
            {
                cancellationToken.ThrowIfCancellationRequested();
                log($"  [{group.GroupName}]");
                foreach (var line in FormatPlanGroup(group, versionsByName))
                    log($"    {line}");
            }
        }
        return accepted;
    }

    internal static IEnumerable<string> FormatPlanGroup(
        UpdateFileGroupResult group, ILookup<string, UnitVersionPreparedDefinition> versionsByName)
    {
        foreach (var name in group.Units.Select(file => file.Name).Distinct(StringComparer.Ordinal))
        {
            if (string.IsNullOrEmpty(name))
                continue;

            var unit = versionsByName[name].FirstOrDefault();
            yield return $"[{group.GroupName}] {name} {DisplayVersion(unit?.CurrentVersion)} ==> {DisplayVersion(unit?.NewVersion)}";
        }
    }

    private static string DisplayVersion(string? version) => string.IsNullOrWhiteSpace(version) ? "N/A" : version;

    private static bool ReadFlag(HeadlessOptions options, string name) =>
        options.Get(name) is string value ? bool.Parse(value) : Config.Options.GetDefaultOption(name);

    internal static string DescribeDirectoryFailure(int? oracleErrorNumber)
    {
        string code = oracleErrorNumber is int number ? $" (ORA-{number:D5})" : "";
        string hint = oracleErrorNumber switch
        {
            1017 => "Check the Nexim credentials (--dbUser and --dbPass) and database service (--dbName).",
            12514 or 12505 => "Check the Nexim database service (--dbName) registered with the Oracle listener.",
            12170 or 12541 or 12545 => "Check the Nexim host and port (--dbHost) and the Oracle listener.",
            _ => "Check the Nexim connection settings (--dbHost, --dbName, --dbUser, --dbPass)."
        };
        return $"Could not read the Nexim LCU directory{code}. {hint} Visual Studio launch profile settings are not applied to direct exe launches.";
    }

    internal static IReadOnlyList<HeadlessModule> SelectModules(
        IEnumerable<(string Line, LcuLineTreePlan Plan)> lines,
        HeadlessOptions options,
        CancellationToken cancellationToken = default)
    {
        var machines = new List<(string Line, LcuMachineTreePlan Machine)>();
        foreach (var (line, plan) in lines)
        {
            cancellationToken.ThrowIfCancellationRequested();
            machines.AddRange(Select(plan.Machines, machine => machine.Name, options.Machines, $"machine in {line}")
                .Select(machine => (line, machine)));
        }
        RequireMatches(machines.Select(item => item.Machine.Name), options.Machines, "machine");

        var modules = new List<HeadlessModule>();
        foreach (var (line, machine) in machines)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!machine.IsSupported)
            {
                if (!IsAll(options.Machines))
                    throw new HeadlessTargetException($"Unsupported machine: {line} / {machine.Name}.");
                continue;
            }
            var candidates = machine.Bases.SelectMany(item => item.Modules.Select((module, index) =>
                (Module: module, Address: LcuLineTreeItemBuilder.ResolveModuleIpAddress(module.IpAddress, index))));
            modules.AddRange(Select(candidates, entry => entry.Module.DisplayName,
                options.Modules, $"module in {line} / {machine.Name}")
                .Select(entry => new HeadlessModule(line, machine.Name!, entry.Module.DisplayName!,
                    machine.MachineType ?? "", entry.Address, entry.Module.LogicalPosition)));
        }
        RequireMatches(modules.Select(item => item.Module), options.Modules, "module");
        return modules;
    }

    private static T[] Select<T>(
        IEnumerable<T> items, Func<T, string?> name, IReadOnlyList<string> requested, string scope)
    {
        var names = requested.ToHashSet(StringComparer.Ordinal);
        var matches = items.Where(item => name(item) is { Length: > 0 } value &&
            (IsAll(requested) || names.Contains(value))).ToArray();
        var ambiguous = matches.GroupBy(name, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1);
        if (ambiguous != null)
            throw new HeadlessTargetException($"Ambiguous {scope}: {ambiguous.Key}.");
        return matches;
    }

    private static void RequireMatches(IEnumerable<string?> found, IReadOnlyList<string> requested, string level)
    {
        var names = found.ToHashSet(StringComparer.Ordinal);
        string[] missing = IsAll(requested) ? [] : requested.Where(name => !names.Contains(name)).ToArray();
        if (missing.Length != 0)
            throw new HeadlessTargetException($"No match for {level}: {string.Join(", ", missing)}.");
        if (names.Count == 0)
            throw new HeadlessTargetException($"No eligible {level} found.");
    }

    private static bool IsAll(IReadOnlyList<string> values) => values.Count == 1 && values[0] == "all";
}
