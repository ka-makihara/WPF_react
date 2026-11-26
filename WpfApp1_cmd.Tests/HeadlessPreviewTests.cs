using System.Text;
using WpfApp1_cmd.Services;
using Xunit;

namespace WpfApp1_cmd.Tests;

public sealed class HeadlessPreviewTests
{
    [Theory]
    [InlineData("n", "Y")]
    [InlineData("nO", " YeS ")]
    public async Task UnitStepPromptsAfterDisplayingGroupAndSkipsOnlyRejectedGroup(string no, string yes)
    {
        UpdateFileGroupResult[] groups =
            [new("First", [new("UnitA", "a.bin", null)]),
             new("Second", [new("UnitB", "b.bin", "fuser.bin")])];
        UnitVersionPreparedDefinition[] versions =
            [new("UnitA", true, 0, "a.bin", null, "1.0", "2.0", 0, "First"),
             new("UnitB", true, 0, "b.bin", "fuser.bin", "1.0", "2.0", 0, "Second")];
        var answers = new Queue<string>([no, "invalid", yes]);
        var output = new List<string>();
        var accepted = await HeadlessPreview.ShowPlanGroupsAsync("Module", groups, versions.ToLookup(unit => unit.Name), output.Add,
            (prompt, _) => { output.Add(prompt); return Task.FromResult<string?>(answers.Dequeue()); }, CancellationToken.None);
        Assert.Same(groups[1], Assert.Single(accepted));

        Assert.Equal(
            ["-------------------- [Step:unit  1/2] Module / First",
             "[First] UnitA 1.0 ==> 2.0",
             "Include this group in the plan? Y (Yes) / N (No) / Q (Quit)",
             "[Step:unit  1/2] Skipped: First",
             "-------------------- [Step:unit  2/2] Module / Second",
             "[Second] UnitB 1.0 ==> 2.0",
             "Include this group in the plan? Y (Yes) / N (No) / Q (Quit)",
             "Enter Y, N, or Q.",
             "Include this group in the plan? Y (Yes) / N (No) / Q (Quit)",
             "[Step:unit  2/2] Accepted: Second",
             "[Plan result] Module: 2 file(s) accepted",
             "  [Second]",
             "    [Second] UnitB 1.0 ==> 2.0"], output);
    }

    [Fact]
    public async Task UnitStepReportsAnEmptyPlanWhenAllGroupsAreSkipped()
    {
        UpdateFileGroupResult[] groups = [new("First", [new("UnitA", "a.bin", null)])];
        var output = new List<string>();
        var accepted = await HeadlessPreview.ShowPlanGroupsAsync("Module", groups,
            Array.Empty<UnitVersionPreparedDefinition>().ToLookup(unit => unit.Name), output.Add,
            (_, _) => Task.FromResult<string?>("N"), CancellationToken.None);

        Assert.Empty(accepted);
        Assert.Equal("[Plan result] Module: 0 file(s) accepted", output[^1]);
    }

    [Fact]
    public async Task UnitStepWaitsForASeparateAnswerToTheLastGroup()
    {
        UpdateFileGroupResult[] groups = Enumerable.Range(1, 36)
            .Select(i => new UpdateFileGroupResult($"Group{i}", [new($"Unit{i}", $"{i}.bin", null)]))
            .ToArray();
        var finalAnswer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new List<string>();
        int promptCount = 0;
        var review = HeadlessPreview.ShowPlanGroupsAsync("Module", groups,
            Array.Empty<UnitVersionPreparedDefinition>().ToLookup(unit => unit.Name), output.Add,
            (_, _) => ++promptCount == groups.Length ? finalAnswer.Task : Task.FromResult<string?>("Y"),
            CancellationToken.None);

        Assert.Equal(36, promptCount);
        Assert.False(review.IsCompleted);
        Assert.DoesNotContain(output, line => line.StartsWith("[Plan result]", StringComparison.Ordinal));
        finalAnswer.SetResult("N");

        var accepted = await review;
        Assert.Equal(35, accepted.Count);
        Assert.DoesNotContain(groups[^1], accepted);
        Assert.Contains("[Step:unit  36/36] Skipped: Group36", output);
    }

    [Theory]
    [InlineData(" YeS ", true)]
    [InlineData("nO", false)]
    [InlineData(null, false)]
    public async Task FinalConfirmationOnlyExecutesTheCompletedPlanAfterYes(string? answer, bool expected)
    {
        var module = new HeadlessModule("Line", "Machine", "Module", "Type", "address", 1);
        var plan = new HeadlessTransferPlan("Data",
            [new(new("Line", "LCU", 1), module, [], new([], []))]);
        var events = new List<string>();
        bool result = await HeadlessTransferStart.ExecuteAsync(plan, (approved, _) =>
        {
            Assert.Same(plan, approved);
            events.Add("execute");
            return Task.CompletedTask;
        }, _ => { }, (prompt, _) =>
        {
            Assert.StartsWith("Start transfer?", prompt);
            events.Add("confirm");
            return Task.FromResult(answer);
        }, CancellationToken.None);

        Assert.Equal(expected, result);
        Assert.Equal(expected ? ["confirm", "execute"] : new[] { "confirm" }, events);
    }

    [Theory]
    [InlineData("q")]
    [InlineData(" QUit ")]
    public async Task UnitStepQuitStopsBeforeRemainingGroups(string answer)
    {
        UpdateFileGroupResult[] groups =
            [new("First", [new("UnitA", "a.bin", null)]), new("Second", [new("UnitB", "b.bin", null)])];
        var output = new List<string>();
        await Assert.ThrowsAsync<HeadlessPreviewQuitException>(() => HeadlessPreview.ShowPlanGroupsAsync(
            "Module", groups, Array.Empty<UnitVersionPreparedDefinition>().ToLookup(unit => unit.Name), output.Add,
            (_, _) => Task.FromResult<string?>(answer), CancellationToken.None));

        Assert.DoesNotContain(output, line => line.Contains("Second") || line.StartsWith("[Plan result]"));
    }

    [Fact]
    public async Task UnitStepStopsOnEndOfInputInsteadOfAcceptingRemainingGroups()
    {
        UpdateFileGroupResult[] groups =
            [new("First", [new("UnitA", "a.bin", null)]), new("Second", [new("UnitB", "b.bin", null)])];
        var output = new List<string>();
        await Assert.ThrowsAsync<EndOfStreamException>(() => HeadlessPreview.ShowPlanGroupsAsync(
            "Module", groups, Array.Empty<UnitVersionPreparedDefinition>().ToLookup(unit => unit.Name), output.Add,
            (_, _) => Task.FromResult<string?>(null), CancellationToken.None));

        Assert.DoesNotContain(output, line => line.Contains("Second") || line.StartsWith("[Plan result]"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UngroupedUnitsAppearInPlanOnlyWhenIgnoreUnitIsEnabled(bool ignoreUnit)
    {
        var directory = Directory.CreateTempSubdirectory("unknown-plan-");
        try
        {
            string root = directory.FullName + Path.DirectorySeparatorChar;
            File.WriteAllText(Path.Combine(root, "unit.bin"), "payload");
            File.WriteAllText(Path.Combine(root, "blocked.bin"), "payload");
            var service = new UnitVersionListService();
            var result = service.Prepare(new(
                [new("Standalone", "2.0"), new("Blocked", "2.0"), new("MissingFile", "2.0")],
                [new("Standalone", "unit.bin", null, "0", "1.0"),
                 new("Blocked", "blocked.bin", null, "2", "1.0"),
                 new("MissingFile", "missing.bin", null, "0", "1.0")],
                [], [], "MachineA", root, false, true, false, false, true, 2,
                AllowMissingUpdateFile: true, IgnoreUnit: ignoreUnit));
            var units = service.Project(result, new Dictionary<string, string>()).ItemsToCreate;
            Assert.All(units, unit => Assert.Equal(ignoreUnit ? "Unknown" : "", unit.UnitGroup));

            var plan = UpdateFileListBuilder.Create([], units.Select(unit => new UpdateFileVersion(
                unit.Name, unit.IsSelected, unit.Path, unit.FuserPath, unit.UnitGroup)).ToArray(),
                [], root, includeUnknown: ignoreUnit);

            if (ignoreUnit)
            {
                var group = Assert.Single(plan);
                Assert.Equal("[Unknown] Standalone 1.0 ==> 2.0",
                    Assert.Single(HeadlessPreview.FormatPlanGroup(group,
                        units.ToLookup(unit => unit.Name, StringComparer.Ordinal))));
            }
            else
            {
                Assert.Empty(plan);
            }
        }
        finally
        {
            File.Delete(Path.Combine(directory.FullName, "unit.bin"));
            File.Delete(Path.Combine(directory.FullName, "blocked.bin"));
            directory.Delete();
        }
    }

    [Fact]
    public void PlanGroupShowsVersionsOncePerUnitAndMarksMissingVersions()
    {
        var group = new UpdateFileGroupResult("FM-65",
            [new("Palette", "first.rom", null), new("Palette", "second.rom", null),
             new("Palette_FPGA", "fpga.jam", null)]);
        UnitVersionPreparedDefinition[] versions =
            [new("Palette", true, 0, "first.rom", null, "1.02", "1.03", 0, "FM-65"),
             new("NotInPlan", true, 0, null, null, "1.00", "2.00", 0, "FM-65")];

        Assert.Equal(["[FM-65] Palette 1.02 ==> 1.03", "[FM-65] Palette_FPGA N/A ==> N/A"],
            HeadlessPreview.FormatPlanGroup(group, versions.ToLookup(unit => unit.Name, StringComparer.Ordinal)));
    }

    [Fact]
    public void CommandLineReplacesYamlAllAndPreservesRepeatedNames()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """
                line: [L1, L2]
                machine: all
                module: all
                dry-run: true
                step: machine
                """);
            var options = HeadlessOptions.Parse(["--params", path, "--module=M1", "--module", "M2", "--step"]);
            Assert.Equal(["L1", "L2"], options.Lines);
            Assert.Equal(["all"], options.Machines);
            Assert.Equal(["M1", "M2"], options.Modules);
            Assert.Equal("module", options.Get("step"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("--module=all", "--module=M1")]
    [InlineData("--line=all", "--module=M1")]
    [InlineData("--execute", "--module=M1")]
    public void RejectsBroadeningOrExecutingPreview(string first, string second)
    {
        Assert.Throws<HeadlessArgumentException>(() =>
            HeadlessOptions.Parse(["--dry-run", "--line=L1", "--machine=all", first, second]));
    }

    [Fact]
    public void ExecuteRequiresAnExplicitModeAndSupportsBackupAndInspection()
    {
        string[] targets = ["--line=L1", "--machine=all", "--module=all"];
        Assert.Throws<HeadlessArgumentException>(() => HeadlessOptions.Parse(targets));
        Assert.Throws<HeadlessArgumentException>(() => HeadlessOptions.Parse([.. targets, "--dry-run=false"]));
        var options = HeadlessOptions.Parse([.. targets, "--execute", "--backup=backups", "--inspection"]);
        Assert.True(options.Execute);
        Assert.Equal("backups", options.Get("backup"));
        Assert.Equal("true", options.Get("inspection"));
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, true, false)]
    [InlineData(false, false, false, true)]
    public async Task LiveModuleDeploysCompletedGroupsAndClearsOnlyOnSuccess(
        bool secondTransferFails, bool inspection, bool inspectionFails, bool deploymentFails)
    {
        var temp = Directory.CreateTempSubdirectory("headless-module-test-");
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            File.WriteAllText(Path.Combine(temp.FullName, "a.bin"), "payload");
            File.WriteAllText(Path.Combine(temp.FullName, "b.bin"), "payload");
            var module = new HeadlessModule("Line", "Machine", "Module", "Type", "127.0.0.1", 1);
            var transfer = new ModuleUpdateService().BuildTransferPreparation(
                [new("First", [new("A", Path.Combine(temp.FullName, "a.bin"), null)]),
                 new("Second", [new("B", Path.Combine(temp.FullName, "b.bin"), null)])],
                [new("A", "a.bin", null, "1", "2"), new("B", "b.bin", null, "1", "2")],
                temp.FullName, "/MCFiles");
            string[] installed = ["[A]", "Version=1", "Path=a.bin", "[B]", "Version=1", "Path=b.bin"];
            var plan = new HeadlessModulePlan(new("Line", "LCU", 1), module, installed, transfer);
            var gateways = new ModuleGateways(secondTransferFails, inspectionFails, deploymentFails);
            var output = new List<string>();
            Task Execute() => HeadlessTransfer.ExecuteModuleAsync(plan, temp.FullName, new("user", "pass"),
                inspection, gateways, gateways, gateways,
                _ => { gateways.Events.Add("clear"); return Task.CompletedTask; }, output.Add, CancellationToken.None);

            if (secondTransferFails || inspectionFails || deploymentFails)
                await Assert.ThrowsAsync<HeadlessTransferException>(Execute);
            else
                await Execute();

            string[] progress = ["[Transfer  1/2] Line / Machine / Module / First",
                "[Transfer  2/2] Line / Machine / Module / Second"];
            Assert.Equal(secondTransferFails
                    ? [.. progress, "[Transfer  2/2] Line / Machine / Module / Second: ConnectionFailed"]
                    : progress,
                output.Where(line => line.StartsWith("[Transfer  ", StringComparison.Ordinal)));

            string[] sent = ["a.bin", "b.bin"];
            Assert.Equal(sent, gateways.SentPaths);
            Assert.Contains("[A]\r\nVersion=2", gateways.Inf!);
            string secondVersion = secondTransferFails ? "1" : "2";
            Assert.Contains($"[B]\r\nVersion={secondVersion}", gateways.Inf!);
            Assert.Equal("Version=1", installed[1]);
            if (inspectionFails)
                Assert.Equal(["send", "inspect", "send", "inspect", "deploy", "inspect-inf"], gateways.Events);
            else if (inspection)
                Assert.Equal(["send", "inspect", "send", "inspect", "deploy", "inspect-inf", "clear"], gateways.Events);
            else if (secondTransferFails || deploymentFails)
                Assert.Equal(["send", "send", "deploy"], gateways.Events);
            else
                Assert.Equal(["send", "send", "deploy", "clear"], gateways.Events);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private sealed class ModuleGateways(bool secondTransferFails, bool inspectionFails, bool deploymentFails) :
        IPostMcFileTransferGateway, IModuleTransferInspectionGateway, IUpdateCommonDeploymentGateway
    {
        public List<string> SentPaths { get; } = [];
        public List<string> Events { get; } = [];
        public string? Inf { get; private set; }

        public Task<string> SendAsync(PostMcFileTransferRequest request, CancellationToken token)
        {
            Events.Add("send");
            SentPaths.AddRange(request.MachineFiles.Select(path => path.TrimStart('\\', '/')));
            return Task.FromResult(secondTransferFails && SentPaths.Count == 2 ? "Internal Server Error" :
                """{"ftp":{"data":[{"errorCode":"","errorMessage":""}]}}""");
        }

        public Task<bool> DownloadFilesAsync(string machineName, string ipAddress, int position,
            IReadOnlyList<string> machineFiles, IReadOnlyList<string> lcuFiles, string targetDirectory,
            CancellationToken token)
        {
            Events.Add("inspect");
            foreach (string file in machineFiles)
                File.WriteAllText(Path.Combine(targetDirectory, file.TrimStart('\\', '/')),
                    inspectionFails ? "damaged" : "payload");
            return Task.FromResult(true);
        }

        public Task<bool> UploadAsync(string machineName, string ipAddress, int position, string machineRelativePath,
            string lcuRelativePath, string localDirectory, CancellationToken token)
        {
            Events.Add("deploy");
            Inf = File.ReadAllText(Path.Combine(localDirectory, lcuRelativePath));
            return Task.FromResult(!deploymentFails);
        }

        public Task<bool> DownloadAsync(string machineName, string ipAddress, int position, string machineRelativePath,
            string lcuRelativePath, string localDirectory, CancellationToken token)
        {
            Events.Add("inspect-inf");
            string path = Path.Combine(localDirectory, machineRelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, Inf);
            return Task.FromResult(true);
        }
    }

    [Fact]
    public void ResolvesSameNameUnderDifferentParents()
    {
        var options = HeadlessOptions.Parse(
            ["--dry-run", "--line=L1", "--line=L2", "--machine=all", "--module=M1"]);
        var result = HeadlessPreview.SelectModules(
            [("L1", Tree("A", "M1", "M2")), ("L2", Tree("B", "M1"))], options);
        Assert.Equal([("L1", "A", "M1"), ("L2", "B", "M1")],
            result.Select(module => (module.Line, module.Machine, module.Module)));
    }

    [Theory]
    [InlineData("M2", "No match")]
    [InlineData("M1", "Ambiguous")]
    public void RejectsMissingOrAmbiguousModule(string module, string expectedMessage)
    {
        var options = HeadlessOptions.Parse(["--dry-run", "--line=L1", "--machine=all", $"--module={module}"]);
        var exception = Assert.Throws<HeadlessTargetException>(() =>
            HeadlessPreview.SelectModules([("L1", Tree("A", "M1", "M1"))], options));
        Assert.Contains(expectedMessage, exception.Message);
    }

    private static LcuLineTreePlan Tree(string name, params string[] modules) => new(
        [], [new(name, null, null, true, true,
            [new(1, 0, null, 0, null,
                modules.Select((module, index) => new LcuModuleTreePlan(index, index, module, null, true)).ToArray())])]);
}
