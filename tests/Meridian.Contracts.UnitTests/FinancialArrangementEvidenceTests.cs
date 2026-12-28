using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Xunit;

namespace Meridian.Contracts.UnitTests;

/// <summary>
/// Portable arrangement evidence must reproduce the whole hypothetical arrangement, including fees,
/// without substituting today's calendars or curves. Monetary expectations are hand-calculated.
/// </summary>
public sealed class FinancialArrangementEvidenceTests
{
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly DateOnly YearOne = new(2027, 1, 1);
    private static readonly DateOnly YearTwo = new(2028, 1, 1);
    private static readonly DateTimeOffset Cutoff = new(2026, 1, 1, 23, 59, 59, TimeSpan.Zero);
    private static readonly Guid CurveId = Guid.Parse("b080ac2d-c15a-4f02-aee4-50eca59babbb");
    private static readonly Guid CurveVersionId = Guid.Parse("5cf281e6-8f91-493c-ac8d-7e74556bc2e6");

    [Fact]
    public void FundingStudy_ReplaysPinnedFloatingServiceOnAHostWithoutCurves()
    {
        var floating = FloatingRequest();
        var ladder = new FinancialArrangementObligationLadderRequest(
            [floating.Definition with { Perspective = ArrangementPerspective.Borrower }], Start, Cutoff,
            RateScenario: StructuredCashFlowScenario.Up100, CurvePins: floating.CurvePins);
        var study = new ArrangementStudyRequest(Ladder: ladder, Funding: [new("USD", Start, "1500")]);
        var package = FinancialArrangementEvidence.ExportStudy(study, curves: [Curve()]);
        var replay = FinancialArrangementEvidence.ReplayStudy(package);
        replay.Should().Be(package);
        using var parsed = JsonDocument.Parse(replay);
        var usd = parsed.RootElement.GetProperty("content").GetProperty("coverage").GetProperty("currencies")[0];
        // 6% x 90/360 paid from opening, then 6% x 91/360 plus principal.
        decimal.Parse(usd.GetProperty("additionalOpeningCash").GetString()!, CultureInfo.InvariantCulture).Should().Be(101516.66666667m);
        var wrongIndex = Curve() with { Definition = Curve().Definition with { IndexName = "OTHER-INDEX" } };
        Assert.Throws<ArgumentException>(() => FinancialArrangementEvidence.ExportStudy(study, curves: [wrongIndex]));
        Assert.Throws<ArgumentException>(() => FinancialArrangementEvidence.ExportStudy(study));
    }

    [Fact]
    public void FundingStudy_UsesRetainedHolidayAndKeepsCurrenciesAndFundingDatesSeparate()
    {
        var usd = Bullet() with
        {
            Perspective = ArrangementPerspective.Borrower,
            Fees = null,
            Conventions = new("Following", false, ["SYNTHETIC"], null, null, null, null, null, null, null, null, null)
        };
        var calendars = new StaticBusinessDayCalendarSource([new HolidayBusinessDayCalendar("SYNTHETIC", 1, [YearOne])]);
        var study = new ArrangementStudyRequest(Ladder: new([usd, usd with { Currency = "EUR" }], Start),
            Funding: [new("USD", Start, "0"), new("USD", YearOne.AddDays(3), "112000"), new("EUR", Start, "0")]);
        var limited = new StaticBusinessDayCalendarSource([new HolidayBusinessDayCalendar("SYNTHETIC", 1, [YearOne],
            coverage: new CalendarCoverage(Start, YearOne))]);
        var provisional = FinancialArrangementObligations.Ladder(study.Ladder!, limited);
        FinancialArrangementCoverage.Analyze(provisional, study.Funding).Diagnostics.Should().Contain(d => d.Code == "CalendarCoverageExceeded");
        Assert.Throws<ArgumentException>(() => FinancialArrangementEvidence.ExportStudy(study, limited));
        var saved = FinancialArrangementEvidence.ExportStudy(study, calendars);
        var replay = FinancialArrangementEvidence.ReplayStudy(saved);
        using var parsed = JsonDocument.Parse(replay);
        var rows = parsed.RootElement.GetProperty("content").GetProperty("coverage").GetProperty("currencies");
        rows[0].GetProperty("firstShortfall").GetString().Should().Be("2027-01-04");
        rows[1].GetProperty("firstShortfall").ValueKind.Should().Be(JsonValueKind.Null);
        Assert.Throws<ArgumentException>(() => FinancialArrangementEvidence.ExportStudy(study));
    }

    [Fact]
    public async Task Replay_FeeBearingAmortizingLoanReopenedFromFile_PreservesEveryComponentAndPrincipal()
    {
        var definition = Bullet() with
        {
            TemplateId = FinancialArrangementTemplates.FixedRateAmortizingLoan,
            MaturityDate = new DateOnly(2031, 1, 1),
            Repayment = new(ArrangementRepaymentKind.EqualPrincipal)
        };
        var request = new FinancialArrangementPreviewRequest(definition, Start, Cutoff);
        var preview = FinancialArrangementBuilder.Preview(request);
        var path = Path.Combine(Path.GetTempPath(), "meridian-arrangement-evidence-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var package = FinancialArrangementEvidence.Export(request, preview);
            await File.WriteAllTextAsync(path, package);

            var replay = FinancialArrangementEvidence.Replay(await File.ReadAllTextAsync(path));

            replay.Verified.Should().BeTrue();
            replay.Diagnostics.Should().NotContain(d => d.Severity == ArrangementDiagnosticSeverity.Error || d.Severity == ArrangementDiagnosticSeverity.Unsupported);
            replay.Packet!.Request.Definition.Should().BeEquivalentTo(definition);
            replay.Packet.Request.AsOfDate.Should().Be(Start);
            replay.Packet.Request.KnowledgeCutoff.Should().Be(Cutoff);
            // 6% of opening balances 100k, 80k, 60k, 40k, 20k; five repayments of 20k.
            replay.Replay!.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Interest)
                .Select(l => l.Amount).Should().Equal(6_000m, 4_800m, 3_600m, 2_400m, 1_200m);
            replay.Replay.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Principal)
                .Select(l => l.Amount).Should().Equal(20_000m, 20_000m, 20_000m, 20_000m, 20_000m);
            replay.Replay.Totals!.Interest.Should().Be(18_000m);
            replay.Replay.Totals.Principal.Should().Be(100_000m);
            replay.Replay.Totals.Fees.Should().Be(750m);
            replay.Replay.Totals.TotalPayments.Should().Be(118_750m);
            replay.Replay.Totals.FinalBalance.Should().Be(0m);
            replay.Replay.IsHypothetical.Should().BeTrue();
            replay.Replay.IsPostable.Should().BeFalse();
            replay.Replay.GrantsTransactionAuthority.Should().BeFalse();
            FinancialArrangementEvidence.Export(replay.Packet.Request, replay.Replay, replay.Packet.CalculationCulture).Should().Be(package,
                "the complete retained request and result reproduce the same portable evidence bytes");
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public void Replay_RateAmendmentAndCallRight_PreservesOriginalTermsWithoutAssumingExercise()
    {
        var original = Bullet() with { FixedRate = 5m, Calls = [new(YearOne, 100.5m)] };
        var originalRequest = new FinancialArrangementPreviewRequest(original);
        var originalPackage = FinancialArrangementEvidence.Export(originalRequest, FinancialArrangementBuilder.Preview(originalRequest));
        var amendment = FinancialArrangementAnalysis.PreviewAmendment(new(original, new(YearOne, "Synthetic rate revision", NewRate: 6m)));
        amendment.HistoryPreserved.Should().BeTrue();
        var amendedRequest = new FinancialArrangementPreviewRequest(amendment.Amended!.Definition);

        var revised = FinancialArrangementEvidence.Replay(FinancialArrangementEvidence.Export(amendedRequest, amendment.Amended));
        var retainedOriginal = FinancialArrangementEvidence.Replay(originalPackage);

        revised.Verified.Should().BeTrue();
        retainedOriginal.Verified.Should().BeTrue();
        // Original: 5,000 + 5,000 + 100,000 + 750. Revised second coupon: 6,000.
        retainedOriginal.Replay!.Totals!.TotalPayments.Should().Be(110_750m);
        revised.Replay!.Totals!.TotalPayments.Should().Be(111_750m);
        revised.Replay.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Interest)
            .Select(l => l.Amount).Should().Equal(5_000m, 6_000m);
        revised.Replay.CashFlows.Single(l => l.Component == ArrangementCashFlowComponent.Principal)
            .Date.Should().Be(YearTwo, "the retained call right is not an exercised redemption");
        retainedOriginal.Packet!.Request.Definition.RateRevisions.Should().BeNull();
        revised.Packet!.Request.Definition.RateRevisions.Should().ContainSingle(r => r.EffectiveDate == YearOne && r.Rate == 6m);
        revised.Packet.Request.Definition.Calls.Should().ContainSingle(c => c.FirstCallDate == YearOne && c.CleanPricePercentOfPar == 100.5m);
        retainedOriginal.Packet.ContentHash.Should().NotBe(revised.Packet.ContentHash);
    }

    [Fact]
    public void Replay_DeclaredCalendarIsUnavailableNow_RetainsPaymentDatesAndFeeObligations()
    {
        var definition = Bullet() with
        {
            Conventions = new("Following", false, ["SYNTHETIC"], null, null, null, null, null, null, null, null, null),
            Fees = [new("periodic", ArrangementFeeKind.PeriodicFixed, ArrangementFeeBasis.FixedAmount, 25m)]
        };
        var calendars = new StaticBusinessDayCalendarSource([new HolidayBusinessDayCalendar("SYNTHETIC", 1, [YearOne])]);
        var request = new FinancialArrangementPreviewRequest(definition);
        var package = FinancialArrangementEvidence.Export(request, FinancialArrangementBuilder.Preview(request, calendars));
        FinancialArrangementBuilder.Preview(request).IsCalculated.Should().BeFalse("the declared calendar is unavailable without retained evidence");

        var replay = FinancialArrangementEvidence.Replay(package);

        replay.Verified.Should().BeTrue();
        // Friday 2027-01-01 is the declared holiday; 2028-01-01 is Saturday.
        replay.Replay!.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Interest)
            .Select(l => (l.Date, l.Amount)).Should().Equal((new DateOnly(2027, 1, 4), 6_000m), (new DateOnly(2028, 1, 3), 6_000m));
        replay.Replay.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Fee)
            .Select(l => (l.Date, l.Amount)).Should().Equal((new DateOnly(2027, 1, 4), 25m), (new DateOnly(2028, 1, 3), 25m));
        replay.Replay.Totals!.TotalPayments.Should().Be(112_050m);
        replay.Replay.EngineResult!.Evidence.Calendars.Should().ContainSingle(c => c.CalendarId == "SYNTHETIC");
    }
    [Fact]
    public void Replay_PinnedForwardCurveAndScenario_ReproducesOriginalProjectedInterestWithoutProviders()
    {
        var request = FloatingRequest() with { RateScenario = StructuredCashFlowScenario.Up100 };
        var package = FinancialArrangementEvidence.Export(request, FinancialArrangementBuilder.Preview(request, curves: [Curve()]));
        FinancialArrangementBuilder.Preview(request).IsCalculated.Should().BeFalse("the future resets need the retained forward curve");

        var replay = FinancialArrangementEvidence.Replay(package);

        replay.Verified.Should().BeTrue();
        // 4% reference + 1% spread + 1% scenario = 6%; 100,000 × 6% × 90/360 and 91/360.
        replay.Replay!.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Interest)
            .Select(l => l.Amount).Should().Equal(1_500m, 1_516.66666667m);
        replay.Replay.Totals!.TotalPayments.Should().Be(103_016.66666667m);
        replay.Packet!.Request.CurvePins.Should().ContainSingle(p => p.CurveVersionId == CurveVersionId);
        replay.Replay.EngineResult!.Evidence.Curves.Should().ContainSingle(c => c.Version.CurveVersionId == CurveVersionId);
        replay.Replay.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Interest)
            .Should().OnlyContain(l => l.RateBasis == "ForwardCurve:SYNTH-SOFR:Up100");
    }

    [Fact]
    public void Export_FractionalPrincipalBeyondJavaScriptIntegerPrecision_RetainsDecimalStringsExactly()
    {
        var definition = Bullet() with
        {
            Principal = 9_007_199_254_740_993.12345678m,
            FixedRate = 0m,
            MaturityDate = YearOne,
            Fees = [new("fractional", ArrangementFeeKind.Upfront, ArrangementFeeBasis.FixedAmount, .00000001m)]
        };
        var request = new FinancialArrangementPreviewRequest(definition);

        var package = FinancialArrangementEvidence.Export(request, FinancialArrangementBuilder.Preview(request));
        using var document = JsonDocument.Parse(package);
        var principal = document.RootElement.GetProperty("request").GetProperty("definition").GetProperty("principal");

        principal.ValueKind.Should().Be(JsonValueKind.String);
        principal.GetString().Should().Be("9007199254740993.12345678");
        var replay = FinancialArrangementEvidence.Replay(package);
        replay.Verified.Should().BeTrue();
        replay.Replay!.Totals!.Principal.Should().Be(9_007_199_254_740_993.12345678m);
        replay.Replay.Totals.TotalPayments.Should().Be(9_007_199_254_740_993.12345679m);
        replay.Replay.Totals.Interest.Should().Be(0m);
    }

    [Theory]
    [InlineData("de-DE")]
    [InlineData("th-TH")]
    public void Replay_ExplicitRepaymentsAndBalloonUnderAnotherCulture_PreservesEconomicsAndEvidence(string replayCulture)
    {
        var previousCulture = CultureInfo.CurrentCulture;
        var previousUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            var definition = Bullet() with
            {
                TemplateId = FinancialArrangementTemplates.FixedRateAmortizingLoan,
                Repayment = new(ArrangementRepaymentKind.ExplicitSchedule,
                    Schedule: [new(YearOne, 40_000m)])
            };
            var request = new FinancialArrangementPreviewRequest(definition);
            var package = FinancialArrangementEvidence.Export(request, FinancialArrangementBuilder.Preview(request));

            var callerCulture = CultureInfo.GetCultureInfo(replayCulture);
            CultureInfo.CurrentCulture = callerCulture;
            CultureInfo.CurrentUICulture = callerCulture;
            var replay = FinancialArrangementEvidence.Replay(package);

            replay.Verified.Should().BeTrue("localized display formatting must not change portable financial evidence");
            replay.Packet!.CalculationCulture.Should().Be("en-US");
            CultureInfo.CurrentCulture.Should().BeSameAs(callerCulture);
            CultureInfo.CurrentUICulture.Should().BeSameAs(callerCulture);
            // 6% on 100,000 then 60,000; the unscheduled 60,000 is a maturity balloon.
            replay.Replay!.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Interest)
                .Select(l => l.Amount).Should().Equal(6_000m, 3_600m);
            replay.Replay.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Principal)
                .Select(l => l.Amount).Should().Equal(40_000m, 60_000m);
            replay.Replay.Totals!.Interest.Should().Be(9_600m);
            replay.Replay.Totals.TotalPayments.Should().Be(110_350m);
            replay.Replay.Totals.FinalBalance.Should().Be(0m);
            replay.Replay.Diagnostics.Should().Contain(d => d.Code == "BalloonAtMaturity");
            FinancialArrangementEvidence.Export(replay.Packet.Request, replay.Replay, replay.Packet.CalculationCulture).Should().Be(package);
            CultureInfo.CurrentCulture.Should().BeSameAs(callerCulture);

            // Recompute the content digest after changing the total: digest consistency alone is
            // insufficient. The retained request must still reproduce every financial amount.
            var altered = JsonNode.Parse(package)!.AsObject();
            altered["preview"]!["totals"]!["totalPayments"] = "1";
            altered.Remove("contentHash");
            var contentHash = Sha256Digest.Compute(Encoding.UTF8.GetBytes(altered.ToJsonString()));
            altered["contentHash"] = contentHash;
            var refused = FinancialArrangementEvidence.Replay(altered.ToJsonString());
            refused.Verified.Should().BeFalse();
            refused.Diagnostics.Should().Contain(d => d.Code == "EvidenceReplayMismatch");
            CultureInfo.CurrentCulture.Should().BeSameAs(callerCulture);
            CultureInfo.CurrentUICulture.Should().BeSameAs(callerCulture);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    [Fact]
    public void Replay_OriginallyCalculatedWithThaiCalendar_RetainsSourceIdentifiersOnEnglishHost()
    {
        var previousCulture = CultureInfo.CurrentCulture;
        var previousUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("th-TH");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("th-TH");
            var request = new FinancialArrangementPreviewRequest(Bullet() with
            {
                RateRevisions = [new(YearOne, 6.25m, "Synthetic rate step")]
            });
            var original = FinancialArrangementBuilder.Preview(request);
            var package = FinancialArrangementEvidence.Export(request, original);
            var callerCulture = CultureInfo.GetCultureInfo("en-US");
            CultureInfo.CurrentCulture = callerCulture;
            CultureInfo.CurrentUICulture = callerCulture;

            var replay = FinancialArrangementEvidence.Replay(package);

            replay.Verified.Should().BeTrue();
            replay.Packet!.CalculationCulture.Should().Be("th-TH");
            replay.Replay!.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Interest)
                .Select(l => l.Amount).Should().Equal(6_000m, 6_250m);
            replay.Replay.Totals!.TotalPayments.Should().Be(113_000m);
            replay.Replay.EngineResult!.Events.Select(e => e.EventId)
                .Should().Equal(original.EngineResult!.Events.Select(e => e.EventId), "existing source event identities must not be regenerated under another calendar");
            replay.Replay.CashFlows.Select(l => l.RateBasis).Should().Equal(original.CashFlows.Select(l => l.RateBasis));
            FinancialArrangementEvidence.Export(replay.Packet.Request, replay.Replay, replay.Packet.CalculationCulture).Should().Be(package);
            CultureInfo.CurrentCulture.Should().BeSameAs(callerCulture);
            CultureInfo.CurrentUICulture.Should().BeSameAs(callerCulture);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    [Fact]
    public void Export_MissingFloatingEvidence_RefusesAnIncompleteCalculation()
    {
        var request = FloatingRequest() with { CurvePins = null };
        var preview = FinancialArrangementBuilder.Preview(request);
        preview.IsCalculated.Should().BeFalse();

        var export = () => FinancialArrangementEvidence.Export(request, preview);

        export.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(ArrangementPerspective.Lender)]
    [InlineData(ArrangementPerspective.Borrower)]
    public void Export_NegativeFixedCoupon_RefusesAbsoluteValuePaymentTotals(ArrangementPerspective perspective)
    {
        var request = new FinancialArrangementPreviewRequest(Bullet() with { FixedRate = -1m, Perspective = perspective });
        var preview = FinancialArrangementBuilder.Preview(request);
        // Each annual interest accrual is 100,000 × -1% = -1,000 before perspective signs.
        preview.EngineResult!.Events.Where(e => e.CashInterest != 0).Select(e => e.CashInterest)
            .Should().Equal(-1_000m, -1_000m);

        var export = () => FinancialArrangementEvidence.Export(request, preview);

        export.Should().Throw<ArgumentException>("reproducing the current absolute-value totals would not establish supported negative-interest economics");
    }

    [Fact]
    public void Export_NegativeInterestAfterRateRevision_RefusesMisleadingPaymentTotals()
    {
        var request = new FinancialArrangementPreviewRequest(Bullet() with
        {
            RateRevisions = [new(YearOne, -1m, "Synthetic signed-rate revision")]
        });
        var preview = FinancialArrangementBuilder.Preview(request);
        preview.EngineResult!.Events.Where(e => e.CashInterest != 0).Select(e => e.CashInterest)
            .Should().Equal(6_000m, -1_000m);

        var export = () => FinancialArrangementEvidence.Export(request, preview);

        export.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Export_PositiveReferenceWithNegativeAllInScenario_RefusesUnsupportedSignedInterest()
    {
        var initial = FloatingRequest();
        var request = initial with
        {
            Definition = initial.Definition with { Floating = new("SYNTH-SOFR", .25m) },
            RateScenario = StructuredCashFlowScenario.Down100
        };
        var preview = FinancialArrangementBuilder.Preview(request, curves: [Curve(.005m)]);
        // Positive 0.5% reference + 0.25% spread - 1% scenario = -0.25% all-in.
        // 100,000 × -0.25% × 90/360 and 91/360: -62.50 and -63.19444444.
        preview.EngineResult!.Events.Where(e => e.CashInterest != 0).Select(e => e.CashInterest)
            .Should().Equal(-62.50m, -63.19444444m);

        var export = () => FinancialArrangementEvidence.Export(request, preview);

        export.Should().Throw<ArgumentException>("checking only the entered spread would miss a negative rate created by the projected scenario");
    }

    [Theory]
    [InlineData("fee")]
    [InlineData("total")]
    [InlineData("request")]
    public void Export_ValidEngineResultWithMismatchedArrangementEvidence_RefusesIt(string changed)
    {
        var request = new FinancialArrangementPreviewRequest(Bullet());
        var preview = FinancialArrangementBuilder.Preview(request);
        if (changed == "fee")
            preview = preview with { CashFlows = preview.CashFlows.Select(l => l.Component == ArrangementCashFlowComponent.Fee ? l with { Amount = 751m } : l).ToArray() };
        else if (changed == "total")
            preview = preview with { Totals = preview.Totals! with { TotalPayments = 1m } };
        else
            request = request with { Definition = request.Definition with { FixedRate = 7m } };

        var export = () => FinancialArrangementEvidence.Export(request, preview);

        export.Should().Throw<ArgumentException>("valid engine cash alone does not establish complete arrangement evidence");
    }

    [Theory]
    [InlineData("fee")]
    [InlineData("total")]
    [InlineData("definition")]
    [InlineData("authority")]
    [InlineData("hypothetical")]
    public void Replay_ChangedEconomicEvidenceOrAuthorityClaim_RefusesTrustedOutput(string changed)
    {
        var node = JsonNode.Parse(Package())!;
        var preview = node["preview"]!;
        switch (changed)
        {
            case "fee":
                preview["cashFlows"]!.AsArray().Single(l => l!["component"]!.GetValue<string>() == "Fee")!["amount"] = "751";
                break;
            case "total":
                preview["totals"]!["totalPayments"] = "1";
                break;
            case "definition":
                node["request"]!["definition"]!["fixedRate"] = "7";
                break;
            case "authority":
                preview["grantsTransactionAuthority"] = true;
                break;
            default:
                preview["isHypothetical"] = false;
                break;
        }

        AssertRefused(node.ToJsonString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("{}")]
    public void Replay_MalformedOrIncompletePackage_ReturnsTypedRefusal(string? package)
        => AssertRefused(package!);

    [Theory]
    [InlineData("schema")]
    [InlineData("method")]
    [InlineData("property")]
    [InlineData("missing")]
    public void Replay_UnsupportedVersionOrShape_RefusesSilentReinterpretation(string changed)
    {
        var node = JsonNode.Parse(Package())!.AsObject();
        switch (changed)
        {
            case "schema":
                node["schemaVersion"] = 999;
                break;
            case "method":
                node["builderVersion"] = "unrecognized-financial-method";
                break;
            case "property":
                node["request"]!["definition"]!["unmodeledGuarantee"] = true;
                break;
            default:
                node.Remove("request");
                break;
        }
        AssertRefused(node.ToJsonString());
    }

    [Fact]
    public void Replay_DuplicateNestedRateWithDifferentCasing_RefusesAmbiguousContract()
    {
        var package = Package();
        using var document = JsonDocument.Parse(package);
        var definition = document.RootElement.GetProperty("request").GetProperty("definition").GetRawText();
        var duplicated = "{\"FixedRate\":\"7\"," + definition[1..];

        AssertRefused(package.Replace(definition, duplicated, StringComparison.Ordinal));
    }

    private static void AssertRefused(string package)
    {
        var replay = FinancialArrangementEvidence.Replay(package);
        replay.Verified.Should().BeFalse();
        replay.Packet.Should().BeNull();
        replay.Replay.Should().BeNull();
        replay.Diagnostics.Should().Contain(d => d.Severity == ArrangementDiagnosticSeverity.Error || d.Severity == ArrangementDiagnosticSeverity.Unsupported);
    }

    private static string Package()
    {
        var request = new FinancialArrangementPreviewRequest(Bullet());
        return FinancialArrangementEvidence.Export(request, FinancialArrangementBuilder.Preview(request));
    }

    private static FinancialArrangementDefinition Bullet() => new(
        FinancialArrangementTemplates.FixedRateBullet, "Synthetic retained arrangement", "USD", Start, YearTwo,
        100_000m, 12, DayCountConvention.Thirty360, ArrangementRateUnit.Percent,
        new(ArrangementRepaymentKind.Bullet), FixedRate: 6m,
        Fees: [new("origination", ArrangementFeeKind.Upfront, ArrangementFeeBasis.FixedAmount, 750m)]);

    private static FinancialArrangementPreviewRequest FloatingRequest() => new(new(
        FinancialArrangementTemplates.FloatingRateLoan, "Synthetic retained floater", "USD", Start, new DateOnly(2026, 7, 1),
        100_000m, 3, DayCountConvention.Actual360, ArrangementRateUnit.Percent,
        new(ArrangementRepaymentKind.Bullet), Floating: new("SYNTH-SOFR", 1m)),
        Start, Cutoff, CurvePins: [new("SYNTH-SOFR", CurveId, CurveVersionId)]);

    private static CashFlowCurveSnapshot Curve(decimal annualFraction = .04m)
    {
        SecurityCurvePointDto[] points = [new(new DateOnly(2026, 12, 31), annualFraction)];
        var recorded = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var definition = new SecurityCurveDefinitionDto(CurveId, "SYNTH-SOFR", SecurityCurveKind.Forward, "USD", "SYNTH-SOFR",
            null, "Actual360", SecurityCurveInterpolation.Linear, "synthetic", null, "test", recorded);
        var version = new SecurityCurveVersionDto(CurveVersionId, CurveId, "SYNTH-SOFR", 1, Start, recorded, recorded,
            "synthetic", "test", points, SecurityCurveRules.ContentSha256(Start, points));
        return new(definition, version);
    }
}
