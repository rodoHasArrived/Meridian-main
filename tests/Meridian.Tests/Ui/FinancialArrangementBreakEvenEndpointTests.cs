using System.Net;
using System.Text;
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
/// The break-even route and payment-in-kind terms over HTTP: both are stateless, permissioned
/// calculations. Expected values are worked by hand in each test.
/// </summary>
public sealed class FinancialArrangementBreakEvenEndpointTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static string Bullet(decimal rate, string fees = "null", string extra = "") => $$"""
        {"templateId":"fixed-rate-bullet","name":"Bullet {{rate}}","currency":"USD",
         "startDate":"2026-01-01","maturityDate":"2028-01-01","principal":100000,"paymentMonths":12,
         "dayCount":"Thirty360","rateUnit":"Percent","fixedRate":{{rate}},"repayment":{"kind":"Bullet"},"fees":{{fees}}{{extra}}}
        """;

    [Fact]
    public async Task Break_even_over_http_solves_the_upfront_fee_and_returns_a_hypothetical_solved_definition()
    {
        // 6% vs 5.5% at a 6% discount rate: 100,000 × 0.5% × (1/1.06 + 1/1.06²) = 916.6963 → 916.70.
        await using var app = await CreateApp(UserPermission.ViewDirectLending);
        using var client = app.GetTestClient();
        var request = $$"""{"baseline":{{Bullet(6m)}},"alternative":{{Bullet(5.5m)}},"term":"UpfrontFee","discountRate":6,"discountRateUnit":"Percent"}""";

        var response = await client.PostAsync("/api/financial-arrangements/break-even", new StringContent(request, Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = body.RootElement;
        root.GetProperty("isSolved").GetBoolean().Should().BeTrue();
        root.GetProperty("isFairValue").GetBoolean().Should().BeFalse();
        root.GetProperty("isHypothetical").GetBoolean().Should().BeTrue();
        root.GetProperty("term").GetString().Should().Be("UpfrontFee");
        root.GetProperty("unit").GetString().Should().Be("USD");
        root.GetProperty("solvedValue").GetString().Should().Be("916.70", "decimals are written as exact strings");
        var fee = root.GetProperty("solvedDefinition").GetProperty("fees")[0];
        fee.GetProperty("feeId").GetString().Should().Be("break-even-upfront-fee");
        fee.GetProperty("basis").GetString().Should().Be("FixedAmount");
    }

    [Fact]
    public async Task Break_even_solved_definition_round_trips_exact_decimals_through_the_preview_route()
    {
        // 9,007,199,254,740,993 is above 2^53, so a JSON number would lose its last digit in a browser.
        // The solved definition must come back as exact text and resubmit to the same definition hash.
        await using var app = await CreateApp(UserPermission.ViewSecurityMaster);
        using var client = app.GetTestClient();
        string Large(decimal rate) => Bullet(rate).Replace("\"principal\":100000", "\"principal\":\"9007199254740993\"", StringComparison.Ordinal);
        var request = $$"""{"baseline":{{Large(6m)}},"alternative":{{Large(5.5m)}},"term":"UpfrontFee","discountRate":6,"discountRateUnit":"Percent"}""";

        var response = await client.PostAsync("/api/financial-arrangements/break-even", new StringContent(request, Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = body.RootElement;
        root.GetProperty("isSolved").GetBoolean().Should().BeTrue();
        var solved = root.GetProperty("solvedDefinition");
        solved.GetProperty("principal").GetString().Should().Be("9007199254740993");
        var hash = root.GetProperty("solvedDefinitionHash").GetString();

        var preview = await client.PostAsync("/api/financial-arrangements/preview",
            new StringContent($$"""{"definition":{{solved.GetRawText()}}}""", Encoding.UTF8, "application/json"));

        preview.StatusCode.Should().Be(HttpStatusCode.OK);
        using var previewBody = JsonDocument.Parse(await preview.Content.ReadAsStringAsync());
        previewBody.RootElement.GetProperty("definitionHash").GetString().Should().Be(hash);
    }

    [Fact]
    public async Task Break_even_without_a_term_is_refused_rather_than_defaulting_to_the_fixed_rate()
    {
        await using var app = await CreateApp(UserPermission.ViewSecurityMaster);
        using var client = app.GetTestClient();
        var request = $$"""{"baseline":{{Bullet(6m)}},"alternative":{{Bullet(5m)}},"discountRate":6,"discountRateUnit":"Percent"}""";

        var response = await client.PostAsync("/api/financial-arrangements/break-even", new StringContent(request, Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Pik_terms_are_accepted_over_http_and_kept_out_of_cash_interest()
    {
        // 50% PIK on 100,000 at 6% for two years: 3,000 cash + 3,000 capitalized, then 3,090 + 3,090; 106,090 repaid.
        await using var app = await CreateApp(UserPermission.ViewSecurityMaster);
        using var client = app.GetTestClient();
        var definition = Bullet(6m, extra: ""","capitalizedInterest":{"capitalizedSharePercent":50}""");

        var response = await client.PostAsync("/api/financial-arrangements/preview",
            new StringContent($$"""{"definition":{{definition}}}""", Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var totals = body.RootElement.GetProperty("totals");
        totals.GetProperty("interest").GetDecimal().Should().Be(6_090m);
        totals.GetProperty("capitalizedInterest").GetDecimal().Should().Be(6_090m);
        totals.GetProperty("principal").GetDecimal().Should().Be(106_090m);
        totals.GetProperty("totalPayments").GetDecimal().Should().Be(112_180m);
    }

    [Fact]
    public async Task Break_even_requires_both_arrangements_and_a_permission()
    {
        await using (var app = await CreateApp(UserPermission.ViewSecurityMaster))
        {
            using var client = app.GetTestClient();
            (await client.PostAsync("/api/financial-arrangements/break-even",
                new StringContent($$"""{"baseline":{{Bullet(6m)}},"term":"FixedRate"}""", Encoding.UTF8, "application/json")))
                .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        await using (var app = await CreateApp((UserPermission)0))
        {
            using var client = app.GetTestClient();
            var request = $$"""{"baseline":{{Bullet(6m)}},"alternative":{{Bullet(5m)}},"term":"FixedRate","discountRate":6,"discountRateUnit":"Percent"}""";
            (await client.PostAsync("/api/financial-arrangements/break-even", new StringContent(request, Encoding.UTF8, "application/json")))
                .StatusCode.Should().Be(HttpStatusCode.Forbidden);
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
