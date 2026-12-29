using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Application.ProviderRouting;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Meridian.Execution.Sdk;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using CoreConfigStore = Meridian.Application.UI.ConfigStore;

namespace Meridian.Tests.Ui;

public sealed partial class BrokeragePortfolioSyncServiceTests
{
    private static readonly DateTimeOffset ScopeTime = new(2026, 12, 10, 15, 0, 0, TimeSpan.Zero);
    private const string ScopeAccount = "SYNTH-42";

    private static async Task<(ServiceProvider Services, ProviderRuntimeCredentialService Runtime,
        ProviderRuntimeCredentialApplicationTracker Tracker)> CreatePaperConnectionsAsync(string root, TimeProvider clock)
    {
        var config = new CoreConfigStore(Path.Combine(root, "appsettings.json"));
        await config.SaveAsync(new AppConfig(DataRoot: root, ProviderConnections: new ProviderConnectionsConfig(
            Connections: [
                new ProviderConnectionConfig("first", "alpaca", "First", TenantId: "tenant",
                    ExternalAccountId: ScopeAccount, CredentialEnvironment: "paper"),
                new ProviderConnectionConfig("second", "alpaca", "Second", TenantId: "tenant",
                    ExternalAccountId: ScopeAccount, CredentialEnvironment: "paper")
            ])));
        var tracker = new ProviderRuntimeCredentialApplicationTracker();
        var runtime = new ProviderRuntimeCredentialService(config, Substitute.For<IProviderCredentialStore>(), applicationTracker: tracker);
        var services = new ServiceCollection().AddSingleton(config).AddSingleton(runtime)
            .AddSingleton<TimeProvider>(clock)
            .AddSingleton<IFundAccountService, InMemoryFundAccountService>().BuildServiceProvider();
        return (services, runtime, tracker);
    }

    [Fact]
    public async Task GetHouseholdAsync_SameHoldingAcrossConnections_WithholdsTotalsOnlyForVisibleActiveDuplicates()
    {
        var root = CreateTempRoot();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = timeout.Token;
            var adapter = new ScopedBroker();
            var (container, runtime, tracker) = await CreatePaperConnectionsAsync(root, new FixedTimeProvider(ScopeTime));
            await using var services = container;
            var accounts = services.GetRequiredService<IFundAccountService>();
            BrokeragePortfolioSyncService Restart() => new(new(root, TimeSpan.FromHours(2), "alpaca"),
                [], [adapter], [adapter], services, NullLogger<BrokeragePortfolioSyncService>.Instance);
            var service = Restart();
            var first = Guid.NewGuid();
            var second = Guid.NewGuid();
            foreach (var (id, connection) in new[] { (first, "first"), (second, "second") })
            {
                await accounts.CreateAccountAsync(new CreateAccountRequest(id, AccountTypeDto.Brokerage,
                    connection, "Synthetic fund account", "USD", ScopeTime.AddDays(-10), "tests"), ct);
                await runtime.BindAsync("alpaca", connection, "tenant", ct);
                tracker.MarkApplied("alpaca");
                await service.LinkAccountAsync(id, new("ALPACA", ScopeAccount, ConnectionId: connection), ct);
                (await service.RunSyncAsync(id, ct: ct, passportTenantId: "tenant", passportCompanyId: connection))
                    .PortfolioComplete.Should().BeTrue();
            }

            service = Restart();
            var reads = adapter.Reads;
            var household = await service.GetHouseholdAsync("alpaca", AllowScope, ct, "tenant");
            household.Accounts.Should().HaveCount(2).And.OnlyContain(row => row.HasDuplicateLink);
            household.Accounts.Select(row => row.LinkId).Should().OnlyHaveUniqueItems();
            foreach (var row in household.Accounts)
            {
                row.Warnings.Should().ContainSingle(message => message.Contains("duplicate brokerage link"));
                row.CashValue!.ExactValue.Should().Be("0");
                row.EquityValue!.ExactValue.Should().Be("1000.01");
                row.BuyingPowerValue!.ExactValue.Should().Be("5000");
            }
            var usd = household.CurrencyTotals.Should().ContainSingle().Which;
            usd.AccountCount.Should().Be(2);
            usd.Cash.Should().BeNull("an observed zero is still an ambiguous household total");
            usd.Equity.Should().BeNull("neither 1000.01 nor 2000.02 is established as household equity");
            usd.CashValue!.Availability.Should().Be(WorkstationFinancialAvailability.Unavailable);
            usd.EquityValue!.ExactValue.Should().BeNull();
            usd.EquityValue.UnavailableReason.Should().Contain("duplicate brokerage link");

            var authorized = await service.GetHouseholdAsync(null,
                (_, _) => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid> { first }), ct);
            var company = await service.GetHouseholdAsync(null, AllowScope, ct, "tenant", "first");
            await service.LinkAccountAsync(second, new("alpaca", "REPLACEMENT"), ct);
            var relinked = await service.GetHouseholdAsync(null, AllowScope, ct);
            foreach (var scoped in new[] { authorized, company, relinked })
            {
                var row = scoped.Accounts.Should().ContainSingle().Which;
                row.FundAccountId.Should().Be(first);
                row.HasDuplicateLink.Should().BeFalse();
                row.Warnings.Concat(scoped.Warnings).Should().NotContain(message => message.Contains("duplicate"));
                scoped.CurrencyTotals.Single().EquityValue!.ExactValue.Should().Be("1000.01");
            }
            adapter.Reads.Should().Be(reads, "household views read retained evidence");
            (await accounts.GetBalanceHistoryAsync(first, ct: ct)).Should().ContainSingle();
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Theory]
    [InlineData("otheruuid", null)]
    [InlineData("SECOND-ID", "otheruuid")]
    [InlineData("id123", null)]
    public async Task GetHouseholdAsync_ProviderAliases_OnlyFlagVisibleLinksWithinTheSameBroker(
        string secondId, string? secondAliases)
    {
        var root = CreateTempRoot();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = timeout.Token;
            var broker = new ScopedBroker { Aliases = "ID123,OTHERUUID" };
            var other = new ScopedBroker { ProviderId = "robinhood" };
            await using var services = new ServiceCollection()
                .AddSingleton<TimeProvider>(new FixedTimeProvider(ScopeTime))
                .AddSingleton<IFundAccountService, InMemoryFundAccountService>().BuildServiceProvider();
            var accounts = services.GetRequiredService<IFundAccountService>();
            var service = new BrokeragePortfolioSyncService(new(root, TimeSpan.FromHours(2), "alpaca"),
                [], [broker, other], [broker, other], services, NullLogger<BrokeragePortfolioSyncService>.Instance);
            async Task<Guid> SyncAsync(string provider, string external)
            {
                var id = Guid.NewGuid();
                await accounts.CreateAccountAsync(new CreateAccountRequest(id, AccountTypeDto.Brokerage,
                    id.ToString("N"), "Synthetic account", "USD", ScopeTime.AddDays(-10), "tests"), ct);
                await service.LinkAccountAsync(id, new(provider, external), ct);
                (await service.RunSyncAsync(id, ct: ct)).PortfolioComplete.Should().BeTrue();
                return id;
            }

            var first = await SyncAsync("alpaca", "ID123");
            var projection = (await service.GetActivityAsync(first, ct))!;
            projection.AccountAliasDigests.Should().NotBeNullOrEmpty();
            (await File.ReadAllTextAsync(projection.ProjectionPath, ct)).Should().NotContain("OTHERUUID");
            broker.Aliases = secondAliases;
            var second = await SyncAsync("alpaca", secondId);
            var independent = await SyncAsync("robinhood", "ID123");
            var household = await service.GetHouseholdAsync(null, AllowScope, ct);
            household.Accounts.Where(row => row.HasDuplicateLink).Select(row => row.FundAccountId)
                .Should().BeEquivalentTo(new[] { first, second });
            household.CurrencyTotals.Single().Equity.Should().BeNull();

            var scoped = await service.GetHouseholdAsync(null,
                (_, _) => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid> { first, independent }), ct);
            scoped.Accounts.Should().HaveCount(2).And.OnlyContain(row => !row.HasDuplicateLink);
            scoped.Warnings.Should().NotContain(message => message.Contains("duplicate"));
            scoped.CurrencyTotals.Single().EquityValue!.ExactValue.Should().Be("2000.02");
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task GetHouseholdAsync_UnknownEnvironment_CannotExcludeOverlapWithEitherPaperOrLive()
    {
        var root = CreateTempRoot();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = timeout.Token;
            var broker = new ScopedBroker();
            var (service, services) = CreateService(root, broker, broker, true, timeProvider: new FixedTimeProvider(ScopeTime));
            await using var provider = services;
            var accounts = services.GetRequiredService<IFundAccountService>();
            async Task SyncAsync(BrokeragePortfolioSyncService source, string code, string external, string currency)
            {
                var id = Guid.NewGuid();
                await accounts.CreateAccountAsync(new CreateAccountRequest(id, AccountTypeDto.Brokerage,
                    code, "Synthetic account", currency, ScopeTime.AddDays(-10), "tests"), ct);
                await source.LinkAccountAsync(id, new("alpaca", external), ct);
                (await source.RunSyncAsync(id, ct: ct)).PortfolioComplete.Should().BeTrue();
            }

            await SyncAsync(service, "paper", ScopeAccount, "USD");
            broker.SyncEnvironment = "live";
            await SyncAsync(service, "live", ScopeAccount, "USD");
            broker.Currency = "EUR";
            await SyncAsync(service, "other", "SYNTH-43", "EUR");
            var distinct = await service.GetHouseholdAsync(null, AllowScope, ct);
            distinct.Accounts.Should().HaveCount(3).And.OnlyContain(row => !row.HasDuplicateLink);
            var mixed = distinct.CurrencyTotals.Single(total => total.Currency == "USD");
            mixed.Cash.Should().BeNull();
            mixed.Equity.Should().BeNull();
            mixed.EquityValue!.UnavailableReason.Should().Contain("different environments");
            mixed.CashValue!.Availability.Should().Be(WorkstationFinancialAvailability.Unavailable);

            var unscoped = new BrokeragePortfolioSyncService(new(root, TimeSpan.FromHours(2), "alpaca"),
                [], [new AccountStatePortfolioAdapter(ScopeTime)], [new ThrowingActivityAdapter("alpaca", "Activity unavailable")],
                services, NullLogger<BrokeragePortfolioSyncService>.Instance);
            await SyncAsync(unscoped, "unknown", ScopeAccount, "USD");
            var ambiguous = await service.GetHouseholdAsync(null, AllowScope, ct);
            ambiguous.Accounts.Where(row => row.HasDuplicateLink).Should().HaveCount(3)
                .And.OnlyContain(row => row.ExternalAccountId == ScopeAccount);
            ambiguous.CurrencyTotals.Single(total => total.Currency == "USD").Equity.Should().BeNull();
            var euro = ambiguous.CurrencyTotals.Single(total => total.Currency == "EUR");
            euro.Equity.Should().Be(1_000.01m);
            euro.CashValue!.ExactValue.Should().Be("0");
            euro.EquityValue!.ExactValue.Should().Be("1000.01");
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task Relink_SameAccountAcrossPaperAndLive_IsolatesHistoryAfterRestartAndRejectsSuspendedSelections()
    {
        var root = CreateTempRoot();
        try
        {
            var id = Guid.NewGuid();
            var adapter = new ScopedBroker();
            var config = new CoreConfigStore(Path.Combine(root, "appsettings.json"));
            await config.SaveAsync(new AppConfig(DataRoot: root, ProviderConnections: new ProviderConnectionsConfig(
                Connections: [
                    new ProviderConnectionConfig("first", "alpaca", "First", TenantId: "tenant",
                        ExternalAccountId: ScopeAccount, CredentialEnvironment: "paper"),
                    new ProviderConnectionConfig("second", "alpaca", "Second", TenantId: "tenant",
                        ExternalAccountId: ScopeAccount, CredentialEnvironment: "live")
                ])));
            var tracker = new ProviderRuntimeCredentialApplicationTracker();
            var runtime = new ProviderRuntimeCredentialService(config, Substitute.For<IProviderCredentialStore>(), applicationTracker: tracker);
            await runtime.BindAsync("alpaca", "first", "tenant");
            await using var services = new ServiceCollection().AddSingleton(config).AddSingleton(runtime)
                .AddSingleton<TimeProvider>(new FixedTimeProvider(ScopeTime))
                .AddSingleton<IFundAccountService, InMemoryFundAccountService>().BuildServiceProvider();
            var accounts = services.GetRequiredService<IFundAccountService>();
            await AddScopedAccountAsync(accounts, id);
            BrokeragePortfolioSyncService Restart() => new(new(root, TimeSpan.FromHours(2), "alpaca"),
                [], [adapter], [adapter], services, NullLogger<BrokeragePortfolioSyncService>.Instance);
            var service = Restart();
            var link = await service.LinkAccountAsync(id, new("alpaca", ScopeAccount, ConnectionId: "first"));
            link!.Environment.Should().Be("paper");
            (await service.RunSyncAsync(id, passportTenantId: "tenant")).Health.Should().Be(WorkstationBrokerageSyncHealth.Failed);
            tracker.MarkApplied("alpaca");
            (await service.RunSyncAsync(id, passportTenantId: "other")).Health.Should().Be(WorkstationBrokerageSyncHealth.Failed);
            (await service.RunSyncAsync(id, new("alpaca", "synth-42"), passportTenantId: "tenant"))
                .Health.Should().Be(WorkstationBrokerageSyncHealth.Failed);
            adapter.Reads.Should().Be(0);
            (await service.RunSyncAsync(id, new("alpaca", ScopeAccount), passportTenantId: "tenant"))
                .Health.Should().Be(WorkstationBrokerageSyncHealth.Healthy);
            var prior = (await service.GetActivityAsync(id))!;
            prior.Link.ConnectionId.Should().Be("first");
            (await service.GetCashFlowAsync(id, null, null)).NetCashFlow.Should().Be(25m);
            adapter.SyncEnvironment = "live";
            await runtime.BindAsync("alpaca", "second", "tenant");
            tracker.MarkApplied("alpaca");
            (await service.RunSyncAsync(id, passportTenantId: "tenant")).Health.Should().Be(WorkstationBrokerageSyncHealth.Failed);
            adapter.Reads.Should().Be(2, "a different selected connection cannot run under the original link");

            var replacement = await service.LinkAccountAsync(id, new("alpaca", ScopeAccount, ConnectionId: "second"));
            replacement!.LinkId.Should().HaveValue().And.NotBe(link.LinkId!.Value);
            service = Restart();
            (await service.GetStatusAsync(id)).LastSuccessfulSyncAt.Should().BeNull();
            (await service.GetReportedAccountStateAsync(id)).Should().BeNull();
            (await service.GetBalanceOriginAsync(id))!.Link!.LinkId.Should().Be(link.LinkId, "the retained balance is still the paper link's");
            (await service.GetActivityAsync(id)).Should().BeNull();
            (await service.GetFillHistoryAsync(id)).Should().BeEmpty();
            (await service.GetCashTransactionHistoryAsync(id)).Should().BeEmpty();
            (await service.GetHouseholdAsync(null, AllowScope)).Accounts.Should().BeEmpty();
            (await service.GetReportedAccountStatesAsync(AllowScope)).Should().BeEmpty();
            (await service.GetCashFlowAsync(id, null, null)).NetCashFlow.Should().BeNull();
            (await service.GetPerformanceAsync(id, null, null)).Points.Should().BeEmpty();

            adapter.Amount = 75m;
            (await service.RunSyncAsync(id, passportTenantId: "tenant")).Health.Should().Be(WorkstationBrokerageSyncHealth.Healthy);
            var current = (await Restart().GetActivityAsync(id))!;
            current.Link.ConnectionId.Should().Be("second");
            current.Status.LinkId.Should().Be(replacement.LinkId);
            current.AccountState!.LinkId.Should().Be(replacement.LinkId);
            (await service.GetHouseholdAsync(null, AllowScope)).Accounts.Single().LinkId.Should().Be(replacement.LinkId);
            (await service.GetCashFlowAsync(id, null, null)).LinkId.Should().Be(replacement.LinkId);
            (await service.GetPerformanceAsync(id, null, null)).LinkId.Should().Be(replacement.LinkId);
            current.Status.Environment.Should().Be("live");
            current.CashTransactions.Should().ContainSingle().Which.Amount.Should().Be(75m);
            (await service.GetCashTransactionHistoryAsync(id)).Should().ContainSingle().Which.Amount.Should().Be(75m);
            (await accounts.GetBalanceHistoryAsync(id)).Should().HaveCount(2, "the same balances in another environment are distinct evidence");
            (await service.GetPerformanceAsync(id, null, null)).HasSufficientHistory.Should().BeFalse();
            (await service.GetLinkHistoryAsync(id))!.Links.Select(item => item.Record.Environment).Should().Equal("paper", "live");
            current.RawSnapshotPath.Should().NotBe(prior.RawSnapshotPath);
            File.Exists(prior.RawSnapshotPath).Should().BeTrue();
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Theory]
    [InlineData(BrokerageBalanceGaps.Cash)]
    [InlineData(BrokerageBalanceGaps.Equity)]
    [InlineData(BrokerageBalanceGaps.BuyingPower)]
    public async Task PortfolioGap_PreservesTheOtherFieldsAndNeverEnrichesWithPlaceholderCashOrEquity(BrokerageBalanceGaps gap)
    {
        var root = CreateTempRoot();
        try
        {
            var id = Guid.NewGuid();
            var adapter = new ScopedBroker { Gaps = gap };
            var (service, services) = CreateService(root, adapter, adapter, true, timeProvider: new FixedTimeProvider(ScopeTime));
            await using var provider = services;
            var accounts = services.GetRequiredService<IFundAccountService>();
            await AddScopedAccountAsync(accounts, id);
            var status = await service.RunSyncAsync(id);
            status.Health.Should().Be(WorkstationBrokerageSyncHealth.Degraded);
            status.PortfolioReceived.Should().BeTrue();
            status.PortfolioComplete.Should().BeFalse();
            var household = await service.GetHouseholdAsync(null, AllowScope);
            var row = household.Accounts.Should().ContainSingle().Which;
            row.Cash.Should().Be(gap == BrokerageBalanceGaps.Cash ? null : 0m);
            row.Equity.Should().Be(gap == BrokerageBalanceGaps.Equity ? null : 1_000.01m);
            row.BuyingPower.Should().Be(gap == BrokerageBalanceGaps.BuyingPower ? null : 5_000m);
            var state = (await service.GetReportedAccountStateAsync(id))!;
            state.Cash.Should().Be(row.Cash);
            state.Equity.Should().Be(row.Equity);
            state.BuyingPower.Should().Be(row.BuyingPower);
            state.TradingBlocked.Should().BeTrue();
            household.CurrencyTotals.Single().Cash.Should().Be(row.Cash);
            (await accounts.GetBalanceHistoryAsync(id)).Should().HaveCount(gap == BrokerageBalanceGaps.BuyingPower ? 1 : 0);
            (await accounts.GetReconciliationRunsAsync(id)).Should().HaveCount(gap == BrokerageBalanceGaps.BuyingPower ? 1 : 0);
            adapter.Gaps = BrokerageBalanceGaps.None;
            (await service.RunSyncAsync(id)).Health.Should().Be(WorkstationBrokerageSyncHealth.Healthy);
            (await accounts.GetBalanceHistoryAsync(id)).Should().ContainSingle().Which.CashBalance.Should().Be(0m);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task LinkEpoch_SameInstantAndConnection_DoesNotRevivePriorActivityOrCorruptNestedEvidence()
    {
        var root = CreateTempRoot();
        try
        {
            var id = Guid.NewGuid();
            var adapter = new ScopedBroker();
            var (service, services) = CreateService(root, adapter, adapter, true, timeProvider: new FixedTimeProvider(ScopeTime));
            await using var provider = services;
            var accounts = services.GetRequiredService<IFundAccountService>();
            await AddScopedAccountAsync(accounts, id);
            await service.LinkAccountAsync(id, new("alpaca", ScopeAccount));
            await service.RunSyncAsync(id);
            var projection = (await service.GetActivityAsync(id))!;
            var json = JsonNode.Parse(await File.ReadAllTextAsync(projection.ProjectionPath))!;
            json["accountState"]!["connectionId"] = "OTHER";
            await File.WriteAllTextAsync(projection.ProjectionPath, json.ToJsonString());
            (await service.GetActivityAsync(id)).Should().BeNull();
            (await service.GetHouseholdAsync(null, AllowScope)).Accounts.Should().BeEmpty();
            await service.LinkAccountAsync(id, new("alpaca", ScopeAccount));
            adapter.Amount = 0m;
            await service.RunSyncAsync(id);
            (await service.GetCashFlowAsync(id, null, null)).NetCashFlow.Should().Be(0m);
            File.Delete(Path.Combine(root, "links", $"{id:N}.json"));
            (await service.GetViewAsync(id)).Should().BeNull();
            (await service.GetCashTransactionHistoryAsync(id)).Should().BeEmpty();
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScheduledRead_AccessRevokedByProviderReturn_StopsBeforeAnotherReadOrRetention(bool duringPortfolio)
    {
        var root = CreateTempRoot();
        try
        {
            var id = Guid.NewGuid();
            var allowed = true;
            var adapter = new ScopedBroker
            {
                OnRead = () => allowed = !duringPortfolio,
                DuringActivity = () => allowed = false
            };
            var (service, services) = CreateService(root, adapter, adapter, true, timeProvider: new FixedTimeProvider(ScopeTime));
            await using var provider = services;
            await AddScopedAccountAsync(services.GetRequiredService<IFundAccountService>(), id);
            await service.LinkAccountAsync(id, new("alpaca", ScopeAccount));
            IBrokerageRefreshSource scheduled = service;
            var link = await scheduled.CurrentAsync(id, default);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => scheduled.RefreshAsync(link!,
                "tenant", "company", "operator", _ => Task.FromResult(allowed), default));
            adapter.Reads.Should().Be(duringPortfolio ? 1 : 2);
            Directory.GetFiles(root, "checkpoint.json", SearchOption.AllDirectories).Should().BeEmpty();
            (await service.GetActivityAsync(id)).Should().BeNull();
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task EnvironmentChangedDuringActivity_DoesNotPoisonTheDurableInboxOnRetry()
    {
        var root = CreateTempRoot();
        try
        {
            var id = Guid.NewGuid();
            var adapter = new ScopedBroker();
            adapter.DuringActivity = () => adapter.SyncEnvironment = "live";
            var (service, services) = CreateService(root, adapter, adapter, true, timeProvider: new FixedTimeProvider(ScopeTime));
            await using var provider = services;
            await AddScopedAccountAsync(services.GetRequiredService<IFundAccountService>(), id);
            await service.LinkAccountAsync(id, new("alpaca", ScopeAccount));
            (await service.RunSyncAsync(id)).Health.Should().Be(WorkstationBrokerageSyncHealth.Failed);
            Directory.GetFiles(root, "checkpoint.json", SearchOption.AllDirectories).Should().BeEmpty();
            adapter.DuringActivity = null;
            adapter.SyncEnvironment = "paper";
            adapter.Amount = 7.11m;
            (await service.RunSyncAsync(id)).Health.Should().Be(WorkstationBrokerageSyncHealth.Healthy);
            (await service.GetCashFlowAsync(id, null, null)).NetCashFlow.Should().Be(7.11m);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task LostPointerDuringRead_NoSharedFinancialSideEffects()
    {
        var root = CreateTempRoot();
        try
        {
            var id = Guid.NewGuid();
            var adapter = new ScopedBroker { OnRead = () => File.Delete(Path.Combine(root, "links", $"{id:N}.json")) };
            var (service, services) = CreateService(root, adapter, adapter, true, timeProvider: new FixedTimeProvider(ScopeTime));
            await using var provider = services;
            var accounts = services.GetRequiredService<IFundAccountService>();
            await AddScopedAccountAsync(accounts, id);
            await service.LinkAccountAsync(id, new("alpaca", ScopeAccount));
            (await service.RunSyncAsync(id)).Health.Should().Be(WorkstationBrokerageSyncHealth.Failed);
            (await service.GetViewAsync(id)).Should().BeNull();
            (await accounts.GetBalanceHistoryAsync(id)).Should().BeEmpty();
            (await accounts.GetReconciliationRunsAsync(id)).Should().BeEmpty();
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task ExecutionOnlyActivity_EquityChangeCannotBeReportedAsInvestmentPerformance()
    {
        var root = CreateTempRoot();
        try
        {
            var id = Guid.NewGuid();
            var adapter = new ScopedBroker { ProvidesCash = false };
            var (service, services) = CreateService(root, adapter, adapter, true, timeProvider: new FixedTimeProvider(ScopeTime));
            await using var provider = services;
            var accounts = services.GetRequiredService<IFundAccountService>();
            await AddScopedAccountAsync(accounts, id);
            await accounts.RecordBalanceSnapshotAsync(new(id, new DateOnly(2026, 12, 8), "USD", 700m, "manual-opening-balance"));
            await service.RunSyncAsync(id);
            var result = await service.GetPerformanceAsync(id, null, null);
            result.CashAdjustedReturn.Should().BeNull();
            result.HasSufficientHistory.Should().BeFalse();
            result.Warnings.Should().Contain(warning => warning.Contains("does not supply cash"));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task Restore_FundBalancesWithoutBrokerageFiles_CannotTurnDepositsIntoReturns()
    {
        var root = CreateTempRoot();
        try
        {
            var id = Guid.NewGuid();
            // Sync starts just before midnight. The complete activity window closes during the read.
            var midnight = new DateTimeOffset(2026, 12, 11, 0, 0, 0, TimeSpan.Zero);
            var time = new FixedTimeProvider(midnight.AddSeconds(-1));
            var broker = new ScopedBroker
            {
                Amount = 300.01m,
                Coverage = new BrokerageActivityCoverageDto(new DateTimeOffset(2026, 12, 8, 0, 0, 0, TimeSpan.Zero), midnight),
                DuringActivity = () => time.UtcNow = midnight
            };
            var (service, services) = CreateService(root, broker, broker, true, timeProvider: time);
            await using var provider = services;
            var accounts = services.GetRequiredService<IFundAccountService>();
            await AddScopedAccountAsync(accounts, id);
            await accounts.RecordBalanceSnapshotAsync(new(id, new DateOnly(2026, 12, 8), "USD", 700m, "manual-opening-balance"));
            await service.LinkAccountAsync(id, new("alpaca", ScopeAccount));
            await service.RunSyncAsync(id);
            (await service.GetPerformanceAsync(id, null, null)).CashAdjustedReturn.Should().Be(0m);
            DeleteTempRoot(root);
            (await accounts.GetBalanceHistoryAsync(id)).Should().HaveCount(2);
            var result = await service.GetPerformanceAsync(id, null, null);
            result.HasSufficientHistory.Should().BeFalse();
            result.CashAdjustedReturn.Should().BeNull();
            result.ReturnFigures.Should().BeEmpty();
            result.Warnings.Should().Contain(message => message.Contains("evidence is unavailable"));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Theory]
    [InlineData(false, BrokerageDiscoveryStatusDto.Success)]
    [InlineData(true, BrokerageDiscoveryStatusDto.InvalidResponse)]
    public async Task DiscoverAccountDiagnosticsAsync_RuntimeBoundByProviderAlias_AcceptsOnlyAnUnambiguousCatalogRow(
        bool duplicateAlias, BrokerageDiscoveryStatusDto expected)
    {
        var root = CreateTempRoot();
        try
        {
            const string accountNumber = "PA3SYNTH01";
            const string uuid = "6f1c2d3e-0000-4000-8000-000000000042";
            var config = new CoreConfigStore(Path.Combine(root, "appsettings.json"));
            await config.SaveAsync(new AppConfig(DataRoot: root, ProviderConnections: new ProviderConnectionsConfig(
                Connections: [
                    new ProviderConnectionConfig("first", "alpaca", "First", TenantId: "tenant",
                        ExternalAccountId: uuid, CredentialEnvironment: "paper")
                ])));
            var tracker = new ProviderRuntimeCredentialApplicationTracker();
            var runtime = new ProviderRuntimeCredentialService(config, Substitute.For<IProviderCredentialStore>(), applicationTracker: tracker);
            await runtime.BindAsync("alpaca", "first", "tenant");
            tracker.MarkApplied("alpaca");
            await using var services = new ServiceCollection().AddSingleton(config).AddSingleton(runtime)
                .AddSingleton<TimeProvider>(new FixedTimeProvider(ScopeTime))
                .AddSingleton<IFundAccountService, InMemoryFundAccountService>().BuildServiceProvider();
            // Alpaca's catalog names the account by its number and lists the UUID only as an alias.
            BrokerageExternalAccountDto Row(string id) => new("alpaca", id, id, "active", "USD", ScopeTime,
                new Dictionary<string, string>
                {
                    ["environment"] = "paper",
                    [BrokerageExternalAccountMetadata.AccountIdAliases] = uuid
                });
            var catalog = new FixedAccountCatalog("alpaca",
                duplicateAlias ? [Row(accountNumber), Row("PA3SYNTH02")] : [Row(accountNumber)]);
            var adapter = new ScopedBroker();
            var service = new BrokeragePortfolioSyncService(new(root, TimeSpan.FromHours(2), "alpaca"),
                [catalog], [adapter], [adapter], services, NullLogger<BrokeragePortfolioSyncService>.Instance);
            var id = Guid.NewGuid();
            await AddScopedAccountAsync(services.GetRequiredService<IFundAccountService>(), id);
            await service.LinkAccountAsync(id, new("alpaca", uuid, ConnectionId: "first"));

            var discovery = await service.DiscoverAccountDiagnosticsAsync(AllowScope, "tenant");

            discovery.Providers.Should().ContainSingle().Which.Status.Should().Be(expected);
            if (duplicateAlias)
            {
                discovery.Accounts.Should().BeEmpty("an alias claimed by two rows cannot choose either account");
            }
            else
            {
                discovery.Accounts.Should().ContainSingle().Which.AccountId.Should().Be(accountNumber);
                discovery.IsComplete.Should().BeTrue();
            }
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    /// <summary>
    /// With full activity coverage and one valuation per day, only the link-history guard stands
    /// between a paper opening equity and a live closing equity for the same external account.
    /// </summary>
    [Fact]
    public async Task GetPerformanceAsync_FullyCoveredWindowAcrossRelink_RejectsPriorEnvironmentEquity()
    {
        var root = CreateTempRoot();
        try
        {
            var id = Guid.NewGuid();
            var time = new FixedTimeProvider(ScopeTime);
            var adapter = new DatedBroker(time);
            var config = new CoreConfigStore(Path.Combine(root, "appsettings.json"));
            await config.SaveAsync(new AppConfig(DataRoot: root, ProviderConnections: new ProviderConnectionsConfig(
                Connections: [
                    new ProviderConnectionConfig("paper-conn", "alpaca", "Paper", TenantId: "tenant",
                        ExternalAccountId: ScopeAccount, CredentialEnvironment: "paper"),
                    new ProviderConnectionConfig("live-conn", "alpaca", "Live", TenantId: "tenant",
                        ExternalAccountId: ScopeAccount, CredentialEnvironment: "live")
                ])));
            var tracker = new ProviderRuntimeCredentialApplicationTracker();
            var runtime = new ProviderRuntimeCredentialService(config, Substitute.For<IProviderCredentialStore>(), applicationTracker: tracker);
            await using var services = new ServiceCollection().AddSingleton(config).AddSingleton(runtime)
                .AddSingleton<TimeProvider>(time)
                .AddSingleton<IFundAccountService, InMemoryFundAccountService>().BuildServiceProvider();
            await AddScopedAccountAsync(services.GetRequiredService<IFundAccountService>(), id);
            BrokeragePortfolioSyncService Restart() => new(new(root, TimeSpan.FromHours(2), "alpaca"),
                [], [adapter], [adapter], services, NullLogger<BrokeragePortfolioSyncService>.Instance);
            async Task SyncOnAsync(BrokeragePortfolioSyncService service, int day, decimal equity)
            {
                var close = new DateTimeOffset(2026, 12, day + 1, 0, 0, 0, TimeSpan.Zero);
                time.UtcNow = close.AddMinutes(-1);
                adapter.Equity = equity;
                adapter.Window = new(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), close);
                (await service.RunSyncAsync(id, passportTenantId: "tenant")).Health
                    .Should().Be(WorkstationBrokerageSyncHealth.Healthy);
            }

            await runtime.BindAsync("alpaca", "paper-conn", "tenant");
            tracker.MarkApplied("alpaca");
            var service = Restart();
            (await service.LinkAccountAsync(id, new("alpaca", ScopeAccount, ConnectionId: "paper-conn")))!
                .Environment.Should().Be("paper");
            await SyncOnAsync(service, 8, 100_000m);

            adapter.SyncEnvironment = "live";
            await runtime.BindAsync("alpaca", "live-conn", "tenant");
            tracker.MarkApplied("alpaca");
            (await service.LinkAccountAsync(id, new("alpaca", ScopeAccount, ConnectionId: "live-conn")))!
                .Environment.Should().Be("live");
            await SyncOnAsync(service, 9, 125_000m);
            await SyncOnAsync(service, 10, 126_250m);

            service = Restart();
            var contaminated = await service.GetPerformanceAsync(id, new DateOnly(2026, 12, 8), new DateOnly(2026, 12, 10));
            contaminated.Coverage!.Status.Should().Be("Covered", "activity coverage alone must not be what blocks this window");
            contaminated.HasSufficientHistory.Should().BeFalse();
            contaminated.CashAdjustedReturn.Should().BeNull("26.25% would be paper opening equity against live closing equity");
            contaminated.ReturnFigures.Should().BeEmpty();
            contaminated.Warnings.Should().Contain(warning => warning.Contains("cannot be attributed"));

            var live = await service.GetPerformanceAsync(id, new DateOnly(2026, 12, 9), new DateOnly(2026, 12, 10));
            live.Coverage!.Status.Should().Be("Covered");
            live.HasSufficientHistory.Should().BeTrue();
            live.CashAdjustedReturn.Should().Be(1_250m);
            var twr = live.ReturnFigures.Should().ContainSingle(row => row.Convention == "TimeWeighted").Which;
            twr.Status.Should().Be("Reported");
            twr.Value.Should().Be(0.01m);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    private static Task<IReadOnlySet<Guid>> AllowScope(IReadOnlyCollection<Guid> ids, CancellationToken ct)
        => Task.FromResult<IReadOnlySet<Guid>>(ids.ToHashSet());

    private static Task AddScopedAccountAsync(IFundAccountService accounts, Guid id)
        => accounts.CreateAccountAsync(new CreateAccountRequest(id, AccountTypeDto.Brokerage,
            ScopeAccount, "Synthetic account", "USD", ScopeTime.AddDays(-10), "tests"));

    private sealed class ScopedBroker : IBrokeragePortfolioSync, IBrokerageActivitySync, IBrokerageSyncEnvironment
    {
        public string ProviderId { get; init; } = "alpaca";
        public string SyncEnvironment { get; set; } = "paper";
        public string Currency { get; set; } = "USD";
        public string? Aliases { get; set; }
        public BrokerageActivityCoverageDto? Coverage { get; init; }
        public BrokerageBalanceGaps Gaps { get; set; }
        public decimal Amount { get; set; } = 25m;
        public decimal ReportedCash { get; init; }
        public bool FailPortfolio { get; set; }
        public int Reads { get; private set; }
        public Action? OnRead { get; init; }
        public bool ProvidesCash { get; init; } = true;
        public Action? DuringActivity { get; set; }

        public Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(string externalAccountId, CancellationToken ct = default)
        {
            Reads++;
            OnRead?.Invoke();
            if (FailPortfolio)
                throw new InvalidOperationException("Broker unavailable.");
            var account = new BrokerageExternalAccountDto(ProviderId, externalAccountId, "Synthetic", "active", Currency,
                ScopeTime, new Dictionary<string, string> { ["environment"] = SyncEnvironment });
            var balance = new BrokerageBalanceSnapshotDto(ReportedCash, 1_000.01m, 5_000m, Currency) { Gaps = Gaps };
            var nested = new BrokerageAccountSnapshotDto(ProviderId, externalAccountId, ScopeTime, Currency, "active",
                BrokerageMarginRegime.RegulationT, ReportedCash, 1_000.01m, 5_000m, TradingBlocked: true,
                SourceAttributes: Aliases is null ? null : new Dictionary<string, string>
                {
                    [BrokerageExternalAccountMetadata.AccountIdAliases] = Aliases
                })
            { Gaps = Gaps };
            return Task.FromResult(new BrokeragePortfolioSnapshotDto(account, balance, [], ScopeTime, nested,
                IsComplete: Gaps == BrokerageBalanceGaps.None));
        }

        public Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(string externalAccountId,
            DateTimeOffset? since = null, CancellationToken ct = default)
        {
            Reads++;
            DuringActivity?.Invoke();
            return Task.FromResult(new BrokerageActivitySnapshotDto(ProviderId, externalAccountId,
                Coverage?.UntilExclusive ?? ScopeTime, [], [],
                ProvidesCash ? [new("cash-1", "DEPOSIT", Amount, Currency, ScopeTime)] : [],
                Cursor: Coverage is null ? null : new("cash-1", ScopeTime, 1, 1, IsComplete: true))
            { CashTransactionsSupported = ProvidesCash, Coverage = Coverage });
        }
    }

    /// <summary>One USD valuation per sync date, no positions and an attested empty cash window.</summary>
    private sealed class DatedBroker(TimeProvider time) : IBrokeragePortfolioSync, IBrokerageActivitySync, IBrokerageSyncEnvironment
    {
        public string ProviderId => "alpaca";
        public string SyncEnvironment { get; set; } = "paper";
        public decimal Equity { get; set; }
        public BrokerageActivityCoverageDto? Window { get; set; }

        public Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(string externalAccountId, CancellationToken ct = default)
        {
            var now = time.GetUtcNow();
            var account = new BrokerageExternalAccountDto(ProviderId, externalAccountId, "Synthetic", "active", "USD",
                now, new Dictionary<string, string> { ["environment"] = SyncEnvironment });
            var nested = new BrokerageAccountSnapshotDto(ProviderId, externalAccountId, now, "USD", "active",
                BrokerageMarginRegime.Cash, Equity, Equity, Equity, TradingBlocked: false);
            return Task.FromResult(new BrokeragePortfolioSnapshotDto(account,
                new BrokerageBalanceSnapshotDto(Equity, Equity, Equity, "USD"), [], now, nested, IsComplete: true));
        }

        public Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(string externalAccountId,
            DateTimeOffset? since = null, CancellationToken ct = default)
            => Task.FromResult(new BrokerageActivitySnapshotDto(ProviderId, externalAccountId,
                Window!.UntilExclusive, [], [], [], Cursor: new(null, null, 1, 0, IsComplete: true))
            { CashTransactionsSupported = true, Coverage = Window });
    }
}
