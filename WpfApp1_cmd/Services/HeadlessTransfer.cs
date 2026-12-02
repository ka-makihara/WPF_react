using System.IO;
using WpfApp1_cmd.Models;
using WpfLcuCtrlLib;

namespace WpfApp1_cmd.Services;

internal sealed class HeadlessTransferException(string message) : Exception(message);

internal static class HeadlessTransfer
{
    private static readonly string LcuRoot = Define.LCU_ROOT_PATH.Replace('\\', '/');

    public static async Task ExecuteAsync(
        HeadlessTransferPlan plan, HeadlessOptions options, Action<string> log, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var credentials = new McAccountProvider().GetCredentials();
        if (!credentials.IsAvailable)
            throw new HeadlessTransferException("Machine transfer credentials are unavailable.");

        string? backupRoot = options.Get("backup") is string path ? Path.GetFullPath(path) : null;
        bool inspection = options.Get("inspection") is string flag
            ? bool.Parse(flag) : Config.Options.GetDefaultOption("inspection");
        var work = plan.Modules.Select(module => (
            Plan: module,
            Files: ModuleUpdateService.CreateStagingFiles(module.Transfer, plan.DataFolder, LcuRoot))).ToArray();
        bool useSftp = options.UseSftp;
        IFileTransferClient fileTransferClient = FileTransferClientFactory.Create(useSftp, log);
        var staging = new LcuFolderUploadService(fileTransferClient);
        var sessions = new Dictionary<NeximLcuTarget, LcuCtrl>();

        try
        {
            foreach (var target in work.GroupBy(item => item.Plan.Lcu))
            {
                token.ThrowIfCancellationRequested();
                var lcu = new LcuCtrl(target.Key.LcuName, target.Key.ComputerId, fileTransferClient);
                sessions.Add(target.Key, lcu);
                var information = new LcuInformationService(new LcuCtrlInformationGateway(lcu, useSftp));
                var account = await information.GetFtpAccountAsync(token);
                if (account.Status != LcuFtpAccountStatus.Available)
                    throw new HeadlessTransferException($"Staging credentials unavailable: {target.Key.LineName}.");
                lcu.FtpUser = account.Username!;
                lcu.FtpPassword = account.Password!;

                // Modules stage and clean up one at a time; budget for the largest module.
                long required = target.Max(item => item.Files.Sum(file => new FileInfo(file.LocalPath).Length));
                var free = await information.GetDiskSpaceAsync(token);
                if (!free.IsAvailable || free.FreeSpace < required)
                    throw new HeadlessTransferException($"LCU staging space unavailable or insufficient: {target.Key.LineName} (requires {required} bytes).");
            }

            await ExecutePreparedAsync(work, backupRoot,
                item => new LcuModuleBackupGateway(sessions[item.Lcu]),
                (item, files, ct) =>
                {
                    var lcu = sessions[item.Lcu];
                    return staging.UploadModuleFilesAsync(lcu.Name.Split(':')[0], lcu.FtpUser, lcu.FtpPassword, files, ct);
                },
                (item, ct) =>
                {
                    var lcu = sessions[item.Lcu];
                    string host = lcu.Name.Split(':')[0];
                    return ExecuteModuleAsync(item, plan.DataFolder, credentials, inspection,
                        new LcuPostMcFileTransferGateway(lcu), new LcuModuleTransferInspectionGateway(lcu),
                        new LcuUpdateCommonDeploymentGateway(lcu),
                        clearToken => staging.ClearModuleFilesAsync(host, lcu.FtpUser, lcu.FtpPassword, clearToken), log, ct);
                }, log, token);
        }
        finally
        {
            foreach (var lcu in sessions.Values)
                lcu.Dispose();
        }
    }

    internal static async Task ExecutePreparedAsync(
        IReadOnlyList<(HeadlessModulePlan Plan, FileTransferRequest[] Files)> work, string? backupRoot,
        Func<HeadlessModulePlan, IModuleBackupGateway> backupGateway,
        Func<HeadlessModulePlan, IReadOnlyList<FileTransferRequest>, CancellationToken, Task> stage,
        Func<HeadlessModulePlan, CancellationToken, Task> transfer,
        Action<string> log, CancellationToken token)
    {
        if (backupRoot != null)
        {
            var backup = new ModuleBackupService();
            string run = $"headless-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}";
            for (int i = 0; i < work.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var item = work[i].Plan;
                var module = item.Module;
                string destination = Path.Combine(backupRoot, run, $"module-{i + 1:D3}");
                var paths = backup.BuildUpdatePaths(backup.SelectOverwrittenPaths(item.InstalledPaths,
                    item.Transfer.Plans.SelectMany(group => group.MachineFiles), token), token);
                log($"[Backup] {Label(module)} -> {destination}");
                var result = await backup.BackupAsync(new(item.Lcu.LineName, module.Machine, module.Module,
                    module.IpAddress, module.Position, destination, paths,
                    $"/{Define.MC_PERIPHERAL_PATH}{Define.UPDATE_INFO_FILE}", LcuRoot + "/", Define.TXT_ENCODING),
                    backupGateway(item), token);
                if (result != ModuleBackupResult.Succeeded)
                    throw new HeadlessTransferException($"Backup failed: {Label(module)} ({result}).");
            }
        }

        foreach (var item in work)
        {
            token.ThrowIfCancellationRequested();
            string label = Label(item.Plan.Module);
            log($"[Transfer] {label}: staging {item.Files.Length} file(s). On failure or cancellation, staging is not cleared.");
            await stage(item.Plan, item.Files, token);
            await transfer(item.Plan, token);
            log($"[Transfer] {label}: completed.");
        }
    }

    internal static async Task ExecuteModuleAsync(HeadlessModulePlan plan, string dataFolder,
        MachineFtpCredentials credentials, bool inspection, IPostMcFileTransferGateway transferGateway,
        IModuleTransferInspectionGateway inspectionGateway, IUpdateCommonDeploymentGateway deploymentGateway,
        Func<CancellationToken, Task> clearStaging, Action<string> log, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var module = plan.Module;
        string label = Label(module);
        var temp = Directory.CreateTempSubdirectory("unit-transfer-");
        try
        {
            var service = new ModuleUpdateService();
            var sender = new PostMcFileTransferService();
            var inspector = new ModuleTransferInspectionService();
            var common = new UpdateCommonService();
            string[] lines = plan.InstalledInfLines.ToArray();
            var versions = plan.Transfer.Versions.ToLookup(version => version.Name, StringComparer.Ordinal);
            var updated = new Dictionary<string, ModuleUpdateVersion>(StringComparer.Ordinal);
            bool inspectionSucceeded = true;
            int completedFiles = 0;
            int currentGroup = 0;
            string TransferProgress() => $"[Transfer  {currentGroup}/{plan.Transfer.Plans.Count}]";
            var transfer = await service.ExecuteAsync(plan.Transfer.Plans, plan.Transfer.Versions, dataFolder, lines,
                (group, _) =>
                {
                    currentGroup++;
                    log($"{TransferProgress()} {label} / {group.GroupName}");
                    return Task.FromResult(true);
                },
                async (group, machineFiles, lcuFiles, ct) =>
                {
                    var result = await sender.SendAsync(new(module.IpAddress, module.Position, credentials.User,
                        credentials.Password, machineFiles, lcuFiles), transferGateway, ct);
                    if (!result.IsSuccess)
                        log($"{TransferProgress()} {label} / {group.GroupName}: {result.Outcome}");
                    return result.IsSuccess;
                },
                (_, _) => { },
                async (group, changes) =>
                {
                    completedFiles += group.MachineFiles.Count;
                    foreach (var change in changes)
                        if (change.IsUpdateCommonVersionChanged && change.Name is string name &&
                            versions[name].FirstOrDefault() is { } version)
                            updated.TryAdd(name, version);

                    if (!inspection)
                        return;
                    var result = await inspector.InspectAsync(new(group.MachineFiles, group.LcuFiles,
                        group.Units.Select(unit => new ModuleInspectionUnit(unit.Name, unit.Path, unit.FusePath)).ToArray(),
                        dataFolder, Directory.CreateDirectory(Path.Combine(temp.FullName, Guid.NewGuid().ToString("N"))).FullName),
                        new(module.Machine, module.IpAddress, module.Position), inspectionGateway, token);
                    if (!result.DownloadSucceeded)
                        log($"[Inspection] {label} / {group.GroupName}: download failed.");
                    foreach (var file in result.FileResults.Where(file => !file.IsMatch))
                        log($"[Inspection] {label} / {group.GroupName}: mismatch: {file.FilePath}");
                    inspectionSucceeded &= result.DownloadSucceeded && result.FileResults.All(file => file.IsMatch);
                }, token);

            // Reflect complete groups even if a subsequent group's transfer failed.
            lines = UpdateCommonService.SetTransferredFilePaths(lines, updated.Values.ToArray(), token);
            var expected = UpdateCommonService.CreateExpectedVersions(plan.InstalledVersions, updated.Values.ToArray());
            var deployment = await common.DeployIfNeededAsync(new(0, completedFiles,
                new(module.Machine, module.IpAddress, module.Position, Define.MC_PERIPHERAL_PATH, lines, temp.FullName,
                    Path.Combine(temp.FullName, "inf-check"), Define.UPDATE_INFO_FILE, Define.TXT_ENCODING, inspection, inspection),
                expected), deploymentGateway, token);
            if (deployment.WasDeployed && !deployment.UploadSucceeded)
                throw new HeadlessTransferException($"UpdateCommon.inf upload failed: {label}.");
            if (deployment.WasDeployed && inspection &&
                (!deployment.InspectionDownloadSucceeded || !UpdateCommonService.VersionsMatch(deployment.Inspection, expected)))
            {
                if (deployment.Inspection is { } result)
                {
                    if (result.ReadError != null)
                        log($"[Inspection] {label}: UpdateCommon.inf read failed: {result.ReadError}");
                    foreach (var entry in result.Entries.Where(entry => entry.Status == UpdateCommonVersionStatus.Mismatched))
                        log($"[Inspection] {label}: version mismatch: {entry.Section} (expected {entry.CurrentVersion}, actual {entry.Version}).");
                    foreach (string section in UpdateCommonService.MissingExpectedSections(result, expected))
                        log($"[Inspection] {label}: missing section: {section}");
                }
                throw new HeadlessTransferException($"UpdateCommon.inf inspection failed: {label}.");
            }
            if (!transfer.IsSuccess || !inspectionSucceeded)
                throw new HeadlessTransferException($"Transfer or file inspection failed: {label}. LCU staging retained.");

            token.ThrowIfCancellationRequested();
            await clearStaging(token);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static string Label(HeadlessModule module) => $"{module.Line} / {module.Machine} / {module.Module}";
}
