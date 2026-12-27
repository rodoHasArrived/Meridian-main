using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.TestHost;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    /// <summary>
    /// A drawn delayed-draw loan is an account liability; one with a draw still to come is refused,
    /// because future proceeds are not a payment and would understate the funding need.
    /// </summary>
    [Fact]
    public async Task Scenario_DelayedDrawBorrower_ProjectsDebtServiceOnlyOnceDrawn()
    {
        using var fixture = await BondEndpointFixture.CreateAsync();
        await using var app = await CreateAppAsync(fixture.Configure, currentUserPermissions: UserPermission.ViewLedgerReports,
            currentUserTenantId: fixture.Scope.TenantId, currentUserCompanyId: fixture.Scope.CompanyId, mapLedgerApi: true);
        using var client = app.GetTestClient();
        var date = fixture.Date;
        var start = date.AddYears(-1);
        // 100,000 committed for three years at 6% annual 30/360, 60,000 drawn at the start; the commitment ended before the analysis date.
        var drawn = new FinancialArrangementDefinition(FinancialArrangementTemplates.FixedRateDelayedDrawLoan, "Synthetic delayed draw",
            "USD", start, date.AddYears(2), 100_000m, 12, DayCountConvention.Thirty360, ArrangementRateUnit.Percent,
            new(ArrangementRepaymentKind.Bullet), FixedRate: 6m,
            Fees: [new("undrawn", ArrangementFeeKind.Commitment, ArrangementFeeBasis.AnnualRateOnUndrawnCommitment, 1m)],
            Perspective: ArrangementPerspective.Borrower)
        { DelayedDraw = new(start.AddMonths(6), [new(start, 60_000m)]) };
        AssetLiabilityAnalysisRequest Request(string run, FinancialArrangementDefinition definition)
            => new(fixture.Context, null, [new("USD", 10_000m, "synthetic settled statement")],
                new AlmLiabilityDiscountDto(FlatAnnualEffectiveRate: 0m, Currency: "USD", AssumptionLabel: "Synthetic zero-rate comparison"),
                definition.MaturityDate, AlmBucketFrequency.Annual)
            { RunId = run, ArrangementDefinition = definition };
        var path = fixture.Route + "/asset-liability";

        using var response = await client.PostAsJsonAsync(path, Request("delayed-draw", drawn), BondWorkflowEndpointsTests.Transport);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var result = (await response.Content.ReadFromJsonAsync<AssetLiabilityAnalysisResult>(BondWorkflowEndpointsTests.Transport))!;
        // On the analysis date: 60,000 × 6% interest and the 40,000 × 1% × ½ fee for the first year; then two coupons and principal.
        result.ArrangementLiability!.Profile.Flows.Select(f => (f.PaymentDate, f.Category, f.Amount)).Should().Equal(
            (date, "Interest", (decimal?)3_600m),
            (date, "Fee", (decimal?)200m),
            (date.AddYears(1), "Interest", (decimal?)3_600m),
            (date.AddYears(2), "Interest", (decimal?)3_600m),
            (date.AddYears(2), "Principal", (decimal?)60_000m));

        // The same loan with 20,000 cancelled after three months, repaid in two equal amounts after one interest-only year.
        // Fee: 40,000 × 1% × ¼ + 20,000 × 1% × ¼ = 150. Interest falls to 30,000 × 6% in the last year.
        var termOut = drawn with
        {
            Repayment = new(ArrangementRepaymentKind.InterestOnlyThenEqualPrincipal, 1),
            DelayedDraw = drawn.DelayedDraw! with { Reductions = [new(start.AddMonths(3), 20_000m, "Synthetic cancellation")] }
        };
        using var amortizing = await client.PostAsJsonAsync(path, Request("term-out", termOut), BondWorkflowEndpointsTests.Transport);
        amortizing.StatusCode.Should().Be(HttpStatusCode.OK, await amortizing.Content.ReadAsStringAsync());
        (await amortizing.Content.ReadFromJsonAsync<AssetLiabilityAnalysisResult>(BondWorkflowEndpointsTests.Transport))!
            .ArrangementLiability!.Profile.Flows.Select(f => (f.PaymentDate, f.Category, f.Amount)).Should().Equal(
                (date, "Interest", (decimal?)3_600m),
                (date, "Fee", (decimal?)150m),
                (date.AddYears(1), "Interest", (decimal?)3_600m),
                (date.AddYears(1), "Principal", (decimal?)30_000m),
                (date.AddYears(2), "Interest", (decimal?)1_800m),
                (date.AddYears(2), "Principal", (decimal?)30_000m));

        var pending = drawn with { DelayedDraw = new(date.AddMonths(6), [new(start, 60_000m), new(date.AddMonths(3), 40_000m)]) };
        using var refused = await client.PostAsJsonAsync(path, Request("pending-draw", pending), BondWorkflowEndpointsTests.Transport);
        refused.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("Borrower receipts");
    }
}
