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
