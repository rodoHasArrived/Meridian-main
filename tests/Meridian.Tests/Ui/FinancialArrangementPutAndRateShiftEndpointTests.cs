using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster.CashFlow;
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
/// Hypothetical put scenarios and the floating-rate shift grid over HTTP: permissioned, stateless
/// calculations whose pinned curves are resolved under the same as-of rules as the preview.
/// Expected amounts are worked by hand in each test.
/// </summary>
public sealed class FinancialArrangementPutAndRateShiftEndpointTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Guid CurveId = Guid.Parse("7b8f3a21-4cae-4f7b-9d32-6e5a1c8b0001");
    private static readonly Guid KnownVersionId = Guid.Parse("7b8f3a21-4cae-4f7b-9d32-6e5a1c8b0002");
    private static readonly Guid FutureVersionId = Guid.Parse("7b8f3a21-4cae-4f7b-9d32-6e5a1c8b0003");

    // 3-year 6% 30/360 bullet puttable from year one at par: put then, 6,000 + 100,000 = 106,000.
    private const string Puttable = """
        {"templateId":"fixed-rate-bullet","name":"Synthetic puttable","currency":"USD",
         "startDate":"2026-01-01","maturityDate":"2029-01-01","principal":100000,"paymentMonths":12,
         "dayCount":"Thirty360","rateUnit":"Percent","fixedRate":6,"repayment":{"kind":"Bullet"},
         "puts":[{"firstPutDate":"2027-01-01","cleanPricePercentOfPar":100}]}
        """;

    // 360,000 quarterly Actual/360 floater, first reset observed at 4%, +1% spread, all-in floor 4% and cap 7%.
    private const string Floater = """
        {"templateId":"floating-rate-loan","name":"Synthetic floater","currency":"USD",
         "startDate":"2026-01-01","maturityDate":"2026-07-01","principal":360000,"paymentMonths":3,
         "dayCount":"Actual360","rateUnit":"Percent","repayment":{"kind":"Bullet"},
         "floating":{"indexName":"SYNTH-SOFR","spread":1,"floor":4,"cap":7,"floorCapBasis":"AllInRate",
           "fixings":[{"resetDate":"2026-01-01","rate":4,"source":"synthetic-fixing-feed"}]}}
        """;

    [Fact]
    public async Task Put_scenarios_are_permissioned_hypothetical_reads()
    {
        await using (var app = await CreateApp(UserPermission.ViewSecurityMaster))
        {
            using var client = app.GetTestClient();
            var preview = await Post(client, "/api/financial-arrangements/preview", $$"""{"definition":{{Puttable}}}""");
            preview.StatusCode.Should().Be(HttpStatusCode.OK);
            using (var body = JsonDocument.Parse(await preview.Content.ReadAsStringAsync()))
            {
                body.RootElement.GetProperty("totals").GetProperty("totalPayments").GetDecimal().Should().Be(118_000m);
                body.RootElement.GetProperty("definition").GetProperty("puts")[0].GetProperty("firstPutDate").GetString().Should().Be("2027-01-01");
                body.RootElement.GetProperty("capabilities").EnumerateArray()
                    .Should().Contain(c => c.GetProperty("capability").GetString() == "PutOptionality" && c.GetProperty("level").GetString() == "Partial");
            }

            var scenarios = await Post(client, "/api/financial-arrangements/put-scenarios", $$"""{"definition":{{Puttable}},"exerciseDates":["2027-01-01"]}""");
            scenarios.StatusCode.Should().Be(HttpStatusCode.OK);
            using (var body = JsonDocument.Parse(await scenarios.Content.ReadAsStringAsync()))
            {
                var root = body.RootElement;
                root.GetProperty("isOptionValue").GetBoolean().Should().BeFalse();
                root.GetProperty("grantsTransactionAuthority").GetBoolean().Should().BeFalse();
                root.GetProperty("toMaturity").GetProperty("totals").GetProperty("totalPayments").GetDecimal().Should().Be(118_000m);
                var put = root.GetProperty("puts")[0];
                put.GetProperty("exerciseDate").GetString().Should().Be("2027-01-01");
                put.GetProperty("isConfirmedRedemption").GetBoolean().Should().BeFalse();
                put.GetProperty("totals").GetProperty("totalPayments").GetDecimal().Should().Be(106_000m);
                put.GetProperty("totalPaymentsDeltaVsMaturity").GetDecimal().Should().Be(-12_000m);
            }

            (await client.PostAsJsonAsync("/api/financial-arrangements/put-scenarios", new { }, Json)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        await using (var app = await CreateApp((UserPermission)0))
        {
            using var client = app.GetTestClient();
            (await Post(client, "/api/financial-arrangements/put-scenarios", $$"""{"definition":{{Puttable}}}""")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task Rate_shift_grid_resolves_pinned_curves_and_refuses_future_observations()
    {
        await using var app = await CreateApp(UserPermission.ViewDirectLending);
        using var client = app.GetTestClient();

        // A curve version recorded after the as-of date is a future observation: refused, nothing shifted.
        var refused = await Post(client, "/api/financial-arrangements/rate-shifts",
            $$"""{"definition":{{Floater}},"curvePins":[{"benchmarkKey":"SYNTH-SOFR","curveId":"{{CurveId}}","curveVersionId":"{{FutureVersionId}}"}]}""");
        refused.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var body = JsonDocument.Parse(await refused.Content.ReadAsStringAsync()))
        {
            body.RootElement.GetProperty("scenarios").GetArrayLength().Should().Be(0);
            body.RootElement.GetProperty("diagnostics").EnumerateArray().Should().Contain(d => d.GetProperty("code").GetString() == "CurveOutsideCutoff");
        }

        // Known curve at 4%: projected P2 (91 days) is 1,000 × 91 × (4% + shift + 1%), bounded to [4%, 7%].
        var grid = await Post(client, "/api/financial-arrangements/rate-shifts",
            $$"""{"definition":{{Floater}},"curvePins":[{"benchmarkKey":"SYNTH-SOFR","curveId":"{{CurveId}}","curveVersionId":"{{KnownVersionId}}"}]}""");
        grid.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var body = JsonDocument.Parse(await grid.Content.ReadAsStringAsync()))
        {
            var root = body.RootElement;
            root.GetProperty("isRiskMeasure").GetBoolean().Should().BeFalse();
            root.GetProperty("grantsTransactionAuthority").GetBoolean().Should().BeFalse();
            var rows = root.GetProperty("scenarios").EnumerateArray().ToArray();
            rows.Select(r => r.GetProperty("scenario").GetString()).Should().Equal("Down300", "Down200", "Down100", "Base", "Up100", "Up200", "Up300");
            var down300 = rows[0].GetProperty("periods")[1];
            down300.GetProperty("interest").GetDecimal().Should().Be(3_640m);
            down300.GetProperty("unboundedInterest").GetDecimal().Should().Be(1_820m);
            down300.GetProperty("bound").GetString().Should().Be("Floor");
            down300.GetProperty("boundEffect").GetDecimal().Should().Be(1_820m);
            var up300 = rows[6];
            up300.GetProperty("capBindingPeriods").GetInt32().Should().Be(1);
            up300.GetProperty("boundEffect").GetDecimal().Should().Be(-910m);
            up300.GetProperty("interestDeltaVsBase").GetDecimal().Should().Be(1_820m);
        }

        (await client.PostAsJsonAsync("/api/financial-arrangements/rate-shifts", new { }, Json)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private static Task<HttpResponseMessage> Post(HttpClient client, string route, string json)
        => client.PostAsync(route, new StringContent(json, Encoding.UTF8, "application/json"));

    private static async Task<WebApplication> CreateApp(UserPermission permissions)
    {
        var curves = Substitute.For<ISecurityCurveStore>();
        curves.GetDefinitionAsync(CurveId, Arg.Any<CancellationToken>()).Returns(new SecurityCurveDefinitionDto(CurveId, "SYNTH-SOFR",
            SecurityCurveKind.Forward, "USD", "SYNTH-SOFR", null, "ACT/360", SecurityCurveInterpolation.Linear, "synthetic", null, "test", DateTimeOffset.UnixEpoch));
        curves.GetVersionByIdAsync(CurveId, KnownVersionId, Arg.Any<CancellationToken>()).Returns(new SecurityCurveVersionDto(KnownVersionId, CurveId, "SYNTH-SOFR", 1,
            new DateOnly(2026, 1, 1), new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), null, "synthetic", "test",
            [new SecurityCurvePointDto(new DateOnly(2026, 12, 31), .04m)], "hash-known"));
        curves.GetVersionByIdAsync(CurveId, FutureVersionId, Arg.Any<CancellationToken>()).Returns(new SecurityCurveVersionDto(FutureVersionId, CurveId, "SYNTH-SOFR", 2,
            new DateOnly(2026, 6, 1), new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero), null, "synthetic", "test",
            [new SecurityCurvePointDto(new DateOnly(2026, 12, 31), .04m)], "hash-future"));

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IFinancialArrangementWorkbenchService>(new FinancialArrangementWorkbenchService(curveStore: curves));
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
