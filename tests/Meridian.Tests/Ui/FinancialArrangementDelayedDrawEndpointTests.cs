using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
/// Delayed-draw terms over HTTP in the browser's shape (decimals as strings). Hand-worked: 60,000 for
/// six months and 100,000 for six months at 6% is 1,800 + 3,000; the 1% fee on 40,000 undrawn for six
/// months is 200.
/// </summary>
public sealed class FinancialArrangementDelayedDrawEndpointTests
{
    private const string Terms = """
        {"templateId":"fixed-rate-delayed-draw-loan","name":"Build-out facility","currency":"USD",
         "startDate":"2026-01-01","maturityDate":"2027-01-01","principal":"100000","paymentMonths":12,
         "dayCount":"Thirty360","rateUnit":"Percent","fixedRate":"6","repayment":{"kind":"Bullet"},
         "fees":[{"feeId":"commitment","kind":"Commitment","basis":"AnnualRateOnUndrawnCommitment","amount":"1"}],
         "delayedDraw":{"commitmentTerminationDate":"2026-12-01","draws":[{"date":"2026-01-01","amount":"60000"},{"date":"2026-07-01","amount":"40000"}]}}
        """;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task A_draw_schedule_is_calculated_exported_and_reproduced_on_a_fresh_host()
    {
        string package;
        await using (var app = await CreateApp())
        {
            using var client = app.GetTestClient();
            var root = await Post(client, "preview", $$"""{"definition":{{Terms}}}""");
            root["isCalculated"]!.GetValue<bool>().Should().BeTrue();
            root["totals"]!["interest"]!.GetValue<decimal>().Should().Be(4_800m);
            root["totals"]!["fees"]!.GetValue<decimal>().Should().Be(200m);
            root["totals"]!["totalPayments"]!.GetValue<decimal>().Should().Be(105_000m);
            root["totals"]!["drawdowns"]!.GetValue<decimal>().Should().Be(100_000m);
            root["commitment"]!["reconciles"]!.GetValue<bool>().Should().BeTrue();
            root["grantsTransactionAuthority"]!.GetValue<bool>().Should().BeFalse();
            package = (await Post(client, "evidence/export", $$"""{"definition":{{Terms}}}""")).ToJsonString();
        }

        await using var reopened = await CreateApp();
        using var second = reopened.GetTestClient();
        var replay = await Post(second, "evidence/replay", new JsonObject { ["packageJson"] = package }.ToJsonString());
        replay["verified"]!.GetValue<bool>().Should().BeTrue();
        decimal.Parse(replay["replay"]!["totals"]!["totalPayments"]!.GetValue<string>(), CultureInfo.InvariantCulture).Should().Be(105_000m);
    }

    /// <summary>
    /// The browser's full shape for a loan with a short first period, a cancellation and a term-out. Drawn 60,000 on 15 February
    /// at 6% 30/360 quarterly: 46 days is 460, then 900, 900 and 450 as 30,000 is repaid from 1 October. The 1% fee: 40,000 for
    /// 46 days is 51.11111111, 40,000 for 30 days is 33.33333333; nothing is undrawn after the 1 May cancellation.
    /// </summary>
    [Fact]
    public async Task A_cancelled_and_amortizing_commitment_is_calculated_and_reproduced()
    {
        const string body = """
            {"definition":{"templateId":"fixed-rate-delayed-draw-loan","name":"Term-out","currency":"USD",
             "startDate":"2026-02-15","maturityDate":"2027-01-01","principal":"100000","paymentMonths":3,
             "dayCount":"Thirty360","rateUnit":"Percent","fixedRate":"6","repayment":{"kind":"InterestOnlyThenEqualPrincipal","interestOnlyPeriods":2},
             "fees":[{"feeId":"commitment","kind":"Commitment","basis":"AnnualRateOnUndrawnCommitment","amount":"1"}],
             "conventions":{"businessDayConvention":null,"accrualAdjusted":null,"paymentCalendars":[],"paymentLagBusinessDays":null,"rollConvention":null,
              "endOfMonthRule":null,"firstRegularDate":"2026-04-01","lastRegularDate":null,"direction":null,"stubPolicy":null,"couponRateUnit":null,"couponCashBasis":null},
             "delayedDraw":{"commitmentTerminationDate":"2026-06-01","draws":[{"date":"2026-02-15","amount":"60000"}],
              "reductions":[{"date":"2026-05-01","amount":"40000","reason":"Cancellation notice"}]}}}
            """;
        await using var app = await CreateApp();
        using var client = app.GetTestClient();

        var root = await Post(client, "preview", body);
        root["isCalculated"]!.GetValue<bool>().Should().BeTrue(root["diagnostics"]!.ToJsonString());
        decimal[] Amounts(string component) => root["cashFlows"]!.AsArray().Where(l => l!["component"]!.GetValue<string>() == component)
            .Select(l => l!["amount"]!.GetValue<decimal>()).ToArray();
        Amounts("Interest").Should().Equal(460m, 900m, 900m, 450m);
        Amounts("Principal").Should().Equal(30_000m, 30_000m);
        Amounts("Fee").Should().Equal(51.11111111m, 33.33333333m);
        root["commitment"]!["totalCancelled"]!.GetValue<decimal>().Should().Be(40_000m);

        var package = (await Post(client, "evidence/export", body)).ToJsonString();
        (await Post(client, "evidence/replay", new JsonObject { ["packageJson"] = package }.ToJsonString()))["verified"]!.GetValue<bool>().Should().BeTrue();

        // A reduction without its amount is a malformed request, not a zero.
        (await client.PostAsync("/api/financial-arrangements/preview", new StringContent(body.Replace("\"amount\":\"40000\",", "", StringComparison.Ordinal), Encoding.UTF8, "application/json")))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("\"amount\":\"40000\"", "\"amount\":\"40000.01\"", "DrawsExceedCommitment")]
    [InlineData("\"kind\":\"Bullet\"", "\"kind\":\"EqualPrincipal\"", "RepaymentNotSupportedByTemplate")]
    public async Task An_incoherent_schedule_returns_its_reason_and_no_cash(string from, string to, string code)
    {
        await using var app = await CreateApp();
        using var client = app.GetTestClient();

        var root = await Post(client, "preview", $$"""{"definition":{{Terms.Replace(from, to, StringComparison.Ordinal)}}}""");

        root["isCalculated"]!.GetValue<bool>().Should().BeFalse();
        root["cashFlows"]!.AsArray().Should().BeEmpty();
        root["diagnostics"]!.AsArray().Select(d => d!["code"]!.GetValue<string>()).Should().Contain(code);
    }

    [Theory]
    [InlineData("\"commitmentTerminationDate\":\"2026-12-01\",", "")]
    [InlineData(",\"amount\":\"40000\"", "")]
    public async Task A_draw_term_left_out_is_refused_rather_than_defaulted(string from, string to)
    {
        await using var app = await CreateApp();
        using var client = app.GetTestClient();

        var response = await client.PostAsync("/api/financial-arrangements/preview",
            new StringContent($$"""{"definition":{{Terms.Replace(from, to, StringComparison.Ordinal)}}}""", Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private static async Task<JsonNode> Post(HttpClient client, string route, string body)
    {
        var response = await client.PostAsync($"/api/financial-arrangements/{route}", new StringContent(body, Encoding.UTF8, "application/json"));
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        return JsonNode.Parse(text)!;
    }

    private static async Task<WebApplication> CreateApp()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IFinancialArrangementWorkbenchService>(new FinancialArrangementWorkbenchService(new StaticBusinessDayCalendarSource([])));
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
