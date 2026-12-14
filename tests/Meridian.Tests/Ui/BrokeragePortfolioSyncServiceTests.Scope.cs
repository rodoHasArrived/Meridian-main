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
            var broker = new ScopedBroker { Amount = 300.01m };
            var (service, services) = CreateService(root, broker, broker, true, timeProvider: new FixedTimeProvider(ScopeTime));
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

    private static Task<IReadOnlySet<Guid>> AllowScope(IReadOnlyCollection<Guid> ids, CancellationToken ct)
        => Task.FromResult<IReadOnlySet<Guid>>(ids.ToHashSet());

    private static Task AddScopedAccountAsync(IFundAccountService accounts, Guid id)
        => accounts.CreateAccountAsync(new CreateAccountRequest(id, AccountTypeDto.Brokerage,
            ScopeAccount, "Synthetic account", "USD", ScopeTime.AddDays(-10), "tests"));

    private sealed class ScopedBroker : IBrokeragePortfolioSync, IBrokerageActivitySync, IBrokerageSyncEnvironment
    {
        public string ProviderId => "alpaca";
        public string SyncEnvironment { get; set; } = "paper";
        public BrokerageBalanceGaps Gaps { get; set; }
        public decimal Amount { get; set; } = 25m;
        public int Reads { get; private set; }
        public Action? OnRead { get; init; }
        public bool ProvidesCash { get; init; } = true;
        public Action? DuringActivity { get; set; }

        public Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(string externalAccountId, CancellationToken ct = default)
        {
            Reads++;
            OnRead?.Invoke();
            var account = new BrokerageExternalAccountDto(ProviderId, externalAccountId, "Synthetic", "active", "USD",
                ScopeTime, new Dictionary<string, string> { ["environment"] = SyncEnvironment });
            var balance = new BrokerageBalanceSnapshotDto(0m, 1_000.01m, 5_000m, "USD") { Gaps = Gaps };
            var nested = new BrokerageAccountSnapshotDto(ProviderId, externalAccountId, ScopeTime, "USD", "active",
                BrokerageMarginRegime.RegulationT, 0m, 1_000.01m, 5_000m, TradingBlocked: true)
            { Gaps = Gaps };
            return Task.FromResult(new BrokeragePortfolioSnapshotDto(account, balance, [], ScopeTime, nested,
                IsComplete: Gaps == BrokerageBalanceGaps.None));
        }

        public Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(string externalAccountId,
            DateTimeOffset? since = null, CancellationToken ct = default)
        {
            Reads++;
            DuringActivity?.Invoke();
            return Task.FromResult(new BrokerageActivitySnapshotDto(ProviderId, externalAccountId, ScopeTime, [], [],
                ProvidesCash ? [new("cash-1", "DEPOSIT", Amount, "USD", ScopeTime)] : [])
            { CashTransactionsSupported = ProvidesCash });
        }
    }
}
