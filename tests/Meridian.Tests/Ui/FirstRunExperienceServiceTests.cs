using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Core.Config;
using Meridian.Storage.Operations;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Ui.Shared.Services;
using Meridian.Testing;
using Meridian.Tests.TestHelpers;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed class FirstRunExperienceServiceTests
{
    [Fact]
    public async Task PendingDirectoryChange_UsesTheActiveStoreEvenOnFirstResolution()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(PendingDirectoryChange_UsesTheActiveStoreEvenOnFirstResolution));
        var config = new ConfigStore(Path.Combine(artifacts.RootPath, "appsettings.json"));
        await config.SaveAsync(new AppConfig(DataRoot: artifacts.RootPath));
        await new FirstRunExperienceService(config).CompleteAsync("local-admin", new CompleteFirstRunRequestDto(
            "monitor-investments", "personal-portfolio", "sample", true));

        await config.SaveAsync(new AppConfig(DataRoot: Path.Combine(artifacts.RootPath, "next")));
        var current = new FirstRunExperienceService(config, effectiveDataRoot: () => artifacts.RootPath);
        (await current.GetAsync("local-admin")).IsComplete.Should().BeTrue();
        (await new FirstRunExperienceService(config).GetAsync("local-admin")).IsComplete.Should().BeFalse();
    }

    [Fact]
    public async Task CompleteAsync_WithoutDeskProvisioner_CreatesPreviewWithoutImportEvidence()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(CompleteAsync_WithoutDeskProvisioner_CreatesPreviewWithoutImportEvidence));
        var configPath = Path.Combine(artifacts.RootPath, "appsettings.json");
        var config = new ConfigStore(configPath);
        await config.SaveAsync(new AppConfig(DataRoot: artifacts.RootPath));
        var service = new FirstRunExperienceService(config);

        var result = await service.CompleteAsync("local-admin", new CompleteFirstRunRequestDto(
            "monitor-investments", "personal-portfolio", "sample", true));

        result.IsComplete.Should().BeTrue();
        result.Workspace.IsSample.Should().BeTrue();
        result.Workspace.Badge.Should().Contain("SAMPLE");
        result.Outcomes.Single(item => item.Key == "workspace-opened").IsComplete.Should().BeTrue();
        result.Outcomes.Single(item => item.Key == "data-imported").IsComplete.Should().BeFalse();
        File.Exists(Path.Combine(artifacts.RootPath, "workspaces", "local-admin", "sample-pack.json")).Should().BeTrue();
    }

    [Fact]
    public async Task GetAsync_SampleMode_ExposesPopulatedSampleWorkspace()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(GetAsync_SampleMode_ExposesPopulatedSampleWorkspace));
        var config = new ConfigStore(Path.Combine(artifacts.RootPath, "appsettings.json"));
        await config.SaveAsync(new AppConfig(DataRoot: artifacts.RootPath));
        var service = new FirstRunExperienceService(config);

        await service.CompleteAsync("local-admin", new CompleteFirstRunRequestDto(
            "monitor-investments", "personal-portfolio", "sample", true));
        var status = await service.GetAsync("local-admin");

        status.SampleWorkspace.Should().NotBeNull();
        status.SampleWorkspace!.Holdings.Should().NotBeEmpty();
        status.SampleWorkspace.ReconciliationBreaks.Should().HaveCount(DemoTenantBlueprint.BreakDefinitions.Count);
        status.SampleWorkspace.PortfolioValue.Should().BeGreaterThan(DemoTenantBlueprint.Cash);
        status.SampleWorkspace.Highlights.Should().BeEmpty();
    }

    [Fact]
    public async Task GetAsync_SampleMode_WhenProvisioningLoadsNothing_OmitsDeskHighlights()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(GetAsync_SampleMode_WhenProvisioningLoadsNothing_OmitsDeskHighlights));
        var config = new ConfigStore(Path.Combine(artifacts.RootPath, "appsettings.json"));
        await config.SaveAsync(new AppConfig(DataRoot: artifacts.RootPath));
        // A provisioner with no stores loads nothing into the desks, so the Ready screen must not
        // advertise loaded desks the user would then find empty.
        var service = new FirstRunExperienceService(config, new DemoTenantProvisioner());

        await service.CompleteAsync("local-admin", new CompleteFirstRunRequestDto(
            "monitor-investments", "personal-portfolio", "sample", true));
        var status = await service.GetAsync("local-admin");

        status.SampleWorkspace.Should().NotBeNull();
        status.SampleWorkspace!.Highlights.Should().BeEmpty();
        // The illustrative sample portfolio preview is still shown.
        status.SampleWorkspace.Holdings.Should().NotBeEmpty();
    }

    [Fact]
    public async Task CompleteAsync_SampleMode_WhenProvisioningLoadsNothing_PersistsNoDeskHighlights()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(CompleteAsync_SampleMode_WhenProvisioningLoadsNothing_PersistsNoDeskHighlights));
        var config = new ConfigStore(Path.Combine(artifacts.RootPath, "appsettings.json"));
        await config.SaveAsync(new AppConfig(DataRoot: artifacts.RootPath));
        // During a demo-store outage, the durable sample artifact must agree with the Ready screen
        // and must not advertise desks that remain empty.
        var service = new FirstRunExperienceService(config, new DemoTenantProvisioner());

        await service.CompleteAsync("local-admin", new CompleteFirstRunRequestDto(
            "monitor-investments", "personal-portfolio", "sample", true));

        var packPath = Path.Combine(artifacts.RootPath, "workspaces", "local-admin", "sample-pack.json");
        using var pack = JsonDocument.Parse(await File.ReadAllTextAsync(packPath));

        pack.RootElement.GetProperty("workspace").GetProperty("highlights").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task GetAsync_NonSampleMode_OmitsSampleWorkspace()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(GetAsync_NonSampleMode_OmitsSampleWorkspace));
        var config = new ConfigStore(Path.Combine(artifacts.RootPath, "appsettings.json"));
        await config.SaveAsync(new AppConfig(DataRoot: artifacts.RootPath));
        var service = new FirstRunExperienceService(config);

        await service.CompleteAsync("local-admin", new CompleteFirstRunRequestDto(
            "reconcile-accounts", "accounting-reconciliation", "skip", false));
        var status = await service.GetAsync("local-admin");

        status.Workspace.IsSample.Should().BeFalse();
        status.SampleWorkspace.Should().BeNull();
    }

    [Fact]
    public async Task CompleteAsync_SampleMode_WithProvisioner_SeedsRealDeskStores()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(CompleteAsync_SampleMode_WithProvisioner_SeedsRealDeskStores));
        var config = new ConfigStore(Path.Combine(artifacts.RootPath, "appsettings.json"));
        await config.SaveAsync(new AppConfig(DataRoot: artifacts.RootPath));

        var breaks = new FileReconciliationBreakQueueRepository(
            Path.Combine(artifacts.RootPath, "workstation"),
            NullLogger<FileReconciliationBreakQueueRepository>.Instance);
        var strategyStore = new StrategyRunStore(new FileOperationalCaseHistoryStore(Path.Combine(artifacts.RootPath, "ops")));
        var provisioner = new DemoTenantProvisioner(breaks, strategyStore, NullLogger<DemoTenantProvisioner>.Instance);
        var service = new FirstRunExperienceService(config, provisioner);

        await service.CompleteAsync("local-admin", new CompleteFirstRunRequestDto(
            "monitor-investments", "personal-portfolio", "sample", true));

        var status = await new FirstRunExperienceService(config, provisioner).GetAsync("local-admin");
        status.Outcomes.Single(item => item.Key == "data-imported").IsComplete.Should().BeTrue();
        status.SampleWorkspace!.Highlights.Select(item => item.Route).Should().BeEquivalentTo(
            new[] { DemoTenantBlueprint.ReconciliationRoute, DemoTenantBlueprint.StrategyRoute });
        (await breaks.GetAllAsync()).Should().HaveCount(DemoTenantBlueprint.BreakDefinitions.Count);
        (await strategyStore.GetRunByIdAsync(DemoTenantBlueprint.StrategyRunId)).Should().NotBeNull();
    }

    [Fact]
    public async Task CompleteAsync_NonSampleMode_DoesNotProvisionDeskStores()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(CompleteAsync_NonSampleMode_DoesNotProvisionDeskStores));
        var config = new ConfigStore(Path.Combine(artifacts.RootPath, "appsettings.json"));
        await config.SaveAsync(new AppConfig(DataRoot: artifacts.RootPath));

        var breaks = new FileReconciliationBreakQueueRepository(
            Path.Combine(artifacts.RootPath, "workstation"),
            NullLogger<FileReconciliationBreakQueueRepository>.Instance);
        var strategyStore = new StrategyRunStore(new FileOperationalCaseHistoryStore(Path.Combine(artifacts.RootPath, "ops")));
        var provisioner = new DemoTenantProvisioner(breaks, strategyStore, NullLogger<DemoTenantProvisioner>.Instance);
        var service = new FirstRunExperienceService(config, provisioner);

        await service.CompleteAsync("local-admin", new CompleteFirstRunRequestDto(
            "reconcile-accounts", "accounting-reconciliation", "skip", false));

        (await breaks.GetAllAsync()).Should().BeEmpty();
        (await strategyStore.GetRunByIdAsync(DemoTenantBlueprint.StrategyRunId)).Should().BeNull();
    }

    [Fact]
    public async Task GetAsync_ProviderDataChoice_LeadsWithProviderSetup()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(GetAsync_ProviderDataChoice_LeadsWithProviderSetup));
        var config = new ConfigStore(Path.Combine(artifacts.RootPath, "appsettings.json"));
        await config.SaveAsync(new AppConfig(DataRoot: artifacts.RootPath));
        var service = new FirstRunExperienceService(config);

        // Setup tells a "Connect a provider" user that Meridian guides the next step, so the Ready
        // screen must lead with provider setup rather than with a desk that has no data yet.
        await service.CompleteAsync("local-admin", new CompleteFirstRunRequestDto(
            "collect-market-data", "market-data", "provider", false));
        var status = await service.GetAsync("local-admin");

        status.DataChoice.Should().Be("provider");
        status.RecommendedActions[0].Route.Should().Be("/settings/providers");
        status.RecommendedActions.Should().Contain(action => action.Route == "/data");
    }

    [Fact]
    public async Task GetAsync_UploadDataChoice_LeadsWithStatementImport()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(GetAsync_UploadDataChoice_LeadsWithStatementImport));
        var config = new ConfigStore(Path.Combine(artifacts.RootPath, "appsettings.json"));
        await config.SaveAsync(new AppConfig(DataRoot: artifacts.RootPath));
        var service = new FirstRunExperienceService(config);

        await service.CompleteAsync("local-admin", new CompleteFirstRunRequestDto(
            "monitor-investments", "personal-portfolio", "upload", false));
        var status = await service.GetAsync("local-admin");

        status.DataChoice.Should().Be("upload");
        status.RecommendedActions[0].Route.Should().Be("/accounting/statement-import");
        status.RecommendedActions[0].Label.Should().Contain("Import");
    }

    [Fact]
    public async Task GetAsync_SkipDataChoice_LeadsWithTheChosenDesk()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(GetAsync_SkipDataChoice_LeadsWithTheChosenDesk));
        var config = new ConfigStore(Path.Combine(artifacts.RootPath, "appsettings.json"));
        await config.SaveAsync(new AppConfig(DataRoot: artifacts.RootPath));
        var service = new FirstRunExperienceService(config);

        await service.CompleteAsync("local-admin", new CompleteFirstRunRequestDto(
            "research-strategies", "strategy-research", "skip", false));
        var status = await service.GetAsync("local-admin");

        status.RecommendedActions[0].Route.Should().Be("/strategy");
        status.RecommendedActions.Should().Contain(action => action.Route == "/accounting/statement-import");
    }

    [Fact]
    public async Task GetAsync_SampleDataChoice_KeepsDeskFirstAndPointsAtTheSampleStatement()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(GetAsync_SampleDataChoice_KeepsDeskFirstAndPointsAtTheSampleStatement));
        var config = new ConfigStore(Path.Combine(artifacts.RootPath, "appsettings.json"));
        await config.SaveAsync(new AppConfig(DataRoot: artifacts.RootPath));
        var service = new FirstRunExperienceService(config);

        // Sample workspaces are already populated, so the desk stays the lead action.
        await service.CompleteAsync("local-admin", new CompleteFirstRunRequestDto(
            "monitor-investments", "personal-portfolio", "sample", true));
        var status = await service.GetAsync("local-admin");

        status.RecommendedActions[0].Route.Should().Be("/portfolio");
        status.RecommendedActions[1].Label.Should().Be("Review the sample statement");
    }

    [Fact]
    public async Task CompleteAsync_OnlyReportStoreAvailable_RecordsImportAndLeavesUnseededDesksUnavailable()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(CompleteAsync_OnlyReportStoreAvailable_RecordsImportAndLeavesUnseededDesksUnavailable));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var config = new ConfigStore(Path.Combine(artifacts.RootPath, "appsettings.json"));
        await config.SaveAsync(new AppConfig(DataRoot: artifacts.RootPath));
        var reports = new FileGovernanceReportPackRepository(artifacts.RootPath, NullLogger<FileGovernanceReportPackRepository>.Instance);
        var service = new FirstRunExperienceService(config, new DemoTenantProvisioner(reportPacks: reports));

        var status = await service.CompleteAsync("operator", new("operate-fund", "fund-operations", "sample", true), timeout.Token);

        status.Outcomes.Single(item => item.Key == "data-imported").IsComplete.Should().BeTrue();
        status.SampleWorkspace!.Highlights.Should().BeEmpty();
        (await reports.GetAsync(DemoTenantBlueprint.ReportPackId, timeout.Token)).Should().NotBeNull();
    }

    [Fact]
    public async Task CompleteAsync_StoreFailureWithSensitiveMessage_RetainsSafeReceiptAndLog()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(CompleteAsync_StoreFailureWithSensitiveMessage_RetainsSafeReceiptAndLog));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        const string syntheticSecret = "fixture-provider-token-123";
        var config = new ConfigStore(Path.Combine(artifacts.RootPath, "appsettings.json"));
        await config.SaveAsync(new AppConfig(DataRoot: artifacts.RootPath));
        var reports = Substitute.For<IGovernanceReportPackRepository>();
        reports.GetAsync(DemoTenantBlueprint.ReportPackId, Arg.Any<CancellationToken>())
            .ThrowsAsync(new IOException(syntheticSecret));
        var logger = new RecordingLogger<DemoTenantProvisioner>();
        var service = new FirstRunExperienceService(config, new DemoTenantProvisioner(reportPacks: reports, logger: logger));

        var status = await service.CompleteAsync("operator", new("operate-fund", "fund-operations", "sample", true), timeout.Token);

        status.Outcomes.Single(item => item.Key == "data-imported").IsComplete.Should().BeFalse();
        var receipt = await File.ReadAllTextAsync(Path.Combine(artifacts.RootPath, "workspaces", "operator", "sample-pack.json"), timeout.Token);
        receipt.Should().Contain("Sample report pack could not be seeded.").And.NotContain(syntheticSecret);
        logger.Entries.Should().ContainSingle().Which.Exception.Should().BeNull();
        logger.Entries.Single().Message.Should().NotContain(syntheticSecret);
    }

    [Fact]
    public async Task CompleteAsync_SamplePackCannotBeWritten_PreservesEarlierWorkspaceAndAllowsRetry()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(CompleteAsync_SamplePackCannotBeWritten_PreservesEarlierWorkspaceAndAllowsRetry));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var config = new ConfigStore(Path.Combine(artifacts.RootPath, "appsettings.json"));
        await config.SaveAsync(new AppConfig(DataRoot: artifacts.RootPath));
        var service = new FirstRunExperienceService(config);
        await service.CompleteAsync("operator", new("collect-market-data", "market-data", "skip", false), timeout.Token);
        var packPath = Path.Combine(artifacts.RootPath, "workspaces", "operator", "sample-pack.json");
        Directory.CreateDirectory(packPath);
        var sample = new CompleteFirstRunRequestDto("research-strategies", "strategy-research", "sample", true);

        var failure = await Record.ExceptionAsync(() => service.CompleteAsync("operator", sample, timeout.Token));

        (failure is IOException or UnauthorizedAccessException).Should().BeTrue();
        var resumed = new FirstRunExperienceService(config);
        var previous = await resumed.GetAsync("operator", timeout.Token);
        previous.StarterKitId.Should().Be("market-data");
        previous.Workspace.IsSample.Should().BeFalse();
        Directory.Delete(packPath);
        var retried = await resumed.CompleteAsync("operator", sample, timeout.Token);
        retried.Workspace.IsSample.Should().BeTrue();
        File.Exists(packPath).Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetAsync_LegacySampleWithoutProvisioningEvidence_PreservesFileAndOmitsDeskHighlights(bool hasLegacyFlags)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(GetAsync_LegacySampleWithoutProvisioningEvidence_PreservesFileAndOmitsDeskHighlights));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var config = new ConfigStore(Path.Combine(artifacts.RootPath, "appsettings.json"));
        await config.SaveAsync(new AppConfig(DataRoot: artifacts.RootPath));
        var service = new FirstRunExperienceService(config);
        await service.CompleteAsync("operator", new("research-strategies", "strategy-research", "sample", true), timeout.Token);
        var path = Path.Combine(artifacts.RootPath, "workspaces", "operator", "first-run.json");
        var legacy = JsonNode.Parse(await File.ReadAllTextAsync(path, timeout.Token))!.AsObject();
        legacy.Remove("hasProvisioningEvidence");
        if (hasLegacyFlags)
        {
            legacy["reconciliationLoaded"] = true;
            legacy["strategyLoaded"] = true;
        }
        else
        {
            legacy.Remove("reconciliationLoaded");
            legacy.Remove("strategyLoaded");
        }
        var original = legacy.ToJsonString();
        await File.WriteAllTextAsync(path, original, timeout.Token);

        var restored = await new FirstRunExperienceService(config).GetAsync("operator", timeout.Token);

        restored.IsComplete.Should().BeTrue();
        restored.SampleWorkspace!.Highlights.Should().BeEmpty();
        (await File.ReadAllTextAsync(path, timeout.Token)).Should().Be(original);
    }

    [Fact]
    public async Task CompleteAsync_RetryAfterConcurrentWorkflowsAndRestart_PreservesOutcomeEvidence()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(CompleteAsync_RetryAfterConcurrentWorkflowsAndRestart_PreservesOutcomeEvidence));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var config = new ConfigStore(Path.Combine(artifacts.RootPath, "appsettings.json"));
        await config.SaveAsync(new AppConfig(DataRoot: artifacts.RootPath));
        var service = new FirstRunExperienceService(config);
        var setup = new CompleteFirstRunRequestDto("monitor-investments", "personal-portfolio", "skip", false);
        var initial = await service.CompleteAsync("operator", setup, timeout.Token);
        var outcomes = new[] { "validation-resolved", "report-run", "result-saved" };

        var responses = await Task.WhenAll(outcomes.Select(key => service.CompleteOutcomeAsync("operator", key, timeout.Token)));
        var resumed = new FirstRunExperienceService(config);
        await resumed.CompleteOutcomeAsync("operator", "report-run", timeout.Token);
        var retried = await resumed.CompleteAsync("operator", setup, timeout.Token);

        retried.Outcomes.Single(item => item.Key == "workspace-opened").Should()
            .Be(initial.Outcomes.Single(item => item.Key == "workspace-opened"));
        foreach (var (key, response) in outcomes.Zip(responses))
        {
            var firstCompletion = response.Outcomes.Single(item => item.Key == key);
            firstCompletion.IsComplete.Should().BeTrue();
            retried.Outcomes.Single(item => item.Key == key).Should().Be(firstCompletion);
        }
        retried.Outcomes.Single(item => item.Key == "data-imported").IsComplete.Should().BeFalse();
    }

    [Theory]
    [InlineData("broker", "/settings/providers", "Connect a broker")]
    [InlineData("market-data", "/settings/providers/data/setup", "Connect market data")]
    public async Task GetAsync_ConnectionChoice_LeadsWithTheMatchingSetup(string choice, string route, string label)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(GetAsync_ConnectionChoice_LeadsWithTheMatchingSetup));
        var service = await CreateServiceAsync(artifacts.RootPath);

        await service.CompleteAsync("operator", new("monitor-investments", "personal-portfolio", choice, false));
        var status = await service.GetAsync("operator");

        status.DataChoice.Should().Be(choice);
        status.RecommendedActions[0].Route.Should().Be(route);
        status.RecommendedActions[0].Label.Should().Be(label);
    }

    [Fact]
    public async Task FirstSync_CannotBeReportedByACaller_AndKeepsTheFirstEvidenceTime()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(FirstSync_CannotBeReportedByACaller_AndKeepsTheFirstEvidenceTime));
        var service = await CreateServiceAsync(artifacts.RootPath);
        var status = await service.CompleteAsync("operator", new("monitor-investments", "personal-portfolio", "broker", false));
        FirstRunExperienceService.AwaitsFirstSync(status).Should().BeTrue();

        var click = () => service.CompleteOutcomeAsync("operator", "First-Sync");
        await click.Should().ThrowAsync<ArgumentException>().WithMessage("*only when a sync finishes*");
        FirstRunExperienceService.AwaitsFirstSync(await service.GetAsync("operator")).Should().BeTrue();

        var syncedAt = new DateTimeOffset(2026, 12, 20, 14, 0, 0, TimeSpan.Zero);
        await service.RecordFirstSyncAsync("operator", syncedAt);
        var recorded = await service.RecordFirstSyncAsync("operator", syncedAt.AddDays(1));

        FirstRunExperienceService.AwaitsFirstSync(recorded).Should().BeFalse();
        recorded.Outcomes.Single(item => item.Key == "first-sync").CompletedAtUtc.Should().Be(syncedAt);
    }

    [Fact]
    public async Task FirstSync_ChecklistFinishedBeforeTheStepExisted_StaysFinished()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(FirstSync_ChecklistFinishedBeforeTheStepExisted_StaysFinished));
        var service = await CreateServiceAsync(artifacts.RootPath);
        var setup = new CompleteFirstRunRequestDto("monitor-investments", "personal-portfolio", "skip", false);
        await service.CompleteAsync("operator", setup);
        await FinishOtherOutcomesAsync(service);
        await RemoveFirstSyncMarkerAsync(artifacts.RootPath);

        var finished = await service.GetAsync("operator");
        finished.Outcomes.Should().HaveCount(5).And.OnlyContain(item => item.IsComplete);
        FirstRunExperienceService.AwaitsFirstSync(finished).Should().BeFalse();

        // Reviewing setup choices does not reopen it either.
        (await service.CompleteAsync("operator", setup)).Outcomes.Should().HaveCount(5).And.OnlyContain(item => item.IsComplete);
    }

    [Fact]
    public async Task FirstSync_UnfinishedOlderChecklist_KeepsTheStepUntilASyncIsRecorded()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(FirstSync_UnfinishedOlderChecklist_KeepsTheStepUntilASyncIsRecorded));
        var service = await CreateServiceAsync(artifacts.RootPath);
        await service.CompleteAsync("operator", new("monitor-investments", "personal-portfolio", "skip", false));
        await RemoveFirstSyncMarkerAsync(artifacts.RootPath);

        await FinishOtherOutcomesAsync(service);

        var status = await service.GetAsync("operator");
        status.Outcomes.Where(item => !item.IsComplete).Select(item => item.Key).Should().Equal("first-sync");
    }

    [Fact]
    public async Task FirstSync_SampleWorkspace_NeitherOffersNorAwaitsTheStep()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(FirstSync_SampleWorkspace_NeitherOffersNorAwaitsTheStep));
        var service = await CreateServiceAsync(artifacts.RootPath);

        var status = await service.CompleteAsync("operator", new("monitor-investments", "personal-portfolio", "sample", true));

        status.Outcomes.Should().NotContain(item => item.Key == "first-sync");
        FirstRunExperienceService.AwaitsFirstSync(status).Should().BeFalse();
    }

    private static async Task<FirstRunExperienceService> CreateServiceAsync(string root)
    {
        var config = new ConfigStore(Path.Combine(root, "appsettings.json"));
        await config.SaveAsync(new AppConfig(DataRoot: root));
        return new FirstRunExperienceService(config);
    }

    private static async Task FinishOtherOutcomesAsync(FirstRunExperienceService service)
    {
        foreach (var key in new[] { "data-imported", "validation-resolved", "report-run", "result-saved" })
            await service.CompleteOutcomeAsync("operator", key);
    }

    private static async Task RemoveFirstSyncMarkerAsync(string root)
    {
        var path = Path.Combine(root, "workspaces", "operator", "first-run.json");
        var saved = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        saved.Remove("tracksFirstSync").Should().BeTrue();
        await File.WriteAllTextAsync(path, saved.ToJsonString());
    }

    [Fact]
    public async Task CompleteOutcomeAsync_RejectsUnknownOutcome()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(CompleteOutcomeAsync_RejectsUnknownOutcome));
        var config = new ConfigStore(Path.Combine(artifacts.RootPath, "appsettings.json"));
        await config.SaveAsync(new AppConfig(DataRoot: artifacts.RootPath));
        var service = new FirstRunExperienceService(config);

        var act = () => service.CompleteOutcomeAsync("operator", "visited-a-page");

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*Unknown activation outcome*");
    }
}
