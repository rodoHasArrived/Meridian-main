using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;

namespace Meridian.DirectLending.Tests;

public sealed class DirectLendingServiceTests
{
    [Theory]
    [InlineData(CurrencyCode.Other)]
    [InlineData((CurrencyCode)99)]
    public async Task PortfolioSummary_ShouldWithholdTotalsWithoutKnownDenomination(CurrencyCode currency)
    {
        var service = new InMemoryDirectLendingService();
        foreach (var commitment in new[] { 1_000_000m, 2_000_000m })
        {
            var request = BuildCreateRequest();
            var loan = await service.CreateLoanAsync(request with
            {
                Terms = request.Terms with { BaseCurrency = currency, CommitmentAmount = commitment }
            });
            await service.AddCollateralAsync(loan.LoanId,
                new AddCollateralRequest(CollateralType.Equipment, "Unspecified appraisal", commitment,
                    currency, new DateOnly(2026, 3, 22)));
        }
        var summary = await service.GetPortfolioSummaryAsync();
        summary.TotalCurrency.Should().BeNull();
        summary.TotalCommitment.Should().BeNull();
        summary.TotalCollateralValue.Should().BeNull();
        summary.CurrencyTotals.Should().ContainSingle().Which.Should().Be(
            new LoanPortfolioCurrencyTotalsDto(currency, null, null, null, null, null, null));
    }

    [Fact]
    public async Task PortfolioSummary_ShouldKeepLoanAndAppraisalCurrenciesSeparateAcrossCollateralChanges()
    {
        var service = new InMemoryDirectLendingService();
        var usd = await service.CreateLoanAsync(BuildCreateRequest());
        var eurRequest = BuildCreateRequest();
        var eur = await service.CreateLoanAsync(eurRequest with
        {
            Terms = eurRequest.Terms with { BaseCurrency = CurrencyCode.EUR, CommitmentAmount = 2_000_000m }
        });
        var drawDate = new DateOnly(2026, 3, 23);
        await service.ActivateLoanAsync(usd.LoanId, new ActivateLoanRequest(drawDate));
        await service.ActivateLoanAsync(eur.LoanId, new ActivateLoanRequest(drawDate));
        await service.BookDrawdownAsync(usd.LoanId, new BookDrawdownRequest(100_000m, drawDate, drawDate, "USD wire"));
        await service.BookDrawdownAsync(eur.LoanId, new BookDrawdownRequest(200_000m, drawDate, drawDate, "EUR wire"));
        var state = await service.AddCollateralAsync(usd.LoanId,
            new AddCollateralRequest(CollateralType.Equipment, "EUR appraisal", 300_000m,
                CurrencyCode.EUR, new DateOnly(2026, 3, 22)));
        var collateralId = state!.Collateral!.Single().CollateralId;

        var summary = await service.GetPortfolioSummaryAsync();
        summary.TotalCurrency.Should().BeNull();
        summary.TotalCommitment.Should().BeNull();
        summary.TotalPrincipalOutstanding.Should().BeNull();
        summary.TotalInterestAccruedUnpaid.Should().BeNull();
        summary.TotalPenaltyAccruedUnpaid.Should().BeNull();
        summary.TotalAvailableToDraw.Should().BeNull();
        summary.TotalCollateralValue.Should().BeNull();
        var usdTotals = summary.CurrencyTotals!.Single(item => item.Currency == CurrencyCode.USD);
        var eurTotals = summary.CurrencyTotals!.Single(item => item.Currency == CurrencyCode.EUR);
        usdTotals.TotalCommitment.Should().Be(1_000_000m);
        usdTotals.TotalPrincipalOutstanding.Should().Be(100_000m);
        usdTotals.TotalAvailableToDraw.Should().Be(900_000m);
        usdTotals.TotalCollateralValue.Should().Be(0m);
        eurTotals.TotalCommitment.Should().Be(2_000_000m);
        eurTotals.TotalPrincipalOutstanding.Should().Be(200_000m);
        eurTotals.TotalAvailableToDraw.Should().Be(1_800_000m);
        eurTotals.TotalCollateralValue.Should().Be(300_000m);

        await service.UpdateCollateralValueAsync(usd.LoanId,
            new UpdateCollateralValueRequest(collateralId, 350_000m, new DateOnly(2026, 3, 23)));
        (await service.GetPortfolioSummaryAsync()).CurrencyTotals!
            .Single(item => item.Currency == CurrencyCode.EUR).TotalCollateralValue.Should().Be(350_000m);

        await service.RemoveCollateralAsync(usd.LoanId, new RemoveCollateralRequest(collateralId, "Released"));
        (await service.GetPortfolioSummaryAsync()).CurrencyTotals!
            .Single(item => item.Currency == CurrencyCode.EUR).TotalCollateralValue.Should().Be(0m);
    }

    [Fact]
    public async Task PortfolioSummary_ShouldRetainScalarCurrencyOnlyForSingleDenomination()
    {
        var service = new InMemoryDirectLendingService();
        var empty = await service.GetPortfolioSummaryAsync();
        empty.TotalCommitment.Should().Be(0m);
        empty.TotalCurrency.Should().BeNull();
        empty.CurrencyTotals.Should().BeEmpty();
        var request = BuildCreateRequest();
        await service.CreateLoanAsync(request with { Terms = request.Terms with { BaseCurrency = CurrencyCode.EUR } });

        var summary = await service.GetPortfolioSummaryAsync();
        summary.TotalCurrency.Should().Be(CurrencyCode.EUR);
        summary.TotalCommitment.Should().Be(1_000_000m);
        summary.TotalCollateralValue.Should().Be(0m);
    }

    [Fact]
    public async Task CreateLoanAsync_ShouldCreateLoanWithInitialTermsVersionAndSchemaVersionedHistory()
    {
        var service = new InMemoryDirectLendingService();
        var commandId = Guid.NewGuid();
        var correlationId = Guid.NewGuid();
        var causationId = Guid.NewGuid();

        var detail = await service.CreateLoanAsync(
            BuildCreateRequest(),
            new DirectLendingCommandMetadataDto(
                CommandId: commandId,
                CorrelationId: correlationId,
                CausationId: causationId,
                SourceSystem: "unit-test",
                ReplayFlag: false));

        var history = await service.GetHistoryAsync(detail.LoanId);
        var rebuilt = await service.RebuildStateFromHistoryAsync(detail.LoanId);

        detail.Status.Should().Be(LoanStatus.Draft);
        detail.CurrentTermsVersion.Should().Be(1);
        history.Should().ContainSingle();
        history[0].EventType.Should().Be("loan.created");
        history[0].EventSchemaVersion.Should().Be(1);
        history[0].CommandId.Should().Be(commandId);
        history[0].CorrelationId.Should().Be(correlationId);
        history[0].CausationId.Should().Be(causationId);
        rebuilt.Should().NotBeNull();
        rebuilt!.AggregateVersion.Should().Be(1);
    }

    [Fact]
    public async Task CreateLoanAsync_ShouldThrowTypedValidationFailure_WhenTermsAreInvalid()
    {
        var service = new InMemoryDirectLendingService();
        var invalid = BuildCreateRequest() with
        {
            Terms = BuildTerms(commitmentAmount: 0m)
        };

        var act = () => service.CreateLoanAsync(invalid);

        var exception = await Assert.ThrowsAsync<DirectLendingCommandException>(act);
        exception.Error.Code.Should().Be(DirectLendingErrorCode.Validation);
        exception.Error.Message.Should().Contain("Commitment amount");
    }

    [Fact]
    public async Task FacilityPreview_ReplaysServicingAndRestatesOnlyAfterCorrectionIsKnown()
    {
        var service = new InMemoryDirectLendingService();
        var loan = await service.CreateLoanAsync(BuildCreateRequest());
        var id = loan.LoanId;
        var day = loan.EffectiveDate.AddDays(1);
        await service.ActivateLoanAsync(id, new(day));
        await service.BookDrawdownAsync(id, new(800_000m, day, day, "draw"));
        await service.ApplyPrincipalPaymentAsync(id, new(500_000m, day.AddDays(1), "repay"));
        await service.BookDrawdownAsync(id, new(400_000m, day.AddDays(2), day.AddDays(2), "redraw"));
        var history = (await service.GetHistoryAsync(id)).ToList();
        var payment = history.Single(e => e.EventType == "loan.principal-payment-applied");
        var recorded = history.Max(e => e.RecordedAt).AddHours(1);
        var corrected = recorded.AddDays(1);
        var json = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        history.Add(new(Guid.NewGuid(), 6, "loan.commitment-cancelled", 1, day.AddDays(3), recorded,
            System.Text.Json.JsonSerializer.Serialize(new CommitmentCancellation(id, 100_000m), json),
            null, null, null, "servicing", false));
        history.Add(new(Guid.NewGuid(), 7, "loan.amount-corrected", 1, payment.EffectiveDate, corrected,
            System.Text.Json.JsonSerializer.Serialize(new FacilityAmountCorrection(id, payment.EventId, 600_000m), json),
            null, null, null, "servicing", false));

        FacilityPreview At(int days, DateTimeOffset known) =>
            FacilityPreviewCalculator.Calculate(loan, history, new(day.AddDays(days), known), corrected);
        var draw = At(0, recorded);
        (draw.FundedPrincipal, draw.UnusedCommitment).Should().Be((800_000m, 200_000m));
        var repayment = At(1, recorded);
        (repayment.FundedPrincipal, repayment.UnusedCommitment).Should().Be((300_000m, 700_000m));
        var redraw = At(2, recorded);
        (redraw.FundedPrincipal, redraw.UnusedCommitment).Should().Be((700_000m, 300_000m));
        var reduced = At(3, recorded);
        (reduced.FundedPrincipal, reduced.UnusedCommitment).Should().Be((700_000m, 200_000m));
        var restated = At(3, corrected);
        (restated.FundedPrincipal, restated.UnusedCommitment).Should().Be((600_000m, 300_000m));
        restated.DailyCommitmentFee.Should().Be(25m);
        restated.SourceEventIds.Should().HaveCount(5);
        At(3, recorded).Should().BeEquivalentTo(reduced);
        (await service.GetHistoryAsync(id)).Should().HaveCount(5);
        (await service.GetServicingStateAsync(id))!.Balances.PrincipalOutstanding.Should().Be(700_000m);
    }

    [Fact]
    public async Task FacilityDraft_RequiresVersionReasonAndValidWindow_AndNeverAmends()
    {
        var service = new InMemoryDirectLendingService();
        var loan = await service.CreateLoanAsync(BuildCreateRequest());
        var version = loan.TermsVersions.Single();
        var date = loan.EffectiveDate;
        await service.ActivateLoanAsync(loan.LoanId, new(date));
        var history = await service.GetHistoryAsync(loan.LoanId);
        var draft = new FacilityDraft(1, version.TermsHash, 900_000m, date, date.AddDays(30), 0.02m, "Shorter window");
        FacilityPreview Preview(FacilityDraft edit, int days = 0) =>
            FacilityPreviewCalculator.Calculate(loan, history, new(date.AddDays(days), Draft: edit), DateTimeOffset.UtcNow);
        Preview(draft, 30).AvailableToDraw.Should().Be(900_000m);
        var expired = Preview(draft, 31);
        expired.AvailableToDraw.Should().Be(0);
        expired.UnusedCommitment.Should().Be(900_000m);
        expired.DailyCommitmentFee.Should().Be(0);
        Assert.Throws<ArgumentException>(() => Preview(draft with { ExpectedVersion = 2 }));
        Assert.Throws<ArgumentException>(() => Preview(draft with { ExpectedTermsHash = "stale" }));
        Assert.Throws<ArgumentException>(() => Preview(draft with { Reason = " " }));
        Assert.Throws<ArgumentException>(() => Preview(draft with { AvailableThrough = date.AddDays(-1) }));
        Assert.Throws<ArgumentException>(() => Preview(draft with { AnnualUnusedFeeRate = -1 }));
        (await service.GetLoanAsync(loan.LoanId))!.TermsVersions.Should().ContainSingle().Which.Should().Be(version);
    }

    [Fact]
    public async Task FacilityPreview_MatchesMixedPrincipalAndCashAccrual_AndRejectsInconsistentHistory()
    {
        var service = new InMemoryDirectLendingService();
        var request = BuildCreateRequest();
        var loan = await service.CreateLoanAsync(request with
        {
            Terms = request.Terms with
            {
                InterestOnlyMonths = 12,
                ExcessPaymentApplication = ExcessPaymentApplication.PrincipalPrepayment
            }
        });
        var id = loan.LoanId;
        var day = loan.EffectiveDate;
        await service.ActivateLoanAsync(id, new(day));
        await service.BookDrawdownAsync(id, new(150_000m, day, day, "wire"));
        var live = await service.ApplyMixedPaymentAsync(id, new(50_000m, day.AddDays(1), null, "prepay"));
        var accrual = await service.PostDailyAccrualAsync(id, new(day.AddDays(2)));
        var history = await service.GetHistoryAsync(id);
        FacilityPreview Preview(IReadOnlyList<LoanEventLineageDto> events) =>
            FacilityPreviewCalculator.Calculate(loan, events, new(day.AddDays(2)), DateTimeOffset.UtcNow);
        var result = Preview(history);
        result.FundedPrincipal.Should().Be(100_000m);
        result.FundedPrincipal.Should().Be(live!.Balances.PrincipalOutstanding);
        result.DailyCommitmentFee.Should().Be(accrual!.CommitmentFeeAmount);
        var draw = history.Single(e => e.EventType == "loan.drawdown-booked");
        Assert.Throws<ArgumentException>(() => Preview([.. history, draw]));
        Assert.Throws<ArgumentException>(() => Preview(history.Where(e => e != draw).ToArray()));
        Assert.Throws<ArgumentException>(() => Preview([.. history, draw with
        {
            EventId = Guid.NewGuid(), AggregateVersion = 6, PayloadJson = draw.PayloadJson.Replace(id.ToString(), Guid.NewGuid().ToString())
        }]));
    }

    [Fact]
    public async Task FacilityPreview_IgnoresAssessedFee_ButStillRejectsUnknownEvents()
    {
        var service = new InMemoryDirectLendingService();
        var loan = await service.CreateLoanAsync(BuildCreateRequest());
        var id = loan.LoanId;
        var day = loan.EffectiveDate;
        await service.ActivateLoanAsync(id, new(day));
        await service.BookDrawdownAsync(id, new(250_000m, day, day, "draw"));
        await service.AssessFeeAsync(id, new AssessFeeRequest("Origination", 1_500m, day, "Upfront"));
        var history = await service.GetHistoryAsync(id);
        var fee = history.Should().ContainSingle(e => e.EventType == "loan.fee-assessed").Subject;
        FacilityPreview Preview(IReadOnlyList<LoanEventLineageDto> events) =>
            FacilityPreviewCalculator.Calculate(loan, events, new(day), DateTimeOffset.UtcNow);

        var result = Preview(history);
        (result.FundedPrincipal, result.UnusedCommitment).Should().Be((250_000m, 750_000m));
        result.SourceEventIds.Should().NotContain(fee.EventId);
        Assert.Throws<ArgumentException>(() => Preview(history.Select(e => e == fee ? e with { EventType = "loan.unknown-movement" } : e).ToArray()));
    }

    [Fact]
    public async Task FacilityPreview_ResolvesRecordedVersionAndSecurityWithNoBalanceCopy()
    {
        var service = new InMemoryDirectLendingService();
        var request = BuildCreateRequest();
        var security = new DirectLendingSecurityMasterReferenceDto(Guid.NewGuid(), "NW", "test", "approved", "map");
        var loan = await service.CreateLoanAsync(request with { Terms = request.Terms with { SecurityMasterReference = security } });
        var amendment = await service.AmendTermsAsync(loan.LoanId,
            new(loan.CurrentTerms with { CommitmentAmount = 800_000m }, "Reduce limit"));
        var events = await service.GetHistoryAsync(loan.LoanId);
        var now = DateTimeOffset.UtcNow;
        var before = events.First().RecordedAt;
        var reference = FacilityPreviewCalculator.Calculate(amendment!, events, new(loan.EffectiveDate), now).Reference;
        reference.Version.Should().Be(2);
        reference.CommittedLimit.Should().Be(800_000m);
        reference.SecurityId.Should().Be(security.SecurityId);
        var initial = FacilityPreviewCalculator.Calculate(amendment!, events, new(loan.EffectiveDate, before), now);
        initial.Reference.Version.Should().Be(1);
        initial.UnusedCommitment.Should().Be(1_000_000m);
        Assert.Throws<ArgumentException>(() =>
            FacilityPreviewCalculator.Calculate(amendment!, [], new(loan.EffectiveDate), now));
    }

    private static CreateLoanRequest BuildCreateRequest(RateTypeKind rateTypeKind = RateTypeKind.Fixed) =>
        new(
            LoanId: Guid.NewGuid(),
            FacilityName: "Northwind Senior Term Loan",
            Borrower: new BorrowerInfoDto(Guid.NewGuid(), "Northwind Holdings", Guid.NewGuid()),
            EffectiveDate: new DateOnly(2026, 3, 22),
            Terms: BuildTerms(rateTypeKind: rateTypeKind));

    private static DirectLendingTermsDto BuildTerms(
        decimal commitmentAmount = 1_000_000m,
        RateTypeKind rateTypeKind = RateTypeKind.Fixed) =>
        new(
            OriginationDate: new DateOnly(2026, 3, 22),
            MaturityDate: new DateOnly(2029, 3, 22),
            CommitmentAmount: commitmentAmount,
            BaseCurrency: CurrencyCode.USD,
            RateTypeKind: rateTypeKind,
            FixedAnnualRate: rateTypeKind == RateTypeKind.Fixed ? 0.08m : null,
            InterestIndexName: rateTypeKind == RateTypeKind.Floating ? "SOFR" : null,
            SpreadBps: rateTypeKind == RateTypeKind.Floating ? 150m : null,
            FloorRate: rateTypeKind == RateTypeKind.Floating ? 0.05m : null,
            CapRate: rateTypeKind == RateTypeKind.Floating ? 0.12m : null,
            DayCountBasis: DayCountBasis.Act360,
            PaymentFrequency: PaymentFrequency.Quarterly,
            AmortizationType: AmortizationType.InterestOnly,
            CommitmentFeeRate: 0.03m,
            DefaultRateSpreadBps: 200m,
            PrepaymentAllowed: true,
            CovenantsJson: "{\"leverage\": \"<= 4.5x\"}");
}
