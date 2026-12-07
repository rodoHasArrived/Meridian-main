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
