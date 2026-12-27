using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.SecurityMaster;
using NSubstitute;

namespace Meridian.Tests.Application;

/// <summary>Buy EUR 5,000,000 against USD at 1.0850 for 15 September 2026: two payments, two currencies.</summary>
public sealed class FxForwardSettlementPreviewTests
{
    private static readonly Guid SecurityId = Guid.Parse("55555555-0000-4000-8000-000000000122");
    private static readonly DateTimeOffset Cutoff = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly ValueDate = new(2026, 9, 15);
    private static readonly ContractualCashFlowRequest Request = new(new DateOnly(2026, 6, 15), Cutoff);

    [Fact]
    public async Task ShowsOneUndiscountedPaymentPerCurrency()
    {
        var result = await PreviewAsync(Terms());

        result.Blockers.Should().BeEmpty();
        result.Events.Select(row => (row.Date, row.Direction, row.Currency, row.ScheduledPrincipal, row.NetCash)).Should().Equal(
            (ValueDate, CashFlowLegDirection.Receive, "EUR", 5_000_000m, 5_000_000m),
            (ValueDate, CashFlowLegDirection.Pay, "USD", 5_425_000m, -5_425_000m));
        result.IsPostable.Should().BeFalse();
        result.ResolvedContract.Should().BeNull("two currencies do not form one single-currency contract, so no run can be retained");
        result.Evidence.Warnings.Should().Contain(note => note.Contains("must not be added together"));
        result.Evidence.SourceTermsHash.Should().HaveLength(64);
    }

    [Fact]
    public async Task RoundsTheQuotePaymentToItsCurrency()
    {
        var result = await PreviewAsync(Terms(notional: 1_000_001m, rate: 157.123m, quote: "JPY"));

        result.Events[1].ScheduledPrincipal.Should().Be(157_123_157m, "yen has no minor unit: 1,000,001 x 157.123 = 157,123,157.123");
    }

    [Theory]
    [InlineData(null, 1.085, null, "ContractInputsUnavailable", "notional")]
    [InlineData(5_000_000, null, null, "ContractInputsUnavailable", "forward rate")]
    [InlineData(5_000_000, 1.085, "Cash", "ForwardSettlementUnsupported", "Cash")]
    public async Task MissingOrDifferentTerms_AreRefused(int? notional, double? rate, string? settlement, string code, string reason)
    {
        var result = await PreviewAsync(Terms(notional, (decimal?)rate, settlement: settlement));

        result.Events.Should().BeEmpty();
        var blocker = result.Blockers.Should().ContainSingle().Subject;
        blocker.Code.Should().Be(code);
        blocker.Message.Should().Contain(reason);
    }

    [Fact]
    public async Task AfterTheValueDate_NothingRemains()
    {
        var result = await PreviewAsync(Terms(), Request with { ValuationDate = ValueDate.AddDays(1) });

        result.Blockers.Should().ContainSingle().Which.Code.Should().Be("ForwardAlreadySettled");
    }

    [Fact]
    public async Task AHorizonBeforeTheValueDate_HasNoRows()
    {
        var result = await PreviewAsync(Terms(), Request with { Horizon = ValueDate.AddDays(-1) });

        result.Blockers.Should().BeEmpty();
        result.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task ANonDeliverableForward_IsStillRefused()
    {
        var result = await PreviewAsync(Terms(), assetClass: "NonDeliverableForward");

        result.Events.Should().BeEmpty();
        result.Blockers.Should().ContainSingle().Which.Code.Should().Be("ContractInputsUnavailable");
    }

    [Fact]
    public void ARowWithoutItsOwnCurrency_KeepsItsRetainedJson()
        => JsonSerializer.Serialize(
                new ContractualCashFlowEvent("e", "main", null, ValueDate, null, null, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, CashFlowLegDirection.Receive),
                ContractualCashFlowJsonContext.Default.ContractualCashFlowEvent)
            .Should().NotContain("urrency");

    private static object Terms(decimal? notional = 5_000_000m, decimal? rate = 1.085m, string quote = "USD", string? settlement = null)
        => new { baseCurrency = "EUR", quoteCurrency = quote, notional, forwardRate = rate, tradeDate = "2026-06-15", valueDate = "2026-09-15", settlementType = settlement };

    private static async Task<ContractualCashFlowResult> PreviewAsync(
        object terms, ContractualCashFlowRequest? request = null, string assetClass = "FxForward")
    {
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetRecordedByIdAsOfAsync(SecurityId, Cutoff, Arg.Any<CancellationToken>()).Returns(new SecurityDetailDto(
            SecurityId, assetClass, SecurityStatusDto.Active, "EUR/USD 15 Sep 2026", "USD",
            JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(terms), [], [], 1,
            new DateTimeOffset(2026, 6, 15, 0, 0, 0, TimeSpan.Zero), null));
        return (await new ContractualCashFlowPreviewService(query, Substitute.For<ISecurityMasterCashFlowService>())
            .PreviewSecurityAsync(SecurityId, request ?? Request))!;
    }
}
