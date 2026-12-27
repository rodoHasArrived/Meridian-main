using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.Valuation;
using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Contracts.CashFlows;
using Microsoft.Extensions.Time.Testing;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using SecurityQuery = Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService;

namespace Meridian.Tests.SecurityMaster;

[Trait("Category", "Unit")]
public sealed class SecurityValuationValidTimeTests
{
    private static readonly Guid BondId = Guid.Parse("a60fcff4-0233-4982-b7eb-618dab96c54d");
    private static readonly Guid PriceReceipt = Guid.Parse("47474f98-afed-4c91-a306-184c8ff02971");
    private static readonly DateTimeOffset January = ValuationTestSecurities.AsOf;

    [Theory]
    [InlineData(1, 2, 1, 100_000)] // February close, March terms already announced.
    [InlineData(2, 2, 2, 80_000)]  // March factor takes effect at this instant.
    [InlineData(2, 3, 3, 75_000)]  // April recording corrects the March factor.
    [InlineData(1, 3, 1, 100_000)] // Even after correction February is still at full face.
    public async Task QuotedFace_UsesFactorGoverningAtBothCutoffs(
        int economicMonth, int knowledgeMonth, long expectedVersion, int expectedMarketValue)
    {
        var original = FactorEvent(1, 1m, January, January);
        var announced = FactorEvent(2, .80m, January.AddMonths(2), January.AddMonths(1));
        var corrected = FactorEvent(3, .75m, January.AddMonths(2), January.AddMonths(3));
        var reader = Reader(original, announced, corrected);
        var pricing = Substitute.For<ISecurityMasterPricingService>();
        var asOf = January.AddMonths(economicMonth);
        var knownAt = January.AddMonths(knowledgeMonth);
        pricing.GetGoldenCopyPriceAsOfAsync(BondId, "book-a", asOf, Arg.Any<CancellationToken>(), knownAt)
            .Returns(new SecurityPriceGoldenCopyDto(BondId, 100m, SecurityPriceKind.MarketGoldenCopy,
                "TEST", asOf, false, 0, [], SecurityPriceUnit.PercentOfPar, asOf, January, knownAt, PriceReceipt));

        var result = await Service(reader, pricing).ValueAsync(Request(asOf, knownAt));

        result.Should().NotBeNull();
        result!.Blockers.Should().BeEmpty();
        result.Currency.Should().Be("USD");
        result.MarketValue.Should().Be(expectedMarketValue, "100,000 original face quoted at par is scaled by the governing factor");
        var terms = result.Inputs.Should().ContainSingle(input => input.Kind == "SecurityTerms").Which;
        terms.Id.Should().Be(BondId);
        terms.Version.Should().Be(expectedVersion);
        terms.AsOf.Should().Be(expectedVersion == 1 ? January : January.AddMonths(2));
        terms.RecordedAt.Should().Be(expectedVersion switch { 1 => January, 2 => January.AddMonths(1), _ => January.AddMonths(3) });
        result.Inputs.Should().ContainSingle(input => input.Kind == "PriceSelectionReceipt" && input.Id == PriceReceipt);
    }

    [Fact]
    public async Task HistoricalDcf_SinglePeriod_PreservesTermsAndCurveEvidenceForDiscountedValue()
    {
        var reader = Reader(FactorEvent(1, 1m, January, January));
        var curve = ValuationTestSecurities.DiscountDefinition();
        var curveVersion = ValuationTestSecurities.Version(curve, ValuationTestSecurities.AsOfDate,
            ValuationTestSecurities.BondDiscountPoints);
        var curves = Substitute.For<ISecurityCurveStore>();
        curves.GetDefinitionAsync(curve.CurveId, Arg.Any<CancellationToken>()).Returns(curve);
        curves.GetVersionByIdAsync(curve.CurveId, curveVersion.CurveVersionId, Arg.Any<CancellationToken>()).Returns(curveVersion);
        var sources = Substitute.For<ISecurityMasterCashFlowStore>();
        sources.GetSourceAsync(BondId, Arg.Any<CancellationToken>()).Returns(new SecurityCashFlowSourceDto(
            BondId, StructuredCashFlowSourceKind.CalculatedBullet, January, false, null, null));
        var query = Substitute.For<SecurityQuery>();
        var flows = new SecurityMasterCashFlowService(sources, [], query, NullLogger<SecurityMasterCashFlowService>.Instance);
        var model = new DiscountedCashFlowValuationModel(flows, curves, NullLogger<DiscountedCashFlowValuationModel>.Instance);
        var service = new SecurityValuationService(query, [model], NullLogger<SecurityValuationService>.Instance, reader);

        var result = await service.ValueAsync(Request(January, January) with
        {
            Model = null,
            Curves = [new SecurityValuationCurveInput("Discount", curve.CurveId, curveVersion.CurveVersionId)]
        });

        result.Should().NotBeNull();
        result!.Blockers.Should().BeEmpty();
        result.PresentValue.Should().Be(1_014_000m, "the two annual coupons and maturity principal discount to 50,000 × 0.96 + 1,050,000 × 0.92");
        result.MarketValue.Should().Be(101_400m, "the position holds one tenth of issue face");
        var terms = result.Inputs.Should().ContainSingle(input => input.Kind == "SecurityTerms").Which;
        terms.ContentSha256.Should().HaveLength(64);
        terms.Version.Should().Be(1);
        terms.RecordedAt.Should().Be(January);
        terms.AsOf.Should().Be(January);
        result.Inputs.Should().ContainSingle(input => input.Kind == "DiscountCurveVersion" && input.Id == curveVersion.CurveVersionId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CorruptSelectedEvent_CannotAttributeAnotherIdentityOrVersionToTheValuation(bool wrongVersion)
    {
        var original = FactorEvent(1, 1m, January, January);
        var definition = SecurityMasterMapping.FromEventEnvelope(original);
        var corrupt = wrongVersion
            ? definition with { Version = 2 }
            : definition with { SecurityId = Guid.Parse("c66742c4-d883-4e76-b22e-6c50305489cd") };
        var envelope = SecurityMasterMapping.ToEventEnvelope(corrupt, "SecurityCreated", "test", "synthetic",
            "corrupt archive fixture", 1, January) with
        { EventTimestamp = January, SecurityId = BondId };
        var pricing = Substitute.For<ISecurityMasterPricingService>();

        var value = () => Service(Reader(envelope), pricing).ValueAsync(Request(January, January));

        await value.Should().ThrowAsync<InvalidOperationException>();
        pricing.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingRecordedEvidence_WithCurrentIdentity_BlocksBeforePricing(bool hasReader)
    {
        var pricing = Substitute.For<ISecurityMasterPricingService>();
        var recording = January.AddMonths(1);
        var reader = hasReader ? Reader(FactorEvent(1, 1m, January, recording)) : null;

        var result = await Service(reader, pricing).ValueAsync(Request(January, recording.AddTicks(-1)));

        AssertBlockedBeforePricing(result, "HistoricalTermsUnavailable", pricing);
    }

    [Theory]
    [InlineData(1, 1)] // Projecting from February would cross the March amendment.
    [InlineData(2, 2)] // Projecting from March can still depend on earlier accruals.
    public async Task HistoricalDcf_MultipleTermPeriods_RefusesSingleRevisionForecast(int months, long expectedVersion)
    {
        var reader = Reader(FactorEvent(1, 1m, January, January),
            FactorEvent(2, .80m, January.AddMonths(2), January.AddMonths(1)));
        var model = Substitute.For<ISecurityValuationModel>();
        model.Kind.Returns(SecurityValuationModelKind.DiscountedCashFlow);
        model.ModelKey.Returns("discounted-cash-flow");
        model.ModelVersion.Returns("v1");
        var service = new SecurityValuationService(Substitute.For<SecurityQuery>(), [model],
            NullLogger<SecurityValuationService>.Instance, reader);
        var cutoff = January.AddMonths(months);

        var result = await service.ValueAsync(Request(cutoff, cutoff) with { Model = null });

        result.Should().NotBeNull();
        result!.Blockers.Should().ContainSingle(blocker => blocker.Code == "HistoricalProjectionSpansTerms");
        result.PresentValue.Should().BeNull();
        result.MarketValue.Should().BeNull();
        result.Inputs.Should().ContainSingle(input => input.Kind == "SecurityTerms" && input.Version == expectedVersion);
        await model.DidNotReceive().ValueAsync(Arg.Any<SecurityValuationRequest>(), Arg.Any<SecurityDetailDto>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ValuingAtExclusiveInstrumentEnd_RefusesExpiredTerms()
    {
        var pricing = Substitute.For<ISecurityMasterPricingService>();
        var expiry = January.AddMonths(1);
        var reader = Reader(FactorEvent(1, 1m, January, January, effectiveTo: expiry));

        var result = await Service(reader, pricing).ValueAsync(Request(expiry, expiry));

        AssertBlockedBeforePricing(result, "TermsNotEffective", pricing);
        result!.Inputs.Should().ContainSingle(input => input.Kind == "SecurityTerms" && input.Version == 1);
    }

    [Theory]
    [InlineData(1, 2, 1, 100_000)]
    [InlineData(2, 2, 2, 80_000)]
    [InlineData(2, 3, 3, 75_000)]
    [InlineData(1, 3, 1, 100_000)]
    public async Task ComparisonAndQuoteUseTheSameGoverningTermsAcrossAnAnnouncedAmendmentAndCorrection(
        int economicMonth, int knowledgeMonth, long expectedVersion, int expectedMarketValue)
    {
        var reader = Reader(FactorEvent(1, 1m, January, January, datedHistory: true),
            FactorEvent(2, .80m, January.AddMonths(2), January.AddMonths(1), datedHistory: true),
            FactorEvent(3, .75m, January.AddMonths(2), January.AddMonths(3), datedHistory: true));
        var asOf = January.AddMonths(economicMonth);
        var knownAt = January.AddMonths(knowledgeMonth);
        var pricing = Substitute.For<ISecurityMasterPricingService>();
        pricing.GetGoldenCopyPriceAsOfAsync(BondId, "book-a", asOf, Arg.Any<CancellationToken>(), knownAt)
            .Returns(new SecurityPriceGoldenCopyDto(BondId, 100m, SecurityPriceKind.MarketGoldenCopy,
                "TEST", asOf, false, 0, [], SecurityPriceUnit.PercentOfPar, asOf, January, knownAt, PriceReceipt));
        var result = await Service(reader, pricing).ValueAsync(Request(asOf, knownAt));

        var store = Substitute.For<ISecurityMasterCashFlowStore>();
        store.GetSourceAsync(BondId, Arg.Any<CancellationToken>()).Returns(
            new SecurityCashFlowSourceDto(BondId, StructuredCashFlowSourceKind.CalculatedBullet, January, false, null, null));
        var query = Substitute.For<SecurityQuery>();
        var service = new SecurityMasterCashFlowService(store, [], query, NullLogger<SecurityMasterCashFlowService>.Instance);
        var contractual = Substitute.For<IContractualCashFlowPreviewService>();
        var row = await new CashFlowEngineShadowComparer(service, contractual, new FakeTimeProvider(knownAt), reader)
            .CompareAsync(BondId, DateOnly.FromDateTime(asOf.UtcDateTime));

        row.LegacyBlocker.Should().Contain("multiple terms periods");
        row.Outcome.Should().Be(CashFlowShadowOutcome.BothBlocked);
        contractual.ReceivedCalls().Should().BeEmpty("a single-revision forecast cannot prove the whole schedule");
        query.ReceivedCalls().Should().BeEmpty("latest recorded terms cannot stand in for the governing period");
        row.OpeningPrincipal.Should().NotBeNull();
        var opening = row.OpeningPrincipal!;
        opening.Input.Version.Should().Be(expectedVersion);
        opening.OutstandingFace.Should().Be(expectedMarketValue);
        result!.MarketValue.Should().Be(opening.OutstandingFace);
        result.Inputs.Should().ContainSingle(input => input.Kind == "OpeningPrincipal" && input.ContentSha256 == opening.Input.ContentSha256);
    }

    private static void AssertBlockedBeforePricing(SecurityValuationResult? result, string code, ISecurityMasterPricingService pricing)
    {
        result.Should().NotBeNull();
        result!.Blockers.Should().ContainSingle(blocker => blocker.Code == code);
        result.Price.Should().BeNull();
        result.MarketValue.Should().BeNull();
        result.PresentValue.Should().BeNull();
        pricing.ReceivedCalls().Should().BeEmpty("a rejected valuation must not request a price-selection receipt");
    }

    private static SecurityValuationRequest Request(DateTimeOffset asOf, DateTimeOffset knownAt)
        => new(BondId, asOf, knownAt, "book-a", 100_000m, Model: SecurityValuationModelKind.QuotedPrice);

    private static SecurityValuationService Service(ISecurityTermsValidTimeReader? reader, ISecurityMasterPricingService pricing)
    {
        var query = Substitute.For<SecurityQuery>();
        query.GetByIdAsync(BondId, Arg.Any<CancellationToken>()).Returns(ValuationTestSecurities.PaidDownBond(.75m, BondId));
        return new SecurityValuationService(query, [new QuotedPriceValuationModel(pricing)],
            NullLogger<SecurityValuationService>.Instance, reader);
    }

    private static SecurityMasterValidTimeQuery Reader(params SecurityMasterEventEnvelope[] history)
    {
        var events = Substitute.For<ISecurityMasterEventStore>();
        events.LoadAsync(BondId, Arg.Any<CancellationToken>()).Returns(history);
        return new SecurityMasterValidTimeQuery(events);
    }

    private static SecurityMasterEventEnvelope FactorEvent(long version, decimal factor, DateTimeOffset validFrom,
        DateTimeOffset recordedAt, DateTimeOffset? effectiveTo = null, bool datedHistory = false)
    {
        var bond = ValuationTestSecurities.PaidDownBond(factor, BondId);
        if (datedHistory)
        {
            var issue = DateOnly.FromDateTime(January.UtcDateTime);
            bond = bond with
            {
                AssetSpecificTerms = SecurityTermsEnvelope.StampDeclaredFormat(JsonSerializer.SerializeToElement(new
                {
                    issueDate = issue,
                    maturityDate = issue.AddYears(2),
                    par = 100_000m,
                    couponRate = 0m,
                    paymentFrequency = "Annual",
                    currentFactor = factor,
                    factorDate = DateOnly.FromDateTime(validFrom.UtcDateTime),
                    factorScheduleEntries = new[] { new { asOfDate = issue, factor = 1m } }
                }))
            };
        }
        var empty = JsonSerializer.SerializeToElement(new { });
        var definition = new SecurityEconomicDefinitionRecord(BondId, "FixedIncome", null, "Bond", "Bond",
            null, null, bond.Status, bond.DisplayName, bond.Currency, empty, bond.CommonTerms, empty, empty,
            version, January, effectiveTo, bond.Identifiers, "Bond", bond.AssetSpecificTerms);
        return SecurityMasterMapping.ToEventEnvelope(definition, version == 1 ? "SecurityCreated" : "TermsAmended",
            "test", "synthetic", "factor review", version, validFrom) with
        { EventTimestamp = recordedAt };
    }
}
