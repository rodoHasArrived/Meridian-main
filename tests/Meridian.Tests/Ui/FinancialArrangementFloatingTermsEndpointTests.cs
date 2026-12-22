using System.Net;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Contracts.Calendars;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Meridian.Tests.Ui;

/// <summary>
/// Reference-rate floors and dated spread steps over HTTP, posted in the browser's shape (decimals as
/// strings). Expected amounts are worked by hand: one 90-day Actual/360 period on 200,000 pays
/// 50,000 × rate; quarterly 30/360 on 100,000 pays 25,000 × rate per quarter.
/// </summary>
public sealed class FinancialArrangementFloatingTermsEndpointTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task A_reference_rate_floor_is_calculated_over_http_and_reported_by_the_fixing_inventory()
    {
        // Reference 0.25% floored at 0.5% on the reference, plus 3% spread: 3.5% → 50,000 × 0.035 = 1,750.
        const string floater = """
            {"templateId":"floating-rate-loan","name":"Benchmark floor","currency":"USD",
             "startDate":"2026-01-01","maturityDate":"2026-04-01","principal":"200000","paymentMonths":0,
             "dayCount":"Actual360","rateUnit":"Percent","repayment":{"kind":"Bullet"},
             "floating":{"indexName":"SYNTH-SOFR","spread":"3","floor":"0.5","cap":null,"floorCapBasis":"ReferenceRate",
               "fixings":[{"resetDate":"2026-01-01","rate":"0.25","source":"synthetic-fixing-feed"}]}}
            """;
        await using var app = await CreateApp();
        using var client = app.GetTestClient();

        var preview = await client.PostAsync("/api/financial-arrangements/preview", Body($$"""{"definition":{{floater}}}"""));
        preview.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var body = JsonDocument.Parse(await preview.Content.ReadAsStringAsync()))
        {
            var root = body.RootElement;
            root.GetProperty("isCalculated").GetBoolean().Should().BeTrue();
            root.GetProperty("grantsTransactionAuthority").GetBoolean().Should().BeFalse();
            root.GetProperty("totals").GetProperty("interest").GetDecimal().Should().Be(1_750m);
        }

        var fixings = await client.PostAsync("/api/financial-arrangements/fixing-requirements", Body($$"""{"definition":{{floater}}}"""));
        fixings.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var body = JsonDocument.Parse(await fixings.Content.ReadAsStringAsync()))
        {
            var requirement = body.RootElement.GetProperty("requirements")[0];
            requirement.GetProperty("allInRateFraction").GetDecimal().Should().Be(0.035m);
            requirement.GetProperty("boundApplied").GetString().Should().Be("ReferenceFloor");
        }
    }

    [Fact]
    public async Task A_spread_step_posted_as_text_changes_only_the_fixing_rows_from_its_accrual_start()
    {
        // As of 2026-07-01, three quarterly resets observed at 4%; spread 2%, stepping to 2.5% from 2026-07-01.
        const string floater = """
            {"templateId":"floating-rate-loan","name":"Step-up","currency":"USD",
             "startDate":"2026-01-01","maturityDate":"2027-01-01","principal":"100000","paymentMonths":3,
             "dayCount":"Thirty360","rateUnit":"Percent","repayment":{"kind":"Bullet"},
             "floating":{"indexName":"SYNTH-SOFR","spread":"2","floorCapBasis":"AllInRate",
               "fixings":[{"resetDate":"2026-01-01","rate":"4","source":"feed"},{"resetDate":"2026-04-01","rate":"4","source":"feed"},
                          {"resetDate":"2026-07-01","rate":"4","source":"feed"}],
               "spreadSteps":[{"effectiveDate":"2026-07-01","spread":"2.5","reason":"Margin step-up"}]}}
            """;
        await using var app = await CreateApp();
        using var client = app.GetTestClient();

        var fixings = await client.PostAsync("/api/financial-arrangements/fixing-requirements",
            Body($$"""{"definition":{{floater}},"asOfDate":"2026-07-01"}"""));

        fixings.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await fixings.Content.ReadAsStringAsync());
        var rates = body.RootElement.GetProperty("requirements").EnumerateArray()
            .Where(r => r.GetProperty("status").GetString() == "Observed")
            .Select(r => r.GetProperty("allInRateFraction").GetDecimal()).ToArray();
        rates.Should().Equal(0.06m, 0.06m, 0.065m);
    }

    [Fact]
    public async Task Planned_draws_and_a_commitment_fee_posted_as_text_are_calculated_and_missing_commitment_is_refused()
    {
        // 6% annual 30/360 for one year: 100,000 for the first half and 150,000 for the second pays 3,000 + 4,500.
        // A 1% fee accrues on 100,000 undrawn, then on 50,000: 500 + 250.
        const string loan = """
            {"templateId":"fixed-rate-bullet","name":"Delayed draw","currency":"USD",
             "startDate":"2026-01-01","maturityDate":"2027-01-01","principal":"100000","paymentMonths":12,
             "dayCount":"Thirty360","rateUnit":"Percent","repayment":{"kind":"Bullet"},"fixedRate":"6",
             "fees":[{"feeId":"commitment","kind":"Commitment","basis":"AnnualRateOnLoanAccrualPeriods","amount":"1"}],
             "drawdowns":{"commitmentAmount":"200000","availabilityEndDate":"2027-01-01","draws":[{"date":"2026-07-01","amount":"50000"}]}}
            """;
        await using var app = await CreateApp();
        using var client = app.GetTestClient();

        using var preview = await client.PostAsync("/api/financial-arrangements/preview", Body($$"""{"definition":{{loan}}}"""));
        preview.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await preview.Content.ReadAsStringAsync());
        var totals = body.RootElement.GetProperty("totals");
        totals.GetProperty("interest").GetDecimal().Should().Be(7_500m);
        totals.GetProperty("fees").GetDecimal().Should().Be(750m);
        totals.GetProperty("drawdowns").GetDecimal().Should().Be(50_000m);
        totals.GetProperty("totalPayments").GetDecimal().Should().Be(158_250m);

        using var refused = await client.PostAsync("/api/financial-arrangements/preview",
            Body($$"""{"definition":{{loan.Replace("\"commitmentAmount\":\"200000\",", "", StringComparison.Ordinal)}}}"""));
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private static StringContent Body(string json) => new(json, System.Text.Encoding.UTF8, "application/json");

    private static async Task<WebApplication> CreateApp()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IFinancialArrangementWorkbenchService>(new FinancialArrangementWorkbenchService(
            new StaticBusinessDayCalendarSource([])));
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = UserPermission.ViewDirectLending;
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "arrangement.analyst";
            await next();
        });
        app.MapFinancialArrangementEndpoints(Json);
        await app.StartAsync();
        return app;
    }
}
