using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Composition;
using Meridian.Contracts.Api;
using Meridian.Contracts.Configuration;
using Meridian.Contracts.Workstation;
using Meridian.Core.Config;
using Meridian.Identity.Auth;
using Meridian.Storage.Migrations;
using Meridian.Testing;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Meridian.Application.Setup;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// Setup Assistant, second batch: provider connection evidence feeds readiness without implying
/// entitlement or trading authority, and the upgrade assessment reads migration ledgers without
/// migrating, backing up, or claiming recovery evidence Meridian does not hold.
/// </summary>
public sealed class SetupAssistantUpgradeReadinessTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    // ── Provider evidence → prerequisite ──────────────────────────────────────────────

    [Fact]
    public void VerifiedProvider_SatisfiesSource_ButStillStatesEntitlementIsNotEstablished()
    {
        var evidence = Evidence() with
        {
            MarketDataSource = "alpaca",
            MarketDataProvider = Provider(ProviderReadinessStatusDto.Ready, ProviderCredentialStateDto.Verified, ProviderVerificationStateDto.Verified)
        };

        var plan = SetupAssistantPlanner.Build(evidence, SetupAssistantProgress.Empty with { ProfileId = "market-data" }, Now);

        var source = plan.Prerequisites.Single(item => item.Id == "market-data-source");
        source.Status.Should().Be(SetupPrerequisiteStatus.Satisfied);
        source.Detail.Should().Contain("verified by the host").And.Contain("does not establish entitlement");
        plan.Capabilities.Single(item => item.Id == "market-data-collection").Status.Should().Be(SetupCapabilityStatus.Ready);
    }

    [Theory]
    [InlineData(ProviderReadinessStatusDto.Review, ProviderCredentialStateDto.Missing, ProviderVerificationStateDto.NotVerified, SetupPrerequisiteStatus.NotConfigured)]
    [InlineData(ProviderReadinessStatusDto.Blocked, ProviderCredentialStateDto.Partial, ProviderVerificationStateDto.NotVerified, SetupPrerequisiteStatus.NotConfigured)]
    [InlineData(ProviderReadinessStatusDto.Blocked, ProviderCredentialStateDto.Invalid, ProviderVerificationStateDto.Failed, SetupPrerequisiteStatus.Invalid)]
    [InlineData(ProviderReadinessStatusDto.Blocked, ProviderCredentialStateDto.Configured, ProviderVerificationStateDto.Failed, SetupPrerequisiteStatus.Invalid)]
    [InlineData(ProviderReadinessStatusDto.Degraded, ProviderCredentialStateDto.Verified, ProviderVerificationStateDto.Verified, SetupPrerequisiteStatus.Degraded)]
    [InlineData(ProviderReadinessStatusDto.Review, ProviderCredentialStateDto.Verified, ProviderVerificationStateDto.Stale, SetupPrerequisiteStatus.ConfiguredUnverified)]
    [InlineData(ProviderReadinessStatusDto.Review, ProviderCredentialStateDto.Configured, ProviderVerificationStateDto.NotVerified, SetupPrerequisiteStatus.ConfiguredUnverified)]
    // Verified once, but the host does not currently see it connected: not ready.
    [InlineData(ProviderReadinessStatusDto.Review, ProviderCredentialStateDto.Verified, ProviderVerificationStateDto.Verified, SetupPrerequisiteStatus.ConfiguredUnverified)]
    public void ProviderEvidence_MapsToDistinctPrerequisiteStates(
        ProviderReadinessStatusDto status,
        ProviderCredentialStateDto credentials,
        ProviderVerificationStateDto verification,
        SetupPrerequisiteStatus expected)
    {
        var evidence = Evidence() with { MarketDataSource = "alpaca", MarketDataProvider = Provider(status, credentials, verification) };

        var plan = SetupAssistantPlanner.Build(evidence, SetupAssistantProgress.Empty with { ProfileId = "market-data" }, Now);

        plan.Prerequisites.Single(item => item.Id == "market-data-source").Status.Should().Be(expected);
        plan.Capabilities.Single(item => item.Id == "market-data-collection").Status.Should().NotBe(SetupCapabilityStatus.Ready);
    }

    [Fact]
    public void VerifiedBrokerageConnection_NeverMakesLiveTradingReady()
    {
        var evidence = Evidence() with
        {
            Brokerage = new SetupBrokerageEvidence("alpaca", LiveExecutionEnabled: true),
            BrokerageProvider = Provider(ProviderReadinessStatusDto.Ready, ProviderCredentialStateDto.Verified, ProviderVerificationStateDto.Verified)
        };

        var plan = SetupAssistantPlanner.Build(evidence, SetupAssistantProgress.Empty with { ProfileId = "trading-execution" }, Now);

        var gateway = plan.Prerequisites.Single(item => item.Id == "brokerage-gateway");
        gateway.Status.Should().Be(SetupPrerequisiteStatus.Satisfied);
        gateway.Detail.Should().Contain("does not grant trading authority");
        plan.Capabilities.Single(item => item.Id == "live-execution").Status.Should().Be(SetupCapabilityStatus.RestrictedByAuthorization);
        plan.Plan.Should().NotContain(step => step.PrerequisiteId == "live-execution-authority");
    }

    [Fact]
    public void FindProvider_MatchesConfiguredSourceCaseInsensitively()
    {
        var providers = new[] { Provider(ProviderReadinessStatusDto.Ready, ProviderCredentialStateDto.Verified, ProviderVerificationStateDto.Verified) };

        SetupAssistantService.FindProvider(providers, "Alpaca").Should().NotBeNull();
        SetupAssistantService.FindProvider(providers, "polygon").Should().BeNull();
    }

    [Fact]
    public async Task CollectEvidence_MatchesHostProviderRowsToTheConfiguredSource()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(CollectEvidence_MatchesHostProviderRowsToTheConfiguredSource));
        var config = new ConfigStore(Path.Combine(artifacts.RootPath, "appsettings.json"));
        await config.SaveAsync(new AppConfig(DataRoot: artifacts.RootPath, DataSource: DataSourceKind.Alpaca));
        IReadOnlyList<SetupProviderEvidence> rows =
        [
            new("Alpaca", "Alpaca", ProviderReadinessStatusDto.Ready, ProviderCredentialStateDto.Verified, ProviderVerificationStateDto.Verified, Now)
        ];
        var service = CreateAssistant(config, _ => Task.FromResult(rows));

        var evidence = await service.CollectEvidenceAsync(CancellationToken.None);

        evidence.MarketDataProvider.Should().NotBeNull();
        evidence.MarketDataProvider!.ProviderId.Should().Be("alpaca");
        evidence.BrokerageProvider.Should().BeNull("the paper gateway needs no provider evidence");
    }

    [Fact]
    public async Task CollectEvidence_TreatsAFailedProviderReadAsNoEvidence()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(CollectEvidence_TreatsAFailedProviderReadAsNoEvidence));
        var config = new ConfigStore(Path.Combine(artifacts.RootPath, "appsettings.json"));
        await config.SaveAsync(new AppConfig(DataRoot: artifacts.RootPath, DataSource: DataSourceKind.Alpaca));
        var service = CreateAssistant(config, _ => throw new InvalidOperationException("readiness read model failed"));

        var evidence = await service.CollectEvidenceAsync(CancellationToken.None);

        evidence.MarketDataProvider.Should().BeNull("a failed read is reported as configured but not verified, never as verified");
    }

    // ── Migration ledger comparison (pure) ───────────────────────────────────────────

    [Fact]
    public void CompareWithLedger_SeparatesPendingChangedAndUnknownScripts()
    {
        var runner = Runner();
        var bundled = new[] { ("001_a.sql", "aaa", 1), ("002_b.sql", "bbb", 2), ("003_c.sql", "ccc", 3) };
        var applied = new Dictionary<string, string?>
        {
            ["001_a.sql"] = "aaa",
            ["002_b.sql"] = "edited",
            ["009_from_newer_version.sql"] = "zzz"
        };

        var inspection = runner.CompareWithLedger(bundled, applied, ledgerExists: true);

        inspection.PendingScripts.Should().Equal("003_c.sql");
        inspection.ChangedScripts.Should().Equal("002_b.sql");
        inspection.ChangedScriptsBlockStartup.Should().BeTrue("the default drift policy refuses edited applied scripts");
        inspection.ScriptsUnknownToThisVersion.Should().Equal("009_from_newer_version.sql");
        inspection.IsCurrent.Should().BeFalse();
    }

    [Fact]
    public void CompareWithLedger_MissingEvidenceIsUnverifiedEvenWhenStartupCanAdoptIt()
    {
        var runner = Runner(MigrationDriftPolicy.Reapply, repeatable: ["002_b.sql"]);
        var bundled = new[] { ("001_a.sql", "aaa", 1), ("002_b.sql", "bbb", 2) };
        var applied = new Dictionary<string, string?> { ["001_a.sql"] = null, ["002_b.sql"] = "older" };

        var inspection = runner.CompareWithLedger(bundled, applied, ledgerExists: true);

        inspection.ChangedScripts.Should().BeEmpty();
        inspection.MissingChecksums.Should().Equal("001_a.sql");
        inspection.IsCurrent.Should().BeFalse();
        PostgresMigrationRunner.ResolveAppliedMigrationAction(null, "aaa", MigrationDriftPolicy.Reapply)
            .Should().Be(PostgresMigrationRunner.AppliedMigrationAction.UpdateChecksum);
    }

    [Fact]
    public void CompareWithLedger_ReportsTheOrdinalRefusalTheRunnerWouldRaise()
    {
        var runner = Runner(trackOrdinals: true);
        var bundled = new[] { ("001_a.sql", "aaa", 1), ("002_gap.sql", "bbb", 2), ("003_c.sql", "ccc", 3) };
        var applied = new Dictionary<string, string?> { ["001_a.sql"] = "aaa", ["003_c.sql"] = "ccc" };

        var inspection = runner.CompareWithLedger(bundled, applied, ledgerExists: true);

        inspection.OrdinalRefusal.Should().Contain("append-only").And.Contain("002_gap.sql");
    }

    // ── Assessor (pure) ──────────────────────────────────────────────────────────────

    [Fact]
    public void NoDatabases_HasNoBlockers_ButIsNeverReportedAsPrepared()
    {
        var result = SetupUpgradeReadinessAssessor.Build(UpgradeEvidence(), Now);

        result.Status.Should().Be(SetupUpgradeReadinessStatus.TechnicallyPossibleRecoveryUnverified);
        result.Checks.Where(check => check.Category == "database").Should().OnlyContain(check => check.Status == SetupUpgradeCheckStatus.NotApplicable);
        result.Checks.Single(check => check.Id == "database-backup").Status.Should().Be(SetupUpgradeCheckStatus.NotApplicable);
        result.Checks.Single(check => check.Id == "data-directory-backup").Status.Should().Be(SetupUpgradeCheckStatus.Unverified);
        result.Summary.Should().Contain("not a statement that the installation can be recovered");
    }

    [Fact]
    public void UnavailableTechnicalChecks_PreventAPositiveSummary()
    {
        var evidence = UpgradeEvidence();
        foreach (var incomplete in new[]
        {
            evidence with { DataRootFreeBytes = null },
            evidence with { EffectiveDataRoot = null },
            evidence with { LifecycleUnavailable = true },
            evidence with { DatabaseStartupPending = true }
        })
        {
            var result = SetupUpgradeReadinessAssessor.Build(incomplete, Now);
            result.Status.Should().Be(SetupUpgradeReadinessStatus.NeedsAttention);
            result.Summary.Should().NotContain("No technical blockers");
        }

        SetupUpgradeReadinessAssessor.Build(evidence with { HostDatabaseFailure = true }, Now)
            .Status.Should().Be(SetupUpgradeReadinessStatus.Blocked);
    }

    [Fact]
    public void PendingMigrationAndNoBackupEvidence_NeedsAttention_AndSaysBackUpFirst()
    {
        var ledger = Inspected("ledger", new PostgresMigrationInspection("Ledger", "ledger", true, 3, 2, ["003_c.sql"], [], false, [], null));

        var result = SetupUpgradeReadinessAssessor.Build(UpgradeEvidence(ledger), Now);

        result.Status.Should().Be(SetupUpgradeReadinessStatus.NeedsAttention);
        var schema = result.Checks.Single(check => check.Id == "schema-ledger");
        schema.Status.Should().Be(SetupUpgradeCheckStatus.Attention);
        schema.Items.Should().Equal("003_c.sql");
        schema.Remediation!.Summary.Should().Contain("Back up").And.Contain("Setup does not run migrations");
        var backup = result.Checks.Single(check => check.Id == "database-backup");
        backup.Status.Should().Be(SetupUpgradeCheckStatus.Unverified);
        backup.Items.Should().Equal("Ledger");
    }

    [Fact]
    public void DatabaseMigratedByNewerVersion_BlocksAndWarnsAgainstDowngrade()
    {
        var ledger = Inspected("ledger", new PostgresMigrationInspection("Ledger", "ledger", true, 2, 3, [], [], false, ["009_newer.sql"], null));

        var result = SetupUpgradeReadinessAssessor.Build(UpgradeEvidence(ledger), Now);

        result.Status.Should().Be(SetupUpgradeReadinessStatus.Blocked);
        var check = result.Checks.Single(item => item.Id == "schema-ledger");
        check.Status.Should().Be(SetupUpgradeCheckStatus.Blocking);
        check.Remediation!.Summary.Should().Contain("Do not downgrade");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ChangedAppliedScripts_BlockOnlyWhenTheHostWouldRefuseThem(bool blocksStartup, bool expectAttention)
    {
        var ledger = Inspected("ledger", new PostgresMigrationInspection("Ledger", "ledger", true, 2, 2, [], ["001_a.sql"], blocksStartup, [], null));

        var check = SetupUpgradeReadinessAssessor.Build(UpgradeEvidence(ledger), Now).Checks.Single(item => item.Id == "schema-ledger");

        check.Status.Should().Be(expectAttention ? SetupUpgradeCheckStatus.Attention : SetupUpgradeCheckStatus.Blocking);
    }

    [Fact]
    public void LowDiskAndUnreadableConfiguration_Block()
    {
        var evidence = UpgradeEvidence() with { DataRootFreeBytes = 512L * 1024 * 1024, ConfigurationLoadError = "JsonException" };

        var result = SetupUpgradeReadinessAssessor.Build(evidence, Now);

        result.Status.Should().Be(SetupUpgradeReadinessStatus.Blocked);
        result.Checks.Single(check => check.Id == "data-root-space").Status.Should().Be(SetupUpgradeCheckStatus.Blocking);
        result.Checks.Single(check => check.Id == "configuration").Status.Should().Be(SetupUpgradeCheckStatus.Blocking);
    }

    // ── Service: failures never read as healthy, and never leak connection details ───

    [Fact]
    public async Task InspectionFailures_AreUnverified_WithRedactedReasons()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(InspectionFailures_AreUnverified_WithRedactedReasons));
        var config = await CreateConfigAsync(artifacts.RootPath);
        const string secret = "Host=db.internal;Username=meridian;Password=synthetic-s3cret";

        IReadOnlyList<SetupSchemaInspectionSource> Sources(IServiceProvider _) =>
        [
            new("ledger", "Ledger", "MERIDIAN_LEDGER_CONNECTION_STRING",
                _ => throw new PostgresException($"password authentication failed ({secret})", "FATAL", "FATAL", "28P01")),
            new("fund-accounts", "Fund accounts", "MERIDIAN_FUND_ACCOUNTS_CONNECTION_STRING",
                async ct => { await Task.Delay(Timeout.Infinite, ct); throw new InvalidOperationException(); }),
            new("fund-structure", "Fund structure", "MERIDIAN_FUND_STRUCTURE_CONNECTION_STRING", null),
            new("reporting", "Reporting", "MERIDIAN_REPORTING_CONNECTION_STRING", null)
        ];

        var service = new SetupUpgradeReadinessService(
            config.CoreStore,
            new ServiceCollection().BuildServiceProvider(),
            () => new PersistenceStatusSnapshot(PersistenceStatusSnapshot.Partial, ["ledger", "fund-accounts", "fund-structure"], ["reporting"]),
            Sources,
            TimeSpan.FromMilliseconds(200),
            TimeProvider.System);

        var result = await service.AssessAsync();

        result.Status.Should().Be(SetupUpgradeReadinessStatus.NeedsAttention);
        var ledger = result.Checks.Single(check => check.Id == "schema-ledger");
        ledger.Status.Should().Be(SetupUpgradeCheckStatus.Unverified);
        ledger.Detail.Should().Contain("rejected the credentials");
        result.Checks.Single(check => check.Id == "schema-fund-accounts").Detail.Should().Contain("did not finish");
        result.Checks.Single(check => check.Id == "schema-fund-structure").Status.Should().Be(SetupUpgradeCheckStatus.Unverified);
        result.Checks.Single(check => check.Id == "schema-reporting").Status.Should().Be(SetupUpgradeCheckStatus.NotApplicable);
        result.Checks.Should().NotContain(check => check.Status == SetupUpgradeCheckStatus.Passed && check.Category == "database");

        var json = JsonSerializer.Serialize(result);
        json.Should().NotContain("synthetic-s3cret").And.NotContain("db.internal");
    }

    [Fact]
    public async Task Endpoint_AssessesWithoutWritingToTheDataDirectory()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(Endpoint_AssessesWithoutWritingToTheDataDirectory));
        var config = await CreateConfigAsync(artifacts.RootPath);
        var before = Snapshot(artifacts.RootPath);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(config);
        builder.Services.AddSingleton(new SetupUpgradeReadinessService(
            config.CoreStore,
            new ServiceCollection().AddSingleton(new Meridian.Storage.StorageOptions { RootPath = artifacts.RootPath }).BuildServiceProvider(),
            () => new PersistenceStatusSnapshot(PersistenceStatusSnapshot.None, [], []),
            _ => [],
            TimeSpan.FromSeconds(5),
            TimeProvider.System));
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

        var result = await app.GetTestClient().GetFromJsonAsync<JsonElement>(UiApiRoutes.SetupAssistantUpgradeReadiness);

        result.GetProperty("status").GetString().Should().Be("TechnicallyPossibleRecoveryUnverified");
        result.GetProperty("checks").EnumerateArray().Select(check => check.GetProperty("id").GetString())
            .Should().Contain(["configuration", "data-root-space", "database-backup", "data-directory-backup"]);
        Snapshot(artifacts.RootPath).Should().BeEquivalentTo(before, "an assessment must not create, change, or remove files");
        await app.StopAsync();
    }

    // ── Helpers ──────────────────────────────────────────────────────────────────────

    private static SetupProviderEvidence Provider(
        ProviderReadinessStatusDto status,
        ProviderCredentialStateDto credentials,
        ProviderVerificationStateDto verification) =>
        new("alpaca", "Alpaca", status, credentials, verification, Now.AddHours(-1));

    private static SetupAssistantEvidence Evidence() => new(
        new SetupEnvironmentDto("test", "linux", ".NET", "/tmp/appsettings.json", true, "/tmp/data", true, 10_000_000_000, "none", "synthetic", false, []),
        new Dictionary<string, SetupLifecycleCheckEvidence>(StringComparer.OrdinalIgnoreCase)
        {
            ["configuration"] = new(Meridian.Contracts.Lifecycle.LifecycleCheckStatus.Passing, "Configuration loaded."),
            ["data-root"] = new(Meridian.Contracts.Lifecycle.LifecycleCheckStatus.Passing, "Data root is writable."),
            ["workstation-assets"] = new(Meridian.Contracts.Lifecycle.LifecycleCheckStatus.Passing, "Bundle available.")
        },
        null,
        [],
        new SetupSchemaEvidence(false, false, false),
        "synthetic",
        new SetupBrokerageEvidence("paper", false, new(SetupPaperOrderState.Admitted)));

    private static PostgresMigrationRunner Runner(
        MigrationDriftPolicy policy = MigrationDriftPolicy.Throw,
        string[]? repeatable = null,
        bool trackOrdinals = false) =>
        new(new PostgresMigrationRunnerOptions
        {
            ConnectionString = "Host=localhost;Database=meridian",
            Schema = "meridian_test",
            ScriptsSubdirectory = Path.Combine("DoesNotExist", "Migrations"),
            DisplayName = "Test",
            LockScopeName = "test",
            ConnectionStringSettingName = "TestOptions.ConnectionString",
            DriftPolicy = policy,
            RepeatableMigrationFileNames = new HashSet<string>(repeatable ?? [], StringComparer.Ordinal),
            TrackOrdinals = trackOrdinals
        });

    private static SetupSchemaInspectionEvidence Inspected(string domain, PostgresMigrationInspection inspection) =>
        new(domain, inspection.DisplayName, "MERIDIAN_LEDGER_CONNECTION_STRING", true, inspection, null);

    private static SetupUpgradeEvidence UpgradeEvidence(params SetupSchemaInspectionEvidence[] configured)
    {
        var all = new List<SetupSchemaInspectionEvidence>(configured);
        foreach (var domain in new[] { "security-master", "ledger", "fund-accounts", "fund-structure", "reporting" })
        {
            if (all.All(item => item.Domain != domain))
                all.Add(new SetupSchemaInspectionEvidence(domain, domain, "MERIDIAN_DATABASE_URL", false, null, null));
        }

        return new SetupUpgradeEvidence("1.4.0", "/srv/meridian/appsettings.json", true, null, "/srv/meridian/data", true, 50L * 1024 * 1024 * 1024, false, all)
        {
            EffectiveDataRoot = "/srv/meridian/data"
        };
    }

    private static SetupAssistantService CreateAssistant(
        ConfigStore config,
        Func<CancellationToken, Task<IReadOnlyList<SetupProviderEvidence>>> providers) =>
        new(
            config.CoreStore,
            new ServiceCollection().BuildServiceProvider(),
            () => new SetupBrokerageEvidence("paper", false, new(SetupPaperOrderState.Admitted)),
            null,
            () => new PersistenceStatusSnapshot(PersistenceStatusSnapshot.None, [], []),
            TimeSpan.FromSeconds(5),
            TimeProvider.System,
            providers);

    private static async Task<ConfigStore> CreateConfigAsync(string root)
    {
        var config = new ConfigStore(Path.Combine(root, "appsettings.json"));
        await config.SaveAsync(new AppConfig(DataRoot: root, DataSource: DataSourceKind.Synthetic));
        return config;
    }

    private static Dictionary<string, (long Length, DateTime Written)> Snapshot(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, path => (new FileInfo(path).Length, File.GetLastWriteTimeUtc(path)));
}
