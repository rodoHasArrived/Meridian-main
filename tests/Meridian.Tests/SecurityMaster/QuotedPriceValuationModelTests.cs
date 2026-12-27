using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.Valuation;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using SecurityMasterQueryContract = Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// The quoted-price model passes the golden-copy selection through: price, unit and receipt become
/// the result, the staleness verdict is a diagnostic, market value follows the quote unit, and no
/// selection is a blocker.
/// </summary>
[Trait("Category", "Unit")]
public sealed partial class QuotedPriceValuationModelTests
{
    private static readonly DateTimeOffset PriceAsOf = ValuationTestSecurities.AsOf.AddDays(-1);
    private static readonly DateTimeOffset KnownAt = ValuationTestSecurities.AsOf.AddHours(6);
    private const string MissingFactorHistory = "a dated factor at or before the first coupon's accrual start is required";

    [Fact]
    public async Task ExplicitDirtyQuote_CannotSilentlyBecomeCleanMarketValue()
    {
        var bond = ValuationTestSecurities.Bond();
        var selection = new SecurityPriceGoldenCopyDto(bond.SecurityId, 101.4m, SecurityPriceKind.MarketGoldenCopy,
            "provider", PriceAsOf, false, 1, [], SecurityPriceUnit.PercentOfPar)
        {
            Quotation = new(SecurityPriceBasis.Dirty, SecurityQuotationConvention.Per100Face,
            SecurityQuoteStatus.Evaluated, DateOnly.FromDateTime(ValuationTestSecurities.AsOf.UtcDateTime), "T+1")
        };
        var result = await new QuotedPriceValuationModel(Pricing(bond, selection)).ValueAsync(
            new SecurityValuationRequest(bond.SecurityId, ValuationTestSecurities.AsOf, Quantity: 100_000m), bond, CancellationToken.None);
        result.IsBlocked.Should().BeTrue();
        result.Blockers.Should().ContainSingle().Which.Code.Should().Be("PriceBasisRequiresNormalization");
        result.MarketValue.Should().BeNull();
    }

    [Fact]
    public async Task PassesTheSelectionThrough_AndValuesFaceValueLotsPercentOfPar()
    {
        var bond = ValuationTestSecurities.Bond();
        var receiptId = Guid.NewGuid();
        var pricing = Pricing(bond, new SecurityPriceGoldenCopyDto(
            bond.SecurityId, 101.4m, SecurityPriceKind.MarketGoldenCopy, "BLOOMBERG", PriceAsOf, false, 1, [],
            SecurityPriceUnit.PercentOfPar, ValuationTestSecurities.AsOf, PriceAsOf, KnownAt, receiptId));
        var model = new QuotedPriceValuationModel(pricing);

        var result = await model.ValueAsync(new SecurityValuationRequest(bond.SecurityId, ValuationTestSecurities.AsOf, KnownAt, "ACC-1", Quantity: 500_000m), bond, CancellationToken.None);

        result.IsBlocked.Should().BeFalse();
        result.Model.Should().Be(SecurityValuationModelKind.QuotedPrice);
        result.ModelKey.Should().Be("quoted-price");
        result.Price.Should().Be(101.4m);
        result.PriceUnit.Should().Be(SecurityPriceUnit.PercentOfPar);
        result.PresentValue.Should().BeNull();
        result.MarketValue.Should().Be(507_000.00m, "500,000 face x 101.4 / 100");
        result.ObservedAsOf.Should().Be(PriceAsOf);
        result.KnowledgeAsOf.Should().Be(KnownAt);
        result.Observability.Should().Be(SecurityValuationObservability.QuotedPrice);
        result.Currency.Should().Be("USD");
        result.Inputs.Should().HaveCount(2);
        var input = result.Inputs.Should().ContainSingle(item => item.Kind == "PriceSelectionReceipt").Which;
        result.Inputs.Should().ContainSingle(item => item.Kind == "OpeningPrincipal" && item.Version == bond.Version);
        input.Kind.Should().Be("PriceSelectionReceipt");
        input.Reference.Should().Be("BLOOMBERG");
        input.Id.Should().Be(receiptId);
        input.AsOf.Should().Be(PriceAsOf);
        result.Diagnostics.Should().BeEmpty();
        await pricing.Received(1).GetGoldenCopyPriceAsOfAsync(bond.SecurityId, "ACC-1", ValuationTestSecurities.AsOf, Arg.Any<CancellationToken>(), KnownAt);
    }

    [Fact]
    public async Task APercentOfParQuote_ScalesTheFaceByTheFactorInEffectOnTheValuationDate()
    {
        // The dated schedule says 0.5 on 2025-12-01 (0.4 only from 2026-06-01); the undated scalar
        // says 0.8. The factor in effect on 2026-01-01 is the schedule's 0.5, not the scalar.
        var bond = ValuationTestSecurities.FactorScheduledBond();
        var pricing = Pricing(bond, new SecurityPriceGoldenCopyDto(
            bond.SecurityId, 101.4m, SecurityPriceKind.MarketGoldenCopy, "BLOOMBERG", PriceAsOf, false, 1, [],
            SecurityPriceUnit.PercentOfPar, ValuationTestSecurities.AsOf, PriceAsOf, KnownAt, Guid.NewGuid()));

        var result = await new QuotedPriceValuationModel(pricing).ValueAsync(
            new SecurityValuationRequest(bond.SecurityId, ValuationTestSecurities.AsOf, Quantity: 500_000m), bond, CancellationToken.None);

        result.Price.Should().Be(101.4m);
        result.MarketValue.Should().Be(253_500.00m, "500,000 par x 0.5 x 101.4 / 100");
    }

    [Fact]
    public async Task AScalarFactorDatedAfterTheValuationDate_DoesNotReduceTheFaceUntilItsDate()
    {
        // The scalar 0.8 is effective from 2026-02-01 and there is no schedule: on 2026-01-01 the face
        // is unfactored, as the cash-flow projection reads it; from 2026-02-01 the factor applies.
        var factorDate = new DateOnly(2026, 2, 1);
        var bond = ValuationTestSecurities.DatedFactorBond(0.8m, factorDate);
        var pricing = Pricing(bond, new SecurityPriceGoldenCopyDto(
            bond.SecurityId, 100m, SecurityPriceKind.MarketGoldenCopy, "BLOOMBERG", PriceAsOf, false, 1, [],
            SecurityPriceUnit.PercentOfPar, ValuationTestSecurities.AsOf, PriceAsOf, KnownAt, Guid.NewGuid()));
        var model = new QuotedPriceValuationModel(pricing);

        var before = await model.ValueAsync(
            new SecurityValuationRequest(bond.SecurityId, ValuationTestSecurities.AsOf, Quantity: 500_000m), bond, CancellationToken.None);
        var onTheDate = await model.ValueAsync(
            new SecurityValuationRequest(bond.SecurityId, new DateTimeOffset(factorDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), Quantity: 500_000m), bond, CancellationToken.None);

        before.MarketValue.Should().Be(500_000.00m, "the 0.8 factor is not yet in effect: 500,000 par x 1 x 100 / 100");
        onTheDate.MarketValue.Should().Be(400_000.00m, "from its date the factor applies: 500,000 par x 0.8 x 100 / 100");
    }

    [Theory]
    [InlineData("schedule", 70)]
    [InlineData("dated-scalar", 70)]
    [InlineData("profile-dated-scalar", 70)]
    [InlineData("none", 90)]
    [InlineData("future-scalar", 90)]
    [InlineData("undated-scalar", 80)]
    public async Task QuotedValuationAndLegacyV4Projection_UseTheSameRetainedOpeningPrincipal(
        string factorSource, int expectedOutstanding)
    {
        // The June factor knows nothing about December's payment. An undated scalar is assumed
        // current, however, so deducting that same payment again would count it twice.
        var bond = RepayingBond(factorSource, new DateOnly(2025, 12, 1));

        await AssertQuoteMatchesLegacyV4ProjectionAsync(bond, expectedOutstanding);
    }

    [Theory]
    [InlineData("schedule", 70, MissingFactorHistory)]
    [InlineData("dated-scalar", 70, MissingFactorHistory)]
    [InlineData("profile-dated-scalar", 70, MissingFactorHistory)]
    [InlineData("none", 90, null)]
    [InlineData("future-scalar", 90, MissingFactorHistory)]
    [InlineData("undated-scalar", 80, MissingFactorHistory)]
    public async Task QuotedOpeningPrincipal_AndAccrualReadinessFollowTheirRetainedEvidence(
        string factorSource, int expectedOutstanding, string? expectedProjectionBlocker)
    {
        var bond = RepayingBond(factorSource, new DateOnly(2025, 12, 1));

        // An opening quoted balance needs no invented coupon history. The v5 accrual walk also
        // needs the balance at the coupon's start, which these factor fixtures do not retain.
        await AssertQuotedPrincipalAndProjectionReadinessAsync(bond, expectedOutstanding, expectedProjectionBlocker);
    }

    [Theory]
    [InlineData("schedule")]
    [InlineData("dated-scalar")]
    [InlineData("profile-dated-scalar")]
    public async Task CompleteFactorAndPrincipalHistory_ReconcilesQuotedAndProjectedPrincipal(string factorSource)
    {
        var bond = RepayingBondWithCompleteAccrualHistory(factorSource);

        await AssertQuotedPrincipalAndProjectionReadinessAsync(bond, 70m);
    }

    [Fact]
    public async Task AQuotedOpeningBalance_DoesNotPermitContradictoryAccrualEvidence()
    {
        var bond = RepayingBondWithCompleteAccrualHistory("schedule", factorDatePayment: 10m);

        await AssertQuotedPrincipalAndProjectionReadinessAsync(bond, 70m,
            "dated factors and explicit principal payments do not reconcile");
    }

    [Theory]
    [InlineData(0, 12345678)]
    [InlineData(1, 11345678)]
    public async Task QuotedFace_RetainsFactorPrecisionBeforeScalingToTheHolding(
        int principalPaid, int expectedMarketValueCents)
    {
        // Cash-flow rows round to cash precision, but a factor must retain its precision before
        // it scales a large holding. Rounding 100 x .12345678 first would overstate this value.
        var bond = ValuationTestSecurities.Bond() with
        {
            AssetSpecificTerms = JsonSerializer.SerializeToElement(new
            {
                issueDate = new DateOnly(2025, 1, 1),
                maturityDate = new DateOnly(2027, 1, 1),
                par = 100m,
                couponRate = 0m,
                paymentFrequency = "Annual",
                currentFactor = 0.12345678m,
                factorDate = new DateOnly(2025, 6, 1),
                principalSchedule = principalPaid == 0
                    ? Array.Empty<object>()
                    : new object[] { new { paymentDate = new DateOnly(2025, 12, 1), amount = principalPaid } }
            })
        };
        var pricing = Pricing(bond, new SecurityPriceGoldenCopyDto(
            bond.SecurityId, 100m, SecurityPriceKind.MarketGoldenCopy, "BLOOMBERG", PriceAsOf, false, 1, [],
            SecurityPriceUnit.PercentOfPar, ValuationTestSecurities.AsOf, PriceAsOf, KnownAt, Guid.NewGuid()));

        var result = await new QuotedPriceValuationModel(pricing).ValueAsync(
            new SecurityValuationRequest(bond.SecurityId, ValuationTestSecurities.AsOf, Quantity: 1_000_000m), bond, CancellationToken.None);

        result.IsBlocked.Should().BeFalse();
        result.MarketValue.Should().Be(expectedMarketValueCents / 100m);
    }

    [Theory]
    [InlineData("2025-05-31")]
    [InlineData("2025-06-01")]
    [InlineData("2026-01-01")]
    [InlineData("2026-02-01")]
    [InlineData("2024-12-31")]
    [InlineData("2027-01-02")]
    public async Task PaymentsAlreadyInTheFactor_NotYetCompleted_OrOutsideTheContract_DoNotReduceQuotedFace(
        string paymentDate)
    {
        var bond = RepayingBond("schedule", DateOnly.ParseExact(paymentDate, "yyyy-MM-dd", CultureInfo.InvariantCulture));

        await AssertQuoteMatchesLegacyV4ProjectionAsync(bond, 80m);
        await AssertQuotedPrincipalAndProjectionReadinessAsync(bond, 80m, MissingFactorHistory);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(110)]
    public async Task LegacyV4CompletedPrincipalPayments_CannotMakeTheQuotedFaceNegative(int paymentAmount)
    {
        var bond = RepayingBond("none", new DateOnly(2025, 12, 1), paymentAmount);

        await AssertQuoteMatchesLegacyV4ProjectionAsync(bond, 0m);
    }

    [Theory]
    [InlineData("schedule")]
    [InlineData("dated-scalar")]
    [InlineData("profile-dated-scalar")]
    [InlineData("future-scalar")]
    [InlineData("undated-scalar")]
    public async Task CurrentV5ProjectionRequiresCouponBalanceHistoryBeyondTheQuotedOpeningFace(string factorSource)
    {
        // These original valuation fixtures identify current face, but carry no factor at the
        // first coupon's 2025-01-01 accrual start. Current-face evidence cannot prove that accrual.
        var bond = RepayingBond(factorSource, new DateOnly(2025, 12, 1));
        var receipt = (await CashFlows(bond).CaptureProjectionAsync(bond.SecurityId, StructuredCashFlowScenario.Base,
            new(ValuationTestSecurities.AsOf, KnownAt: KnownAt)))!;

        receipt.ModelVersion.Should().Be(SecurityMasterCashFlowService.ContextCalculationVersion);
        receipt.Projection.BlockedReason.Should().Contain("dated factor at or before the first coupon's accrual start");
        receipt.Projection.Schedule.Should().BeEmpty();
    }

    [Theory]
    [InlineData(100, false)]
    [InlineData(110, true)]
    public async Task CurrentV5PrincipalWalkAcceptsExactPayoffAndRefusesOverpayment(int paymentAmount, bool overpayment)
    {
        var bond = RepayingBond("none", new DateOnly(2025, 12, 1), paymentAmount);
        var receipt = (await CashFlows(bond).CaptureProjectionAsync(bond.SecurityId, StructuredCashFlowScenario.Base,
            new(ValuationTestSecurities.AsOf, KnownAt: KnownAt)))!;

        receipt.ModelVersion.Should().Be(SecurityMasterCashFlowService.ContextCalculationVersion);
        if (overpayment)
        {
            receipt.Projection.BlockedReason.Should().Contain("principal payment exceeds the outstanding balance");
            receipt.Projection.Schedule.Should().BeEmpty();
        }
        else
        {
            receipt.Projection.BlockedReason.Should().BeNull();
            receipt.Projection.Schedule.Sum(row => row.PrincipalAmount).Should().Be(0m);
        }
    }

    [Fact]
    public async Task FullyReconciledDatedHistoryMakesCurrentV5ProjectionAndQuotedFaceAgree()
    {
        // A separate complete synthetic history proves 100 at issue, a matching 20 June payment
        // and post-payment factor .8, then a further 10 payment in December: current face is 70.
        var bond = RepayingBond("none", new DateOnly(2025, 12, 1));
        var terms = JsonSerializer.Deserialize<Dictionary<string, object>>(bond.AssetSpecificTerms.GetRawText())!;
        terms["factorScheduleEntries"] = new[]
        {
            new { asOfDate = new DateOnly(2025, 1, 1), factor = 1m },
            new { asOfDate = new DateOnly(2025, 6, 1), factor = .8m }
        };
        terms["principalSchedule"] = new[]
        {
            new { paymentDate = new DateOnly(2025, 6, 1), amount = 20m },
            new { paymentDate = new DateOnly(2025, 12, 1), amount = 10m }
        };
        bond = bond with { AssetSpecificTerms = JsonSerializer.SerializeToElement(terms) };
        var receipt = (await CashFlows(bond).CaptureProjectionAsync(bond.SecurityId, StructuredCashFlowScenario.Base,
            new(ValuationTestSecurities.AsOf, KnownAt: KnownAt)))!;

        receipt.ModelVersion.Should().Be(SecurityMasterCashFlowService.ContextCalculationVersion);
        receipt.Projection.BlockedReason.Should().BeNull();
        receipt.Projection.Schedule.Should().OnlyContain(row => row.RowVersion == 2);
        receipt.Projection.Schedule.Sum(row => row.PrincipalAmount).Should().Be(70m);
        receipt.Projection.Schedule.First().InterestSegments!.Select(segment => segment.ReferencePrincipal)
            .Should().Equal(100m, 80m, 70m);
        await AssertQuotedOpeningFaceAsync(bond, 70m);
    }

    [Theory]
    [InlineData(100, null)]
    [InlineData(110, "a principal payment exceeds the outstanding balance")]
    public async Task CompletedPrincipalPayments_CannotMakeTheQuotedFaceNegative(
        int paymentAmount, string? expectedProjectionBlocker)
    {
        var bond = RepayingBond("none", new DateOnly(2025, 12, 1), paymentAmount);

        await AssertQuotedPrincipalAndProjectionReadinessAsync(bond, 0m, expectedProjectionBlocker);
    }

    [Fact]
    public async Task AQuoteWithoutAUnit_HasNoMarketValue_AndSaysSo()
    {
        var bond = ValuationTestSecurities.Bond();
        var pricing = Pricing(bond, new SecurityPriceGoldenCopyDto(
            bond.SecurityId, 101.4m, SecurityPriceKind.MarketGoldenCopy, "BLOOMBERG", PriceAsOf, false, 1, [], SecurityPriceUnit.Unspecified));

        var result = await new QuotedPriceValuationModel(pricing).ValueAsync(
            new SecurityValuationRequest(bond.SecurityId, ValuationTestSecurities.AsOf, Quantity: 500_000m), bond, CancellationToken.None);

        result.IsBlocked.Should().BeFalse();
        result.Price.Should().Be(101.4m);
        result.PriceUnit.Should().Be(SecurityPriceUnit.Unspecified);
        result.MarketValue.Should().BeNull("zero is never substituted for a value that cannot be computed");
        result.Diagnostics.Should().ContainSingle().Which.Should().StartWith("MarketValueUnavailable");
    }

    [Fact]
    public async Task ValuesUnitLotsPerUnit_AndReportsAStaleFallbackAsADiagnostic()
    {
        var equity = ValuationTestSecurities.Equity();
        var pricing = Pricing(equity, new SecurityPriceGoldenCopyDto(
            equity.SecurityId, 12.5m, SecurityPriceKind.MarketGoldenCopy, "POLYGON", PriceAsOf, true, 9, [],
            SecurityPriceUnit.CurrencyPerUnit, ValuationTestSecurities.AsOf, PriceAsOf, KnownAt, Guid.NewGuid()));
        var model = new QuotedPriceValuationModel(pricing);

        var result = await model.ValueAsync(new SecurityValuationRequest(equity.SecurityId, ValuationTestSecurities.AsOf, Quantity: 1_000m), equity, CancellationToken.None);

        result.IsBlocked.Should().BeFalse();
        result.Price.Should().Be(12.5m);
        result.PriceUnit.Should().Be(SecurityPriceUnit.CurrencyPerUnit);
        result.MarketValue.Should().Be(12_500m, "1,000 shares x 12.5");
        result.Diagnostics.Should().HaveCount(2, "the price also states no quote currency");
        result.Diagnostics[0].Should().StartWith("StaleFallback").And.Contain("POLYGON").And.Contain("9 day");
        result.Diagnostics[1].Should().StartWith("QuoteCurrencyUnstated").And.Contain("USD");
    }

    [Fact]
    public async Task WithoutAQuantity_ThereIsNoMarketValue()
    {
        var equity = ValuationTestSecurities.Equity();
        var pricing = Pricing(equity, new SecurityPriceGoldenCopyDto(
            equity.SecurityId, 12.5m, SecurityPriceKind.MarketGoldenCopy, "POLYGON", PriceAsOf, false, 0, [], SecurityPriceUnit.CurrencyPerUnit));

        var result = await new QuotedPriceValuationModel(pricing).ValueAsync(new SecurityValuationRequest(equity.SecurityId, ValuationTestSecurities.AsOf), equity, CancellationToken.None);

        result.Price.Should().Be(12.5m);
        result.Quantity.Should().BeNull();
        result.MarketValue.Should().BeNull();
    }

    [Fact]
    public async Task NoSelection_Blocks_AndSubstitutesNothing()
    {
        var bond = ValuationTestSecurities.Bond();
        var pricing = Pricing(bond, null);

        var result = await new QuotedPriceValuationModel(pricing).ValueAsync(new SecurityValuationRequest(bond.SecurityId, ValuationTestSecurities.AsOf, Quantity: 1m), bond, CancellationToken.None);

        result.IsBlocked.Should().BeTrue();
        result.Blockers.Should().ContainSingle().Which.Code.Should().Be("NoPriceSelection");
        result.Price.Should().BeNull();
        result.MarketValue.Should().BeNull();
        result.PriceUnit.Should().Be(SecurityPriceUnit.Unspecified);
    }

    private static SecurityDetailDto RepayingBond(string factorSource, DateOnly paymentDate, decimal paymentAmount = 10m)
    {
        var terms = new Dictionary<string, object>
        {
            ["issueDate"] = new DateOnly(2025, 1, 1),
            ["maturityDate"] = new DateOnly(2027, 1, 1),
            ["par"] = 100m,
            ["couponRate"] = 0m,
            ["paymentFrequency"] = "Annual",
            ["principalSchedule"] = new[] { new { paymentDate, amount = paymentAmount } }
        };
        if (factorSource == "schedule")
        {
            terms["factorScheduleEntries"] = new[] { new { asOfDate = new DateOnly(2025, 6, 1), factor = 0.8m } };
        }
        else if (factorSource != "none")
        {
            terms["currentFactor"] = 0.8m;
            if (factorSource != "undated-scalar")
            {
                terms["factorDate"] = factorSource == "future-scalar"
                    ? new DateOnly(2026, 6, 1)
                    : new DateOnly(2025, 6, 1);
            }
        }

        var retainedTerms = factorSource == "profile-dated-scalar"
            ? JsonSerializer.SerializeToElement(new { profileFields = terms })
            : JsonSerializer.SerializeToElement(terms);
        return ValuationTestSecurities.Bond() with { AssetSpecificTerms = retainedTerms };
    }

    private static async Task AssertQuoteMatchesLegacyV4ProjectionAsync(SecurityDetailDto bond, decimal expectedOutstanding)
    {
        // Without observed factors, quoted-price v2 intentionally retains v1 undated
        // factor and clamping rules. Compare it to the matching historical projection model;
        // context v5 separately requires a fully reconciled coupon-balance history.
        var source = new SecurityCashFlowSourceDto(bond.SecurityId, StructuredCashFlowSourceKind.CalculatedBullet, KnownAt, false, null, null);
        var frozen = typeof(SecurityMasterCashFlowService).GetMethod("BuildCalculatedProjection",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var projection = (StructuredCashFlowProjectionDto)frozen.Invoke(null,
            [bond, source.SourceKind, StructuredCashFlowScenario.Base, StructuredCashFlowStaleness.Fresh,
                source.LastUpdatedUtc, ValuationTestSecurities.AsOf, null, null, null])!;
        projection = SecurityCashFlowScheduleRowCodec.ForVersion(projection, 1);
        var receipt = new SecurityCashFlowCalculationReceipt(SecurityMasterCashFlowService.PreviousContextCalculationVersion,
            bond, source, StructuredCashFlowScenario.Base,
            new(ValuationTestSecurities.AsOf, KnownAt: KnownAt, SecurityVersion: bond.Version), [], projection, string.Empty);
        receipt = receipt with { ContentSha256 = SecurityMasterCashFlowService.ReceiptHash(receipt) };
        var receipts = Substitute.For<ISecurityCashFlowReceiptStore>();
        receipts.GetAsync(receipt.ContentSha256, Arg.Any<CancellationToken>()).Returns(receipt);

        var replay = await CashFlows(bond, receipts).ReplayProjectionAsync(receipt.ContentSha256);

        receipt.ModelVersion.Should().Be("bond-cash-flow-context-v4");
        replay.Should().NotBeNull();
        replay!.BlockedReason.Should().BeNull();
        replay.Schedule.Should().OnlyContain(row => row.RowVersion == 1 && row.InterestSegments == null);
        JsonSerializer.Serialize(replay, SecurityCashFlowReceiptJsonContext.Default.StructuredCashFlowProjectionDto)
            .Should().Be(JsonSerializer.Serialize(receipt.Projection, SecurityCashFlowReceiptJsonContext.Default.StructuredCashFlowProjectionDto));
        replay.Schedule.Sum(static row => row.PrincipalAmount).Should().Be(expectedOutstanding);
        await AssertQuotedOpeningFaceAsync(bond, expectedOutstanding);
    }

    private static SecurityDetailDto RepayingBondWithCompleteAccrualHistory(
        string factorSource, decimal factorDatePayment = 20m)
    {
        var issueDate = new DateOnly(2025, 1, 1);
        var terms = new Dictionary<string, object>
        {
            ["issueDate"] = issueDate,
            ["maturityDate"] = new DateOnly(2027, 1, 1),
            ["par"] = 100m,
            ["couponRate"] = 0m,
            ["paymentFrequency"] = "Annual"
        };
        if (factorSource == "schedule")
        {
            // The opening 1.0 balance and the 20 payment explain the later 0.8 factor; the
            // December 10 then reduces both the quoted and projected principal to 70.
            terms["factorScheduleEntries"] = new[]
            {
                new { asOfDate = issueDate, factor = 1m },
                new { asOfDate = new DateOnly(2025, 6, 1), factor = 0.8m }
            };
            terms["principalSchedule"] = new[]
            {
                new { paymentDate = new DateOnly(2025, 6, 1), amount = factorDatePayment },
                new { paymentDate = new DateOnly(2025, 12, 1), amount = 10m }
            };
        }
        else
        {
            // A scalar dated at issue supplies the coupon's opening balance directly.
            terms["currentFactor"] = 0.8m;
            terms["factorDate"] = issueDate;
            terms["principalSchedule"] = new[] { new { paymentDate = new DateOnly(2025, 12, 1), amount = 10m } };
        }

        var retainedTerms = factorSource == "profile-dated-scalar"
            ? JsonSerializer.SerializeToElement(new { profileFields = terms })
            : JsonSerializer.SerializeToElement(terms);
        return ValuationTestSecurities.Bond() with { AssetSpecificTerms = retainedTerms };
    }

    private static async Task AssertQuotedPrincipalAndProjectionReadinessAsync(
        SecurityDetailDto bond, decimal expectedOutstanding, string? expectedProjectionBlocker = null)
    {
        var projection = await CashFlows(bond).GetProjectionAsOfAsync(
            bond.SecurityId, StructuredCashFlowScenario.Base, ValuationTestSecurities.AsOf);

        projection.Should().NotBeNull();
        if (expectedProjectionBlocker is null)
        {
            projection!.BlockedReason.Should().BeNull();
            projection.Schedule.Sum(static row => row.PrincipalAmount).Should().Be(expectedOutstanding);
        }
        else
        {
            projection!.BlockedReason.Should().Contain(expectedProjectionBlocker);
            projection.Schedule.Should().BeEmpty("unreconciled accrual evidence must not yield a partial projection");
        }
        await AssertQuotedOpeningFaceAsync(bond, expectedOutstanding);
    }

    private static SecurityMasterCashFlowService CashFlows(SecurityDetailDto bond, ISecurityCashFlowReceiptStore? receipts = null, DateTimeOffset? cutoff = null,
        ISecurityFactorObservationStore? observations = null)
    {
        var store = Substitute.For<ISecurityMasterCashFlowStore>();
        store.GetSourceAsync(bond.SecurityId, Arg.Any<CancellationToken>()).Returns(
            new SecurityCashFlowSourceDto(bond.SecurityId, StructuredCashFlowSourceKind.CalculatedBullet, KnownAt, false, null, null));
        var query = Substitute.For<SecurityMasterQueryContract>();
        // Current query results declare their family; historical model packets elsewhere in
        // this suite keep the original untagged bond terms and their retained fingerprints.
        var current = bond with { AssetSpecificTerms = SecurityTermsEnvelope.StampDeclaredFormat(bond.AssetSpecificTerms) };
        query.GetByIdAsync(bond.SecurityId, Arg.Any<CancellationToken>()).Returns(current);
        query.GetRecordedByIdAsOfAsync(bond.SecurityId, cutoff ?? KnownAt, Arg.Any<CancellationToken>()).Returns(current);
        return new(null, store, [], query, NullLogger<SecurityMasterCashFlowService>.Instance, receiptStore: receipts, factorObservations: observations);
    }

    private static async Task AssertQuotedOpeningFaceAsync(SecurityDetailDto bond, decimal expectedOutstanding)
    {
        var pricing = Pricing(bond, new SecurityPriceGoldenCopyDto(
            bond.SecurityId, 100m, SecurityPriceKind.MarketGoldenCopy, "BLOOMBERG", PriceAsOf, false, 1, [],
            SecurityPriceUnit.PercentOfPar, ValuationTestSecurities.AsOf, PriceAsOf, KnownAt, Guid.NewGuid()));
        var model = new QuotedPriceValuationModel(pricing);
        foreach (var quantity in new[] { 100m, 200m })
        {
            var result = await model.ValueAsync(
                new SecurityValuationRequest(bond.SecurityId, ValuationTestSecurities.AsOf, Quantity: quantity), bond, CancellationToken.None);

            result.IsBlocked.Should().BeFalse();
            result.MarketValue.Should().Be(expectedOutstanding * quantity / 100m,
                "a quote per 100 of current face uses the same outstanding principal as the projection, scaled to the holding");
        }
    }

    private static ISecurityMasterPricingService Pricing(SecurityDetailDto security, SecurityPriceGoldenCopyDto? selection)
    {
        var pricing = Substitute.For<ISecurityMasterPricingService>();
        pricing.GetGoldenCopyPriceAsOfAsync(security.SecurityId, Arg.Any<string?>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>())
            .Returns(selection);
        return pricing;
    }
}
