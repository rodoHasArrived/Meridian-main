using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Composition;
using Meridian.Application.Composition.Startup;
using Meridian.Contracts.Lifecycle;
using Meridian.Contracts.Workstation;
using Meridian.Core.Config;
using Meridian.Execution.Sdk;
using Meridian.Identity.Auth;
using Meridian.Testing;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Meridian.Application.Setup;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// Setup Assistant readiness: capability states come only from host evidence, progress is
/// personal and secret-free, and nothing in setup changes databases or trading authority.
/// </summary>
public sealed class SetupAssistantTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    // ── Planner: pure evidence → readiness ─────────────────────────────────────────────

    [Fact]
    public void FreshMinimalInstall_LocalCapabilitiesReady_DatabaseCapabilitiesNameMissingConnections()
    {
        var plan = SetupAssistantPlanner.Build(MinimalEvidence(), SetupAssistantProgress.Empty with { ProfileId = "minimal-offline" }, Now);

        Capability(plan, "local-workspace").Status.Should().Be(SetupCapabilityStatus.Ready);
        var marketData = Capability(plan, "market-data-collection");
        marketData.Status.Should().Be(SetupCapabilityStatus.Ready);
        marketData.UsesSyntheticData.Should().BeTrue("synthetic demonstration data must stay labelled");
        marketData.Limitations.Should().Contain(item => item.Contains("synthetic", StringComparison.OrdinalIgnoreCase));
        marketData.FirstUseRoute.Should().Be("/data");

        // Every host refuses a backtest whose instruments Security Master does not know, so the
        // database-free goal must not promise one.
        var research = Capability(plan, "historical-research");
        research.IsSelected.Should().BeFalse();
        research.Status.Should().Be(SetupCapabilityStatus.ConfigurationIncomplete);
        research.StatusDetail.Should().Contain("Security Master database connection");
        research.FirstUseRoute.Should().BeNull();

        var accounting = Capability(plan, "investment-accounting");
        accounting.Status.Should().Be(SetupCapabilityStatus.NotConfigured);
        accounting.StatusDetail.Should().Contain("Ledger database connection");
        accounting.FirstUseRoute.Should().BeNull("an unavailable capability must not offer a first-use link");
        Prerequisite(plan, "persistence-ledger").Remediation!.ConfigurationKeys.Should().Contain("MERIDIAN_DATABASE_URL");

        // Optional database capabilities are not part of the minimal plan, so they do not block it.
        plan.Plan.Should().BeEmpty();
        plan.Capabilities.Where(item => item.Status == SetupCapabilityStatus.Ready)
            .Select(item => item.Id)
            .Should().NotContain(["historical-research", "investment-accounting", "portfolio-records", "governed-reporting", "security-master", "live-execution"]);
    }

    [Fact]
    public void DatabaseConfiguredButSchemaNotAttested_ReportsConnectionAndSchemaSeparately()
    {
        var evidence = MinimalEvidence() with
        {
            PersistenceConfiguredDomains = ["ledger", "fund-structure", "fund-accounts", "security-master"],
            Schemas = new SetupSchemaEvidence(LedgerReady: false, FundAccountsReady: true, FundStructureReady: true)
        };

        var plan = SetupAssistantPlanner.Build(evidence, SetupAssistantProgress.Empty with { ProfileId = "accounting-reconciliation" }, Now);

        Prerequisite(plan, "persistence-ledger").Status.Should().Be(SetupPrerequisiteStatus.Satisfied);
        var schema = Prerequisite(plan, "schema-ledger");
        schema.Status.Should().Be(SetupPrerequisiteStatus.Invalid);
        schema.Remediation!.Summary.Should().Contain("setup does not run them");
        Capability(plan, "investment-accounting").Status.Should().Be(SetupCapabilityStatus.ConfigurationInvalid);
        Capability(plan, "portfolio-records").Status.Should().Be(SetupCapabilityStatus.Ready);
        plan.Plan.Select(step => step.PrerequisiteId).Should().Contain("schema-ledger");
    }

    [Fact]
    public void SecurityMaster_RequiresItsOwnStartupEvidenceAndIgnoresItOffline()
    {
        var schemas = new SetupSchemaEvidence(true, true, true, true, true, true, true)
        {
            SecurityMasterSchemaReady = true,
            SecurityMasterTermsVerified = true
        };
        var selected = SetupAssistantProgress.Empty with { AdditionalCapabilityIds = ["security-master"] };
        var host = MinimalEvidence() with { PersistenceConfiguredDomains = ["security-master"], Schemas = schemas };
        SetupAssistantPlanDto Plan(SetupAssistantEvidence evidence) => SetupAssistantPlanner.Build(evidence, selected, Now);

        var missing = Plan(host with { PersistenceConfiguredDomains = [] });
        Capability(missing, "security-master").Status.Should().Be(SetupCapabilityStatus.NotConfigured);
        missing.Plan.Select(step => step.PrerequisiteId).Should().Contain("persistence-security-master").And.NotContain("schema-security-master");

        var offline = Plan(host with { EvaluatedBy = SetupAssistantPlanner.OfflineEvaluator });
        Capability(offline, "security-master").Status.Should().Be(SetupCapabilityStatus.Unverified);
        Prerequisite(offline, "persistence-security-master").Status.Should().Be(SetupPrerequisiteStatus.Satisfied);
        Prerequisite(offline, "schema-security-master").Detail.Should().Contain("does not connect");

        var pending = Plan(host with { LifecycleChecks = WithCheck(host.LifecycleChecks!, "postgresql", LifecycleCheckStatus.Pending, "Starting") });
        Prerequisite(pending, "schema-security-master").Status.Should().Be(SetupPrerequisiteStatus.Pending);
        Capability(Plan(host with { Schemas = null }), "security-master").Status.Should().Be(SetupCapabilityStatus.Unverified);
        var failed = Plan(host with { Schemas = schemas with { SecurityMasterSchemaReady = false } });
        Capability(failed, "security-master").Status.Should().Be(SetupCapabilityStatus.ConfigurationInvalid);
        var migrated = Plan(host with { Schemas = schemas with { SecurityMasterTermsVerified = false } });
        Capability(migrated, "security-master").Status.Should().Be(SetupCapabilityStatus.Unverified);
        Prerequisite(migrated, "schema-security-master").Remediation!.DocumentationPath
            .Should().Be(SetupAssistantPlanner.SecurityMasterActivationDocumentation);
        Capability(Plan(host), "security-master").Status.Should().Be(SetupCapabilityStatus.Ready);
    }

    [Fact]
    public void DatabaseStartupStillRunning_SchemaIsPendingNotReady()
    {
        var evidence = MinimalEvidence() with
        {
            PersistenceConfiguredDomains = ["ledger", "fund-structure"],
            Schemas = new SetupSchemaEvidence(false, false, false),
            LifecycleChecks = WithCheck(MinimalEvidence().LifecycleChecks!, "postgresql", LifecycleCheckStatus.Pending, "Database initialization is still running.")
        };

        var plan = SetupAssistantPlanner.Build(evidence, SetupAssistantProgress.Empty, Now);

        Prerequisite(plan, "schema-ledger").Status.Should().Be(SetupPrerequisiteStatus.Pending);
        Capability(plan, "investment-accounting").Status.Should().Be(SetupCapabilityStatus.Unverified);
    }

    [Fact]
    public void PartiallyConfiguredAccounting_IsIncompleteAndPlanListsOnlyMissingSteps()
    {
        var evidence = MinimalEvidence() with
        {
            PersistenceConfiguredDomains = ["ledger"],
            Schemas = new SetupSchemaEvidence(LedgerReady: true, false, false)
        };

        var plan = SetupAssistantPlanner.Build(evidence, SetupAssistantProgress.Empty with { AdditionalCapabilityIds = ["investment-accounting"] }, Now);

        Capability(plan, "investment-accounting").Status.Should().Be(SetupCapabilityStatus.ConfigurationIncomplete);
        // The schema step waits on its connection, so only the connection is listed as work.
        plan.Plan.Select(step => step.PrerequisiteId).Should().Equal("persistence-fund-structure");
        plan.Plan.Single().Order.Should().Be(1);
        Prerequisite(plan, "schema-fund-structure").Status.Should().Be(SetupPrerequisiteStatus.NotConfigured);
    }

    [Fact]
    public void ReportingWithoutAnyDatabase_IsNotConfigured_EvenThoughItsCheckIsDegraded()
    {
        var plan = SetupAssistantPlanner.Build(MinimalEvidence(), SetupAssistantProgress.Empty with { ProfileId = "fund-operations" }, Now);

        Prerequisite(plan, "reporting-durability").Status.Should().Be(SetupPrerequisiteStatus.Degraded);
        Capability(plan, "governed-reporting").Status.Should().Be(SetupCapabilityStatus.NotConfigured);
        // Steps that wait on a database connection are folded into it, so a fresh install sees
        // only the connections to configure, in dependency order.
        plan.Plan.Select(step => step.PrerequisiteId).Should().Equal(
            "persistence-security-master", "persistence-ledger", "persistence-fund-accounts", "persistence-fund-structure");
        plan.Plan.Single(step => step.PrerequisiteId == "persistence-ledger").UnblocksCapabilityIds
            .Should().BeEquivalentTo(["investment-accounting", "governed-reporting"]);
    }

    [Fact]
    public void ProviderConfigured_IsAvailableButUnverified_AndNeverImpliesEntitlement()
    {
        var evidence = MinimalEvidence() with { MarketDataSource = "alpaca" };

        var plan = SetupAssistantPlanner.Build(evidence, SetupAssistantProgress.Empty with { ProfileId = "market-data" }, Now);

        var source = Prerequisite(plan, "market-data-source");
        source.Status.Should().Be(SetupPrerequisiteStatus.ConfiguredUnverified);
        source.Detail.Should().Contain("does not establish entitlement");
        Capability(plan, "market-data-collection").Status.Should().Be(SetupCapabilityStatus.AvailableUnverified);
        Capability(plan, "market-data-collection").UsesSyntheticData.Should().BeFalse();
        plan.Plan.Should().Contain(step => step.PrerequisiteId == "market-data-source"
            && step.Remediation!.Route == "/settings/providers");
    }

    [Theory]
    [InlineData(false, SetupCapabilityStatus.Ready)]
    [InlineData(true, SetupCapabilityStatus.ConfigurationInvalid)]
    public void TradingProfile_NeverMarksLiveExecutionReady(bool liveRoutingEnabledInHost, SetupCapabilityStatus paper)
    {
        var evidence = MinimalEvidence() with
        {
            Brokerage = SetupBrokerageEvidence.FromConfiguration(new BrokerageConfiguration
            {
                LiveExecutionEnabled = liveRoutingEnabledInHost,
                BrokerFlows = { ["paper"] = new BrokerFlowFlags { PaperOrderFlowEnabled = true } }
            })
        };

        var plan = SetupAssistantPlanner.Build(evidence, SetupAssistantProgress.Empty with { ProfileId = "trading-execution" }, Now);

        Capability(plan, "paper-execution").Status.Should().Be(paper);
        var live = Capability(plan, "live-execution");
        live.Status.Should().Be(SetupCapabilityStatus.RestrictedByAuthorization);
        live.FirstUseRoute.Should().BeNull();
        Prerequisite(plan, "live-execution-authority").Authority.Should().Be(SetupConfigurationAuthority.Governed);
        plan.Plan.Should().NotContain(step => step.PrerequisiteId == "live-execution-authority",
            "governed authority is never presented as a setup step");
    }

    [Fact]
    public void ReadinessChecksUnavailable_HostDependentPrerequisitesAreUnverifiedNotReady()
    {
        var evidence = MinimalEvidence() with { LifecycleChecks = null, LifecycleUnavailableReason = "readiness checks did not finish within 5 seconds" };

        var plan = SetupAssistantPlanner.Build(evidence, SetupAssistantProgress.Empty, Now);

        Prerequisite(plan, "workstation-assets").Status.Should().Be(SetupPrerequisiteStatus.Unverified);
        Prerequisite(plan, "data-root").Status.Should().Be(SetupPrerequisiteStatus.Unverified);
        Capability(plan, "local-workspace").Status.Should().Be(SetupCapabilityStatus.Unverified);
        plan.Notices.Should().Contain(item => item.Contains("did not finish within 5 seconds"));
    }

    [Fact]
    public void PreviouslyVerifiedCapabilityThatLosesItsDependency_IsFlaggedAsRegressed_OthersUnaffected()
    {
        var progress = SetupAssistantProgress.Empty with
        {
            ProfileId = "minimal-offline",
            LastVerifiedAtUtc = new Dictionary<string, DateTimeOffset>
            {
                ["local-workspace"] = Now.AddDays(-1),
                ["paper-execution"] = Now.AddDays(-1)
            }
        };
        var evidence = MinimalEvidence() with
        {
            LifecycleChecks = WithCheck(MinimalEvidence().LifecycleChecks!, "data-root", LifecycleCheckStatus.Failing, "Data root does not exist.")
        };

        var plan = SetupAssistantPlanner.Build(evidence, progress, Now);

        var local = Capability(plan, "local-workspace");
        local.Status.Should().Be(SetupCapabilityStatus.DependencyUnavailable);
        local.HasRegressed.Should().BeTrue();
        local.LastVerifiedAtUtc.Should().Be(Now.AddDays(-1));
        var paper = Capability(plan, "paper-execution");
        paper.Status.Should().Be(SetupCapabilityStatus.Ready);
        paper.HasRegressed.Should().BeFalse();
        plan.Plan.First().PrerequisiteId.Should().Be("data-root");
    }

    [Fact]
    public void DeferredPrerequisite_StaysUnmetAndMovesAfterActiveSteps()
    {
        var progress = SetupAssistantProgress.Empty with
        {
            ProfileId = "accounting-reconciliation",
            DeferredPrerequisiteIds = ["persistence-security-master"]
        };

        var plan = SetupAssistantPlanner.Build(MinimalEvidence(), progress, Now);

        Capability(plan, "security-master").Status.Should().Be(SetupCapabilityStatus.NotConfigured, "deferring a step never satisfies it");
        plan.Plan.Last().PrerequisiteId.Should().Be("persistence-security-master");
        plan.Plan.Last().IsDeferred.Should().BeTrue();
        plan.Plan.Where(step => !step.IsDeferred).Should().NotBeEmpty();
    }

    // ── Service: evidence collection, persistence, and protection ─────────────────────

    [Fact]
    public async Task ExistingInstallation_IsRecognizedWithoutChangingConfigurationOrData()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(ExistingInstallation_IsRecognizedWithoutChangingConfigurationOrData));
        var (config, configPath) = await CreateConfigAsync(artifacts.RootPath, DataSourceKind.Synthetic);
        var ledgerFile = Path.Combine(artifacts.RootPath, "ledger", "journal.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(ledgerFile)!);
        await File.WriteAllTextAsync(ledgerFile, "{\"entry\":1}\n");
        var configBefore = await File.ReadAllTextAsync(configPath);
        var ledgerBefore = await File.ReadAllTextAsync(ledgerFile);

        var service = CreateService(config, new ServiceCollection().AddSingleton<IRuntimeReadinessService>(new FakeReadiness(HealthyChecks())));
        var plan = await service.GetAsync("operator");

        plan.Environment.ExistingInstallationDetected.Should().BeTrue();
        plan.Environment.ExistingInstallationSignals.Should().Contain(item => item.Contains("data directory already contains"));
        (await File.ReadAllTextAsync(configPath)).Should().Be(configBefore);
        (await File.ReadAllTextAsync(ledgerFile)).Should().Be(ledgerBefore);
        File.Exists(service.ProgressPath("operator")).Should().BeFalse("reading the plan must not write progress");
    }

    [Fact]
    public async Task ExistingFirstRunChoice_IsUsedAsTheProfileWhenNoneWasChosen()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(ExistingFirstRunChoice_IsUsedAsTheProfileWhenNoneWasChosen));
        var (config, _) = await CreateConfigAsync(artifacts.RootPath, DataSourceKind.Synthetic);
        var firstRun = new FirstRunExperienceService(config);
        await firstRun.CompleteAsync("operator", new CompleteFirstRunRequestDto("research-strategies", "strategy-research", "skip", false));

        var service = CreateService(config, new ServiceCollection().AddSingleton(firstRun));
        var plan = await service.GetAsync("operator");

        plan.SelectedProfileId.Should().Be("strategy-research");
        Capability(plan, "paper-execution").IsSelected.Should().BeTrue();
    }

    [Fact]
    public async Task InterruptedSetup_ProgressSurvivesRestartAndReadinessIsRecomputed()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(InterruptedSetup_ProgressSurvivesRestartAndReadinessIsRecomputed));
        var (config, _) = await CreateConfigAsync(artifacts.RootPath, DataSourceKind.Synthetic);
        var healthy = new ServiceCollection().AddSingleton<IRuntimeReadinessService>(new FakeReadiness(HealthyChecks()));

        var first = CreateService(config, healthy);
        await first.UpdateProgressAsync("operator", new UpdateSetupAssistantProgressRequestDto(
            "minimal-offline", ["portfolio-records"], ["persistence-fund-accounts"]));
        var verified = await first.RecheckAsync("operator");
        Capability(verified, "local-workspace").WasPreviouslyVerified.Should().BeTrue();

        // "Restart": a new service instance whose host now reports a failing data root.
        var failing = new ServiceCollection().AddSingleton<IRuntimeReadinessService>(new FakeReadiness(
            WithCheckList(HealthyChecks(), "data-root", LifecycleCheckStatus.Failing, "Data root is not writable.")));
        var resumed = await CreateService(config, failing).GetAsync("operator");

        resumed.SelectedProfileId.Should().Be("minimal-offline");
        resumed.AdditionalCapabilityIds.Should().Equal("portfolio-records");
        Prerequisite(resumed, "persistence-fund-accounts").IsDeferred.Should().BeTrue();
        var local = Capability(resumed, "local-workspace");
        local.Status.Should().Be(SetupCapabilityStatus.DependencyUnavailable, "completed steps are rechecked, not trusted");
        local.HasRegressed.Should().BeTrue();
    }

    [Fact]
    public async Task InvalidProgressUpdate_IsRejectedAndPreviousProgressIsKept()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(InvalidProgressUpdate_IsRejectedAndPreviousProgressIsKept));
        var (config, _) = await CreateConfigAsync(artifacts.RootPath, DataSourceKind.Synthetic);
        var service = CreateService(config, new ServiceCollection());
        await service.UpdateProgressAsync("operator", new UpdateSetupAssistantProgressRequestDto("market-data", null, null));
        var before = await File.ReadAllTextAsync(service.ProgressPath("operator"));

        var unknownProfile = () => service.UpdateProgressAsync("operator", new UpdateSetupAssistantProgressRequestDto("hedge-everything", null, null));
        var unknownCapability = () => service.UpdateProgressAsync("operator", new UpdateSetupAssistantProgressRequestDto(null, ["teleport"], null));

        await unknownProfile.Should().ThrowAsync<ArgumentException>();
        await unknownCapability.Should().ThrowAsync<ArgumentException>();
        (await File.ReadAllTextAsync(service.ProgressPath("operator"))).Should().Be(before);
    }

    [Fact]
    public async Task ProgressiveExpansion_AddsOnlyTheNewCapabilityPrerequisites_AndKeepsTheProfile()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(ProgressiveExpansion_AddsOnlyTheNewCapabilityPrerequisites_AndKeepsTheProfile));
        var (config, _) = await CreateConfigAsync(artifacts.RootPath, DataSourceKind.Synthetic);
        var service = CreateService(config, new ServiceCollection().AddSingleton<IRuntimeReadinessService>(new FakeReadiness(HealthyChecks())));

        var minimal = await service.UpdateProgressAsync("operator", new UpdateSetupAssistantProgressRequestDto("minimal-offline", null, null));
        minimal.Plan.Should().BeEmpty();

        var expanded = await service.UpdateProgressAsync("operator", new UpdateSetupAssistantProgressRequestDto(null, ["portfolio-records"], null));

        expanded.SelectedProfileId.Should().Be("minimal-offline");
        expanded.Plan.Select(step => step.PrerequisiteId).Should().Equal("persistence-fund-accounts");
        expanded.Plan.Should().OnlyContain(step => step.UnblocksCapabilityIds.SequenceEqual(new[] { "portfolio-records" }));
    }

    [Fact]
    public async Task ReadinessThatHangs_TimesOutToUnverified()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(ReadinessThatHangs_TimesOutToUnverified));
        var (config, _) = await CreateConfigAsync(artifacts.RootPath, DataSourceKind.Synthetic);
        var service = CreateService(
            config,
            new ServiceCollection().AddSingleton<IRuntimeReadinessService>(new HangingReadiness()),
            TimeSpan.FromMilliseconds(50));

        var plan = await service.RecheckAsync("operator").WaitAsync(TimeSpan.FromSeconds(5));

        Capability(plan, "local-workspace").Status.Should().Be(SetupCapabilityStatus.Unverified);
        plan.Notices.Should().Contain(item => item.Contains("did not finish"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProviderIgnoringCancellation_RecheckHonorsDeadlineAndCallerCancellation(bool cancel)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(ProviderIgnoringCancellation_RecheckHonorsDeadlineAndCallerCancellation));
        var (config, _) = await CreateConfigAsync(artifacts.RootPath, DataSourceKind.Polygon);
        using var caller = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = CreateService(
            config,
            new ServiceCollection().AddSingleton<IRuntimeReadinessService>(new FakeReadiness(HealthyChecks())),
            cancel ? TimeSpan.FromMinutes(1) : TimeSpan.FromMilliseconds(50),
            _ =>
            {
                entered.SetResult();
                return new TaskCompletionSource<IReadOnlyList<SetupProviderEvidence>>().Task;
            });

        var check = service.RecheckAsync("operator", caller.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (cancel)
        {
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check.WaitAsync(TimeSpan.FromSeconds(5)));
            return;
        }

        var plan = await check.WaitAsync(TimeSpan.FromSeconds(5));
        Prerequisite(plan, "market-data-source").Status.Should().Be(SetupPrerequisiteStatus.ConfiguredUnverified);
        Capability(plan, "local-workspace").Status.Should().Be(SetupCapabilityStatus.Ready);
    }

    [Fact]
    public async Task ReadinessThatThrows_IsUnverifiedNotHealthy()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(ReadinessThatThrows_IsUnverifiedNotHealthy));
        var (config, _) = await CreateConfigAsync(artifacts.RootPath, DataSourceKind.Synthetic);
        var service = CreateService(config, new ServiceCollection().AddSingleton<IRuntimeReadinessService>(new ThrowingReadiness()));

        var plan = await service.GetAsync("operator");

        Capability(plan, "local-workspace").Status.Should().Be(SetupCapabilityStatus.Unverified);
        plan.Notices.Should().Contain(item => item.Contains("InvalidOperationException"));
    }

    [Fact]
    public async Task SavedMarketDataSource_IsTheSourceTheHostConfigurationConsumersRead()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(SavedMarketDataSource_IsTheSourceTheHostConfigurationConsumersRead));
        var (config, configPath) = await CreateConfigAsync(artifacts.RootPath, DataSourceKind.Synthetic);
        var service = CreateService(config, new ServiceCollection().AddSingleton<IRuntimeReadinessService>(new FakeReadiness(HealthyChecks())));
        (await service.GetAsync("operator")).Environment.MarketDataSource.Should().Be("synthetic");

        await config.SaveAsync(config.Load() with { DataSource = DataSourceKind.Polygon });

        // An independent reader of the same file (the host's own loader) sees the same value.
        ConfigStore.LoadConfig(configPath).DataSource.Should().Be(DataSourceKind.Polygon);
        var plan = await service.GetAsync("operator");
        plan.Environment.MarketDataSource.Should().Be("polygon");
        Prerequisite(plan, "market-data-source").Status.Should().Be(SetupPrerequisiteStatus.ConfiguredUnverified);
    }

    [Fact]
    public async Task BrokerageConfigurationFromHost_KeepsLiveExecutionRestricted()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(BrokerageConfigurationFromHost_KeepsLiveExecutionRestricted));
        var (config, _) = await CreateConfigAsync(artifacts.RootPath, DataSourceKind.Synthetic);
        var brokerage = new BrokerageConfiguration { Gateway = "alpaca", LiveExecutionEnabled = false };
        var service = CreateService(config, new ServiceCollection()
            .AddSingleton<IRuntimeReadinessService>(new FakeReadiness(HealthyChecks()))
            .AddSingleton(brokerage));

        var plan = await service.UpdateProgressAsync("operator", new UpdateSetupAssistantProgressRequestDto("trading-execution", null, null));

        Prerequisite(plan, "brokerage-gateway").Status.Should().Be(SetupPrerequisiteStatus.ConfiguredUnverified);
        Capability(plan, "live-execution").Status.Should().Be(SetupCapabilityStatus.RestrictedByAuthorization);
        brokerage.LiveExecutionEnabled.Should().BeFalse("setup never changes trading authority");
        brokerage.Gateway.Should().Be("alpaca");
    }

    // ── Endpoint ─────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Endpoints_ReadPlanAndRejectUnknownProfile()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(Endpoints_ReadPlanAndRejectUnknownProfile));
        var (config, _) = await CreateConfigAsync(artifacts.RootPath, DataSourceKind.Synthetic);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IRuntimeReadinessService>(new FakeReadiness(HealthyChecks()));
        builder.Services.AddSingleton(sp => new SetupAssistantService(config.CoreStore, sp));
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "operator";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = UserPermission.ViewDiagnostics;
            await next();
        });
        app.MapSetupAssistantEndpoints();
        await app.StartAsync();
        var client = app.GetTestClient();

        var plan = await client.GetFromJsonAsync<JsonElement>("/api/workstation/setup-assistant");
        plan.GetProperty("capabilities").EnumerateArray()
            .Single(item => item.GetProperty("id").GetString() == "local-workspace")
            .GetProperty("status").GetString().Should().Be("Ready");

        var rejected = await client.PutAsJsonAsync("/api/workstation/setup-assistant/progress",
            new UpdateSetupAssistantProgressRequestDto("not-a-profile", null, null));
        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var accepted = await client.PutAsJsonAsync("/api/workstation/setup-assistant/progress",
            new UpdateSetupAssistantProgressRequestDto("market-data", null, null));
        accepted.StatusCode.Should().Be(HttpStatusCode.OK);

        var recheck = await client.PostAsync("/api/workstation/setup-assistant/recheck", content: null);
        recheck.StatusCode.Should().Be(HttpStatusCode.OK);
        await app.StopAsync();
    }

    // ── Helpers ──────────────────────────────────────────────────────────────────────

    private static SetupCapabilityDto Capability(SetupAssistantPlanDto plan, string id) =>
        plan.Capabilities.Single(item => item.Id == id);

    private static SetupPrerequisiteDto Prerequisite(SetupAssistantPlanDto plan, string id) =>
        plan.Prerequisites.Single(item => item.Id == id);

    private static SetupAssistantEvidence MinimalEvidence() => new(
        new SetupEnvironmentDto("test", "linux", ".NET", "/tmp/appsettings.json", true, "/tmp/data", true, 10_000_000_000, "none", "synthetic", false, []),
        HealthyChecks().ToDictionary(item => item.Id, item => new SetupLifecycleCheckEvidence(item.Status, item.Message)),
        null,
        [],
        new SetupSchemaEvidence(false, false, false),
        "synthetic",
        new SetupBrokerageEvidence("paper", false, new(SetupPaperOrderState.Admitted)),
        PriceHistory: new SetupPriceHistoryEvidence(SetupPriceHistoryState.DailyBarsStored, 1, ["SPY"], ["synthetic"]));

    private static IReadOnlyList<RuntimeLifecycleCheckDto> HealthyChecks() =>
    [
        Check("configuration", LifecycleCheckStatus.Passing, "Configuration loaded."),
        Check("data-root", LifecycleCheckStatus.Passing, "Data root is writable."),
        Check("workstation-assets", LifecycleCheckStatus.Passing, "Workstation bundle is available."),
        Check("postgresql", LifecycleCheckStatus.Degraded, "PERSISTENCE: NONE"),
        Check("reporting-durability", LifecycleCheckStatus.Degraded, "REPORTING: INCOMPLETE")
    ];

    private static RuntimeLifecycleCheckDto Check(string id, LifecycleCheckStatus status, string message) => new()
    {
        Id = id,
        DisplayName = id,
        Requirement = LifecycleCheckRequirement.Required,
        Status = status,
        Message = message
    };

    private static IReadOnlyDictionary<string, SetupLifecycleCheckEvidence> WithCheck(
        IReadOnlyDictionary<string, SetupLifecycleCheckEvidence> checks, string id, LifecycleCheckStatus status, string message) =>
        new Dictionary<string, SetupLifecycleCheckEvidence>(checks) { [id] = new(status, message) };

    private static IReadOnlyList<RuntimeLifecycleCheckDto> WithCheckList(
        IReadOnlyList<RuntimeLifecycleCheckDto> checks, string id, LifecycleCheckStatus status, string message) =>
        checks.Where(item => item.Id != id).Append(Check(id, status, message)).ToArray();

    private static async Task<(ConfigStore Config, string Path)> CreateConfigAsync(string root, DataSourceKind source)
    {
        var path = Path.Combine(root, "appsettings.json");
        var config = new ConfigStore(path);
        await config.SaveAsync(new AppConfig(DataRoot: root, DataSource: source));
        return (config, path);
    }

    /// <summary>
    /// Mirrors the Ui.Shared registration: the host's brokerage configuration and completed
    /// first-run choice are passed in as delegates over the same services.
    /// </summary>
    private static SetupAssistantService CreateService(
        ConfigStore config,
        IServiceCollection services,
        TimeSpan? readinessTimeout = null,
        Func<CancellationToken, Task<IReadOnlyList<SetupProviderEvidence>>>? providers = null)
    {
        var provider = services.BuildServiceProvider();
        return new SetupAssistantService(
            config.CoreStore,
            provider,
            () => provider.GetService<BrokerageConfiguration>() is { } brokerage
                ? SetupBrokerageEvidence.FromGateway(brokerage, provider.GetService<IExecutionGateway>())
                : null,
            async (username, ct) =>
            {
                var firstRun = provider.GetService<FirstRunExperienceService>();
                if (firstRun is null)
                    return null;
                var status = await firstRun.GetAsync(username, ct);
                return status.IsComplete ? status.StarterKitId : null;
            },
            () => new PersistenceStatusSnapshot(PersistenceStatusSnapshot.None, [], []),
            readinessTimeout ?? TimeSpan.FromSeconds(5),
            TimeProvider.System,
            providers);
    }

    [Theory]
    [InlineData(LifecycleCheckStatus.Failing, SetupUpgradeReadinessStatus.Blocked)]
    [InlineData(LifecycleCheckStatus.Pending, SetupUpgradeReadinessStatus.NeedsAttention)]
    [InlineData(null, SetupUpgradeReadinessStatus.NeedsAttention)]
    public async Task Upgrade_HonorsTheHostDatabaseCheckEvenWithoutConfiguredLedgers(
        LifecycleCheckStatus? status, SetupUpgradeReadinessStatus expected)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(Upgrade_HonorsTheHostDatabaseCheckEvenWithoutConfiguredLedgers));
        var (config, _) = await CreateConfigAsync(artifacts.RootPath, DataSourceKind.Synthetic);
        await using var host = new ServiceCollection()
            .AddSingleton(new Meridian.Storage.StorageOptions { RootPath = artifacts.RootPath })
            .AddSingleton<IRuntimeReadinessService>(status is null
                ? new HangingReadiness()
                : new FakeReadiness([Check("postgresql", status.Value, "Password=synthetic-secret")]))
            .BuildServiceProvider();
        var service = new SetupUpgradeReadinessService(config.CoreStore, host,
            () => new PersistenceStatusSnapshot(PersistenceStatusSnapshot.None, [], []),
            _ => [], TimeSpan.FromMilliseconds(200), TimeProvider.System);

        var result = await service.AssessAsync().WaitAsync(TimeSpan.FromSeconds(5));

        result.Status.Should().Be(expected);
        JsonSerializer.Serialize(result).Should().NotContain("synthetic-secret");
    }

    private sealed class FakeReadiness(IReadOnlyList<RuntimeLifecycleCheckDto> checks) : IRuntimeReadinessService
    {
        public ValueTask<RuntimeLifecycleSnapshotDto> EvaluateAsync(CancellationToken ct = default) =>
            ValueTask.FromResult(new RuntimeLifecycleSnapshotDto
            {
                SessionId = "test",
                State = RuntimeLifecycleState.Ready,
                Readiness = RuntimeReadinessStatus.Ready,
                StartedAtUtc = Now,
                StateChangedAtUtc = Now,
                ActivePhase = "ready",
                AcceptingWork = true,
                ShutdownRequested = false,
                Checks = checks
            });
    }

    private sealed class HangingReadiness : IRuntimeReadinessService
    {
        public ValueTask<RuntimeLifecycleSnapshotDto> EvaluateAsync(CancellationToken ct = default) =>
            new(new TaskCompletionSource<RuntimeLifecycleSnapshotDto>().Task);
    }

    private sealed class ThrowingReadiness : IRuntimeReadinessService
    {
        public ValueTask<RuntimeLifecycleSnapshotDto> EvaluateAsync(CancellationToken ct = default) =>
            throw new InvalidOperationException("probe failed");
    }
}

/// <summary>
/// Uses the host's real persistence probe, so it changes process environment variables and must
/// not run alongside other tests that read them.
/// </summary>
[Collection("Sequential")]
public sealed class SetupAssistantCredentialProtectionTests : IDisposable
{
    // Generated per run so the test carries no credential-shaped literal for secret scanners.
    private static readonly string Secret = "synthetic-" + Guid.NewGuid().ToString("N");
    private readonly Dictionary<string, string?> _original = new();

    public SetupAssistantCredentialProtectionTests()
    {
        foreach (var variable in TrackedVariables())
        {
            _original[variable] = Environment.GetEnvironmentVariable(variable);
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    public void Dispose()
    {
        foreach (var (variable, value) in _original)
            Environment.SetEnvironmentVariable(variable, value);
    }

    private static IEnumerable<string> TrackedVariables()
    {
        yield return Meridian.Storage.MeridianDatabaseEnvironment.UnifiedVariable;
        yield return "MERIDIAN_REPORTING_CONNECTION_STRING";
        foreach (var variable in Meridian.Storage.MeridianDatabaseEnvironment.PropagatedConnectionStringVariables)
            yield return variable;
    }

    [Fact]
    public async Task UnifiedDatabaseUrl_IsDetectedFromTheSameSwitchesCompositionUses_WithoutLeakingItsSecret()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(UnifiedDatabaseUrl_IsDetectedFromTheSameSwitchesCompositionUses_WithoutLeakingItsSecret));
        var configPath = Path.Combine(artifacts.RootPath, "appsettings.json");
        var config = new ConfigStore(configPath);
        await config.SaveAsync(new AppConfig(DataRoot: artifacts.RootPath));
        Environment.SetEnvironmentVariable(
            Meridian.Storage.MeridianDatabaseEnvironment.UnifiedVariable,
            $"Host=db.invalid;Database=meridian;Username=meridian;Password={Secret}");

        // Public constructor: the real persistence probe the host's status and readiness use.
        var service = new SetupAssistantService(config.CoreStore, new ServiceCollection().BuildServiceProvider());
        await service.UpdateProgressAsync("operator", new UpdateSetupAssistantProgressRequestDto("accounting-reconciliation", null, null));
        var plan = await service.RecheckAsync("operator");

        LedgerStartup.IsConfigured().Should().BeTrue("the composition switch sees the unified URL");
        plan.Prerequisites.Single(item => item.Id == "persistence-ledger").Status.Should().Be(SetupPrerequisiteStatus.Satisfied);
        // No migration receipt is registered, so schema compatibility is unverified, not assumed.
        plan.Prerequisites.Single(item => item.Id == "schema-security-master").Status.Should().Be(SetupPrerequisiteStatus.Unverified);
        plan.Capabilities.Single(item => item.Id == "security-master").Status.Should().Be(SetupCapabilityStatus.Unverified);
        plan.Prerequisites.Single(item => item.Id == "schema-ledger").Status.Should().Be(SetupPrerequisiteStatus.Unverified);
        plan.Capabilities.Single(item => item.Id == "investment-accounting").Status.Should().NotBe(SetupCapabilityStatus.Ready);

        var serialized = JsonSerializer.Serialize(plan);
        serialized.Should().NotContain(Secret);
        serialized.Should().NotContain("db.invalid");
        var stored = await File.ReadAllTextAsync(service.ProgressPath("operator"));
        stored.Should().NotContain(Secret);
        stored.Should().NotContain("db.invalid");
        using var document = JsonDocument.Parse(stored);
        document.RootElement.EnumerateObject().Select(property => property.Name).Should()
            .BeEquivalentTo(["schemaVersion", "profileId", "additionalCapabilityIds", "deferredPrerequisiteIds", "lastVerifiedAtUtc"]);
    }
}
