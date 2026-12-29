using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Commands;
using Meridian.Application.Composition;
using Meridian.Application.Setup;
using Meridian.Application.UI;
using Meridian.Contracts.Lifecycle;
using Meridian.Contracts.Workstation;
using Meridian.Core.Config;
using Meridian.Platform.Results;
using Meridian.Testing;
using Xunit;

namespace Meridian.Tests.Application.Commands;

/// <summary>
/// <c>--setup-readiness</c> evaluates the Setup Assistant plan from this machine's configuration
/// without a running host. It must report runtime checks as unverified rather than ready, block
/// only on configuration, never write configuration or personal progress, never echo secrets, and
/// never treat live trading as something setup can establish.
/// </summary>
public sealed class SetupReadinessCommandTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 9, 0, 0, TimeSpan.Zero);

    private static readonly string[] AccountingDomains = ["ledger", "fund-accounts", "fund-structure", "security-master", "reporting"];

    [Theory]
    [InlineData("null")]
    [InlineData("{invalid")]
    public async Task UnreadableConfiguration_BlocksTheOfflinePlan(string content)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(UnreadableConfiguration_BlocksTheOfflinePlan));
        var path = await WriteConfigAsync(artifacts.RootPath, artifacts.RootPath);
        await File.WriteAllTextAsync(path, content);

        var (result, output, _) = await RunAsync(path, ["--setup-readiness"]);
        result.ExitCode.Should().Be(ErrorCode.ConfigurationInvalid.ToExitCode());
        output.Should().Contain("setup-blocked");
        (await File.ReadAllTextAsync(path)).Should().Be(content);
    }

    [Fact]
    public void CanHandle_OnlyItsOwnFlag()
    {
        var command = new SetupReadinessCommand("appsettings.json");

        command.CanHandle(["--setup-readiness"]).Should().BeTrue();
        command.CanHandle(["--setup"]).Should().BeFalse("--setup stays the quickstart alias");
        command.CanHandle(["--setup-profile", "custom"]).Should().BeFalse();
    }

    [Fact]
    public void StandaloneQuery_OnlyWhenNoOtherHostFlagIsPresent()
    {
        SetupReadinessCommand.IsStandaloneQuery(["--setup-readiness", "--config", "/srv/appsettings.json", "--setup-profile", "custom", "--json"])
            .Should().BeTrue();
        SetupReadinessCommand.IsStandaloneQuery(["--setup-readiness", "--backfill"]).Should().BeFalse();
        SetupReadinessCommand.IsStandaloneQuery(["--provider-capabilities"]).Should().BeFalse();
    }

    [Fact]
    public async Task FreshInstallWithoutPriceHistory_ReportsResearchBlocked_AndSaysHowToLoadBars()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(FreshInstallWithoutPriceHistory_ReportsResearchBlocked_AndSaysHowToLoadBars));
        var configPath = await WriteConfigAsync(artifacts.RootPath, artifacts.RootPath);

        var (result, output, _) = await RunAsync(configPath, ["--setup-readiness", "--setup-profile", "minimal-offline", "--setup-capabilities", "historical-research", "--json"]);

        result.ExitCode.Should().Be(ErrorCode.ConfigurationInvalid.ToExitCode());
        using var json = JsonDocument.Parse(output);
        json.RootElement.GetProperty("blockedCapabilityIds").EnumerateArray().Select(item => item.GetString())
            .Should().Equal("historical-research");
        var history = Prerequisite(json.RootElement.GetProperty("plan"), "price-history");
        history.GetProperty("status").GetString().Should().Be("NotConfigured");
        history.GetProperty("remediation").GetProperty("summary").GetString().Should().Contain("--import-bars-csv");
    }

    [Fact]
    public async Task FreshMinimalInstall_SyntheticMarketDataIsReady_RuntimeChecksStayUnverified_AndExitIsZero()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(FreshMinimalInstall_SyntheticMarketDataIsReady_RuntimeChecksStayUnverified_AndExitIsZero));
        var configPath = await WriteConfigAsync(artifacts.RootPath, artifacts.RootPath);

        var (result, output, _) = await RunAsync(configPath, ["--setup-readiness", "--setup-profile", "minimal-offline", "--json"]);

        result.ExitCode.Should().Be(0);
        using var json = JsonDocument.Parse(output);
        var root = json.RootElement;
        root.GetProperty("outcome").GetString().Should().Be("not-verified");
        root.GetProperty("blockedCapabilityIds").GetArrayLength().Should().Be(0);
        root.GetProperty("notVerifiedCapabilityIds").EnumerateArray().Select(item => item.GetString())
            .Should().Equal("local-workspace");

        var plan = root.GetProperty("plan");
        plan.GetProperty("evaluatedBy").GetString().Should().Be(SetupAssistantPlanner.OfflineEvaluator);
        Capability(plan, "market-data-collection").GetProperty("status").GetString().Should().Be("Ready");
        Capability(plan, "market-data-collection").GetProperty("usesSyntheticData").GetBoolean().Should().BeTrue();
        Prerequisite(plan, "data-root").GetProperty("status").GetString().Should().Be("Satisfied",
            "the offline check applies the host's own data-root rule to an existing directory");
        var assets = Prerequisite(plan, "workstation-assets");
        assets.GetProperty("status").GetString().Should().Be("Unverified");
        assets.GetProperty("detail").GetString().Should().Contain("Only the running host verifies this");

        // Database capabilities outside the goal are explained but do not block it.
        Capability(plan, "investment-accounting").GetProperty("status").GetString().Should().Be("NotConfigured");
        Capability(plan, "investment-accounting").GetProperty("isSelected").GetBoolean().Should().BeFalse();
        plan.GetProperty("notices").EnumerateArray().Select(item => item.GetString())
            .Should().Contain(item => item!.Contains("without a running host", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AccountingGoalWithoutDatabases_ExitsWithConfigurationCode_AndOrdersTheDatabaseStepFirst()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(AccountingGoalWithoutDatabases_ExitsWithConfigurationCode_AndOrdersTheDatabaseStepFirst));
        var configPath = await WriteConfigAsync(artifacts.RootPath, artifacts.RootPath);

        var (result, output, _) = await RunAsync(configPath, ["--setup-readiness", "--setup-profile", "accounting-reconciliation"]);

        result.ExitCode.Should().Be(ErrorCode.ConfigurationInvalid.ToExitCode());
        output.Should().Contain("[NOT CONFIGURED] Investment accounting (investment-accounting)");
        output.Should().Contain("Settings: MERIDIAN_DATABASE_URL, MERIDIAN_LEDGER_CONNECTION_STRING (restart the host after changing)");
        output.Should().Contain("Guide: docs/reference/environment-variables.md");
        output.Should().NotContain("Ledger schema migrated [", "a schema step is folded into its unconfigured connection");
        output.Should().Contain("Result: setup-blocked.");
    }

    [Fact]
    public async Task DatabasesConfigured_ConnectionIsConfiguration_SchemaStaysUnverifiedOffline_AndNothingIsMigrated()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(DatabasesConfigured_ConnectionIsConfiguration_SchemaStaysUnverifiedOffline_AndNothingIsMigrated));
        var configPath = await WriteConfigAsync(artifacts.RootPath, artifacts.RootPath);

        var (result, output, _) = await RunAsync(configPath,
            ["--setup-readiness", "--setup-profile", "accounting-reconciliation", "--json"],
            new PersistenceStatusSnapshot(PersistenceStatusSnapshot.Partial, AccountingDomains, ["banking"]));

        result.ExitCode.Should().Be(0, "nothing is blocked by configuration once the connections are configured");
        using var json = JsonDocument.Parse(output);
        var plan = json.RootElement.GetProperty("plan");
        Prerequisite(plan, "persistence-ledger").GetProperty("status").GetString().Should().Be("Satisfied");
        Prerequisite(plan, "persistence-security-master").GetProperty("status").GetString().Should().Be("Satisfied");
        Capability(plan, "security-master").GetProperty("status").GetString().Should().Be("Unverified");
        Prerequisite(plan, "schema-security-master").GetProperty("status").GetString().Should().Be("Unverified");
        var schema = Prerequisite(plan, "schema-ledger");
        schema.GetProperty("status").GetString().Should().Be("Unverified");
        schema.GetProperty("detail").GetString().Should().Contain("does not connect to the database");
        Capability(plan, "investment-accounting").GetProperty("status").GetString().Should().Be("Unverified");
        json.RootElement.GetProperty("outcome").GetString().Should().Be("not-verified");
    }

    [Fact]
    public async Task MissingDataRoot_BlocksLocalCapabilities_AndCorrectingTheConfiguredDirectoryIsPickedUp()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(MissingDataRoot_BlocksLocalCapabilities_AndCorrectingTheConfiguredDirectoryIsPickedUp));
        var missing = Path.Combine(artifacts.RootPath, "not-created");
        var configPath = await WriteConfigAsync(artifacts.RootPath, missing);

        var (blocked, blockedOutput, _) = await RunAsync(configPath, ["--setup-readiness", "--setup-profile", "minimal-offline", "--json"]);

        blocked.ExitCode.Should().Be(ErrorCode.ConfigurationInvalid.ToExitCode());
        using (var json = JsonDocument.Parse(blockedOutput))
        {
            var plan = json.RootElement.GetProperty("plan");
            Prerequisite(plan, "data-root").GetProperty("status").GetString().Should().Be("Unavailable");
            Capability(plan, "local-workspace").GetProperty("status").GetString().Should().Be("DependencyUnavailable");
            json.RootElement.GetProperty("blockedCapabilityIds").EnumerateArray().Select(item => item.GetString())
                .Should().BeEquivalentTo(["local-workspace", "market-data-collection"]);
        }

        Directory.Exists(missing).Should().BeFalse("the assessment never creates the data directory");

        // The operator points DataRoot at an existing directory; the next run reads the new value.
        var existing = Directory.CreateDirectory(Path.Combine(artifacts.RootPath, "data")).FullName;
        await WriteConfigAsync(artifacts.RootPath, existing);
        var (fixedResult, fixedOutput, _) = await RunAsync(configPath, ["--setup-readiness", "--setup-profile", "minimal-offline", "--json"]);

        fixedResult.ExitCode.Should().Be(0);
        using var fixedJson = JsonDocument.Parse(fixedOutput);
        fixedJson.RootElement.GetProperty("plan").GetProperty("environment").GetProperty("dataRoot").GetString().Should().Be(existing);
        Prerequisite(fixedJson.RootElement.GetProperty("plan"), "data-root").GetProperty("status").GetString().Should().Be("Satisfied");
    }

    [Fact]
    public async Task ExistingInstallation_IsRecognized_AndNoConfigurationOrProgressFileChanges()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(ExistingInstallation_IsRecognized_AndNoConfigurationOrProgressFileChanges));
        var configPath = await WriteConfigAsync(artifacts.RootPath, artifacts.RootPath);
        var progressPath = Path.Combine(artifacts.RootPath, "workspaces", "operator", "setup-assistant.json");
        Directory.CreateDirectory(Path.GetDirectoryName(progressPath)!);
        await File.WriteAllTextAsync(progressPath, """{"schemaVersion":1,"profileId":"market-data","additionalCapabilityIds":[],"deferredPrerequisiteIds":["persistence-security-master"],"lastVerifiedAtUtc":{}}""");
        var ledgerFile = Path.Combine(artifacts.RootPath, "ledger", "journal.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(ledgerFile)!);
        await File.WriteAllTextAsync(ledgerFile, "{\"entry\":\"synthetic\"}\n");
        var before = Snapshot(artifacts.RootPath);

        var (result, output, _) = await RunAsync(configPath, ["--setup-readiness", "--setup-profile", "market-data", "--setup-capabilities", "paper-execution", "--json"]);

        result.ExitCode.Should().Be(ErrorCode.ConfigurationInvalid.ToExitCode(),
            "the market-data goal includes Security Master, whose database is not configured here");
        Snapshot(artifacts.RootPath).Should().BeEquivalentTo(before, "the assessment reads; it never writes configuration, progress or records");
        using var json = JsonDocument.Parse(output);
        var environment = json.RootElement.GetProperty("plan").GetProperty("environment");
        environment.GetProperty("existingInstallationDetected").GetBoolean().Should().BeTrue();
        environment.GetProperty("existingInstallationSignals").EnumerateArray().Select(item => item.GetString())
            .Should().Contain("The data directory already contains Meridian data.");
        json.RootElement.GetProperty("blockedCapabilityIds").EnumerateArray().Select(item => item.GetString())
            .Should().Contain("security-master")
            // Paper trading depends on whether the checkout above this test folder has its own configuration.
            .And.OnlyContain(id => id == "security-master" || id == "paper-execution");
        json.RootElement.GetProperty("selectedCapabilityIds").EnumerateArray().Select(item => item.GetString())
            .Should().Contain(["market-data-collection", "security-master", "paper-execution"]);
        // Personal deferrals belong to the operator's own plan; the installation view does not apply them.
        Prerequisite(json.RootElement.GetProperty("plan"), "persistence-security-master").GetProperty("isDeferred").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task TradingGoal_WithLiveRoutingEnabledInHostConfiguration_StaysGovernedSeparately()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(TradingGoal_WithLiveRoutingEnabledInHostConfiguration_StaysGovernedSeparately));
        var configPath = await WriteConfigAsync(artifacts.RootPath, artifacts.RootPath,
            brokerageSection: """{ "Gateway": "paper", "LiveExecutionEnabled": true }""");

        // The real constructor path reads the Execution:Brokerage section the host binds.
        var brokerage = SetupReadinessCommand.ReadBrokerage(configPath);
        brokerage!.Gateway.Should().Be("paper");
        brokerage.LiveExecutionEnabled.Should().BeTrue();
        brokerage.PaperOrders!.State.Should().Be(SetupPaperOrderState.LiveSwitchOn);

        var (result, output, _) = await RunAsync(configPath, ["--setup-readiness", "--setup-profile", "custom", "--setup-capabilities", "paper-execution,live-execution", "--json"]);

        result.ExitCode.Should().Be(ErrorCode.ConfigurationInvalid.ToExitCode(),
            "the paper gateway with live execution on refuses every order; governed authority itself never affects the exit code");
        using var json = JsonDocument.Parse(output);
        json.RootElement.GetProperty("governedCapabilityIds").EnumerateArray().Select(item => item.GetString())
            .Should().Equal("live-execution");
        json.RootElement.GetProperty("blockedCapabilityIds").EnumerateArray().Select(item => item.GetString())
            .Should().Equal("paper-execution");
        var plan = json.RootElement.GetProperty("plan");
        Capability(plan, "live-execution").GetProperty("status").GetString().Should().Be("RestrictedByAuthorization");
        Capability(plan, "live-execution").GetProperty("firstUseRoute").ValueKind.Should().Be(JsonValueKind.Null);
        Capability(plan, "paper-execution").GetProperty("status").GetString().Should().Be("ConfigurationInvalid");
        plan.GetProperty("plan").EnumerateArray().Select(step => step.GetProperty("prerequisiteId").GetString())
            .Should().NotContain("live-execution-authority", "governed authority is never a setup step");
    }

    [Fact]
    public async Task PageOption_AssessesThatPagesCapability_AndRefusesPagesItCannotAssess()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(PageOption_AssessesThatPagesCapability_AndRefusesPagesItCannotAssess));
        var configPath = await WriteConfigAsync(artifacts.RootPath, artifacts.RootPath);
        SetupReadinessCommand.IsStandaloneQuery(["--setup-readiness", "--setup-page", "/accounting/close"]).Should().BeTrue();

        var (blocked, output, _) = await RunAsync(configPath, ["--setup-readiness", "--setup-page", "/accounting/close", "--json"]);
        blocked.ExitCode.Should().Be(ErrorCode.ConfigurationInvalid.ToExitCode());
        using var json = JsonDocument.Parse(output);
        json.RootElement.GetProperty("blockedCapabilityIds").EnumerateArray().Select(item => item.GetString())
            .Should().Equal("investment-accounting");

        // A zero exit code would read as "this page is ready" when nothing was assessed.
        var (unassessed, unassessedOutput, unassessedError) = await RunAsync(configPath, ["--setup-readiness", "--setup-page", "/portfolio/nav"]);
        unassessed.ExitCode.Should().Be(ErrorCode.ValidationFailed.ToExitCode());
        unassessedOutput.Should().BeEmpty();
        unassessedError.Should().Contain("No setup requirement is declared for /portfolio/nav").And.Contain("/accounting");

        var (missing, _, missingError) = await RunAsync(configPath, ["--setup-readiness", "--setup-page", "--json"]);
        missing.ExitCode.Should().Be(ErrorCode.ValidationFailed.ToExitCode());
        missingError.Should().Contain("--setup-page requires a workstation page path");
    }

    [Theory]
    [InlineData("--setup-profile", "unknown-goal", "Unknown setup profile 'unknown-goal'")]
    [InlineData("--setup-capabilities", "security-master,bogus", "Unknown setup capability 'bogus'")]
    public async Task UnknownIds_AreRejectedWithTheValidChoices_WithoutEvaluating(string option, string value, string message)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(UnknownIds_AreRejectedWithTheValidChoices_WithoutEvaluating) + option);
        var configPath = await WriteConfigAsync(artifacts.RootPath, artifacts.RootPath);

        var (result, output, error) = await RunAsync(configPath, ["--setup-readiness", option, value]);

        result.ExitCode.Should().Be(ErrorCode.ValidationFailed.ToExitCode());
        output.Should().BeEmpty();
        error.Should().Contain(message).And.Contain("Profiles: minimal-offline").And.NotContain("(Parameter");
    }

    [Fact]
    public async Task ProfileOptionWithoutAValue_IsRejected()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(ProfileOptionWithoutAValue_IsRejected));
        var configPath = await WriteConfigAsync(artifacts.RootPath, artifacts.RootPath);

        var (result, _, error) = await RunAsync(configPath, ["--setup-readiness", "--setup-profile", "--json"]);

        result.ExitCode.Should().Be(ErrorCode.ValidationFailed.ToExitCode());
        error.Should().Contain("--setup-profile requires a profile id");
    }

    [Fact]
    public async Task NoGoal_ListsGoalsAndEveryCapability_InTextOutput()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(NoGoal_ListsGoalsAndEveryCapability_InTextOutput));
        var configPath = await WriteConfigAsync(artifacts.RootPath, artifacts.RootPath);

        var (result, output, _) = await RunAsync(configPath, ["--setup-readiness"]);

        result.ExitCode.Should().Be(0);
        output.Should().Contain("offline: evaluated from this machine's configuration, no running host");
        output.Should().Contain("Goal:           none selected (local workstation only)");
        output.Should().Contain("Capabilities you can add later (--setup-capabilities):");
        output.Should().Contain("[GOVERNED SEPARATELY] Live trading (live-execution)");
        output.Should().Contain("Goals (--setup-profile):").And.Contain("strategy-research");
        foreach (var id in SetupAssistantPlanner.CapabilityIds)
            output.Should().Contain($"({id})");
    }

    // ── Planner semantics the offline assessment depends on ──────────────────────────────

    [Fact]
    public void MissingConfigurationFile_IsNotConfigured_NotAnUnavailableDependency()
    {
        var evidence = Evidence(configurationFileExists: false) with
        {
            // The host's own check fails for the same reason the file is absent.
            LifecycleChecks = new Dictionary<string, SetupLifecycleCheckEvidence>(StringComparer.OrdinalIgnoreCase)
            {
                ["configuration"] = new(LifecycleCheckStatus.Failing, "Configuration file is unavailable."),
                ["data-root"] = new(LifecycleCheckStatus.Passing, "Data root is available."),
                ["workstation-assets"] = new(LifecycleCheckStatus.Passing, "Bundle available.")
            }
        };

        var plan = SetupAssistantPlanner.Build(evidence, SetupAssistantProgress.Empty, Now);

        var file = plan.Prerequisites.Single(item => item.Id == "configuration-file");
        file.Status.Should().Be(SetupPrerequisiteStatus.NotConfigured);
        file.Detail.Should().Contain("built-in defaults");
        file.Remediation!.Summary.Should().Contain("never overwritten");
        plan.Capabilities.Single(item => item.Id == "local-workspace").Status.Should().Be(SetupCapabilityStatus.ConfigurationIncomplete);
    }

    [Fact]
    public void ExistingConfigurationFileTheHostRejects_StaysUnavailable()
    {
        var evidence = Evidence(configurationFileExists: true) with
        {
            LifecycleChecks = new Dictionary<string, SetupLifecycleCheckEvidence>(StringComparer.OrdinalIgnoreCase)
            {
                ["configuration"] = new(LifecycleCheckStatus.Failing, "Configuration could not be parsed.")
            }
        };

        var plan = SetupAssistantPlanner.Build(evidence, SetupAssistantProgress.Empty, Now);

        plan.Prerequisites.Single(item => item.Id == "configuration-file").Status.Should().Be(SetupPrerequisiteStatus.Unavailable);
    }

    [Fact]
    public void HostEvidence_KeepsHostWording_AndEvaluatorIdentity()
    {
        var plan = SetupAssistantPlanner.Build(Evidence(configurationFileExists: true), SetupAssistantProgress.Empty, Now);

        plan.EvaluatedBy.Should().Be(SetupAssistantPlanner.HostEvaluator);
        plan.Prerequisites.Single(item => item.Id == "workstation-assets").Detail.Should().Be("This host does not report this readiness check.");
        plan.Notices.Should().NotContain(item => item.Contains("without a running host", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EvaluateSelection_PreviewsAGoal_WithoutReadingOrWritingPersonalProgress()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(EvaluateSelection_PreviewsAGoal_WithoutReadingOrWritingPersonalProgress));
        var configPath = await WriteConfigAsync(artifacts.RootPath, artifacts.RootPath);
        var service = Offline(configPath, NoDatabases());

        var preview = await service.EvaluateSelectionAsync("PERSONAL-PORTFOLIO", ["Security-Master"]);

        preview.SelectedProfileId.Should().Be("personal-portfolio", "ids are canonicalized");
        preview.AdditionalCapabilityIds.Should().Equal("security-master");
        preview.Capabilities.Single(item => item.Id == "portfolio-records").IsSelected.Should().BeTrue();
        Directory.Exists(Path.Combine(artifacts.RootPath, "workspaces")).Should().BeFalse();
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────────

    private static async Task<(CliResult Result, string Output, string Error)> RunAsync(
        string configPath,
        string[] args,
        PersistenceStatusSnapshot? persistence = null)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var snapshot = persistence ?? NoDatabases();
        var command = new SetupReadinessCommand(
            () => Offline(configPath, snapshot),
            output,
            error);
        var result = await command.ExecuteAsync(args);
        return (result, output.ToString(), error.ToString());
    }

    private static SetupAssistantService Offline(string configPath, PersistenceStatusSnapshot persistence) =>
        SetupAssistantService.CreateOfflineAssessment(
            new ConfigStore(configPath),
            () => SetupReadinessCommand.ReadBrokerage(configPath),
            () => persistence,
            new FixedTime(Now));

    private static PersistenceStatusSnapshot NoDatabases() =>
        new(PersistenceStatusSnapshot.None, Array.Empty<string>(), AccountingDomains);

    private static async Task<string> WriteConfigAsync(string root, string dataRoot, string? brokerageSection = null)
    {
        var path = Path.Combine(root, "appsettings.json");
        await new ConfigStore(path).SaveAsync(new AppConfig(DataRoot: dataRoot, DataSource: DataSourceKind.Synthetic));
        if (brokerageSection is not null)
        {
            var json = await File.ReadAllTextAsync(path);
            var trimmed = json.TrimEnd();
            json = trimmed[..^1].TrimEnd() + $",\n  \"Execution\": {{ \"Brokerage\": {brokerageSection} }}\n}}";
            await File.WriteAllTextAsync(path, json);
        }

        return path;
    }

    private static Dictionary<string, string> Snapshot(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(
                file => Path.GetRelativePath(root, file),
                file => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))));

    private static SetupAssistantEvidence Evidence(bool configurationFileExists) => new(
        new SetupEnvironmentDto("test", "linux", ".NET", "/srv/meridian/appsettings.json", configurationFileExists, "/srv/meridian/data", true,
            50_000_000_000, "none", "synthetic", false, []),
        new Dictionary<string, SetupLifecycleCheckEvidence>(StringComparer.OrdinalIgnoreCase),
        null,
        [],
        null,
        "synthetic",
        new SetupBrokerageEvidence("paper", false, new(SetupPaperOrderState.Admitted)));

    private static JsonElement Capability(JsonElement plan, string id) =>
        plan.GetProperty("capabilities").EnumerateArray().Single(item => item.GetProperty("id").GetString() == id);

    private static JsonElement Prerequisite(JsonElement plan, string id) =>
        plan.GetProperty("prerequisites").EnumerateArray().Single(item => item.GetProperty("id").GetString() == id);

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
