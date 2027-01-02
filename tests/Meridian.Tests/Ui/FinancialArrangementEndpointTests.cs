using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.SecurityMaster;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>
/// The builder endpoints over HTTP: a permissioned, stateless calculation whose JSON carries the
/// same cash flows as the pure builder, and which never touches a curve or other store it was not
/// asked to resolve.
/// </summary>
public sealed class FinancialArrangementEndpointTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Synthetic 2-year 6% annual bullet; 30/360 so each coupon is exactly 6,000.
    private const string BulletJson = """
        {"templateId":"fixed-rate-bullet","name":"Synthetic bullet","currency":"USD",
         "startDate":"2026-01-01","maturityDate":"2028-01-01","principal":100000,"paymentMonths":12,
         "dayCount":"Thirty360","rateUnit":"Percent","fixedRate":6,"repayment":{"kind":"Bullet"},
         "fees":[{"feeId":"origination","kind":"Upfront","basis":"PercentOfOriginalPrincipal","amount":1}]}
        """;

    [Fact]
    public async Task Study_FundedRevisionRetainsCashPathAcrossHostsAndRejectsMissingTerms()
    {
        const string export = "/api/financial-arrangements/study/export";
        const string replay = "/api/financial-arrangements/study/replay";
        var definition = JsonSerializer.Deserialize<FinancialArrangementDefinition>(BulletJson, Json)! with
        {
            Perspective = ArrangementPerspective.Borrower
        };
        var start = definition.StartDate;
        var study = new ArrangementStudyRequest(new(definition, start,
            [new("repricing", start.AddMonths(6), new(start.AddYears(1), "Step down", NewRate: 5m))]),
            Funding: [new("USD", start, "111999.99999999")]);

        string package;
        await using (var app = await CreateApp(UserPermission.ViewDirectLending))
        {
            using var client = app.GetTestClient();
            var response = await client.PostAsJsonAsync(export, study, Json);
            package = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, package);
            var missing = JsonSerializer.SerializeToNode(study, Json)!;
            missing["history"]!["amendments"]![0]!.AsObject().Remove("recordedOn");
            (await client.PostAsJsonAsync(export, missing, Json)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        await using var second = await CreateApp(UserPermission.ViewSecurityMaster);
        using var offline = second.GetTestClient();
        var verified = await offline.PostAsJsonAsync(replay, new { packageJson = package }, Json);
        (await verified.Content.ReadAsStringAsync()).Should().Be(package);
        using var file = JsonDocument.Parse(package);
        var content = file.RootElement.GetProperty("content");
        // 1,000 upfront + 6,000 + 105,000 is one hundred-millionth over opening cash.
        content.GetProperty("coverage").GetProperty("currencies")[0].GetProperty("additionalOpeningCash")
            .GetString().Should().Be("0.00000001");
        content.GetProperty("history").GetProperty("revisionInForce").GetInt32().Should().Be(1);
        var edited = package.Replace("111999.99999999", "112000", StringComparison.Ordinal);
        (await offline.PostAsJsonAsync(replay, new { packageJson = edited }, Json)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await using var denied = await CreateApp((UserPermission)0);
        (await denied.GetTestClient().PostAsJsonAsync(replay, new { packageJson = package }, Json)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Interim_Thirty360HalfYearSeparatesUnpaidInterestFromCashDue()
    {
        const string route = "/api/financial-arrangements/interim";
        var definition = JsonSerializer.Deserialize<FinancialArrangementDefinition>(BulletJson, Json)!;
        var date = new DateOnly(2026, 7, 1);
        var request = new FinancialArrangementPreviewRequest(definition, date);
        await using var app = await CreateApp(UserPermission.ViewDirectLending);
        using var client = app.GetTestClient();
        var result = await client.PostAsJsonAsync(route, new { request, date }, Json);
        result.StatusCode.Should().Be(HttpStatusCode.OK);
        var interim = await result.Content.ReadFromJsonAsync<ArrangementInterimResult>(Json);
        interim!.AccruedCashInterest.Should().Be(3000m);
        interim.CashInterestDue.Should().Be(0m);
        interim.IsPostable.Should().BeFalse();
        (await client.PostAsJsonAsync(route, new { request }, Json)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Coverage_RebuildsBorrowerLadderAndPreservesAnEarlierGapDespiteLaterFunding()
    {
        const string route = "/api/financial-arrangements/coverage";
        var definition = JsonSerializer.Deserialize<FinancialArrangementDefinition>(BulletJson, Json)! with
        {
            Perspective = ArrangementPerspective.Borrower
        };
        var start = definition.StartDate;
        var request = new ArrangementCoverageRequest(new([definition], start, Bucket: ArrangementLadderBucket.Year),
            [new("USD", start, "5000"), new("USD", start.AddYears(2), "110000")]);
        await using var app = await CreateApp(UserPermission.ViewDirectLending);
        using var client = app.GetTestClient();
        var response = await client.PostAsJsonAsync(route, request, Json);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<ArrangementCoverage>(Json);
        result!.IsComplete.Should().BeTrue();
        result.Ladder.IsSettledCash.Should().BeFalse();
        var usd = result.Currencies.Single();
        usd.Days.Select(d => d.Headroom).Should().Equal(4000m, -2000m, 2000m);
        usd.Days[0].Fees.Should().Be(1000m);
        usd.Days[2].Principal.Should().Be(100000m);
        usd.FirstShortfall.Should().Be(start.AddYears(1));
        usd.AdditionalOpeningCash.Should().Be(2000m);

        // Without 110,000 the ending deficit becomes 108,000, an increase of 106,000 over the earlier 2,000.
        usd.Days[2].ExtraCashIfFundingMissed.Should().Be(106000m);
        var missingRate = JsonSerializer.SerializeToNode(request, Json)!;
        missingRate["ladder"]!["arrangements"]![0]!["floating"] = System.Text.Json.Nodes.JsonNode.Parse("""
            {"indexName":"SYNTH","spread":1,"fixings":[{"resetDate":"2026-01-01","source":"synthetic"}]}
            """);
        (await client.PostAsJsonAsync(route, missingRate, Json)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var malformed = JsonSerializer.Serialize(request, Json).Replace("\"fees\":", "\"fee\":", StringComparison.Ordinal);
        var rejected = await client.PostAsync(route, new StringContent(malformed, System.Text.Encoding.UTF8, "application/json"));
        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var invalid = await client.PostAsJsonAsync(route, request with { Funding = [] }, Json);
        (await invalid.Content.ReadFromJsonAsync<ArrangementCoverage>(Json))!.IsComplete.Should().BeFalse();
        await using var denied = await CreateApp((UserPermission)0);
        (await denied.GetTestClient().PostAsJsonAsync(route, request, Json)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Preview_over_http_returns_component_cash_and_hypothetical_flags()
    {
        await using var app = await CreateApp(UserPermission.ViewSecurityMaster);
        using var client = app.GetTestClient();

        var response = await client.PostAsync("/api/financial-arrangements/preview",
            new StringContent($$"""{"definition":{{BulletJson}}}""", System.Text.Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = body.RootElement;
        root.GetProperty("isHypothetical").GetBoolean().Should().BeTrue();
        root.GetProperty("isPostable").GetBoolean().Should().BeFalse();
        root.GetProperty("grantsTransactionAuthority").GetBoolean().Should().BeFalse();
        root.GetProperty("isCalculated").GetBoolean().Should().BeTrue();
        var totals = root.GetProperty("totals");
        totals.GetProperty("interest").GetDecimal().Should().Be(12_000m);
        totals.GetProperty("principal").GetDecimal().Should().Be(100_000m);
        totals.GetProperty("fees").GetDecimal().Should().Be(1_000m);
        totals.GetProperty("totalPayments").GetDecimal().Should().Be(113_000m);
    }

    [Fact]
    public async Task Borrower_compares_a_declining_servicing_charge_with_an_upfront_charge()
    {
        await using var app = await CreateApp(UserPermission.ViewDirectLending);
        using var client = app.GetTestClient();

        var upfront = JsonSerializer.Deserialize<FinancialArrangementDefinition>(BulletJson, Json)! with
        {
            TemplateId = FinancialArrangementTemplates.FixedRateAmortizingLoan,
            MaturityDate = new DateOnly(2031, 1, 1),
            Perspective = ArrangementPerspective.Borrower,
            Repayment = new(ArrangementRepaymentKind.EqualPrincipal)
        };
        var recurring = upfront with
        {
            Fees = [new("servicing", ArrangementFeeKind.AnnualOpeningBalance,
                ArrangementFeeBasis.AnnualRateOnLoanAccrualPeriods, 1m)]
        };

        var response = await client.PostAsJsonAsync("/api/financial-arrangements/preview", new { definition = recurring }, Json);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        result.GetProperty("isCalculated").GetBoolean().Should().BeTrue();
        result.GetProperty("isPostable").GetBoolean().Should().BeFalse();
        result.GetProperty("grantsTransactionAuthority").GetBoolean().Should().BeFalse();
        var feeLines = result.GetProperty("cashFlows").EnumerateArray().Where(x => x.GetProperty("component").GetString() == "Fee").ToArray();
        feeLines.Select(x => x.GetProperty("amount").GetDecimal()).Should().Equal(-1_000m, -800m, -600m, -400m, -200m);
        feeLines[0].GetProperty("feeAccrual").GetProperty("yearFraction").GetDecimal().Should().Be(1m);

        var unsupported = recurring with
        {
            TemplateId = FinancialArrangementTemplates.FixedRateBullet,
            Repayment = new(ArrangementRepaymentKind.Bullet)
        };
        var comparison = await client.PostAsJsonAsync("/api/financial-arrangements/compare",
            new FinancialArrangementComparisonRequest([upfront, recurring, unsupported], DiscountRate: 5m,
                DiscountRateUnit: ArrangementRateUnit.Percent), Json);
        comparison.StatusCode.Should().Be(HttpStatusCode.OK);
        var rows = (await comparison.Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("rows");
        rows[1].GetProperty("feesDelta").GetDecimal().Should().Be(2_000m);
        rows[1].GetProperty("totalPaymentsDelta").GetDecimal().Should().Be(2_000m);
        rows[1].GetProperty("interestDelta").GetDecimal().Should().Be(0m);
        // Independent PV: discount [27,000, 25,600, 24,200, 22,800, 21,400] on days
        // [365, 730, 1096, 1461, 1826] from inception. Effective cost solves PV = 100,000.
        rows[1].GetProperty("presentValue").GetDecimal().Should().BeApproximately(105_356.64405321m, .00000001m);
        rows[1].GetProperty("effectiveAnnualCost").GetDecimal().Should().BeApproximately(.06996223m, .00000001m);
        rows[2].GetProperty("calculated").GetBoolean().Should().BeFalse();
        rows[2].GetProperty("totalPaymentsDelta").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Templates_compare_and_amendment_routes_answer_and_missing_permission_is_forbidden()
    {
        await using (var app = await CreateApp(UserPermission.ViewDirectLending))
        {
            using var client = app.GetTestClient();
            var templates = await client.GetFromJsonAsync<JsonElement>("/api/financial-arrangements/templates", Json);
            templates.GetArrayLength().Should().Be(FinancialArrangementTemplates.All.Count);

            var definition = JsonSerializer.Deserialize<FinancialArrangementDefinition>(BulletJson, Json)!;
            var compare = await client.PostAsJsonAsync("/api/financial-arrangements/compare",
                new FinancialArrangementComparisonRequest([definition, definition with { Name = "6.5%", FixedRate = 6.5m }]), Json);
            compare.StatusCode.Should().Be(HttpStatusCode.OK);
            var comparison = await compare.Content.ReadFromJsonAsync<JsonElement>(Json);
            // 6.5% − 6% on 100,000 for 2 years = 1,000 more interest.
            comparison.GetProperty("rows")[1].GetProperty("interestDelta").GetDecimal().Should().Be(1_000m);
            comparison.GetProperty("isFairValue").GetBoolean().Should().BeFalse();

            var amendment = await client.PostAsJsonAsync("/api/financial-arrangements/amendments/preview",
                new FinancialArrangementAmendmentRequest(definition, new ArrangementAmendment(new DateOnly(2027, 1, 1), "Synthetic repricing", NewRate: 7m)), Json);
            var amended = await amendment.Content.ReadFromJsonAsync<JsonElement>(Json);
            amended.GetProperty("historyPreserved").GetBoolean().Should().BeTrue();
            amended.GetProperty("isApplied").GetBoolean().Should().BeFalse();

            (await client.PostAsJsonAsync("/api/financial-arrangements/preview", new { }, Json)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        await using (var app = await CreateApp((UserPermission)0))
        {
            var denied = await app.GetTestClient().GetAsync("/api/financial-arrangements/templates");
            denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task Curve_pins_are_resolved_under_the_as_of_cutoff_and_future_curves_are_refused()
    {
        var curves = Substitute.For<ISecurityCurveStore>();
        var curveId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        curves.GetDefinitionAsync(curveId, Arg.Any<CancellationToken>()).Returns(new SecurityCurveDefinitionDto(curveId, "SYNTH-SOFR",
            SecurityCurveKind.Forward, "USD", "SYNTH-SOFR", null, "ACT/360", SecurityCurveInterpolation.Linear, "synthetic", null, "test", DateTimeOffset.UnixEpoch));
        curves.GetVersionByIdAsync(curveId, versionId, Arg.Any<CancellationToken>()).Returns(new SecurityCurveVersionDto(versionId, curveId, "SYNTH-SOFR", 1,
            new DateOnly(2026, 6, 1), new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero), null, "synthetic", "test",
            [new SecurityCurvePointDto(new DateOnly(2027, 1, 1), .04m)], "hash"));
        var service = new FinancialArrangementWorkbenchService(calendars: null, curveStore: curves);
        var definition = new FinancialArrangementDefinition(FinancialArrangementTemplates.FloatingRateLoan, "Floater", "USD",
            new DateOnly(2026, 1, 1), new DateOnly(2026, 7, 1), 100_000m, 3, DayCountConvention.Actual360, ArrangementRateUnit.Percent,
            new(ArrangementRepaymentKind.Bullet), Floating: new("SYNTH-SOFR", 1m));

        var preview = await service.PreviewAsync(new(definition, CurvePins: [new("SYNTH-SOFR", curveId, versionId)]));

        preview.IsCalculated.Should().BeFalse();
        preview.Diagnostics.Should().Contain(d => d.Code == "CurveOutsideCutoff", "a curve published after the as-of date is a future observation");

        // A curve known on the as-of date projects both resets at 4% + 1% spread = 5% (Actual/360):
        // 2026-01-01→04-01 is 90 days → 1,250; 04-01→07-01 is 91 days → 1,263.88888889 (8 dp).
        var knownId = Guid.NewGuid();
        curves.GetVersionByIdAsync(curveId, knownId, Arg.Any<CancellationToken>()).Returns(new SecurityCurveVersionDto(knownId, curveId, "SYNTH-SOFR", 2,
            new DateOnly(2026, 1, 1), new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), null, "synthetic", "test",
            [new SecurityCurvePointDto(new DateOnly(2026, 12, 31), .04m)], "hash-2"));
        var projected = await service.PreviewAsync(new(definition, CurvePins: [new("SYNTH-SOFR", curveId, knownId)]));

        projected.IsCalculated.Should().BeTrue();
        projected.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Interest).Select(l => l.Amount).Should().Equal(1_250m, 1_263.88888889m);
        projected.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Interest).Should().OnlyContain(l => l.RateBasis == "ForwardCurve:SYNTH-SOFR");
        projected.EngineResult!.Evidence.Curves.Should().ContainSingle(c => c.Version.CurveVersionId == knownId);

        // The +100bp scenario shifts projected resets only: 6% → 1,500 and 1,516.66666667.
        var stressed = await service.PreviewAsync(new(definition, RateScenario: StructuredCashFlowScenario.Up100, CurvePins: [new("SYNTH-SOFR", curveId, knownId)]));
        stressed.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Interest).Select(l => l.Amount).Should().Equal(1_500m, 1_516.66666667m);
    }

    [Fact]
    public async Task Period_comparison_and_obligation_ladder_routes_return_reconciled_hypothetical_reads()
    {
        await using (var app = await CreateApp(UserPermission.ViewSecurityMaster))
        {
            using var client = app.GetTestClient();
            var definition = JsonSerializer.Deserialize<FinancialArrangementDefinition>(BulletJson, Json)!;

            // 6.5% − 6% on 100,000 = 500 more interest on each of the two annual coupon dates; the 1,000 fee is common.
            var periods = await client.PostAsJsonAsync("/api/financial-arrangements/compare/periods",
                new FinancialArrangementComparisonRequest([definition, definition with { Name = "6.5%", FixedRate = 6.5m }]), Json);
            periods.StatusCode.Should().Be(HttpStatusCode.OK);
            var explained = await periods.Content.ReadFromJsonAsync<JsonElement>(Json);
            explained.GetProperty("isComplete").GetBoolean().Should().BeTrue();
            explained.GetProperty("isFairValue").GetBoolean().Should().BeFalse();
            var rows = explained.GetProperty("periods");
            rows.GetArrayLength().Should().Be(3, "start-date fee, 2027 coupon and 2028 coupon plus principal");
            rows[1].GetProperty("deltas")[1].GetProperty("interest").GetDecimal().Should().Be(500m);
            rows[2].GetProperty("cumulativeNetDelta")[1].GetDecimal().Should().Be(1_000m);
            var reconciliation = explained.GetProperty("reconciliations")[0];
            reconciliation.GetProperty("reconciles").GetBoolean().Should().BeTrue();
            reconciliation.GetProperty("totalsPaymentsDelta").GetDecimal().Should().Be(1_000m);

            // Lender as of the start: −100,000 advance + 1,000 fee in January 2026; +6,000 in 2027; +106,000 in 2028. Net 13,000.
            var ladder = await client.PostAsJsonAsync("/api/financial-arrangements/obligation-ladder",
                new FinancialArrangementObligationLadderRequest([definition], new DateOnly(2026, 1, 1), Bucket: ArrangementLadderBucket.Year), Json);
            ladder.StatusCode.Should().Be(HttpStatusCode.OK);
            var laid = await ladder.Content.ReadFromJsonAsync<JsonElement>(Json);
            laid.GetProperty("isComplete").GetBoolean().Should().BeTrue();
            laid.GetProperty("isSettledCash").GetBoolean().Should().BeFalse();
            laid.GetProperty("grantsTransactionAuthority").GetBoolean().Should().BeFalse();
            laid.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("net").GetDecimal()).Should().Equal(-99_000m, 6_000m, 106_000m);
            laid.GetProperty("rows")[0].GetProperty("certainty").GetString().Should().Be("Contractual");
            laid.GetProperty("currencyTotals")[0].GetProperty("net").GetDecimal().Should().Be(13_000m);

            var missing = await client.PostAsJsonAsync("/api/financial-arrangements/obligation-ladder", new { asOfDate = "2026-01-01" }, Json);
            missing.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        await using (var app = await CreateApp((UserPermission)0))
        {
            var denied = await app.GetTestClient().PostAsJsonAsync("/api/financial-arrangements/obligation-ladder",
                new FinancialArrangementObligationLadderRequest([], new DateOnly(2026, 1, 1)), Json);
            denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task Call_scenarios_and_fixing_requirements_are_permissioned_hypothetical_reads()
    {
        // 3-year 6% 30/360 bullet callable from year one at 102: called then, the holder receives
        // 6,000 + 100,000 + 2,000 = 108,000; to maturity 18,000 + 100,000 = 118,000.
        const string callable = """
            {"templateId":"fixed-rate-bullet","name":"Synthetic callable","currency":"USD",
             "startDate":"2026-01-01","maturityDate":"2029-01-01","principal":100000,"paymentMonths":12,
             "dayCount":"Thirty360","rateUnit":"Percent","fixedRate":6,"repayment":{"kind":"Bullet"},
             "calls":[{"firstCallDate":"2027-01-01","cleanPricePercentOfPar":102}]}
            """;
        // Six-month quarterly floater as of 2026-04-01 with the first reset observed at 4% (+1% spread).
        const string floater = """
            {"templateId":"floating-rate-loan","name":"Synthetic floater","currency":"USD",
             "startDate":"2026-01-01","maturityDate":"2026-07-01","principal":100000,"paymentMonths":3,
             "dayCount":"Actual360","rateUnit":"Percent","repayment":{"kind":"Bullet"},
             "floating":{"indexName":"SYNTH-SOFR","spread":1,"fixings":[{"resetDate":"2026-01-01","rate":4,"source":"synthetic-fixing-feed"}]}}
            """;
        await using (var app = await CreateApp(UserPermission.ViewDirectLending))
        {
            using var client = app.GetTestClient();
            var scenarios = await client.PostAsync("/api/financial-arrangements/call-scenarios",
                new StringContent($$"""{"definition":{{callable}},"exerciseDates":["2027-01-01"]}""", System.Text.Encoding.UTF8, "application/json"));
            scenarios.StatusCode.Should().Be(HttpStatusCode.OK);
            using (var body = JsonDocument.Parse(await scenarios.Content.ReadAsStringAsync()))
            {
                var root = body.RootElement;
                root.GetProperty("isOptionValue").GetBoolean().Should().BeFalse();
                root.GetProperty("grantsTransactionAuthority").GetBoolean().Should().BeFalse();
                root.GetProperty("toMaturity").GetProperty("totals").GetProperty("totalPayments").GetDecimal().Should().Be(118_000m);
                var call = root.GetProperty("calls")[0];
                call.GetProperty("exerciseDate").GetString().Should().Be("2027-01-01");
                call.GetProperty("isConfirmedRedemption").GetBoolean().Should().BeFalse();
                call.GetProperty("totals").GetProperty("redemptionPremium").GetDecimal().Should().Be(2_000m);
                call.GetProperty("totals").GetProperty("totalPayments").GetDecimal().Should().Be(108_000m);
                call.GetProperty("cashFlows").EnumerateArray().Should().Contain(l => l.GetProperty("component").GetString() == "RedemptionPremium");
            }

            var fixings = await client.PostAsync("/api/financial-arrangements/fixing-requirements",
                new StringContent($$"""{"definition":{{floater}},"asOfDate":"2026-04-01"}""", System.Text.Encoding.UTF8, "application/json"));
            fixings.StatusCode.Should().Be(HttpStatusCode.OK);
            using (var body = JsonDocument.Parse(await fixings.Content.ReadAsStringAsync()))
            {
                var root = body.RootElement;
                root.GetProperty("complete").GetBoolean().Should().BeFalse();
                var requirements = root.GetProperty("requirements");
                requirements[0].GetProperty("status").GetString().Should().Be("Observed");
                requirements[0].GetProperty("allInRateFraction").GetDecimal().Should().Be(0.05m);
                requirements[1].GetProperty("status").GetString().Should().Be("ForwardCurveRequired");
            }

            (await client.PostAsJsonAsync("/api/financial-arrangements/call-scenarios", new { }, Json)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await client.PostAsJsonAsync("/api/financial-arrangements/fixing-requirements", new { }, Json)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        await using (var app = await CreateApp((UserPermission)0))
        {
            using var client = app.GetTestClient();
            (await client.PostAsync("/api/financial-arrangements/call-scenarios",
                new StringContent($$"""{"definition":{{callable}}}""", System.Text.Encoding.UTF8, "application/json"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await client.PostAsync("/api/financial-arrangements/fixing-requirements",
                new StringContent($$"""{"definition":{{floater}}}""", System.Text.Encoding.UTF8, "application/json"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task Prepayment_scenario_over_http_keeps_the_contractual_case_and_refuses_unpermitted_callers()
    {
        // 100,000 at 6% 30/360, five annual 20,000 repayments, prepayable at a 2% fee. Prepaying 30,000
        // after year one with installments preserved: interest 6,000 + 3,000 + 1,800 + 600 = 11,400,
        // fee 600, total 112,000 against 118,000 to schedule, with the last payment in year four.
        const string loan = """
            {"templateId":"fixed-rate-amortizing-loan","name":"Synthetic prepayable","currency":"USD",
             "startDate":"2026-01-01","maturityDate":"2031-01-01","principal":100000,"paymentMonths":12,
             "dayCount":"Thirty360","rateUnit":"Percent","fixedRate":6,"repayment":{"kind":"EqualPrincipal"},
             "prepayment":{"feeRate":2}}
            """;
        const string scenario = $$"""{"definition":{{loan}},"application":"PreserveInstallments","prepayments":[{"date":"2027-01-01","amount":30000}]}""";
        await using (var app = await CreateApp(UserPermission.ViewDirectLending))
        {
            using var client = app.GetTestClient();
            var response = await client.PostAsync("/api/financial-arrangements/prepayment-scenario",
                new StringContent(scenario, System.Text.Encoding.UTF8, "application/json"));
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = body.RootElement;
            root.GetProperty("isConfirmedPrepayment").GetBoolean().Should().BeFalse();
            root.GetProperty("grantsTransactionAuthority").GetBoolean().Should().BeFalse();
            root.GetProperty("isCalculated").GetBoolean().Should().BeTrue();
            root.GetProperty("contractual").GetProperty("totals").GetProperty("totalPayments").GetDecimal().Should().Be(118_000m);
            var prepaid = root.GetProperty("prepaid").GetProperty("totals");
            prepaid.GetProperty("interest").GetDecimal().Should().Be(11_400m);
            prepaid.GetProperty("fees").GetDecimal().Should().Be(600m);
            prepaid.GetProperty("totalPayments").GetDecimal().Should().Be(112_000m);
            root.GetProperty("prepaidFinalPaymentDate").GetString().Should().Be("2030-01-01");
            root.GetProperty("applied")[0].GetProperty("balanceBefore").GetDecimal().Should().Be(80_000m);

            var unstated = await client.PostAsync("/api/financial-arrangements/prepayment-scenario",
                new StringContent($$"""{"definition":{{loan}},"prepayments":[{"date":"2027-01-01","amount":30000}]}""", System.Text.Encoding.UTF8, "application/json"));
            using (var refused = JsonDocument.Parse(await unstated.Content.ReadAsStringAsync()))
            {
                refused.RootElement.GetProperty("isCalculated").GetBoolean().Should().BeFalse();
                refused.RootElement.GetProperty("diagnostics").EnumerateArray()
                    .Should().Contain(d => d.GetProperty("code").GetString() == "PrepaymentApplicationRequired");
            }
            (await client.PostAsJsonAsync("/api/financial-arrangements/prepayment-scenario", new { }, Json)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        await using (var app = await CreateApp((UserPermission)0))
        {
            using var client = app.GetTestClient();
            (await client.PostAsync("/api/financial-arrangements/prepayment-scenario",
                new StringContent(scenario, System.Text.Encoding.UTF8, "application/json"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task Revision_history_over_http_reconstructs_terms_as_recorded_and_applies_nothing()
    {
        // Synthetic 2-year 5% bullet repriced to 6% from 2027-01-01, recorded 2026-11-30:
        // coupons 5,000 then 6,000; total 111,000. As recorded on 2026-06-30 the original 110,000 applies.
        const string original = """
            {"templateId":"fixed-rate-bullet","name":"Synthetic bullet","currency":"USD",
             "startDate":"2026-01-01","maturityDate":"2028-01-01","principal":100000,"paymentMonths":12,
             "dayCount":"Thirty360","rateUnit":"Percent","fixedRate":5,"repayment":{"kind":"Bullet"}}
            """;
        const string amendments = """
            [{"revisionId":"rev-1","recordedOn":"2026-11-30",
              "amendment":{"effectiveDate":"2027-01-01","reason":"Synthetic repricing","newRate":6}}]
            """;
        static StringContent Body(string json) => new(json, System.Text.Encoding.UTF8, "application/json");
        const string route = "/api/financial-arrangements/revisions/history";

        await using (var app = await CreateApp(UserPermission.ViewSecurityMaster))
        {
            using var client = app.GetTestClient();
            var latest = await client.PostAsync(route, Body($$"""{"original":{{original}},"originalRecordedOn":"2025-12-15","amendments":{{amendments}}}"""));
            latest.StatusCode.Should().Be(HttpStatusCode.OK);
            using (var body = JsonDocument.Parse(await latest.Content.ReadAsStringAsync()))
            {
                var root = body.RootElement;
                root.GetProperty("isComplete").GetBoolean().Should().BeTrue();
                root.GetProperty("isApplied").GetBoolean().Should().BeFalse();
                root.GetProperty("isPostable").GetBoolean().Should().BeFalse();
                root.GetProperty("grantsTransactionAuthority").GetBoolean().Should().BeFalse();
                root.GetProperty("revisionInForce").GetInt32().Should().Be(1);
                root.GetProperty("revisions")[0].GetProperty("totals").GetProperty("totalPayments").GetDecimal().Should().Be(110_000m);
                root.GetProperty("revisions")[1].GetProperty("totals").GetProperty("totalPayments").GetDecimal().Should().Be(111_000m);
                root.GetProperty("governingRevisions").EnumerateArray()
                    .Select(g => (g.GetProperty("date").GetString(), g.GetProperty("component").GetString(), g.GetProperty("revisionId").GetString()))
                    .Should().Equal(("2027-01-01", "Interest", "original"), ("2028-01-01", "Interest", "rev-1"), ("2028-01-01", "Principal", "original"));
            }

            var asRecorded = await client.PostAsync(route,
                Body($$"""{"original":{{original}},"originalRecordedOn":"2025-12-15","amendments":{{amendments}},"asRecordedOn":"2026-06-30"}"""));
            using (var body = JsonDocument.Parse(await asRecorded.Content.ReadAsStringAsync()))
            {
                body.RootElement.GetProperty("revisionInForce").GetInt32().Should().Be(0);
                body.RootElement.GetProperty("termsInForce").GetProperty("totals").GetProperty("totalPayments").GetDecimal().Should().Be(110_000m);
            }

            (await client.PostAsJsonAsync(route, new { }, Json)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        await using (var app = await CreateApp((UserPermission)0))
        {
            using var client = app.GetTestClient();
            (await client.PostAsync(route, Body($$"""{"original":{{original}},"originalRecordedOn":"2025-12-15"}""")))
                .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
    }

    [Theory]
    [InlineData(UserPermission.ViewSecurityMaster)]
    [InlineData(UserPermission.ViewDirectLending)]
    public async Task Repayment_design_round_trips_exact_workstation_forecasts_and_obligations(UserPermission permission)
    {
        const string route = "/api/financial-arrangements/repayment-design";
        await using var app = await CreateApp(permission);
        using var client = app.GetTestClient();
        using var study = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "fixtures", "repayment-design.json")));
        var draft = study.RootElement.GetProperty("draft");
        var expected = study.RootElement.GetProperty("expected");
        var web = await client.PostAsJsonAsync(route, new { draft }, Json);
        web.StatusCode.Should().Be(HttpStatusCode.OK);
        var desktop = await web.Content.ReadFromJsonAsync<RepaymentDesignResponse>(Meridian.Ui.Services.DesktopJsonOptions.Api);
        desktop!.Errors.Should().BeEmpty();
        desktop.TotalPayments.Should().Be(expected.GetProperty("totalPayments").GetString());
        desktop.InterestDelta.Should().Be(expected.GetProperty("interestDelta").GetString());
        desktop.Periods.Should().BeEquivalentTo(expected.GetProperty("periods").Deserialize<RepaymentDesignPeriod[]>(Json),
            options => options.WithStrictOrdering());
        var reopened = await client.PostAsJsonAsync(route, new RepaymentDesignRequest(Packet: desktop.Packet),
            Meridian.Ui.Services.DesktopJsonOptions.Api);
        var replay = await reopened.Content.ReadFromJsonAsync<RepaymentDesignResponse>(Json);
        replay.Should().BeEquivalentTo(desktop);
        var definition = JsonSerializer.Deserialize(desktop.DefinitionJson!, FinancialArrangementJsonContext.Default.FinancialArrangementDefinition);
        var ladder = FinancialArrangementObligations.Ladder(new([definition!], definition!.StartDate));
        ladder.IsComplete.Should().BeTrue();
        ladder.Lines.Where(l => l.Date == definition.MaturityDate).Sum(l => l.CashAmount).Should().Be(-84900);
    }

    [Fact]
    public async Task Repayment_design_rejects_ambiguous_inputs_and_requires_permission()
    {
        const string route = "/api/financial-arrangements/repayment-design";
        await using var denied = await CreateApp((UserPermission)0);
        using var unauthorized = denied.GetTestClient();
        (await unauthorized.PostAsJsonAsync(route, new { packet = "{}" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await using var allowed = await CreateApp(UserPermission.ViewDirectLending);
        using var client = allowed.GetTestClient();
        foreach (var invalid in new[] { """{"packet":"{}", "packet":"{}"}""", """{"draft":{"principal":1000}}""", """{"execute":true}""" })
        {
            using var body = new StringContent(invalid, System.Text.Encoding.UTF8, "application/json");
            (await client.PostAsync(route, body)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
    }

    private static async Task<WebApplication> CreateApp(UserPermission permissions)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IFinancialArrangementWorkbenchService>(new FinancialArrangementWorkbenchService(
            new StaticBusinessDayCalendarSource([])));
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "arrangement.analyst";
            await next();
        });
        app.MapFinancialArrangementEndpoints(Json);
        await app.StartAsync();
        return app;
    }
}
