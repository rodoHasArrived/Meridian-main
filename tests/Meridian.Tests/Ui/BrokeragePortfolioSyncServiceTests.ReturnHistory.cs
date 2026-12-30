using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Ui;

public sealed partial class BrokeragePortfolioSyncServiceTests
{
    private static readonly DateOnly HistoryOpen = new(2026, 7, 29);
    private static readonly DateOnly HistoryClose = new(2026, 7, 31);

    [Fact]
    public Task ReturnHistory_StatementOnASyncedDay_DoesNotReplaceOrBlockTheSyncedBalance()
        => WithCashHistoryAsync([
            new("move", "TRANSFER", -500m, "USD", BridgeDay),
            new("in", "DEPOSIT", 40m, "USD", BridgeDay),
            new("div", "DIV", 12m, "USD", BridgeDay, "ACME")
        ], async (service, id, activity, ct) =>
        {
            var accounts = activity.Services.GetRequiredService<IFundAccountService>();
            await accounts.RecordBalanceSnapshotAsync(new RecordAccountBalanceSnapshotRequest(
                id, HistoryClose, "USD", 1m, StatementBalanceSource.For("synthetic"), SecuritiesMarketValue: 1m), ct);
            (await service.GetPerformanceAsync(id, null, null, ct)).HasSufficientHistory
                .Should().BeFalse("the single-account read still asks for one balance per day");

            (await service.ReadValuationDatesAsync(id, null, null, ct)).Should().Equal(HistoryOpen, HistoryClose);
            var history = await service.ReadReturnHistoryAsync(id, HistoryOpen, HistoryClose, ct);

            history.Blockers.Should().BeEmpty();
            history.Currency.Should().Be("USD");
            history.Flows.Should().OnlyContain(row => row.Currency == "USD");
            history.Valuations.Should().Equal(new AccountValuation(HistoryOpen, 120_000m), new AccountValuation(HistoryClose, 125_000m));
            history.Flows.Select(row => (row.TransactionId, row.Amount, row.IsTransfer)).Should()
                .BeEquivalentTo([("move", -500m, true), ("in", 40m, false)], "a dividend is earned, not paid in");
            (await service.ReadCapitalFlowsAsync(id, HistoryOpen, HistoryClose, ct)).Should().BeEquivalentTo(history.Flows);
        }, openingSecurities: 0m);

    [Fact]
    public Task ReturnHistory_FreeTextAloneCannotIdentifyATransfer()
        => WithCashHistoryAsync([
            new("typed", "TRANSFER", -500m, "USD", BridgeDay),
            new("unknown", "UNKNOWN", 500m, "USD", BridgeDay, Description: "External wire transfer")
        ], async (service, id, _, ct) =>
        {
            var history = await service.ReadReturnHistoryAsync(id, HistoryOpen, HistoryClose, ct);
            history.Flows.Single(row => row.TransactionId == "typed").TransferUnconfirmed.Should().BeFalse();
            history.Flows.Single(row => row.TransactionId == "unknown").TransferUnconfirmed.Should().BeTrue();
            var account = new HouseholdReturns.Account(id, "Review");
            var result = await new HouseholdReturns(service, [account], "USD", null, null)
                .MeasureAsync("Account", "a", "Review", [account], ct);
            result.Figures.Should().HaveCount(2).And.OnlyContain(figure => figure.Status == "ReviewRequired");
            result.Figures[0].Reasons.Should().Contain(reason => reason.Contains("description alone"));
        }, openingSecurities: 0m);

    [Fact]
    public Task ReturnHistory_AnIncompleteReadCannotSettleAnotherOwnersTransfer()
        => WithCashHistoryAsync([new("unconfirmed", "TRANSFER", 500m, "USD", BridgeDay)], async (service, id, _, ct) =>
        {
            var observed = await service.ReadCapitalFlowsAsync(id, DateOnly.MinValue, DateOnly.MaxValue, ct);
            observed.Should().ContainSingle().Which.TransferUnconfirmed.Should().BeTrue();
        }, arrange: activity => activity.Complete = false, openingSecurities: 0m);

    [Fact]
    public Task ReturnHistory_UnclassifiedCash_Blocks()
        => WithCashHistoryAsync([new("odd", "UNKNOWN", -20m, "USD", BridgeDay)], async (service, id, _, ct) =>
            (await service.ReadReturnHistoryAsync(id, HistoryOpen, HistoryClose, ct)).Blockers
                .Should().ContainSingle().Which.Should().StartWith("1 cash row(s) could not be classified"), openingSecurities: 0m);

    [Fact]
    public Task ReturnHistory_CashOnlyBalance_IsNotAValuation()
        => WithCashHistoryAsync([], async (service, id, _, ct) =>
            (await service.ReadValuationDatesAsync(id, null, null, ct)).Should().Equal(HistoryClose));

    [Theory]
    [InlineData(false, "Its balances come from statements.")]
    [InlineData(true, "Some of its balances come from a read-only connection")]
    public Task ReturnHistory_WithoutCashActivity_SaysDepositsAreUnknown(bool observed, string expected)
        => WithCashHistoryAsync([], async (service, _, activity, ct) =>
        {
            var accounts = activity.Services.GetRequiredService<IFundAccountService>();
            var id = Guid.NewGuid();
            await accounts.CreateAccountAsync(new CreateAccountRequest(id, AccountTypeDto.Brokerage,
                "SYNTH-STATEMENT", "Synthetic statements", "USD", CashClose.AddDays(-30), "tests"), ct);
            foreach (var date in new[] { HistoryOpen, HistoryClose })
                await accounts.RecordBalanceSnapshotAsync(new RecordAccountBalanceSnapshotRequest(
                    id, date, "USD", 100m, observed && date == HistoryClose
                        ? ObservedBalanceSource.For("synthetic") : StatementBalanceSource.For("synthetic"), SecuritiesMarketValue: 100m), ct);

            (await service.ReadReturnHistoryAsync(id, HistoryOpen, HistoryClose, ct)).Blockers
                .Should().ContainSingle().Which.Should().StartWith(expected);
        });
}
