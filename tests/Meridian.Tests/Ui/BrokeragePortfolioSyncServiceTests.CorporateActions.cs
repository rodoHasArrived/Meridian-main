using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Ui;

public sealed partial class BrokeragePortfolioSyncServiceTests
{
    [Fact]
    public async Task RunSyncAsync_RetainsTypedCorporateActionsInHistoryWithoutChangingTheProjection()
    {
        var root = CreateTempRoot();
        try
        {
            var activity = new CorporateActionAdapter();
            var (service, serviceProvider) = CreateService(root, new FixedPortfolioAdapter("alpaca"), activity, includeSecurityLookup: true);
            var fundAccountId = Guid.NewGuid();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await serviceProvider.GetRequiredService<IFundAccountService>().CreateAccountAsync(
                new CreateAccountRequest(fundAccountId, AccountTypeDto.Brokerage, "BRK-001", "Primary Brokerage", "USD",
                    DateTimeOffset.UtcNow.AddDays(-10), "tests"), cts.Token);
            var request = new WorkstationBrokerageSyncRunRequestDto("alpaca", "PA-123", "ops-review");

            await service.RunSyncAsync(fundAccountId, request, cts.Token);
            (await service.GetCorporateActionHistoryAsync(fundAccountId, cts.Token)).Should().BeNull("untyped activity is no evidence either way");

            activity.Events =
            [
                Event("split-1", "SSP", BrokerageActivityCategory.CorporateAction, BrokerageActivitySubtype.StockSplit, 0m, 10m),
                Event("jnl-1", "JNLC", BrokerageActivityCategory.Journal, BrokerageActivitySubtype.CashJournal, 5m, null)
            ];
            await service.RunSyncAsync(fundAccountId, request, cts.Token);
            activity.Events = [];
            await service.RunSyncAsync(fundAccountId, request, cts.Token);

            var action = (await service.GetCorporateActionHistoryAsync(fundAccountId, cts.Token)).Should().ContainSingle().Subject;
            action.Should().Match<FundAccountBrokerageCorporateActionDto>(row => row.EventId == "split-1"
                && row.EventType == "StockSplit" && row.Symbol == "AAPL" && row.Quantity == 10m && row.EffectiveDate != null);
            (await service.GetActivityAsync(fundAccountId, cts.Token))!.CorporateActions.Should().BeNullOrEmpty();
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    private static BrokerageActivityEventDto Event(string id, string code, BrokerageActivityCategory category,
        BrokerageActivitySubtype subtype, decimal amount, decimal? quantity)
        => new(id, code, category, subtype, ActivityEconomicTime.AddHours(-1), "USD", amount, "AAPL", quantity);

    private sealed class CorporateActionAdapter : IBrokerageActivitySync
    {
        public string ProviderId => "alpaca";
        public IReadOnlyList<BrokerageActivityEventDto>? Events { get; set; }

        public Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(string externalAccountId,
            DateTimeOffset? since = null, CancellationToken ct = default)
            => Task.FromResult(new BrokerageActivitySnapshotDto(ProviderId, externalAccountId, DateTimeOffset.UtcNow, [], [], [], Activities: Events));
    }
}
