using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Application.SecurityMaster.Valuation;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Meridian.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using static Meridian.Tests.SecurityMaster.CashFlowEngineShadowComparerTests;
using SecurityQuery = Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

public sealed partial class QuotedPriceValuationModelTests
{
    [Theory]
    [InlineData("schedule")]
    [InlineData("dated-scalar")]
    [InlineData("profile-dated-scalar")]
    public async Task PaydownTiesTheQuoteToTheReportOnTheGoverningVersion(string source)
    {
        var bond = RepayingBondWithCompleteAccrualHistory(source);
        bond = bond with { AssetSpecificTerms = SecurityTermsEnvelope.StampDeclaredFormat(bond.AssetSpecificTerms) };
        var opening = await AssertQuoteAndReport(bond, ValuationTestSecurities.AsOfDate, 70m);
        opening.CompletedPayments.Should().Be(10m, "the 20 already reflected in 0.8 cannot be charged twice");
        opening.AppliedFactor.Should().Be(0.8m);
        opening.FactorSource.Should().Be(source == "schedule" ? "Schedule" : "Scalar");
        opening.DisplayAmount.Should().Be(70m);

        var replay = await AssertQuoteAndReport(bond, ValuationTestSecurities.AsOfDate, 70m);
        replay.Should().Be(opening);
        var reissued = await AssertQuoteAndReport(bond with { Version = bond.Version + 1 }, ValuationTestSecurities.AsOfDate, 70m);
        reissued.Input.ContentSha256.Should().NotBe(opening.Input.ContentSha256);
    }

    [Theory]
    [InlineData("USD", 2, "80.56")]
    [InlineData("JPY", 0, "81")]
    [InlineData("KWD", 3, "80.556")]
    [InlineData("CLF", 4, "80.5556")]
    public async Task WeekendMonthEndUsesContractualDatesAndRoundsOnlyTheDisplay(string currency, int precision, string expected)
    {
        // 31 January is a Saturday. A redemption on the day is still outstanding at the opening.
        var monthEnd = new DateOnly(2026, 1, 31);
        var bond = ValuationTestSecurities.Bond(currency: currency) with
        {
            AssetSpecificTerms = SecurityTermsEnvelope.StampDeclaredFormat(JsonSerializer.SerializeToElement(new
            {
                issueDate = new DateOnly(2025, 1, 1),
                maturityDate = new DateOnly(2027, 1, 1),
                par = 100m,
                couponRate = 0m,
                paymentFrequency = "Annual",
                currentFactor = 0.8055555m,
                factorDate = new DateOnly(2025, 1, 1),
                principalSchedule = new[] { new { paymentDate = monthEnd, amount = 5m } }
            }))
        };
        var opening = await AssertQuoteAndReport(bond, monthEnd, 80.55555m);
        opening.Currency.Should().Be(currency);
        opening.CurrencyPrecision.Should().Be(precision);
        opening.DisplayAmount.Should().Be(decimal.Parse(expected, CultureInfo.InvariantCulture));
        opening.ScheduleOpening.Should().Be(80.5556m);
        opening.CompletedPayments.Should().Be(0m);

        var after = await AssertQuoteAndReport(bond, monthEnd.AddDays(1), 75.55555m);
        after.CompletedPayments.Should().Be(5m);
        after.Input.ContentSha256.Should().NotBe(opening.Input.ContentSha256);
    }

    [Fact]
    public async Task AFutureFactorCannotReduceTheReportedOrQuotedFace()
    {
        var date = ValuationTestSecurities.AsOfDate;
        var payment = date.AddMonths(1);
        var issue = date.AddYears(-1);
        var bond = ValuationTestSecurities.Bond() with
        {
            AssetSpecificTerms = SecurityTermsEnvelope.StampDeclaredFormat(JsonSerializer.SerializeToElement(new
            {
                issueDate = issue,
                maturityDate = date.AddYears(1),
                par = 100m,
                couponRate = 0m,
                paymentFrequency = "Annual",
                factorScheduleEntries = new[] { new { asOfDate = issue, factor = 1m }, new { asOfDate = payment, factor = 0.8m } },
                principalSchedule = new[] { new { paymentDate = payment, amount = 20m } }
            }))
        };
        var opening = await AssertQuoteAndReport(bond, date, 100m);
        opening.FactorSource.Should().Be("Schedule");
        opening.FactorDate.Should().Be(issue);
        var after = await AssertQuoteAndReport(bond, payment.AddDays(1), 80m);
        after.FactorDate.Should().Be(payment);
        after.CompletedPayments.Should().Be(0m);
    }

    [Fact]
    public async Task OpeningAtMaturityIsStillOutstandingButCannotOutliveTheBond()
    {
        var maturity = new DateOnly(2028, 1, 1);
        var bond = ValuationTestSecurities.Bond(maturity: maturity);
        await AssertQuoteAndReport(bond, maturity, 1_000_000m);
        foreach (var date in new[] { ValuationTestSecurities.AsOfDate.AddDays(-1), maturity.AddDays(1) })
        {
            var cutoff = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var quote = await QuoteAtPar(bond, cutoff, 100m);
            quote.IsBlocked.Should().BeTrue();
            quote.MarketValue.Should().BeNull();
            var clock = new FakeTimeProvider(ValuationTestSecurities.AsOf.AddYears(3));
            var report = await new CashFlowEngineShadowComparer(CashFlows(bond, cutoff: clock.GetUtcNow()),
                Substitute.For<IContractualCashFlowPreviewService>(), clock, Timeline(bond)).CompareAsync(bond.SecurityId, date);
            report.OpeningPrincipal.Should().BeNull();
            report.LegacyBlocker.Should().NotBeNullOrEmpty();
        }
    }

    [Theory]
    [InlineData("1.20")]
    [InlineData("-0.01")]
    [InlineData("unreadable")]
    [InlineData("0.85")]
    public async Task InvalidOrContradictoryFactorsCannotBeUsedForTheQuote(string factor)
    {
        var date = ValuationTestSecurities.AsOfDate;
        var bond = ValuationTestSecurities.Bond() with
        {
            AssetSpecificTerms = SecurityTermsEnvelope.StampDeclaredFormat(JsonSerializer.SerializeToElement(new
            {
                issueDate = date,
                maturityDate = date.AddYears(1),
                par = 100m,
                couponRate = 0m,
                paymentFrequency = "Annual",
                currentFactor = factor,
                factorDate = date,
                factorScheduleEntries = new[] { new { asOfDate = date, factor = 0.80m } }
            }))
        };
        var quote = await QuoteAtPar(bond, ValuationTestSecurities.AsOf, 100m);
        quote.MarketValue.Should().BeNull();
        quote.Blockers.Should().ContainSingle(blocker => blocker.Code == "MissingOpeningPrincipalInput");
    }

    [Fact]
    public async Task OneReportPinsBothReadersBeforeALateCorrectionAndRetainsNoCalculation()
    {
        var clock = new FakeTimeProvider(KnownAt);
        var securities = new[] { ValuationTestSecurities.Bond(), ValuationTestSecurities.Bond() };
        var store = Substitute.For<ISecurityMasterCashFlowStore>();
        var query = Substitute.For<SecurityQuery>();
        var receipts = Substitute.For<ISecurityCashFlowReceiptStore>();
        var contractual = Substitute.For<IContractualCashFlowPreviewService>();
        foreach (var security in securities)
        {
            store.GetSourceAsync(security.SecurityId, Arg.Any<CancellationToken>()).Returns(
                new SecurityCashFlowSourceDto(security.SecurityId, StructuredCashFlowSourceKind.CalculatedBullet,
                    KnownAt.AddHours(-1), false, null, null));
            var correction = ValuationTestSecurities.PaidDownBond(0.5m, security.SecurityId) with { Version = 2 };
            query.GetByIdAsync(security.SecurityId, Arg.Any<CancellationToken>()).Returns(correction);
            query.GetRecordedByIdAsOfAsync(security.SecurityId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
                .Returns(call => call.Arg<DateTimeOffset>() <= KnownAt ? security : correction);
            contractual.PreviewSecurityAsync(security.SecurityId, Arg.Any<ContractualCashFlowRequest>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    clock.Advance(TimeSpan.FromHours(1));
                    return Task.FromResult<ContractualCashFlowResult?>(null);
                });
        }
        var service = new SecurityMasterCashFlowService(store, [], query,
            NullLogger<SecurityMasterCashFlowService>.Instance, receiptStore: receipts);
        var history = Timeline(securities);
        var result = await new CashFlowEngineShadowComparer(service, contractual, clock, history)
            .CompareAsync(securities.Select(s => s.SecurityId).ToArray(), ValuationTestSecurities.AsOfDate);
        result.GeneratedAt.Should().Be(KnownAt);
        result.Securities.Should().HaveCount(2).And.OnlyContain(row => row.OpeningPrincipal!.Input.Version == 1
            && row.OpeningPrincipal.OutstandingFace == 1_000_000m);
        await contractual.Received(2).PreviewSecurityAsync(Arg.Any<Guid>(),
            Arg.Is<ContractualCashFlowRequest>(r => r.KnowledgeCutoff == KnownAt), Arg.Any<CancellationToken>());
        await history.Received(2).GetTimelineAsync(Arg.Any<Guid>(), KnownAt, Arg.Any<CancellationToken>());
        await query.DidNotReceiveWithAnyArgs().GetByIdAsync(default, default);
        await query.DidNotReceiveWithAnyArgs().GetRecordedByIdAsOfAsync(default, default, default);
        await receipts.DidNotReceiveWithAnyArgs().RetainAsync(default!, default);
    }

    [Theory]
    [InlineData("face")]
    [InlineData("currency")]
    [InlineData("maturity")]
    public async Task MissingInputsCannotValueAbsolutePaymentsOrReportUnverifiedFace(string missing)
    {
        var terms = new Dictionary<string, object>
        {
            ["issueDate"] = new DateOnly(2025, 1, 1),
            ["maturityDate"] = new DateOnly(2027, 1, 1),
            ["par"] = 100m,
            ["couponRate"] = 0m,
            ["paymentFrequency"] = "Annual",
            ["principalSchedule"] = new[] { new { paymentDate = new DateOnly(2025, 12, 1), amount = 10m } }
        };
        if (missing == "face")
            terms.Remove("par");
        if (missing == "maturity")
            terms.Remove("maturityDate");
        var bond = ValuationTestSecurities.Bond() with
        {
            Currency = missing == "currency" ? "" : "USD",
            AssetSpecificTerms = SecurityTermsEnvelope.StampDeclaredFormat(JsonSerializer.SerializeToElement(terms))
        };
        var date = ValuationTestSecurities.AsOf;
        var quote = await QuoteAtPar(bond, date, 100m);
        quote.MarketValue.Should().BeNull();
        quote.Blockers.Should().ContainSingle(blocker => blocker.Code == "MissingOpeningPrincipalInput");
        quote.Inputs.Should().ContainSingle(input => input.Kind == "PriceSelectionReceipt");
        var report = await new CashFlowEngineShadowComparer(CashFlows(bond),
            Substitute.For<IContractualCashFlowPreviewService>(), new FakeTimeProvider(KnownAt), Timeline(bond))
            .CompareAsync(bond.SecurityId, DateOnly.FromDateTime(date.UtcDateTime));
        report.OpeningPrincipal.Should().BeNull();
        report.LegacyBlocker.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task ARecordedRestatementAffectsBothConsumersOnlyOnceKnown()
    {
        var bond = ValuationTestSecurities.Bond();
        bond = bond with { AssetSpecificTerms = SecurityTermsEnvelope.StampDeclaredFormat(bond.AssetSpecificTerms) };
        var date = ValuationTestSecurities.AsOfDate;
        var revised = KnownAt.AddMinutes(1);
        var observations = Substitute.For<ISecurityFactorObservationStore>();
        var initial = new SecurityFactorObservationRecord(Guid.NewGuid(), bond.SecurityId, date,
            0.874m, "trustee", "first", KnownAt, "synthetic");
        var correction = initial with { ObservationId = Guid.NewGuid(), RecordedAt = revised, Factor = 0.861m, EvidenceRef = "correction" };
        observations.ListEffectiveAsync(bond.SecurityId, KnownAt, Arg.Any<CancellationToken>()).Returns(new[] { initial });
        observations.ListEffectiveAsync(bond.SecurityId, revised, Arg.Any<CancellationToken>()).Returns(new[] { correction });

        var first = await AssertQuoteAndReport(bond, date, 874_000m, observations, KnownAt);
        var second = await AssertQuoteAndReport(bond, date, 861_000m, observations, revised);
        second.Input.ContentSha256.Should().NotBe(first.Input.ContentSha256);
        (await AssertQuoteAndReport(bond, date, 874_000m, observations, KnownAt)).Should().Be(first);
    }

    [Theory]
    [InlineData("late")]
    [InlineData("foreign")]
    [InlineData("ambiguous")]
    public async Task InvalidObservationScopeBlocksBothConsumers(string defect)
    {
        var bond = ValuationTestSecurities.Bond();
        var date = ValuationTestSecurities.AsOfDate;
        var row = new SecurityFactorObservationRecord(Guid.NewGuid(), defect == "foreign" ? Guid.NewGuid() : bond.SecurityId,
            date, 0.874m, "trustee", "first", defect == "late" ? KnownAt.AddTicks(1) : KnownAt, "synthetic");
        var observations = Substitute.For<ISecurityFactorObservationStore>();
        SecurityFactorObservationRecord[] rows = defect == "ambiguous" ? [row, row with { Factor = 0.861m }] : [row];
        observations.ListEffectiveAsync(bond.SecurityId, KnownAt, Arg.Any<CancellationToken>()).Returns(rows);
        var quote = await QuoteAtPar(bond, ValuationTestSecurities.AsOf, 1_000_000m, observations, KnownAt);
        quote.MarketValue.Should().BeNull();
        quote.Blockers.Should().ContainSingle(item => item.Reason.Contains("Factor observations"));
        var report = await new CashFlowEngineShadowComparer(CashFlows(bond, observations: observations),
            Substitute.For<IContractualCashFlowPreviewService>(), new FakeTimeProvider(KnownAt), Timeline(bond)).CompareAsync(bond.SecurityId, date);
        report.OpeningPrincipal.Should().BeNull();
        report.LegacyBlocker.Should().Contain("Factor observations");
    }

    [Fact]
    public async Task ANewerDatedScalarTakesPrecedenceOverAnEarlierObservedBalance()
    {
        var date = ValuationTestSecurities.AsOfDate;
        var issue = date.AddYears(-1);
        var bond = ValuationTestSecurities.Bond() with
        {
            AssetSpecificTerms = SecurityTermsEnvelope.StampDeclaredFormat(JsonSerializer.SerializeToElement(new
            {
                issueDate = issue,
                maturityDate = date.AddYears(1),
                par = 100m,
                couponRate = 0m,
                paymentFrequency = "Annual",
                currentFactor = 0.8m,
                factorDate = date.AddMonths(-1)
            }))
        };
        var observation = new SecurityFactorObservationRecord(Guid.NewGuid(), bond.SecurityId, issue, 1m, "trustee", null, KnownAt, "synthetic");
        var observations = Substitute.For<ISecurityFactorObservationStore>();
        observations.ListEffectiveAsync(bond.SecurityId, KnownAt, Arg.Any<CancellationToken>()).Returns(new[] { observation });

        var result = await AssertQuoteAndReport(bond, date, 80m, observations, KnownAt);
        result.FactorSource.Should().Be("Scalar");
        result.FactorDate.Should().Be(date.AddMonths(-1));
        var receipt = await CashFlows(bond, observations: observations).CaptureProjectionAsync(bond.SecurityId,
            StructuredCashFlowScenario.Base, new(ValuationTestSecurities.AsOf, KnownAt: KnownAt));
        receipt!.Projection.Schedule.Sum(row => row.PrincipalAmount).Should().Be(result.OutstandingFace);
    }

    private static SecurityDetailDto WithPrincipalPayment(SecurityDetailDto bond, DateOnly paymentDate, decimal amount)
    {
        var terms = bond.AssetSpecificTerms.Deserialize<Dictionary<string, JsonElement>>()!;
        terms["principalSchedule"] = JsonSerializer.SerializeToElement(new[]
        {
            new StructuredPrincipalScheduleEntry(paymentDate, amount)
        });
        return bond with { AssetSpecificTerms = JsonSerializer.SerializeToElement(terms) };
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, false)]
    [InlineData(-1, true)]
    [InlineData(0, true)]
    public async Task DeclaredBond_UsesTheLatestDatedOpeningBalanceForQuotesAndCoupons(int scalarMonth, bool hasPayment)
    {
        var issue = ValuationTestSecurities.AsOfDate;
        var bond = ValuationTestSecurities.DatedFactorBond(0.8m, issue.AddMonths(scalarMonth));
        if (hasPayment)
            bond = WithPrincipalPayment(bond, issue.AddYears(1), 100_000m);

        var observation = new SecurityFactorObservationRecord(Guid.NewGuid(), bond.SecurityId, issue.AddMonths(-2), 1m,
            "trustee", null, KnownAt, "synthetic");
        var observations = new PrincipalFactorScenario.FixedObservations([observation]);
        var service = PrincipalFactorScenario.Service(observations, clock: new FakeTimeProvider(KnownAt), pool: bond);
        var opening = await AssertQuoteAndReport(bond, issue, 800_000m, observations, KnownAt);
        opening.FactorSource.Should().Be("Scalar");
        opening.FactorDate.Should().Be(issue.AddMonths(scalarMonth));

        var live = await service.GetProjectionAsOfAsync(bond.SecurityId, StructuredCashFlowScenario.Base, ValuationTestSecurities.AsOf);
        var captured = await service.CaptureProjectionAsync(bond.SecurityId, StructuredCashFlowScenario.Base,
            new(ValuationTestSecurities.AsOf, KnownAt: KnownAt));
        foreach (var result in new[] { live!, captured!.Projection })
        {
            result.BlockedReason.Should().BeNull();
            result.Schedule.Sum(item => item.PrincipalAmount).Should().Be(800_000m);
            result.Schedule.Select(item => item.InterestAmount).Should().Equal(40_000m, hasPayment ? 35_000m : 40_000m);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEarlierObservationCannotMakeADeclaredScheduleAppearToAgreeWithTheDatedScalar(bool hasPayment)
    {
        var issue = ValuationTestSecurities.AsOfDate;
        var date = issue.AddMonths(2);
        var asOf = ValuationTestSecurities.AsOf.AddMonths(2);
        var knownAt = asOf.AddHours(1);
        var bond = ValuationTestSecurities.DatedFactorBond(0.8m, issue.AddMonths(1));
        if (hasPayment)
            bond = WithPrincipalPayment(bond, issue.AddMonths(1), 200_000m);
        var observation = new SecurityFactorObservationRecord(Guid.NewGuid(), bond.SecurityId, issue, 1m, "trustee", null, KnownAt, "synthetic");
        var observations = Substitute.For<ISecurityFactorObservationStore>();
        observations.ListEffectiveAsync(bond.SecurityId, knownAt, Arg.Any<CancellationToken>()).Returns(new[] { observation });
        using var files = TestArtifactDirectory.Create(nameof(AnEarlierObservationCannotMakeADeclaredScheduleAppearToAgreeWithTheDatedScalar));
        var service = CashFlows(bond, new FileSecurityCashFlowReceiptStore(files.RootPath), knownAt, observations);
        var quoted = await QuoteAtPar(bond, asOf, 1_000_000m, observations, knownAt);
        quoted.MarketValue.Should().Be(800_000m);

        var captured = await service.CaptureProjectionAsync(bond.SecurityId, StructuredCashFlowScenario.Base,
            new(asOf, KnownAt: knownAt));
        captured!.ModelVersion.Should().Be(SecurityMasterCashFlowService.ReconciledPrincipalContextCalculationVersion);
        var reopened = CashFlows(bond, new FileSecurityCashFlowReceiptStore(files.RootPath));
        var replay = await reopened.ReplayProjectionAsync(captured);
        replay.BlockedReason.Should().Be(captured.Projection.BlockedReason);
        replay.Schedule.Should().BeEquivalentTo(captured.Projection.Schedule);

        var comparison = await new CashFlowEngineShadowComparer(service, Substitute.For<IContractualCashFlowPreviewService>(),
            new FakeTimeProvider(knownAt), Timeline(bond)).CompareAsync(bond.SecurityId, date);
        if (hasPayment)
        {
            captured.Projection.BlockedReason.Should().BeNull();
            captured.Projection.ScheduleEvidence.Should().NotBeNull();
            captured.Projection.Schedule.Sum(item => item.PrincipalAmount).Should().Be(800_000m);
            comparison.OpeningPrincipal!.OutstandingFace.Should().Be(800_000m);
            comparison.LegacyBlocker.Should().BeNull();
            comparison.Outcome.Should().Be(CashFlowShadowOutcome.ContractualOnlyBlocked);
            return;
        }

        // V8 retained a 1,000,000 bullet and refused only the comparison. V11 refuses the
        // unsupported schedule itself. The original bullet remains replayable in the v8 fixture.
        captured.Projection.Schedule.Should().BeEmpty();
        captured.Projection.BlockedReason.Should().Contain("matching contractual principal payments");
        comparison.LegacyBlocker.Should().Be(captured.Projection.BlockedReason);
        comparison.OpeningPrincipal.Should().BeNull();
        comparison.LegacyPaymentDates.Should().Be(0);
        comparison.Outcome.Should().Be(CashFlowShadowOutcome.BothBlocked);
    }

    [Fact]
    public async Task ReplacementOfAnEffectiveDateCanReviseUpwardsButCannotRestorePaidPrincipal()
    {
        var date = ValuationTestSecurities.AsOfDate;
        var issue = date.AddYears(-1);
        var bond = ValuationTestSecurities.Bond() with
        {
            AssetSpecificTerms = SecurityTermsEnvelope.StampDeclaredFormat(JsonSerializer.SerializeToElement(new
            {
                issueDate = issue,
                maturityDate = date.AddYears(1),
                par = 100m,
                couponRate = 0m,
                paymentFrequency = "Annual",
                factorScheduleEntries = new[] { new { asOfDate = issue, factor = 0.8m }, new { asOfDate = date.AddMonths(-1), factor = 0.6m } }
            }))
        };
        var observations = Substitute.For<ISecurityFactorObservationStore>();
        var observation = new SecurityFactorObservationRecord(Guid.NewGuid(), bond.SecurityId,
            date.AddMonths(-1), 0.7m, "trustee", null, KnownAt, "synthetic");
        observations.ListEffectiveAsync(bond.SecurityId, KnownAt, Arg.Any<CancellationToken>()).Returns(new[] { observation });
        await AssertQuoteAndReport(bond, date, 70m, observations, KnownAt);

        observations.ListEffectiveAsync(bond.SecurityId, KnownAt, Arg.Any<CancellationToken>()).Returns(new[] { observation with { Factor = 0.9m } });
        var result = await QuoteAtPar(bond, ValuationTestSecurities.AsOf, 100m, observations, KnownAt);
        result.MarketValue.Should().BeNull();
        result.Blockers.Should().ContainSingle(item => item.Reason.Contains("increasing factor"));
        var comparison = await new CashFlowEngineShadowComparer(CashFlows(bond, observations: observations),
            Substitute.For<IContractualCashFlowPreviewService>(), new FakeTimeProvider(KnownAt), Timeline(bond)).CompareAsync(bond.SecurityId, date);
        comparison.OpeningPrincipal.Should().BeNull();
        comparison.LegacyBlocker.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task RetainedDisplayAliasesCannotAlterPrincipalEvidence()
    {
        var bond = ValuationTestSecurities.Bond();
        var alias = new SecurityAliasDto(Guid.NewGuid(), bond.SecurityId, "custodian", "ALT", null, SecurityAliasScope.Operations,
            null, "synthetic", KnownAt, KnownAt.AddDays(-1), null, true);
        var normal = await AssertQuoteAndReport(bond, ValuationTestSecurities.AsOfDate, 1_000_000m);
        var aliased = await AssertQuoteAndReport(bond with { Aliases = [alias] }, ValuationTestSecurities.AsOfDate, 1_000_000m);
        aliased.Input.Should().Be(normal.Input);
    }

    [Theory]
    [InlineData(SecurityMasterCashFlowService.ContextCalculationVersion, true)]
    [InlineData(SecurityMasterCashFlowService.DeclaredFactorContextCalculationVersion, false)]
    public async Task DeclaredBond_ShadowChecksPrecedenceAgainstTheEvaluatedModel(string model, bool scheduleFirst)
    {
        var issue = ValuationTestSecurities.AsOfDate;
        var bond = PrincipalFactorScenario.WithTerms(ValuationTestSecurities.DatedFactorBond(0.8m, issue),
            ("factorScheduleEntries", new[] { new StructuredFactorScheduleEntry(issue.AddMonths(-1), 1m) }));
        var evaluated = (await CashFlows(bond).CaptureProjectionAsync(bond.SecurityId, StructuredCashFlowScenario.Base,
            new(ValuationTestSecurities.AsOf, KnownAt: KnownAt)))!;
        // Simulate evaluation by an earlier service. V8 paid on the older 1.0
        // schedule point. V11 already read the more recent 0.8 opening scalar.
        var projection = evaluated.Projection;
        if (scheduleFirst)
            projection = projection with
            {
                Schedule = projection.Schedule.Select(row => row with
                {
                    PrincipalAmount = row.PrincipalAmount > 0m ? 1_000_000m : 0m,
                    InterestAmount = 50_000m,
                    Factor = row.PrincipalAmount > 0m ? 0m : 1m
                }).ToArray()
            };
        var service = Substitute.For<ISecurityMasterCashFlowService>();
        service.GetCashFlowSourceAsync(bond.SecurityId, Arg.Any<CancellationToken>()).Returns(evaluated.Source);
        service.EvaluateProjectionAsync(Arg.Any<SecurityDetailDto>(), Arg.Any<SecurityCashFlowSourceDto>(),
            StructuredCashFlowScenario.Base, Arg.Any<BondCalculationContext>(), Arg.Any<CancellationToken>())
            .Returns(evaluated with { ModelVersion = model, Projection = projection });
        var report = await new CashFlowEngineShadowComparer(service, Substitute.For<IContractualCashFlowPreviewService>(),
            new FakeTimeProvider(KnownAt), Timeline(bond)).CompareAsync(bond.SecurityId, issue);
        if (scheduleFirst)
        {
            report.LegacyBlocker.Should().Contain("principal disagree");
            report.OpeningPrincipal.Should().BeNull();
        }
        else
        {
            report.LegacyBlocker.Should().BeNull();
            report.OpeningPrincipal!.OutstandingFace.Should().Be(800_000m);
        }
    }

    [Fact]
    public async Task DeclaredBond_ShadowRoundsTheExactBalanceAfterCompletedPaymentsOnlyOnce()
    {
        var bond = PrincipalFactorScenario.WithTerms(PrincipalFactorScenario.DeclaredBond(), ("par", 100m),
            ("factorScheduleEntries", new[] { new StructuredFactorScheduleEntry(new DateOnly(2026, 1, 1), 0.8055555m) }),
            ("principalSchedule", new[] { new StructuredPrincipalScheduleEntry(new DateOnly(2026, 3, 1), 5.00003m) }));
        var asOf = PrincipalFactorScenario.AsOf;
        var opening = await AssertQuoteAndReport(bond, DateOnly.FromDateTime(asOf.UtcDateTime), 75.55552m);
        var projection = await CashFlows(bond).GetProjectionAsOfAsync(bond.SecurityId, StructuredCashFlowScenario.Base, asOf);
        opening.ScheduleOpening.Should().Be(75.5555m);
        projection!.Schedule.Sum(row => row.PrincipalAmount).Should().Be(opening.ScheduleOpening);
    }

    private static async Task<BondOpeningPrincipal> AssertQuoteAndReport(SecurityDetailDto bond, DateOnly date, decimal expected,
        ISecurityFactorObservationStore? observations = null, DateTimeOffset? known = null)
    {
        var cutoff = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var knownAt = known ?? cutoff.AddHours(15);
        var contractual = Substitute.For<IContractualCashFlowPreviewService>();
        var report = await new CashFlowEngineShadowComparer(CashFlows(bond, cutoff: knownAt, observations: observations), contractual, new FakeTimeProvider(knownAt), Timeline(bond))
            .CompareAsync([bond.SecurityId, bond.SecurityId], date);
        report.GeneratedAt.Should().Be(knownAt);
        var row = report.Securities.Should().ContainSingle().Which;
        row.LegacyBlocker.Should().BeNull();
        row.Outcome.Should().Be(CashFlowShadowOutcome.ContractualOnlyBlocked, "the synthetic contractual preview is unavailable");
        await contractual.Received(1).PreviewSecurityAsync(bond.SecurityId,
            Arg.Is<ContractualCashFlowRequest>(request => request.ValuationDate == date && request.KnowledgeCutoff == knownAt),
            Arg.Any<CancellationToken>());
        row.OpeningPrincipal.Should().NotBeNull();
        var opening = row.OpeningPrincipal!;
        opening.PaymentCalendar.Should().Be("UnadjustedContractualDate");
        opening.OutstandingFace.Should().Be(expected);
        opening.Input.VersionId.Should().Be(bond.SecurityId);
        opening.Input.Key.Should().Be("opening-principal-v1");
        opening.Input.Version.Should().Be(bond.Version);
        opening.Input.AsOf.Should().Be(cutoff);
        opening.Input.ContentSha256.Should().HaveLength(64);

        var result = await QuoteAtPar(bond, cutoff, opening.OriginalFace, observations, knownAt);
        result.ModelVersion.Should().Be("v4");
        result.MarketValue.Should().Be(expected, "currency display precision must never round the holding");
        var input = result.Inputs.Should().ContainSingle(item => item.Kind == "OpeningPrincipal").Which;
        input.Should().Be(new SecurityValuationInputDto(opening.Input.Kind, opening.Input.Key, bond.SecurityId,
            bond.Version, opening.Input.ContentSha256, cutoff));
        return opening;
    }

    internal static Task<SecurityValuationResult> QuoteAtPar(SecurityDetailDto bond, DateTimeOffset cutoff, decimal quantity,
        ISecurityFactorObservationStore? observations = null, DateTimeOffset? known = null, string? quoteCurrency = null)
    {
        var knownAt = known ?? cutoff.AddHours(15);
        var pricing = Pricing(bond, new SecurityPriceGoldenCopyDto(bond.SecurityId, 100m, SecurityPriceKind.MarketGoldenCopy,
            "DESK", cutoff, false, 0, [], SecurityPriceUnit.PercentOfPar, cutoff, cutoff, knownAt, Guid.NewGuid())
        {
            QuoteCurrency = quoteCurrency
        });
        return new QuotedPriceValuationModel(pricing, observations).ValueAsync(
            new SecurityValuationRequest(bond.SecurityId, cutoff, knownAt, Quantity: quantity), bond, CancellationToken.None);
    }
}
