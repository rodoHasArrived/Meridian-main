using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Composition;
using Meridian.Application.Setup;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Configuration;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.Workstation;
using Meridian.Core.Config;
using Meridian.Identity;
using Meridian.Storage;
using Meridian.Storage.Banking;
using Meridian.Storage.Migrations;
using Meridian.Storage.MoneyMarket;
using Meridian.Testing;
using Meridian.TestSupport;
using Meridian.Tests.Storage;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed class SetupAssistantUpgradeCoverageTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnknownInventory_DoesNotClearDatabaseBackupsOrLeakConnectionDetails(bool failEnvironment)
    {
        using var files = TestArtifactDirectory.Create(nameof(UnknownInventory_DoesNotClearDatabaseBackupsOrLeakConnectionDetails));
        var config = await ConfigAsync(files.RootPath);
        await using var services = Host(files.RootPath).BuildServiceProvider();
        var service = new SetupUpgradeReadinessService(config.CoreStore, services,
            () => failEnvironment ? throw new InvalidOperationException("Password=synthetic-secret") : new PersistenceStatusSnapshot("none", [], []),
            _ => throw new InvalidOperationException("Password=synthetic-secret"),
            TimeSpan.FromSeconds(1), TimeProvider.System);

        var result = await service.AssessAsync();

        result.Status.Should().Be(SetupUpgradeReadinessStatus.NeedsAttention);
        result.Checks.Single(c => c.Id == "database-inventory").Status.Should().Be(SetupUpgradeCheckStatus.Unverified);
        result.Checks.Single(c => c.Id == "database-backup").Status.Should().Be(SetupUpgradeCheckStatus.Unverified);
        JsonSerializer.Serialize(result).Should().NotContain("synthetic-secret").And.NotContain("No database is configured");
    }

    [Fact]
    public async Task UncoveredDomainsAndRetainedBindings_AreIncludedWithoutProbing()
    {
        using var files = TestArtifactDirectory.Create(nameof(UncoveredDomainsAndRetainedBindings_AreIncludedWithoutProbing));
        var config = await ConfigAsync(files.RootPath);
        await using var services = Host(files.RootPath).BuildServiceProvider();
        var called = false;
        var service = new SetupUpgradeReadinessService(config.CoreStore, services,
            () => new PersistenceStatusSnapshot("partial", ["extra-store", "future-store"], []),
            _ => [new("banking", "Banking", "MERIDIAN_BANKING_CONNECTION_STRING", _ =>
            {
                called = true;
                throw new InvalidOperationException();
            })], TimeSpan.FromSeconds(1), TimeProvider.System);

        var result = await service.AssessAsync();

        called.Should().BeFalse();
        result.Status.Should().Be(SetupUpgradeReadinessStatus.NeedsAttention);
        result.Checks.Single(c => c.Id == "database-backup").Items.Should().BeEquivalentTo("Banking", "extra-store", "future-store");
        result.Checks.Where(c => c.Category == "database").Should().HaveCount(3).And.OnlyContain(c => c.Status == SetupUpgradeCheckStatus.Unverified);
    }

    [Fact]
    public async Task SavedSwitch_ReassessesBothDirectoriesUntilTheHostConsumesIt()
    {
        using var files = TestArtifactDirectory.Create(nameof(SavedSwitch_ReassessesBothDirectoriesUntilTheHostConsumesIt));
        var active = Directory.CreateDirectory(Path.Combine(files.RootPath, "active")).FullName;
        var saved = Directory.CreateDirectory(Path.Combine(files.RootPath, "next")).FullName;
        var record = Path.Combine(active, "history.json");
        await File.WriteAllTextAsync(record, "retained");
        var config = await ConfigAsync(files.RootPath);
        await config.SaveAsync(new AppConfig(DataRoot: "next", DataSource: DataSourceKind.Synthetic));
        await using var before = Host(active).BuildServiceProvider();
        await using var after = Host(saved).BuildServiceProvider();

        var pending = await Service(config, before).AssessAsync();
        pending.Status.Should().Be(SetupUpgradeReadinessStatus.NeedsAttention);
        pending.Checks.Single(c => c.Id == "data-directory-backup").Items.Should().Equal(active, saved);
        pending.Checks.Single(c => c.Id == "data-root-activation").Detail.Should().Contain(active).And.Contain(saved);
        Directory.Delete(saved);
        (await Service(config, before).AssessAsync()).Status.Should().Be(SetupUpgradeReadinessStatus.Blocked);
        Directory.Exists(saved).Should().BeFalse();
        Directory.CreateDirectory(saved);
        var restarted = await Service(config, after).AssessAsync();
        restarted.Checks.Should().NotContain(c => c.Id == "data-root-activation");
        restarted.Checks.Single(c => c.Id == "data-directory-backup").Items.Should().Equal(saved);
        (await File.ReadAllTextAsync(record)).Should().Be("retained");
        Directory.EnumerateFileSystemEntries(saved).Should().BeEmpty();
    }

    [Fact]
    public async Task StalledReader_IsBoundedAndCallerCancellationPropagates()
    {
        using var files = TestArtifactDirectory.Create(nameof(StalledReader_IsBoundedAndCallerCancellationPropagates));
        var config = await ConfigAsync(files.RootPath);
        await using var services = Host(files.RootPath).BuildServiceProvider();
        var stalled = new TaskCompletionSource<PostgresMigrationInspection>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new SetupUpgradeReadinessService(config.CoreStore, services,
            () => new PersistenceStatusSnapshot("partial", ["ledger"], []),
            _ => [new("ledger", "Ledger", "MERIDIAN_LEDGER_CONNECTION_STRING", _ => stalled.Task)],
            TimeSpan.FromMilliseconds(100), TimeProvider.System);
        using var cancel = new CancellationTokenSource();
        try
        {
            var result = await service.AssessAsync().WaitAsync(TimeSpan.FromSeconds(5));
            result.Status.Should().Be(SetupUpgradeReadinessStatus.NeedsAttention);
            result.Checks.Single(c => c.Id == "schema-ledger").Detail.Should().Contain("did not finish");
            var assessment = service.AssessAsync(cancel.Token);
            cancel.Cancel();
            await FluentActions.Awaiting(() => assessment).Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            stalled.TrySetCanceled();
        }
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task RealRunners_IdentifyPendingAndIncompatibleLedgersWithoutApplyingScripts()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var ct = timeout.Token;
        await using var server = await PostgresTestServer.CreateAsync("MERIDIAN_LEDGER_CONNECTION_STRING", ct: ct);
        using var files = TestArtifactDirectory.Create(nameof(RealRunners_IdentifyPendingAndIncompatibleLedgersWithoutApplyingScripts));
        var config = await ConfigAsync(files.RootPath);
        var schema = server.CreateSchemaName("upgrade");
        var moneyMarket = server.CreateSchemaName("upgrade_mm");
        var cs = server.ConnectionString;
        await using var services = Host(files.RootPath)
            .AddSingleton(new BankingStoreOptions { ConnectionString = cs, Schema = schema })
            .AddSingleton(new MoneyMarketStoreOptions { ConnectionString = cs, Schema = moneyMarket })
            .AddSingleton(new ScopedAccessStoreOptions { ConnectionString = cs, Schema = schema })
            .AddSingleton(new AssetOperationsOptions { ConnectionString = cs, Schema = schema })
            .AddSingleton(new DirectLendingOptions { ConnectionString = cs, Schema = schema })
            .BuildServiceProvider();
        var service = Service(config, services, "banking", "money-market", "direct-lending", "asset-operations", "scoped-access");
        var initial = await service.AssessAsync(ct);
        initial.Checks.Where(c => c.Category == "database" && c.Status == SetupUpgradeCheckStatus.Attention)
            .Should().HaveCount(5).And.OnlyContain(c => c.Items.Count > 0);
        initial.Checks.Single(c => c.Id == "database-backup").Items.Should().HaveCount(5);

        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(ct);
        await using var create = new NpgsqlCommand($"""
            create schema {schema};
            create table {schema}.asset_operations_schema_migrations (migration_id text, checksum text);
            insert into {schema}.asset_operations_schema_migrations values ('999_future.sql', 'fixture');
            """, connection);
        await create.ExecuteNonQueryAsync(ct);
        var drift = await service.AssessAsync(ct);
        drift.Status.Should().Be(SetupUpgradeReadinessStatus.Blocked);
        drift.Checks.Single(c => c.Id == "schema-asset-operations").Items.Should().Equal("999_future.sql");
        drift.Checks.Single(c => c.Id == "schema-direct-lending").Status.Should().Be(SetupUpgradeCheckStatus.Attention);
        await using var verify = new NpgsqlCommand($"""
            select count(*) from information_schema.tables where table_schema in ('{schema}', '{moneyMarket}');
            """, connection);
        (await verify.ExecuteScalarAsync(ct)).Should().Be(1L);
    }

    private static IServiceCollection Host(string root) =>
        new ServiceCollection().AddSingleton(new StorageOptions { RootPath = root });

    private static SetupUpgradeReadinessService Service(ConfigStore config, IServiceProvider host, params string[] domains) =>
        new(config.CoreStore, host, () => new PersistenceStatusSnapshot(domains.Length == 0 ? "none" : "partial", domains, []),
            SetupUpgradeReadinessService.ResolveSources, TimeSpan.FromSeconds(5), TimeProvider.System);

    private static async Task<ConfigStore> ConfigAsync(string root)
    {
        var config = new ConfigStore(Path.Combine(root, "appsettings.json"));
        await config.SaveAsync(new AppConfig(DataRoot: root, DataSource: DataSourceKind.Synthetic));
        return config;
    }
}
